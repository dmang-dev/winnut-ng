using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinNutNg.Core.Platform;

public enum PowerAction
{
    Shutdown,
    Sleep,
    Hibernate,

    /// <summary>Only for schedules (<see cref="Settings.PowerSchedule"/>).</summary>
    Restart,
}

/// <summary>What this computer's firmware and Windows offer, from <c>GetPwrCapabilities</c> (as <c>powercfg /a</c> shows).</summary>
/// <param name="ModernStandby">S0 low-power idle ("AoAc"), which laptops have instead of S3.</param>
/// <param name="HibernationFile">Hibernation is turned on (<c>powercfg /hibernate on</c>).</param>
public readonly record struct PowerCapabilities(bool S1, bool S2, bool S3, bool S4, bool S5, bool HibernationFile, bool ModernStandby);

/// <summary>Shuts down, sleeps or hibernates Windows.</summary>
public static unsafe partial class PowerActions
{
    /// <summary>Reads what this computer offers. Null if Windows doesn't say.</summary>
    public static PowerCapabilities? GetCapabilities()
    {
        // SYSTEM_POWER_CAPABILITIES is 76 bytes of BOOLEANs, then counts and enums; only the leading BOOLEANs are read.
        var buffer = stackalloc byte[256];
        if (!GetPwrCapabilities(buffer))
        {
            return null;
        }

        return new PowerCapabilities(
            S1: buffer[3] != 0,
            S2: buffer[4] != 0,
            S3: buffer[5] != 0,
            S4: buffer[6] != 0,
            S5: buffer[7] != 0,
            HibernationFile: buffer[8] != 0,
            ModernStandby: buffer[20] != 0);
    }

    /// <summary>
    /// Whether this computer can do <paramref name="action"/>. It can always shut down. Hibernating needs S4 and
    /// hibernation turned on; sleeping needs S1–S3 or Modern Standby. If Windows doesn't say, assume it can.
    /// </summary>
    public static bool IsAvailable(PowerAction action) => GetCapabilities() is not { } c || action switch
    {
        PowerAction.Hibernate => c.S4 && c.HibernationFile,
        PowerAction.Sleep => c.S1 || c.S2 || c.S3 || c.ModernStandby,
        _ => true,
    };

    /// <summary>What actually happens for <paramref name="action"/> here: itself, or a shutdown if it isn't available.</summary>
    public static PowerAction Effective(PowerAction action) => IsAvailable(action) ? action : PowerAction.Shutdown;

    /// <summary>
    /// Carries out <paramref name="action"/>. A shutdown is recorded in Windows as unplanned, for a power failure; a
    /// restart (which only a schedule asks for) as planned.
    /// </summary>
    public static void Execute(PowerAction action, bool forceCloseApplications)
    {
        switch (action)
        {
            case PowerAction.Restart:
                using (Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                    Arguments = forceCloseApplications ? "/r /f /t 0 /d p:0:0" : "/r /t 0 /d p:0:0",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }))
                {
                }

                break;
            case PowerAction.Shutdown:
                using (Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                    Arguments = forceCloseApplications ? "/s /f /t 0 /d u:6:12" : "/s /t 0 /d u:6:12",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }))
                {
                }

                break;
            case PowerAction.Sleep:
            case PowerAction.Hibernate:
                if (!SetSuspendState(action == PowerAction.Hibernate, forceCloseApplications, false))
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, null);
        }
    }

    [LibraryImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool GetPwrCapabilities(byte* capabilities);

    [LibraryImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetSuspendState(
        [MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
        [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);
}
