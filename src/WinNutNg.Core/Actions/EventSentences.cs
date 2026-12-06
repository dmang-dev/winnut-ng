using System.Globalization;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.Actions;

/// <summary>
/// An event as one English sentence, for <c>{message}</c> when nothing better is given. The app passes its own,
/// translated sentences (the ones the Activity list shows) to the engine instead.
/// </summary>
public static class EventSentences
{
    public static string English(UpsEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var charge = e.Snapshot?.BatteryCharge is { } c ? c.ToString("0", CultureInfo.InvariantCulture) + " %" : "unknown charge";
        var runtime = e.Snapshot?.BatteryRuntime is { } r ? $"{(int)r.TotalMinutes} min left" : "runtime unknown";
        return e.Kind switch
        {
            UpsEventKind.OnBattery => $"Power failure: running on battery ({charge}, {runtime}).",
            UpsEventKind.OnLine => "Power restored. Running on mains again.",
            UpsEventKind.LowBattery => $"Battery low: {charge} ({runtime}).",
            UpsEventKind.ReplaceBattery => "The UPS reports that its battery needs replacing.",
            UpsEventKind.Overload => "The UPS is overloaded.",
            UpsEventKind.ForcedShutdown => "The NUT server ordered a forced shutdown (FSD).",
            UpsEventKind.ConnectionLost => $"Connection lost: {e.Detail}",
            UpsEventKind.ConnectionRestored => "Connection restored.",
            UpsEventKind.ShutdownStarting => "Shutdown condition reached; countdown started.",
            UpsEventKind.ShutdownCancelled => "The shutdown was cancelled.",
            UpsEventKind.BeforeShutdown => "The countdown has ended; this computer is shutting down.",
            UpsEventKind.Test => "This is a test from WinNUT-ng.",
            UpsEventKind.BatteryTestStarted => "The scheduled battery test started.",
            UpsEventKind.BatteryTestNotStarted => $"The scheduled battery test couldn't start: {e.Detail}",
            UpsEventKind.BatteryTestResult => $"Battery test finished: {e.Detail}",
            UpsEventKind.BatteryAgeReached => $"The battery dates from {e.Detail}: it has reached the age set for replacing it.",
            UpsEventKind.PowerReturnRequested =>
                $"The UPS was asked to turn its output off in {e.Detail} s and on again when mains returns, so this computer starts again.",
            UpsEventKind.PowerReturnNotRequested => $"The UPS couldn't be asked to turn on again when mains returns: {e.Detail}",
            _ => e.Kind.ToString(),
        };
    }
}
