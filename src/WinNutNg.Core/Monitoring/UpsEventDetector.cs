using NutSharp;

namespace WinNutNg.Core.Monitoring;

public enum UpsEventKind
{
    /// <summary>The UPS switched to battery (OB appeared).</summary>
    OnBattery,

    /// <summary>Mains power is back (OL appeared after OB).</summary>
    OnLine,

    LowBattery,
    ReplaceBattery,
    Overload,
    ForcedShutdown,

    /// <summary>The connection to the NUT server dropped; the monitor is reconnecting.</summary>
    ConnectionLost,

    /// <summary>The monitor reconnected after <see cref="ConnectionLost"/>.</summary>
    ConnectionRestored,

    /// <summary>The shutdown countdown started.</summary>
    ShutdownStarting,

    /// <summary>The shutdown countdown was cancelled.</summary>
    ShutdownCancelled,

    /// <summary>The countdown ended; the power action comes next.</summary>
    BeforeShutdown,

    /// <summary>Not a real event: an action's Test button.</summary>
    Test,

    /// <summary>A scheduled battery test started.</summary>
    BatteryTestStarted,

    /// <summary>A scheduled battery test couldn't start; <see cref="Engine.UpsEvent.Detail"/> says why.</summary>
    BatteryTestNotStarted,

    /// <summary>A battery test ended, however it was started; <see cref="Engine.UpsEvent.Detail"/> has the UPS's result.</summary>
    BatteryTestResult,

    /// <summary>
    /// The battery reached the replacement age set for the UPS; <see cref="Engine.UpsEvent.Detail"/> has the battery's
    /// date, yyyy-MM-dd. Raised once, then every 30 days until the date changes.
    /// </summary>
    BatteryAgeReached,

    /// <summary>
    /// Just before this computer shut down or hibernated, the UPS was asked to turn its output off and on again when mains
    /// returns (<c>shutdown.return</c>); <see cref="Engine.UpsEvent.Detail"/> has the delay in seconds.
    /// </summary>
    PowerReturnRequested,

    /// <summary>The UPS was meant to be asked that, but couldn't be; <see cref="Engine.UpsEvent.Detail"/> says why.</summary>
    PowerReturnNotRequested,
}

/// <summary>Turns consecutive snapshots into the power events worth telling the user about.</summary>
public static class UpsEventDetector
{
    /// <summary>The flags behind events that end when the flag goes away.</summary>
    private static readonly (UpsStatusCodes Flag, UpsEventKind Kind)[] Conditions =
    [
        (UpsStatusCodes.LowBattery, UpsEventKind.LowBattery),
        (UpsStatusCodes.ReplaceBattery, UpsEventKind.ReplaceBattery),
        (UpsStatusCodes.Overloaded, UpsEventKind.Overload),
        (UpsStatusCodes.ForcedShutdown, UpsEventKind.ForcedShutdown),
    ];

    public static IReadOnlyList<UpsEventKind> Detect(UpsSnapshot? previous, UpsSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (current.IsStale || current.Status.Flags == UpsStatusCodes.None)
        {
            return [];
        }

        var fresh = previous is { IsStale: false } ? previous : null;
        var before = fresh?.Status.Flags ?? UpsStatusCodes.None;
        var added = current.Status.Flags & ~before;
        var events = new List<UpsEventKind>();

        if (added.HasFlag(UpsStatusCodes.OnBattery))
        {
            events.Add(UpsEventKind.OnBattery);
        }

        // Back on mains (see UpsSnapshot.IsOnline, which counts CAL without OB) after being on battery.
        if (current.IsOnline && fresh?.IsOnline != true && before.HasFlag(UpsStatusCodes.OnBattery))
        {
            events.Add(UpsEventKind.OnLine);
        }

        foreach (var (flag, kind) in Conditions)
        {
            if (added.HasFlag(flag))
            {
                events.Add(kind);
            }
        }

        return events;
    }

    /// <summary>The UPS's <c>ups.test.result</c>, when a battery test has just ended; otherwise null.</summary>
    public static string? DetectTestResult(UpsSnapshot? previous, UpsSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (previous is null or { IsStale: true } || current.IsStale
            || !current.Variables.TryGetValue(TestResultVariable, out var result) || string.IsNullOrWhiteSpace(result)
            || previous.Variables.GetValueOrDefault(TestResultVariable) == result)
        {
            return null;
        }

        // Not an ending: a test that started or was scheduled, or a UPS that forgot its last result.
        return result.Contains("progress", StringComparison.OrdinalIgnoreCase)
            || result.Contains("scheduled", StringComparison.OrdinalIgnoreCase)
            || result.Contains("no test", StringComparison.OrdinalIgnoreCase)
            ? null
            : result.Trim();
    }

    /// <summary>Whether a test result reads as a pass, such as "Done and passed".</summary>
    public static bool IsPass(string? result) => result?.Contains("pass", StringComparison.OrdinalIgnoreCase) == true;

    private const string TestResultVariable = "ups.test.result";

    /// <summary>
    /// Conditions that ended between two readings: their flag was set and now isn't. Mains power returning is the
    /// <see cref="UpsEventKind.OnLine"/> event itself, so it isn't repeated here.
    /// </summary>
    public static IReadOnlyList<UpsEventKind> DetectCleared(UpsSnapshot? previous, UpsSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (previous is null or { IsStale: true } || current.IsStale || current.Status.Flags == UpsStatusCodes.None)
        {
            return [];
        }

        var removed = previous.Status.Flags & ~current.Status.Flags;
        return [.. Conditions.Where(c => removed.HasFlag(c.Flag)).Select(c => c.Kind)];
    }
}
