using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Shutdown;

/// <summary>
/// Rough times left while a UPS is on battery: until this computer's power action, from its limits and the countdown,
/// and until the NUT server shuts itself down, from <see cref="UpsProfile.ServerShutdownMinutes"/> (upstream #244: the
/// NAS that is the primary shuts down after 5 minutes, and the PC must go first).
/// </summary>
public static class ShutdownForecast
{
    /// <summary>
    /// About how long until this computer's power action: the countdown under way, or the first limit it will reach
    /// plus the countdown. Null when it isn't on battery, doesn't power this computer, or no limit says when (the
    /// low-battery flag and FSD can't be foreseen).
    /// </summary>
    public static TimeSpan? ComputerTimeLeft(UpsProfile profile, UpsSnapshot? snapshot, PowerSettings power, PendingShutdown? pending,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(power);
        if (pending is not null && (pending.ProfileId == profile.Id || (pending.ProfileIds?.Contains(profile.Id) ?? false)))
        {
            return Positive(pending.Deadline - now);
        }

        if (!profile.PowersThisComputer || snapshot is not { IsOnBattery: true, IsStale: false })
        {
            return null;
        }

        var limits = power.LimitsFor(profile);
        var candidates = new List<TimeSpan>();
        if (limits.OnBatteryLimitMinutes > 0 && snapshot.OnBatterySince is { } since)
        {
            candidates.Add(TimeSpan.FromMinutes(limits.OnBatteryLimitMinutes) - (now - since));
        }

        var trusted = !snapshot.BatteryRuntimeEstimated || limits.TrustEstimatedValues;
        if (trusted && snapshot.BatteryRuntime is { } runtime)
        {
            if (limits.RuntimeFloorSeconds > 0)
            {
                candidates.Add(runtime - TimeSpan.FromSeconds(limits.RuntimeFloorSeconds));
            }

            // The charge limit, assuming the charge falls evenly over the runtime left.
            if (limits.BatteryChargeFloorPercent > 0 && snapshot.BatteryCharge is > 0 and var charge
                && (!snapshot.BatteryChargeEstimated || limits.TrustEstimatedValues))
            {
                candidates.Add(runtime * Math.Max(0, (charge - limits.BatteryChargeFloorPercent) / charge));
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        var countdown = power.Immediate ? TimeSpan.Zero : TimeSpan.FromSeconds(power.CountdownSeconds);
        return Positive(candidates.Min()) + countdown;
    }

    /// <summary>About how long until the NUT server shuts itself down; null when that isn't set or the UPS is on mains.</summary>
    public static TimeSpan? ServerTimeLeft(UpsProfile profile, UpsSnapshot? snapshot, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.ServerShutdownMinutes > 0 && snapshot is { IsOnBattery: true, OnBatterySince: { } since }
            ? Positive(TimeSpan.FromMinutes(profile.ServerShutdownMinutes) - (now - since))
            : null;
    }

    /// <summary>
    /// Whether this computer could still be running when the NUT server shuts itself down: the longest it can wait on
    /// battery (its time-on-battery limit, the countdown and the postponement) isn't shorter than the server's time.
    /// The charge and runtime limits don't count: on a fresh battery they come late. Null when all is well or the
    /// server's time isn't set.
    /// </summary>
    public static ServerOrderProblem? CheckOrder(UpsProfile profile, PowerSettings power, ShutdownLimits limits)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(power);
        ArgumentNullException.ThrowIfNull(limits);
        if (!profile.PowersThisComputer || profile.ServerShutdownMinutes <= 0)
        {
            return null;
        }

        var server = TimeSpan.FromMinutes(profile.ServerShutdownMinutes);
        var after = power.Immediate
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(power.CountdownSeconds + (power.AllowExtension ? power.ExtensionSeconds : 0));

        // A minute for this computer to shut down before the server goes.
        var margin = TimeSpan.FromMinutes(1);
        var mostMinutes = (int)Math.Floor((server - after - margin).TotalMinutes);
        if (limits.OnBatteryLimitMinutes <= 0)
        {
            return new ServerOrderProblem(ServerOrderReason.NoTimeLimit, server, after, mostMinutes);
        }

        var longest = TimeSpan.FromMinutes(limits.OnBatteryLimitMinutes) + after;
        return longest + margin > server ? new ServerOrderProblem(ServerOrderReason.TooLate, server, longest, mostMinutes) : null;
    }

    private static TimeSpan Positive(TimeSpan t) => t < TimeSpan.Zero ? TimeSpan.Zero : t;
}

public enum ServerOrderReason
{
    /// <summary>No time-on-battery limit: only charge and runtime, which may come after the server's time.</summary>
    NoTimeLimit,

    /// <summary>The time-on-battery limit plus the countdown reaches the server's time.</summary>
    TooLate,
}

/// <param name="Server">When the server shuts itself down.</param>
/// <param name="Computer">For <see cref="ServerOrderReason.TooLate"/>, the longest this computer may wait; otherwise the countdown.</param>
/// <param name="MostMinutes">The longest time-on-battery limit that leaves a minute to spare; 0 or less if none can.</param>
public sealed record ServerOrderProblem(ServerOrderReason Reason, TimeSpan Server, TimeSpan Computer, int MostMinutes);
