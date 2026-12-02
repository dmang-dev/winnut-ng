using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Shutdown;

/// <summary>A shutdown that has been triggered and is counting down.</summary>
public sealed record PendingShutdown(
    Guid ProfileId,
    string UpsTitle,
    ShutdownTrigger Trigger,
    DateTimeOffset StartedAt,
    DateTimeOffset Deadline,
    bool CanExtend)
{
    /// <summary>Whether the user may call this countdown off (see <see cref="ShutdownPolicy.CanBeCancelledByUser"/>).</summary>
    public bool CanCancel => ShutdownPolicy.CanBeCancelledByUser(Trigger);
}

public enum ShutdownCancelReason
{
    /// <summary>Mains power came back (or, for FSD, the flag cleared).</summary>
    PowerRestored,

    /// <summary>The server answered again, which ends a <see cref="ShutdownTrigger.ServerLost"/> countdown.</summary>
    ServerReachable,

    /// <summary>The user pressed Cancel.</summary>
    User,

    /// <summary>The app lost its connection to the WinNUT-ng service, which runs the countdown.</summary>
    ServiceStopped,
}

public sealed record ShutdownCancellation(PendingShutdown Pending, ShutdownCancelReason Reason);

/// <summary>
/// Feeds snapshots from every UPS that powers this computer through <see cref="ShutdownPolicy"/> and runs the
/// countdown. Raises <see cref="ExecuteRequested"/> exactly once per triggered shutdown. Thread-safe.
/// </summary>
/// <remarks>
/// After the user cancels a countdown, the limits they set themselves no longer trigger for that UPS until it is back
/// on mains. FSD and the UPS's low-battery flag still do.
/// </remarks>
public sealed partial class ShutdownCoordinator : IDisposable
{
    private readonly Lock _sync = new();
    private readonly Func<PowerSettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly HashSet<Guid> _cancelledByUser = [];
    private readonly Dictionary<Guid, ITimer> _lostTimers = [];
    private ITimer? _timer;
    private PendingShutdown? _pending;
    private bool _executed;

    public ShutdownCoordinator(Func<PowerSettings> settings, TimeProvider? timeProvider = null, ILogger? logger = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _time = timeProvider ?? TimeProvider.System;
        _log = logger ?? NullLogger.Instance;
    }

    public PendingShutdown? Pending
    {
        get
        {
            lock (_sync)
            {
                return _pending;
            }
        }
    }

    public bool HasExecuted
    {
        get
        {
            lock (_sync)
            {
                return _executed;
            }
        }
    }

    public event EventHandler<PendingShutdown>? CountdownStarted;

    /// <summary>The deadline moved (the user extended it), or a stronger trigger took over the countdown.</summary>
    public event EventHandler<PendingShutdown>? CountdownChanged;

    public event EventHandler<ShutdownCancellation>? CountdownCancelled;

    public event EventHandler<PendingShutdown>? ExecuteRequested;

    public void Evaluate(UpsProfile profile, UpsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!profile.PowersThisComputer)
        {
            return;
        }

        var settings = _settings();
        var limits = settings.LimitsFor(profile);
        PendingShutdown? started = null;
        PendingShutdown? upgraded = null;
        ShutdownCancellation? cancelled = null;

        lock (_sync)
        {
            if (snapshot.IsStale)
            {
                // The server is up but has lost the UPS: as blind as having lost the server.
                ArmServerLostLocked(profile, snapshot, limits);
            }
            else
            {
                DisarmServerLostLocked(profile.Id);
                if (snapshot.IsOnline && !snapshot.IsOnBattery)
                {
                    _cancelledByUser.Remove(profile.Id);
                }
            }

            if (_pending is { } pending && pending.ProfileId == profile.Id)
            {
                var reason = pending.Trigger == ShutdownTrigger.ServerLost && !snapshot.IsStale
                    ? ShutdownCancelReason.ServerReachable
                    : ShutdownPolicy.ShouldCancel(snapshot, pending.Trigger) ? ShutdownCancelReason.PowerRestored : (ShutdownCancelReason?)null;
                if (reason is { } r)
                {
                    ClearPendingLocked();
                    cancelled = new ShutdownCancellation(pending, r);
                }
                else if (pending.CanCancel && !_executed
                         && ShutdownPolicy.Evaluate(snapshot, limits) is var stronger and not ShutdownTrigger.None
                         && !ShutdownPolicy.CanBeCancelledByUser(stronger))
                {
                    // FSD or low battery arrived during a countdown the user could cancel: they no longer can.
                    _pending = upgraded = pending with { Trigger = stronger };
                }
            }

            if (_pending is null)
            {
                var trigger = ShutdownPolicy.Evaluate(snapshot, limits);
                if (trigger != ShutdownTrigger.None && !IsSuppressedLocked(profile.Id, trigger))
                {
                    started = StartLocked(profile, trigger, settings);
                }
            }
        }

