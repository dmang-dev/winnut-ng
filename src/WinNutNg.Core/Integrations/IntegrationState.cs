using System.Text;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;
using NutSharp;

namespace WinNutNg.Core.Integrations;

/// <summary>What this computer is doing about the power, as MQTT and Prometheus report it.</summary>
public enum ComputerState
{
    Idle,

    /// <summary>A shutdown countdown is under way.</summary>
    Countdown,

    /// <summary>The power action is being carried out (or its pre-shutdown programs run).</summary>
    ShuttingDown,

    /// <summary>Test mode: the countdown ran out and the action was only simulated.</summary>
    Simulated,
}

/// <param name="Slug">For topics and ids: lower case letters, digits, '-' and '_', unique among the UPSes.</param>
/// <param name="ComputerLeft">About how long until this computer's power action (see <see cref="ShutdownForecast"/>).</param>
/// <param name="ServerLeft">About how long until the NUT server shuts itself down.</param>
/// <param name="EnergyWattHours">Everything the UPS delivered since WinNUT-ng started counting (see <see cref="History.EnergyMeter"/>).</param>
public sealed record UpsReport(
    UpsProfile Profile,
    string Slug,
    MonitorState State,
    UpsSnapshot? Snapshot,
    TimeSpan? ComputerLeft,
    TimeSpan? ServerLeft,
    double? EnergyWattHours = null)
{
    public string Name => string.IsNullOrWhiteSpace(Profile.DisplayName) ? Profile.UpsName : Profile.DisplayName;

    /// <summary>Connected with readings that aren't stale.</summary>
    public bool IsConnected => State == MonitorState.Connected && Snapshot is { IsStale: false };

    public bool OnBattery => IsConnected && Snapshot!.IsOnBattery;

    public bool LowBattery => IsConnected && Snapshot!.Status.Has(UpsStatusCodes.LowBattery);
}

/// <param name="Pending">The countdown or the action under way, if any.</param>
/// <param name="TimeLeft">Until the countdown runs out.</param>
public sealed record ComputerReport(ComputerState State, PowerAction Action, PendingShutdown? Pending, TimeSpan? TimeLeft);

/// <summary>One moment's state of every UPS and of this computer.</summary>
public sealed record IntegrationState(IReadOnlyList<UpsReport> Upses, ComputerReport Computer, DateTimeOffset Time)
{
    /// <param name="lastNotice">The latest power action notice: whether the pending countdown's action is under way.</param>
    public static IntegrationState From(IUpsEngine engine, PowerActionNotice? lastNotice, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var power = engine.Power;
        var pending = engine.Pending;
        var slugs = new HashSet<string>(StringComparer.Ordinal);
        var upses = engine.Upses.Select(u => new UpsReport(
            u.Profile,
            UniqueSlug(Slug(string.IsNullOrWhiteSpace(u.Profile.DisplayName) ? u.Profile.UpsName : u.Profile.DisplayName,
                u.Profile.Id.ToString("N")[..8]), slugs),
            u.State,
            u.Snapshot,
            ShutdownForecast.ComputerTimeLeft(u.Profile, u.Snapshot, power, pending, now),
            ShutdownForecast.ServerTimeLeft(u.Profile, u.Snapshot, now),
            engine.EnergyTotal(u.Profile.Id))).ToList();

        var state = ComputerState.Idle;
        var action = pending?.ActionOr(power.Action) ?? power.Action;
        if (pending is not null)
        {
            state = ComputerState.Countdown;
            if (lastNotice is { } notice && notice.Pending == pending)
            {
                action = notice.Action;
                state = notice.Outcome switch
                {
                    PowerActionOutcome.Preparing or PowerActionOutcome.Executing or PowerActionOutcome.ShuttingDownInstead =>
                        ComputerState.ShuttingDown,
                    PowerActionOutcome.Simulated => ComputerState.Simulated,
                    _ => ComputerState.Countdown,
                };
            }
        }

        var left = state == ComputerState.Countdown && pending is not null
            ? pending.Deadline - now < TimeSpan.Zero ? TimeSpan.Zero : pending.Deadline - now
            : (TimeSpan?)null;
        return new IntegrationState(upses, new ComputerReport(state, action, pending, left), now);
    }

    /// <summary>
    /// Lower case ASCII letters, digits, '-' and '_' only, for MQTT topics and Home Assistant ids; anything else becomes
    /// '_'. Falls back to <paramref name="fallback"/> when nothing is left.
    /// </summary>
    public static string Slug(string? text, string fallback)
    {
        var builder = new StringBuilder();
        foreach (var c in (text ?? string.Empty).Trim().ToLowerInvariant())
        {
            var keep = c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-';
            if (keep)
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '_')
            {
                builder.Append('_');
            }
        }

        var slug = builder.ToString().Trim('_');
        return slug.Length == 0 ? fallback : slug;
    }

    private static string UniqueSlug(string slug, HashSet<string> taken)
    {
        var candidate = slug;
        for (var n = 2; !taken.Add(candidate); n++)
        {
            candidate = $"{slug}_{n}";
        }

        return candidate;
    }

    public static string StateName(ComputerState state) => state switch
    {
        ComputerState.Countdown => "countdown",
        ComputerState.ShuttingDown => "shutting_down",
        ComputerState.Simulated => "simulated",
        _ => "idle",
    };

    public static string ActionName(PowerAction action) => action switch
    {
        PowerAction.Sleep => "sleep",
        PowerAction.Hibernate => "hibernate",
        PowerAction.Restart => "restart",
        _ => "shutdown",
    };

    public static string TriggerName(ShutdownTrigger trigger) => trigger switch
    {
        ShutdownTrigger.ForcedShutdown => "forced_shutdown",
        ShutdownTrigger.LowBatteryFlag => "low_battery",
        ShutdownTrigger.ChargeBelowThreshold => "charge",
        ShutdownTrigger.RuntimeBelowThreshold => "runtime",
        ShutdownTrigger.TimeOnBattery => "time_on_battery",
        ShutdownTrigger.ServerLost => "server_lost",
        ShutdownTrigger.Scheduled => "scheduled",
        _ => "none",
    };
}
