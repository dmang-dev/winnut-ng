using WinNutNg.App.ViewModels;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.History;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.App.Localization;

/// <summary>What the event log calls each kind of record, for its filter.</summary>
public enum EventGroup
{
    Power,
    Connection,
    Shutdown,
    Actions,
    BatteryTests,
}

/// <summary>
/// An event log record as a sentence in the app's language and a severity: the wording and colours the Recent events
/// list uses.
/// </summary>
public static class EventPresentation
{
    public static (string Message, Severity Severity) Describe(EventRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.ActionOutcome is { } outcome)
        {
            return DescribeAction(outcome, record.Action ?? "?", record.Detail);
        }

        if (record.PowerOutcome is { } power)
        {
            var action = record.PowerAction ?? PowerAction.Shutdown;
            return power switch
            {
                PowerActionOutcome.Preparing => (Loc.Get("Shutdown_Preparing"), Severity.Caution),
                PowerActionOutcome.Simulated => (Loc.Get("Event_TestModeExecuted_" + action), Severity.Caution),
                PowerActionOutcome.Executing => (Loc.Get("Event_Executing_" + action), Severity.Critical),
                PowerActionOutcome.ShuttingDownInstead => (
                    WithDetail(Loc.Get(action == PowerAction.Sleep ? "Event_SleepUnavailable" : "Event_HibernateUnavailable"), record.Detail),
                    Severity.Critical),
                _ => (Loc.Format("Event_ExecuteFailed", record.Detail), Severity.Critical),
            };
        }

        if (record.ToUpsEvent() is not { } e)
        {
            return (record.Detail ?? string.Empty, Severity.Neutral);
        }

        return e.Kind switch
        {
            UpsEventKind.ShutdownStarting when e.Detail == nameof(ShutdownTrigger.Scheduled) => (Loc.Get("Event_ScheduleStarted"), Severity.Critical),
            UpsEventKind.ShutdownStarting => (
                Enum.TryParse<ShutdownTrigger>(e.Detail, out var trigger) && trigger != ShutdownTrigger.None
                    ? WithinSentence(Loc.Get("Event_ShutdownStarted"), Loc.Get($"History_Trigger_{trigger}"))
                    : Loc.Get("Event_ShutdownStarted"),
                Severity.Critical),
            UpsEventKind.ShutdownCancelled => Enum.TryParse<ShutdownCancelReason>(e.Detail, out var reason)
                ? (Loc.Get(reason switch
                {
                    // A schedule's countdown is the only one without a UPS.
                    ShutdownCancelReason.User when e.ProfileId == Guid.Empty => "Event_ScheduleCancelledByUser",
                    ShutdownCancelReason.User => "Event_ShutdownCancelledByUser",
                    ShutdownCancelReason.ServerReachable => "Event_ShutdownCancelledServerBack",
                    ShutdownCancelReason.ServiceStopped => "Event_ShutdownCancelledServiceStopped",
                    ShutdownCancelReason.PowerRestored => "Event_ShutdownCancelled",
                    _ => "Event_ShutdownCancelledAny",
                }), reason is ShutdownCancelReason.User or ShutdownCancelReason.ServiceStopped ? Severity.Caution : Severity.Success)
                : (Loc.Get("Event_ShutdownCancelledAny"), Severity.Success),
            _ => (EventText.Describe(e), SeverityOf(e.Kind, e.Detail)),
        };
    }

    public static (string Message, Severity Severity) DescribeAction(ActionOutcome outcome, string name, string? detail) => outcome switch
    {
        ActionOutcome.Succeeded => (Loc.Format("Action_Succeeded", name), Severity.Neutral),
        ActionOutcome.Simulated => (Loc.Format("Action_Simulated", name), Severity.Neutral),
        ActionOutcome.Skipped => (Loc.Format("Action_Skipped", name), Severity.Caution),
        ActionOutcome.Refused => (Loc.Format("Action_Refused", name, detail), Severity.Critical),
        _ => (Loc.Format("Action_Failed", name, detail), Severity.Caution),
    };

    /// <summary>The colour of a UPS event in Recent events and the log.</summary>
    public static Severity SeverityOf(UpsEventKind kind, string? detail) => kind switch
    {
        UpsEventKind.OnBattery or UpsEventKind.ReplaceBattery or UpsEventKind.ConnectionLost
            or UpsEventKind.BatteryTestNotStarted or UpsEventKind.BeforeShutdown or UpsEventKind.BatteryAgeReached
            or UpsEventKind.PowerReturnRequested => Severity.Caution,
        UpsEventKind.LowBattery or UpsEventKind.Overload or UpsEventKind.ForcedShutdown
            or UpsEventKind.ShutdownStarting or UpsEventKind.PowerReturnNotRequested => Severity.Critical,
        UpsEventKind.OnLine or UpsEventKind.ConnectionRestored => Severity.Success,
        UpsEventKind.BatteryTestResult => UpsEventDetector.IsPass(detail) ? Severity.Success : Severity.Caution,
        _ => Severity.Neutral,
    };

    public static EventGroup GroupOf(EventRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.ActionOutcome is not null)
        {
            return EventGroup.Actions;
        }

        if (record.PowerOutcome is not null)
        {
            return EventGroup.Shutdown;
        }

        return record.Event switch
        {
            UpsEventKind.ConnectionLost or UpsEventKind.ConnectionRestored => EventGroup.Connection,
            UpsEventKind.ShutdownStarting or UpsEventKind.ShutdownCancelled or UpsEventKind.BeforeShutdown
                or UpsEventKind.PowerReturnRequested or UpsEventKind.PowerReturnNotRequested => EventGroup.Shutdown,
            UpsEventKind.BatteryTestStarted or UpsEventKind.BatteryTestNotStarted or UpsEventKind.BatteryTestResult => EventGroup.BatteryTests,
            _ => EventGroup.Power,
        };
    }

    private static string WithDetail(string text, string? detail) => detail is { Length: > 0 } ? $"{text} ({detail})" : text;

    /// <summary>"Countdown started (charge limit)." from "Countdown started." and "charge limit".</summary>
    private static string WithinSentence(string sentence, string note)
    {
        var end = sentence.Length > 0 && sentence[^1] is '.' or '。' or '።' ? sentence[^1..] : string.Empty;
        return $"{sentence[..^end.Length]} ({note}){end}";
    }
}
