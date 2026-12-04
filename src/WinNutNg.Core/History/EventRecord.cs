using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.History;

/// <summary>
/// One line of the event log: a UPS event, an event action's result, or the power action. Exactly one of
/// <see cref="Event"/>, <see cref="ActionOutcome"/> and <see cref="PowerOutcome"/> is set. It keeps what the sentence
/// needs rather than the sentence, so the log reads in whatever language the app uses.
/// </summary>
public sealed record EventRecord
{
    public required DateTimeOffset Time { get; init; }

    public Guid ProfileId { get; init; }

    /// <summary>The UPS's display name at the time.</summary>
    public required string Ups { get; init; }

    public UpsEventKind? Event { get; init; }

    public ActionOutcome? ActionOutcome { get; init; }

    /// <summary>The action's name, for <see cref="ActionOutcome"/>.</summary>
    public string? Action { get; init; }

    /// <summary>The event that ran the action, for <see cref="ActionOutcome"/>.</summary>
    public UpsEventKind? ActionEvent { get; init; }

    public PowerActionOutcome? PowerOutcome { get; init; }

    public PowerAction? PowerAction { get; init; }

    /// <summary>For a lost connection the error, for a countdown its trigger or why it was cancelled, and so on.</summary>
    public string? Detail { get; init; }

    public double? Charge { get; init; }

    public double? RuntimeSeconds { get; init; }

    public bool RuntimeEstimated { get; init; }

    public static EventRecord Of(UpsEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return new()
        {
            Time = e.Time,
            ProfileId = e.ProfileId,
            Ups = e.UpsTitle,
            Event = e.Kind,
            Detail = e.Detail,
            Charge = e.Snapshot?.BatteryCharge,
            RuntimeSeconds = e.Snapshot?.BatteryRuntime?.TotalSeconds,
            RuntimeEstimated = e.Snapshot?.BatteryRuntimeEstimated ?? false,
        };
    }

    public static EventRecord Of(ActionNotice notice, DateTimeOffset time)
    {
        ArgumentNullException.ThrowIfNull(notice);
        return new()
        {
            Time = time,
            ProfileId = notice.ProfileId,
            Ups = notice.UpsTitle,
            ActionOutcome = notice.Outcome,
            Action = notice.ActionName,
            ActionEvent = notice.Event,

            // A program's output can be long; the first line says what happened, the log file has the rest.
            Detail = notice.Detail?.Split('\n', 2)[0].TrimEnd('\r'),
        };
    }

    public static EventRecord Of(PowerActionNotice notice, DateTimeOffset time)
    {
        ArgumentNullException.ThrowIfNull(notice);
        return new()
        {
            Time = time,
            ProfileId = notice.Pending.ProfileId,
            Ups = notice.Pending.UpsTitle,
            PowerOutcome = notice.Outcome,
            PowerAction = notice.Action,
            Detail = notice.Error,
        };
    }

    /// <summary>
    /// The event as the engine raised it, with a snapshot that carries the charge and runtime, for code that formats
    /// <see cref="UpsEvent"/>s. Null for an action or power record.
    /// </summary>
    public UpsEvent? ToUpsEvent()
    {
        if (Event is not { } kind)
        {
            return null;
        }

        var snapshot = Charge is null && RuntimeSeconds is null
            ? null
            : new UpsSnapshot
            {
                UpsName = Ups,
                Timestamp = Time,
                Variables = new Dictionary<string, string>(),
                BatteryCharge = Charge,
                BatteryRuntime = RuntimeSeconds is { } s ? TimeSpan.FromSeconds(s) : null,
                BatteryRuntimeEstimated = RuntimeEstimated,
            };
        return new UpsEvent(kind, ProfileId, Ups, Time, snapshot, Detail);
    }
}
