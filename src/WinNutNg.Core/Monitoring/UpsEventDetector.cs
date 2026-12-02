using WinNutNg.Nut;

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

        var before = previous is { IsStale: false } ? previous.Status.Flags : UpsStatusCodes.None;
        var added = current.Status.Flags & ~before;
        var events = new List<UpsEventKind>();

        if (added.HasFlag(UpsStatusCodes.OnBattery))
        {
            events.Add(UpsEventKind.OnBattery);
        }

        if (added.HasFlag(UpsStatusCodes.Online) && before.HasFlag(UpsStatusCodes.OnBattery))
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
