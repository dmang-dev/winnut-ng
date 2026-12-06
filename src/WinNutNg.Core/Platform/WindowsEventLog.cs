using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.Platform;

public enum EventLogLevel
{
    Information,
    Warning,
    Error,
}

/// <summary>One entry for the Windows event log.</summary>
/// <param name="Id">The event ID: 1000 + the UPS event, 2000 + the power action's outcome, 3000 + an action's outcome.</param>
public sealed record EventLogEntry(int Id, EventLogLevel Level, string Message);

/// <summary>
/// Copies power, connection and shutdown events, the power action and failed event actions to the Windows Application
/// log under the source WinNUT-ng, for monitoring tools that read the event log. In English, like other services'
/// entries. Only where the installer registered the source: registering needs an administrator, and an unregistered
/// source makes Event Viewer show "the description cannot be found" around each message.
/// </summary>
public sealed partial class WindowsEventLog : IDisposable
{
    public const string Source = "WinNUT-ng";

    /// <summary>Where Windows keeps the source's registration, under HKLM.</summary>
    public const string RegistryKey = @"SYSTEM\CurrentControlSet\Services\EventLog\Application\" + Source;

    public const int UpsEventBase = 1000;
    public const int PowerActionBase = 2000;
    public const int ActionBase = 3000;

    private readonly IUpsEngine _engine;
    private readonly Func<bool> _enabled;
    private readonly Action<EventLogEntry> _write;
    private readonly ILogger _log;
    private int _failures;

