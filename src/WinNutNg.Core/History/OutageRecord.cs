using System.Text.Json.Serialization;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.History;

/// <summary>How an outage ended.</summary>
public enum OutageEnd
{
    /// <summary>Still going.</summary>
    Ongoing,

    /// <summary>Mains power came back.</summary>
    PowerRestored,

    /// <summary>WinNUT-ng shut the computer down (or put it to sleep) during the outage.</summary>
    Shutdown,

    /// <summary>Monitoring of the UPS stopped: disconnected by hand, settings changed, or WinNUT-ng closed.</summary>
    MonitoringStopped,

    /// <summary>WinNUT-ng stopped without saying how it ended: a crash, the power failing, or the process being killed.</summary>
    Unknown,
}

/// <summary>What happened to the computer during an outage.</summary>
public enum OutageShutdown
{
    None,

    /// <summary>Test mode: the shutdown was only logged.</summary>
    Simulated,

    Executed,
    Failed,
}

[Flags]
public enum OutageNotes
{
    None = 0,

    /// <summary>The UPS was already on battery at the first reading, so the outage is at least this long.</summary>
    StartedBeforeMonitoring = 1,

    /// <summary>The connection was lost during the outage, so the end is when the next reading came, not when power returned.</summary>
    EndApproximate = 2,
}

/// <summary>One power outage on one UPS. Times are UTC.</summary>
public sealed record OutageRecord
{
    public Guid ProfileId { get; init; }

    /// <summary>The UPS's name in WinNUT-ng.</summary>
    public string Ups { get; init; } = string.Empty;

    /// <summary><c>ups@host:port</c>.</summary>
    public string UpsId { get; init; } = string.Empty;

    public DateTimeOffset Start { get; init; }

    public DateTimeOffset? End { get; init; }

    /// <summary>Lowest battery charge seen, in percent.</summary>
    public double? LowestCharge { get; init; }

    /// <summary>Lowest runtime seen, in seconds.</summary>
    public double? LowestRuntimeSeconds { get; init; }

    /// <summary>The first charge the UPS reported on battery, in percent (an estimated charge doesn't count).</summary>
    public double? StartCharge { get; init; }

    public DateTimeOffset? StartChargeTime { get; init; }

    /// <summary>The last charge the UPS reported on battery.</summary>
    public double? EndCharge { get; init; }

    public DateTimeOffset? EndChargeTime { get; init; }

    /// <summary>The average load on battery, in percent, over <see cref="LoadReadings"/> readings.</summary>
    public double? AverageLoad { get; init; }

    public int LoadReadings { get; init; }

    /// <summary>What started a shutdown countdown, if one started.</summary>
    public ShutdownTrigger? Countdown { get; init; }

    public OutageShutdown Shutdown { get; init; }

    public OutageEnd EndedBy { get; init; }

    public OutageNotes Notes { get; init; }

    /// <summary>When this was last brought up to date; the end of an outage that was never closed.</summary>
    public DateTimeOffset Updated { get; init; }

    [JsonIgnore]
    public TimeSpan? Duration => End is { } end ? end - Start : null;

    /// <summary>How many points of charge were lost per minute on battery, from readings at least a minute apart.</summary>
    [JsonIgnore]
    public double? ChargeFallPerMinute =>
        StartCharge is { } first && EndCharge is { } last && StartChargeTime is { } from && EndChargeTime is { } to
        && to - from >= TimeSpan.FromMinutes(1)
            ? (first - last) / (to - from).TotalMinutes
            : null;
}
