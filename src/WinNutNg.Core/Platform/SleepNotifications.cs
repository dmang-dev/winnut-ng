using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace WinNutNg.Core.Platform;

/// <summary>
/// Tells when Windows goes to sleep and when it wakes, through <c>PowerRegisterSuspendResumeNotification</c>. Windows
/// calls the handlers one at a time, and waits (up to its own limit) for <c>suspending</c> to return before it sleeps.
/// Unlike <c>SystemEvents.PowerModeChanged</c>, this also reports a wake with nobody at the computer (a wake timer,
/// Wake-on-LAN, maintenance), which Windows announces only as "resume automatic". Unlike a service's
/// <c>OnPowerEvent</c>, which .NET queues on the thread pool, the order is kept and sleep waits for the handler.
/// </summary>
/// <remarks>
/// <c>resumed</c> runs once per wake, on Windows' own thread, like <c>suspending</c>, and never while the other is still
/// running. Neither may throw: an exception is swallowed so it can't reach Windows, so handlers report their own errors.
/// </remarks>
public sealed unsafe partial class SleepNotifications : IDisposable
{
    private const uint DeviceNotifyCallback = 2;
    private const uint PbtApmSuspend = 0x4;
    private const uint PbtApmResumeSuspend = 0x7;
    private const uint PbtApmResumeAutomatic = 0x12;

    private readonly Action _suspending;
    private readonly Action _resumed;
    private readonly Lock _sync = new();
    private GCHandle _self;
    private IntPtr _parameters;
    private IntPtr _registration;
    private bool _asleep;

    public SleepNotifications(Action suspending, Action resumed)
    {
        _suspending = suspending ?? throw new ArgumentNullException(nameof(suspending));
        _resumed = resumed ?? throw new ArgumentNullException(nameof(resumed));
        _self = GCHandle.Alloc(this);
        _parameters = Marshal.AllocHGlobal(sizeof(SubscribeParameters));
        *(SubscribeParameters*)_parameters = new SubscribeParameters
        {
            Callback = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint>)&OnNotify,
            Context = GCHandle.ToIntPtr(_self),
        };

        var error = PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, _parameters, out _registration);
        if (error != 0)
        {
            Free();
            throw new Win32Exception((int)error);
        }
    }

    /// <summary>
    /// Follows sleep and wake. If Windows refuses, logs why and returns an object that does nothing: monitoring matters
    /// more than following sleep.
    /// </summary>
    public static IDisposable Follow(Action suspending, Action resumed, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            return new SleepNotifications(suspending, resumed);
        }
        catch (Win32Exception ex)
        {
            LogNotFollowing(log, ex);
            return new Nothing();
        }
    }

    /// <summary>What Windows reports, for tests: <c>4</c> suspend, <c>7</c> resume by the user, <c>0x12</c> resume.</summary>
    internal void Notify(uint type)
    {
        // One at a time, handlers included: a wake must not overtake the sleep it follows.
        lock (_sync)
        {
            switch (type)
            {
                case PbtApmSuspend when !_asleep:
                    _asleep = true;
                    _suspending();
                    break;

                // Every wake brings "resume automatic", and a wake by the user also "resume suspend": act on the first.
                case PbtApmResumeAutomatic or PbtApmResumeSuspend when _asleep:
                    _asleep = false;
                    _resumed();
                    break;
            }
        }
    }

    public void Dispose()
    {
        if (_registration != IntPtr.Zero)
        {
            _ = PowerUnregisterSuspendResumeNotification(_registration);
            _registration = IntPtr.Zero;
        }

        Free();
    }

    private void Free()
    {
        if (_parameters != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_parameters);
            _parameters = IntPtr.Zero;
        }

        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint OnNotify(IntPtr context, uint type, IntPtr setting)
    {
#pragma warning disable CA1031 // Nothing may escape into Windows' power manager.
        try
        {
            if (GCHandle.FromIntPtr(context).Target is SleepNotifications self)
            {
                self.Notify(type);
            }
        }
        catch (Exception)
        {
        }
#pragma warning restore CA1031

        return 0;
    }

    [LoggerMessage(LogLevel.Warning, "Can't follow sleep and wake; a countdown won't pause while the computer sleeps")]
    private static partial void LogNotFollowing(ILogger logger, Exception ex);

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerRegisterSuspendResumeNotification(uint flags, IntPtr recipient, out IntPtr registrationHandle);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);
}
