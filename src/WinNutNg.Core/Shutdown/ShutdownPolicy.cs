using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using NutSharp;

namespace WinNutNg.Core.Shutdown;

public enum ShutdownTrigger
{
    None,
    ForcedShutdown,
    LowBatteryFlag,
    ChargeBelowThreshold,
    RuntimeBelowThreshold,

    /// <summary>The UPS has been on battery for longer than the configured limit.</summary>
    TimeOnBattery,

    /// <summary>The UPS was on battery when its server stopped answering, and it stayed silent too long.</summary>
    ServerLost,

    /// <summary>A <see cref="PowerSchedule"/> came due. No UPS is behind it, and a power event takes it over.</summary>
    Scheduled,
}

/// <summary>Decides from one snapshot whether this computer must shut down. Pure, so it is easy to test.</summary>
public static class ShutdownPolicy
{
    /// <summary>Evaluates with the default limits; see <see cref="PowerSettings.LimitsFor"/> for a UPS's own.</summary>
    public static ShutdownTrigger Evaluate(UpsSnapshot snapshot, PowerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Evaluate(snapshot, settings.Defaults);
    }

    public static ShutdownTrigger Evaluate(UpsSnapshot snapshot, ShutdownLimits limits)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(limits);

        if (snapshot.IsStale)
        {
            return ShutdownTrigger.None;
        }

        // An FSD flag that was already set while on mains when monitoring started is most likely stale (#55): acting on
        // it would shut the PC down every time it starts. One that appears while we watch, or comes with OB, is real.
        if (limits.RespectForcedShutdown
            && snapshot.Status.Has(UpsStatusCodes.ForcedShutdown)
            && (snapshot.IsOnBattery || !snapshot.ForcedShutdownAtStart))
        {
            return ShutdownTrigger.ForcedShutdown;
        }

        if (!snapshot.IsOnBattery)
        {
            return ShutdownTrigger.None;
        }

        if (limits.ShutdownOnLowBatteryFlag && snapshot.Status.Has(UpsStatusCodes.LowBattery))
        {
            return ShutdownTrigger.LowBatteryFlag;
        }

        if (limits.BatteryChargeFloorPercent > 0
            && snapshot.BatteryCharge is { } charge
            && (!snapshot.BatteryChargeEstimated || limits.TrustEstimatedValues)
            && charge <= limits.BatteryChargeFloorPercent)
        {
            return ShutdownTrigger.ChargeBelowThreshold;
        }

        if (limits.RuntimeFloorSeconds > 0
            && snapshot.BatteryRuntime is { } runtime
            && (!snapshot.BatteryRuntimeEstimated || limits.TrustEstimatedValues)
            && runtime.TotalSeconds <= limits.RuntimeFloorSeconds)
        {
            return ShutdownTrigger.RuntimeBelowThreshold;
        }

        if (limits.OnBatteryLimitMinutes > 0
            && snapshot.OnBatterySince is { } since
            && snapshot.Timestamp - since >= TimeSpan.FromMinutes(limits.OnBatteryLimitMinutes))
        {
            return ShutdownTrigger.TimeOnBattery;
        }

        return ShutdownTrigger.None;
    }

    /// <summary>Whether a pending shutdown should be called off because mains power is back.</summary>
    public static bool ShouldCancel(UpsSnapshot snapshot, ShutdownTrigger activeTrigger)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.IsStale || !snapshot.IsOnline || snapshot.IsOnBattery)
        {
            return false;
        }

        // Mains power alone doesn't undo a forced shutdown: the primary is going down and may still cut the power.
        // Only the flag clearing does.
        return activeTrigger != ShutdownTrigger.ForcedShutdown || !snapshot.Status.Has(UpsStatusCodes.ForcedShutdown);
    }

    /// <summary>
    /// Whether the user may call off a countdown for this trigger. The limits they set themselves can be; FSD and the
    /// UPS's own low-battery flag mean the power is about to go regardless.
    /// </summary>
    public static bool CanBeCancelledByUser(ShutdownTrigger trigger) => trigger
        is ShutdownTrigger.ChargeBelowThreshold
        or ShutdownTrigger.RuntimeBelowThreshold
        or ShutdownTrigger.TimeOnBattery
        or ShutdownTrigger.ServerLost
        or ShutdownTrigger.Scheduled;
}