    /// <param name="enabled">Whether to write now; read for every entry, so a settings change applies at once.</param>
    /// <param name="write">Writes one entry; <see cref="ReportEvent"/> unless a test gives another.</param>
    public WindowsEventLog(IUpsEngine engine, Func<bool> enabled, Action<EventLogEntry> write, ILogger log)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _enabled = enabled ?? throw new ArgumentNullException(nameof(enabled));
        _write = write ?? throw new ArgumentNullException(nameof(write));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _engine.EventRaised += OnEvent;
        _engine.PowerActionReported += OnPowerAction;
        _engine.ActionReported += OnAction;
    }

    /// <summary>Follows <paramref name="engine"/> into the event log, or returns null (and logs why) where the source isn't registered.</summary>
    public static WindowsEventLog? Attach(IUpsEngine engine, Func<bool> enabled, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (!IsRegistered())
        {
            LogNotRegistered(log);
            return null;
        }

        return new WindowsEventLog(engine, enabled, ReportEvent, log);
    }

    /// <summary>Whether the installer registered the source. Any user may read the key.</summary>
    public static bool IsRegistered()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(RegistryKey);
            return key is not null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _engine.EventRaised -= OnEvent;
        _engine.PowerActionReported -= OnPowerAction;
        _engine.ActionReported -= OnAction;
    }

    /// <summary>The entry for a UPS event; null for the Test button's and for a condition that cleared.</summary>
    public static EventLogEntry? Of(UpsEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Cleared || e.Kind == UpsEventKind.Test)
        {
            return null;
        }

        var level = e.Kind switch
        {
            UpsEventKind.LowBattery or UpsEventKind.ForcedShutdown or UpsEventKind.Overload or UpsEventKind.PowerReturnNotRequested => EventLogLevel.Error,
            UpsEventKind.OnBattery or UpsEventKind.ReplaceBattery or UpsEventKind.ConnectionLost or UpsEventKind.ShutdownStarting
                or UpsEventKind.BeforeShutdown or UpsEventKind.BatteryTestNotStarted or UpsEventKind.BatteryAgeReached
                or UpsEventKind.PowerReturnRequested => EventLogLevel.Warning,
            UpsEventKind.BatteryTestResult when !UpsEventDetector.IsPass(e.Detail) => EventLogLevel.Warning,
            _ => EventLogLevel.Information,
        };
        var sentence = EventSentences.English(e);
        var note = e.Kind switch
        {
            UpsEventKind.ShutdownStarting or UpsEventKind.BeforeShutdown when !string.IsNullOrEmpty(e.Detail) => $" Reason: {e.Detail}.",
            UpsEventKind.ShutdownCancelled when !string.IsNullOrEmpty(e.Detail) => $" Reason: {e.Detail}.",
            _ => string.Empty,
        };
        return new EventLogEntry(UpsEventBase + (int)e.Kind, level, $"{Title(e.UpsTitle)}: {sentence}{note}");
    }

    /// <summary>The entry for the power action.</summary>
    public static EventLogEntry Of(PowerActionNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        var (verb, noun) = notice.Action switch
        {
            PowerAction.Sleep => ("sleep", "sleep"),
            PowerAction.Hibernate => ("hibernate", "hibernation"),
            PowerAction.Restart => ("restart", "restart"),
            _ => ("shut down", "shutdown"),
        };
        var (level, sentence) = notice.Outcome switch
        {
            PowerActionOutcome.Preparing => (EventLogLevel.Warning, $"The countdown has ended; waiting for pre-shutdown programs before the {noun}."),
            PowerActionOutcome.Simulated => (EventLogLevel.Warning, $"Test mode: this computer would {verb} now."),
            PowerActionOutcome.Executing => (EventLogLevel.Warning, $"This computer is going to {verb} now."),
            PowerActionOutcome.ShuttingDownInstead => (EventLogLevel.Error,
                $"This computer can't {verb}{(notice.Error is { Length: > 0 } error ? $" ({error})" : string.Empty)}, so it is shutting down instead."),
            _ => (EventLogLevel.Error, $"The {noun} failed: {notice.Error}"),
        };
        var because = notice.Pending.IsScheduled ? "Scheduled" : $"{Title(notice.Pending.UpsTitle)}, {notice.Pending.Trigger}";
        return new EventLogEntry(PowerActionBase + (int)notice.Outcome, level, $"{sentence} ({because})");
    }

    /// <summary>The entry for an event action that failed or was refused; null for the others, which aren't news.</summary>
    public static EventLogEntry? Of(ActionNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        if (notice.Event == UpsEventKind.Test || notice.Outcome is not (ActionOutcome.Failed or ActionOutcome.Refused))
        {
            return null;
        }

        var verb = notice.Outcome == ActionOutcome.Refused ? "was refused" : "failed";
        return new EventLogEntry(ActionBase + (int)notice.Outcome, notice.Outcome == ActionOutcome.Refused ? EventLogLevel.Error : EventLogLevel.Warning,
            $"Action \"{notice.ActionName}\" {verb} ({notice.Event} on {Title(notice.UpsTitle)}): {notice.Detail}");
    }

    private static string Title(string title) => string.IsNullOrWhiteSpace(title) ? "WinNUT-ng" : title;

    private void OnEvent(object? sender, UpsEvent e) => Write(Of(e));

    private void OnPowerAction(object? sender, PowerActionNotice notice) => Write(Of(notice));

    private void OnAction(object? sender, ActionNotice notice) => Write(Of(notice));

    private void Write(EventLogEntry? entry)
    {
        if (entry is null || !_enabled())
        {
            return;
        }

        try
        {
            _write(entry);
        }
#pragma warning disable CA1031 // The event log is a copy; nothing may stop monitoring for it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Said once, and again every hundredth time, so a broken event log doesn't fill the file log.
            if (Interlocked.Increment(ref _failures) % 100 == 1)
            {
                LogWriteFailed(_log, ex);
            }
        }
    }

    /// <summary>Writes one entry to the Application log through the registered source.</summary>
    public static void ReportEvent(EventLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var handle = RegisterEventSourceW(null, Source);
        if (handle == IntPtr.Zero)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "RegisterEventSource failed.");
        }

        try
        {
            ushort type = entry.Level switch
            {
                EventLogLevel.Error => 0x0001,   // EVENTLOG_ERROR_TYPE
                EventLogLevel.Warning => 0x0002, // EVENTLOG_WARNING_TYPE
                _ => 0x0004,                     // EVENTLOG_INFORMATION_TYPE
            };

            // The registered message file (EventLogMessages.dll) prints the one string as it is. 31 839 characters is the
            // most an entry may hold.
            var message = entry.Message.Length > 31_000 ? entry.Message[..31_000] : entry.Message;
            var text = Marshal.StringToHGlobalUni(message);
            try
            {
                unsafe
                {
                    var strings = stackalloc IntPtr[1];
                    strings[0] = text;
                    if (!ReportEventW(handle, type, 0, (uint)entry.Id, IntPtr.Zero, 1, 0, strings, IntPtr.Zero))
                    {
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "ReportEvent failed.");
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(text);
            }
        }
        finally
        {
            DeregisterEventSource(handle);
        }
    }

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr RegisterEventSourceW(string? uncServerName, string sourceName);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool ReportEventW(IntPtr eventLog, ushort type, ushort category, uint eventId, IntPtr userSid,
        ushort numStrings, uint dataSize, IntPtr* strings, IntPtr rawData);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeregisterEventSource(IntPtr eventLog);

    [LoggerMessage(LogLevel.Information, "The Windows event log source WinNUT-ng isn't registered (a portable copy?); events go to the file log only")]
    private static partial void LogNotRegistered(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "Couldn't write to the Windows event log")]
    private static partial void LogWriteFailed(ILogger logger, Exception ex);
}
