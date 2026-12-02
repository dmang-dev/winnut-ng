using WinNutNg.Nut;

namespace WinNutNg.Core.Monitoring;

public enum UpsEventKind
{
    OnBattery,
    OnLine,
    LowBattery,
    ReplaceBattery,
    Overload,
    ForcedShutdown,
}

/// <summary>Turns consecutive snapshots into the power events worth telling the user about.</summary>
public static class UpsEventDetector
{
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

        if (added.HasFlag(UpsStatusCodes.LowBattery))
        {
            events.Add(UpsEventKind.LowBattery);
        }

        if (added.HasFlag(UpsStatusCodes.ReplaceBattery))
        {
            events.Add(UpsEventKind.ReplaceBattery);
        }

        if (added.HasFlag(UpsStatusCodes.Overloaded))
        {
            events.Add(UpsEventKind.Overload);
        }

        if (added.HasFlag(UpsStatusCodes.ForcedShutdown))
        {
            events.Add(UpsEventKind.ForcedShutdown);
        }

        return events;
    }
}
