using System.Globalization;
using WinNutNg.App.ViewModels;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.App.Localization;

/// <summary>
/// An event as one sentence in the app's language, the same wording the Activity list uses. The engine puts it in
/// <c>{message}</c> for webhooks and email, and in WINNUTNG_MESSAGE for programs.
/// </summary>
public static class EventText
{
    public static string Describe(UpsEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var s = e.Snapshot;
        var charge = s?.BatteryCharge is { } c ? c.ToString("0", CultureInfo.CurrentCulture) : "—";
        var runtime = s?.BatteryRuntime is { } r
            ? Loc.Format(s.BatteryRuntimeEstimated ? "Runtime_RemainingEstimated" : "Runtime_Remaining", UpsViewModel.FormatDuration(r))
            : Loc.Get("Runtime_Unknown");
        return e.Kind switch
        {
            UpsEventKind.OnBattery => Loc.Format("Event_OnBattery", charge, runtime),
            UpsEventKind.OnLine => Loc.Get("Event_OnLine"),
            UpsEventKind.LowBattery => Loc.Format("Event_LowBattery", charge, runtime),
            UpsEventKind.ReplaceBattery => Loc.Get("Event_ReplaceBattery"),
            UpsEventKind.Overload => Loc.Get("Event_Overload"),
            UpsEventKind.ForcedShutdown => Loc.Get("Event_ForcedShutdown"),
            UpsEventKind.ConnectionLost => Loc.Format("Event_ConnectionLost", e.Detail),
            UpsEventKind.ConnectionRestored => Loc.Get("Event_Reconnected"),
            UpsEventKind.ShutdownStarting => Loc.Get("Event_ShutdownStarted"),
            UpsEventKind.ShutdownCancelled => Loc.Get("Event_ShutdownCancelledAny"),
            UpsEventKind.BeforeShutdown => Loc.Get("Event_BeforeShutdown"),
            UpsEventKind.Test => Loc.Get("Event_Test"),
            UpsEventKind.BatteryTestStarted => Loc.Get("Event_BatteryTestStarted"),
            UpsEventKind.BatteryTestNotStarted => Loc.Format("Event_BatteryTestNotStarted", e.Detail),
            UpsEventKind.BatteryTestResult => Loc.Format("Event_BatteryTestResult", e.Detail),
            UpsEventKind.BatteryAgeReached => BatteryAge(e.Detail),
            UpsEventKind.PowerReturnRequested => Loc.Format("Event_PowerReturnRequested", e.Detail),
            UpsEventKind.PowerReturnNotRequested => Loc.Format("Event_PowerReturnNotRequested", e.Detail),
            _ => EventSentencesFallback(e),
        };
    }

    /// <summary>"The battery dates from …" with the event's yyyy-MM-dd date in the user's format.</summary>
    public static string BatteryAge(string? detail) => Loc.Format("Event_BatteryAgeReached",
        DateOnly.TryParseExact(detail, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("d", CultureInfo.CurrentCulture)
            : detail);

    private static string EventSentencesFallback(UpsEvent e) => Core.Actions.EventSentences.English(e);
}