        if (cancelled is not null)
        {
            LogCancelled(cancelled.Pending.UpsTitle, cancelled.Reason);
            CountdownCancelled?.Invoke(this, cancelled);
        }

        if (upgraded is not null)
        {
            LogUpgraded(upgraded.UpsTitle, upgraded.Trigger);
            CountdownChanged?.Invoke(this, upgraded);
        }

        if (started is not null)
        {
            Announce(started);
        }
    }

    /// <summary>
    /// The monitor lost its connection. If the UPS was last seen on battery and the fail-safe is on, a countdown starts
    /// unless the server answers again within the UPS's <see cref="ShutdownLimits.ServerLostSeconds"/>.
    /// </summary>
    public void ReportConnectionLost(UpsProfile profile, UpsSnapshot? lastSnapshot)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!profile.PowersThisComputer || lastSnapshot is null)
        {
            return;
        }

        var limits = _settings().LimitsFor(profile);
        lock (_sync)
        {
            ArmServerLostLocked(profile, lastSnapshot, limits);
        }
    }

    /// <summary>The monitor was stopped on purpose (sleep, settings change, disconnect): forget its fail-safe timer.</summary>
    public void ReportMonitorStopped(Guid profileId)
    {
        lock (_sync)
        {
            DisarmServerLostLocked(profileId);
        }
    }

    /// <summary>Postpones the deadline once by the configured extension. Returns false if not allowed.</summary>
    public bool Extend()
    {
        PendingShutdown? changed;
        lock (_sync)
        {
            if (_pending is not { CanExtend: true } pending || _executed)
            {
                return false;
            }

            var deadline = pending.Deadline + TimeSpan.FromSeconds(_settings().ExtensionSeconds);
            _pending = changed = pending with { Deadline = deadline, CanExtend = false };
            var due = deadline - _time.GetUtcNow();
            _timer?.Change(due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }

        LogExtended(changed.Deadline);
        CountdownChanged?.Invoke(this, changed);
        return true;
    }

    /// <summary>
    /// Calls the countdown off at the user's request, if its trigger allows that. The same UPS's own limits then stay
    /// quiet until it is back on mains. Returns false if not allowed.
    /// </summary>
    public bool Cancel()
    {
        ShutdownCancellation cancelled;
        lock (_sync)
        {
            if (_pending is not { CanCancel: true } pending || _executed)
            {
                return false;
            }

            ClearPendingLocked();
            _cancelledByUser.Add(pending.ProfileId);
            cancelled = new ShutdownCancellation(pending, ShutdownCancelReason.User);
        }

        LogCancelled(cancelled.Pending.UpsTitle, cancelled.Reason);
        CountdownCancelled?.Invoke(this, cancelled);
        return true;
    }

    /// <summary>Skips the rest of the countdown.</summary>
    public void ExecuteNow() => OnDeadline();

    private bool IsSuppressedLocked(Guid profileId, ShutdownTrigger trigger) =>
        _cancelledByUser.Contains(profileId) && ShutdownPolicy.CanBeCancelledByUser(trigger);

    private PendingShutdown StartLocked(UpsProfile profile, ShutdownTrigger trigger, PowerSettings settings)
    {
        var now = _time.GetUtcNow();
        var delay = settings.Immediate ? TimeSpan.Zero : TimeSpan.FromSeconds(settings.CountdownSeconds);
        _pending = new PendingShutdown(
            profile.Id,
            profile.Title,
            trigger,
            now,
            now + delay,
            CanExtend: !settings.Immediate && settings.AllowExtension && settings.ExtensionSeconds > 0);
        _executed = false;
        return _pending;
    }

    private void ClearPendingLocked()
    {
        _timer?.Dispose();
        _timer = null;
        _pending = null;
        _executed = false;
    }

    private void Announce(PendingShutdown started)
    {
        LogStarted(started.UpsTitle, started.Trigger, (started.Deadline - started.StartedAt).TotalSeconds);
        CountdownStarted?.Invoke(this, started);

        // Arm the timer only after listeners know about the countdown, so they never see "execute" first.
        lock (_sync)
        {
            if (ReferenceEquals(_pending, started) && !_executed)
            {
                var due = started.Deadline - _time.GetUtcNow();
                _timer = _time.CreateTimer(_ => OnDeadline(), null, due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void ArmServerLostLocked(UpsProfile profile, UpsSnapshot lastSnapshot, ShutdownLimits limits)
    {
        if (limits.ServerLostSeconds <= 0 || !lastSnapshot.IsOnBattery || _lostTimers.ContainsKey(profile.Id))
        {
            return;
        }

        LogServerLostArmed(profile.Title, limits.ServerLostSeconds);
        _lostTimers[profile.Id] = _time.CreateTimer(
            _ => OnServerLost(profile), null, TimeSpan.FromSeconds(limits.ServerLostSeconds), Timeout.InfiniteTimeSpan);
    }

    private void DisarmServerLostLocked(Guid profileId)
    {
        if (_lostTimers.Remove(profileId, out var timer))
        {
            timer.Dispose();
        }
    }

    private void OnServerLost(UpsProfile profile)
    {
        PendingShutdown? started = null;
        lock (_sync)
        {
            if (!_lostTimers.Remove(profile.Id, out var timer))
            {
                return; // Disarmed while the callback was on its way.
            }

            timer.Dispose();
            if (_pending is null && !IsSuppressedLocked(profile.Id, ShutdownTrigger.ServerLost))
            {
                started = StartLocked(profile, ShutdownTrigger.ServerLost, _settings());
            }
        }

        if (started is not null)
        {
            Announce(started);
        }
    }

    private void OnDeadline()
    {
        PendingShutdown pending;
        lock (_sync)
        {
            if (_pending is null || _executed)
            {
                return;
            }

            _executed = true;
            _timer?.Dispose();
            _timer = null;
            pending = _pending;
        }

        LogExecuting(pending.UpsTitle, pending.Trigger);
        ExecuteRequested?.Invoke(this, pending);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _timer?.Dispose();
            _timer = null;
            foreach (var timer in _lostTimers.Values)
            {
                timer.Dispose();
            }

            _lostTimers.Clear();
        }
    }

    [LoggerMessage(LogLevel.Warning, "{Ups}: shutdown condition {Trigger} met; acting in {Seconds:0} s")]
    private partial void LogStarted(string ups, ShutdownTrigger trigger, double seconds);

    [LoggerMessage(LogLevel.Warning, "{Ups}: shutdown cancelled ({Reason})")]
    private partial void LogCancelled(string ups, ShutdownCancelReason reason);

    [LoggerMessage(LogLevel.Warning, "{Ups}: lost while on battery; shutting down unless it answers within {Seconds} s")]
    private partial void LogServerLostArmed(string ups, int seconds);

    [LoggerMessage(LogLevel.Warning, "{Ups}: {Trigger} during the countdown; it can no longer be cancelled")]
    private partial void LogUpgraded(string ups, ShutdownTrigger trigger);

    [LoggerMessage(LogLevel.Information, "Shutdown postponed until {Deadline}")]
    private partial void LogExtended(DateTimeOffset deadline);

    [LoggerMessage(LogLevel.Critical, "{Ups}: executing power action ({Trigger})")]
    private partial void LogExecuting(string ups, ShutdownTrigger trigger);
}
