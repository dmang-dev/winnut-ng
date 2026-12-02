using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Nut;

namespace WinNutNg.Core.Shutdown;

public enum ShutdownTrigger
{
    None,
    ForcedShutdown,
    LowBatteryFlag,
    ChargeBelowThreshold,
    RuntimeBelowThreshold,
}

/// <summary>Decides from one snapshot whether this computer must shut down. Pure, so it is easy to test.</summary>
public static class ShutdownPolicy
{
    public static ShutdownTrigger Evaluate(UpsSnapshot snapshot, PowerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(settings);

        if (snapshot.IsStale)
        {
            return ShutdownTrigger.None;
        }

        if (settings.RespectForcedShutdown && snapshot.Status.Has(UpsStatusCodes.ForcedShutdown))
        {
            return ShutdownTrigger.ForcedShutdown;
        }

        if (!snapshot.IsOnBattery)
        {
            return ShutdownTrigger.None;
        }

        if (settings.ShutdownOnLowBatteryFlag && snapshot.Status.Has(UpsStatusCodes.LowBattery))
        {
            return ShutdownTrigger.LowBatteryFlag;
        }

        if (snapshot.BatteryCharge is { } charge && charge <= settings.BatteryChargeFloorPercent)
        {
            return ShutdownTrigger.ChargeBelowThreshold;
        }

        if (snapshot.BatteryRuntime is { } runtime && runtime.TotalSeconds <= settings.RuntimeFloorSeconds)
        {
            return ShutdownTrigger.RuntimeBelowThreshold;
        }

        return ShutdownTrigger.None;
    }

    /// <summary>Whether a pending shutdown should be called off because mains power is back.</summary>
    public static bool ShouldCancel(UpsSnapshot snapshot, ShutdownTrigger activeTrigger)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        // A forced shutdown from the NUT primary is not undone by power returning; the primary is going down too.
        return activeTrigger != ShutdownTrigger.ForcedShutdown
               && !snapshot.IsStale
               && snapshot.IsOnline
               && !snapshot.IsOnBattery;
    }
}
