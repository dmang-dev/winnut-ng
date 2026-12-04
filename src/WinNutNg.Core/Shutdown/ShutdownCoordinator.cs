using System.Text.Json.Serialization;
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
    bool CanExtend,
    IReadOnlyList<Guid>? ProfileIds = null)
{
    /// <summary>Whether the user may call this countdown off (see <see cref="ShutdownPolicy.CanBeCancelledByUser"/>).</summary>
    public bool CanCancel => ShutdownPolicy.CanBeCancelledByUser(Trigger);

    /// <summary>
    /// Every UPS behind the countdown: in <see cref="PowerRedundancy.All"/> mode, all that are down; otherwise the one
    /// in <see cref="ProfileId"/>.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<Guid> Upses => ProfileIds is { Count: > 0 } ids ? ids : [ProfileId];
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

    /// <summary>
    /// The computer woke up after the power action had run (sleep or hibernate, a shutdown that failed, or test mode).
    /// That countdown is over, and the next readings decide afresh. Nothing was cancelled.
    /// </summary>
    Resumed,
}

public sealed record ShutdownCancellation(PendingShutdown Pending, ShutdownCancelReason Reason);

/// <summary>
/// Feeds snapshots from every UPS that powers this computer through <see cref="ShutdownPolicy"/> and runs the
/// countdown. Raises <see cref="ExecuteRequested"/> exactly once per triggered shutdown. Thread-safe.
/// </summary>
/// <remarks>
/// <para>
/// After the user cancels a countdown, the limits they set themselves no longer trigger for that UPS until it is back
/// on mains. FSD and the UPS's low-battery flag still do.
/// </para>
/// <para>
/// In <see cref="PowerRedundancy.All"/> mode each UPS is <em>down</em> once it triggers, and stays down until
/// <see cref="ShutdownPolicy.ShouldCancel"/> says it recovered (or, for <see cref="ShutdownTrigger.ServerLost"/>, until
/// it answers); <em>healthy</em> while it has fresh data and isn't down; and <em>unknown</em> otherwise. A countdown
/// starts when at least one UPS is down (and not cancelled by the user), none is healthy, and none became unknown less
/// than <see cref="UnknownGrace"/> ago. It is cancelled as soon as one is healthy. An FSD counts only for its own UPS.
/// </para>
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
    private readonly Dictionary<Guid, UpsTrack> _tracks = [];
    private ITimer? _graceTimer;
    private PendingShutdown? _pending;
    private bool _executed;
    private DateTimeOffset? _asleepSince;

    /// <summary>
    /// In <see cref="PowerRedundancy.All"/> mode, how long a UPS that has just become unknown (not connected yet after a
    /// start or a settings change, or just lost) still holds a shutdown back, so a healthy UPS that is a little slower to
    /// answer than a low one doesn't count as gone.
    /// </summary>
    public static readonly TimeSpan UnknownGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The least time a countdown that was paused by sleep still runs after waking, so the monitors can reconnect and a
    /// UPS that is back on mains can call it off before anything happens.
    /// </summary>
    public static readonly TimeSpan ResumeGrace = TimeSpan.FromSeconds(30);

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

    /// <summary>
    /// Decides on a reading. <paramref name="beforeAnnounce"/> runs once the decision is made but before any listener
    /// hears of it, so the caller can pass the reading and its events on first. Listeners then hear "on battery" before
    /// "countdown started", and a slow listener still can't delay the decision. It runs on every call, also when nothing
    /// was decided, and the decision is announced even if it throws.
    /// </summary>
    public void Evaluate(UpsProfile profile, UpsSnapshot snapshot, Action? beforeAnnounce = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!profile.PowersThisComputer)
        {
            beforeAnnounce?.Invoke();
            return;
        }

        var settings = _settings();
        var limits = settings.LimitsFor(profile);
        if (settings.Redundancy == PowerRedundancy.All)
        {
            EvaluateAll(profile, snapshot, settings, limits, beforeAnnounce);
            return;
        }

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

        try
        {
            beforeAnnounce?.Invoke();
        }
        finally
        {
            Publish(new Outcome(Started: started, Upgraded: upgraded, Cancelled: cancelled));
        }
    }

    /// <summary>
    /// The monitor lost its connection. If the UPS was last seen on battery and the fail-safe is on, a countdown starts
    /// unless the server answers again within the UPS's <see cref="ShutdownLimits.ServerLostSeconds"/>.
    /// </summary>
    public void ReportConnectionLost(UpsProfile profile, UpsSnapshot? lastSnapshot)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!profile.PowersThisComputer)
        {
            return;
        }

        var settings = _settings();
        var limits = settings.LimitsFor(profile);
        Outcome outcome = default;
        lock (_sync)
        {
            if (lastSnapshot is not null)
            {
                ArmServerLostLocked(profile, lastSnapshot, limits);
            }

            if (settings.Redundancy == PowerRedundancy.All)
            {
                TrackLocked(profile).MakeUnknown(_time.GetUtcNow());
                outcome = DecideAllLocked(settings, ShutdownCancelReason.PowerRestored);
            }
        }

        Publish(outcome);
    }

    /// <summary>
    /// The UPSes to watch, at start and after every settings change. In <see cref="PowerRedundancy.All"/> mode, each one
    /// that powers this computer is unknown until it reports, and holds a shutdown back for <see cref="UnknownGrace"/>.
    /// </summary>
    public void SetUpses(IEnumerable<UpsProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var now = _time.GetUtcNow();
        lock (_sync)
        {
            var powering = profiles.Where(p => p.PowersThisComputer).ToList();
            foreach (var id in _tracks.Keys.Except(powering.Select(p => p.Id)).ToList())
            {
                _tracks.Remove(id);
            }

            foreach (var profile in powering)
            {
                var track = TrackLocked(profile);
                track.Profile = profile;
                track.Restart(now);
            }
        }
    }

    /// <summary>
    /// A monitor is starting: at start-up, after sleep, after a settings change, or on the user's Connect. In
    /// <see cref="PowerRedundancy.All"/> mode its UPS is unknown again, with a fresh <see cref="UnknownGrace"/>, and what
    /// it reported before no longer counts.
    /// </summary>
    public void ReportMonitorStarting(Guid profileId)
    {
        lock (_sync)
        {
            if (_tracks.TryGetValue(profileId, out var track))
            {
                track.Restart(_time.GetUtcNow());
            }
        }
    }

    /// <summary>
    /// The monitor was stopped on purpose (sleep, settings change, disconnect): forget its fail-safe timer. In
    /// <see cref="PowerRedundancy.All"/> mode its UPS is unknown, and no longer down: nothing is decided on data from
    /// before it stopped, which matters most while the computer sleeps.
    /// </summary>
    public void ReportMonitorStopped(Guid profileId)
    {
        lock (_sync)
        {
            DisarmServerLostLocked(profileId);
            if (_tracks.TryGetValue(profileId, out var track))
            {
                track.MakeUnknown(_time.GetUtcNow());
                track.Recover();
            }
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
            foreach (var id in pending.Upses)
            {
                _cancelledByUser.Add(id);
            }

            // In all mode, also a UPS that went down after the countdown started and so isn't named in it: the user
            // cancelled the shutdown, so it mustn't start the next one.
            foreach (var track in _tracks.Values)
            {
                if (track.Down is { } down && ShutdownPolicy.CanBeCancelledByUser(down))
                {
                    _cancelledByUser.Add(track.Profile.Id);
                    track.Suppressed = true;
                }
            }

            cancelled = new ShutdownCancellation(pending, ShutdownCancelReason.User);
        }

        LogCancelled(cancelled.Pending.UpsTitle, cancelled.Reason);
        CountdownCancelled?.Invoke(this, cancelled);
        return true;
    }

    /// <summary>Skips the rest of the countdown.</summary>
    public void ExecuteNow() => OnDeadline();

    /// <summary>
    /// Whether the power action for <paramref name="pending"/> is still wanted: its countdown ran out and nothing has
    /// ended it since, as waking from sleep does. The engine checks this after each wait before the action.
    /// </summary>
    public bool IsDue(PendingShutdown pending)
    {
        lock (_sync)
        {
            return _executed && ReferenceEquals(_pending, pending);
        }
    }

    /// <summary>
    /// The computer is going to sleep. A countdown that hasn't run out pauses, as Windows timers do, so that its deadline
    /// (what the countdown window shows, and what Postpone adds to) stays true.
    /// </summary>
    public void Suspend()
    {
        lock (_sync)
        {
            if (_asleepSince is not null)
            {
                return;
            }

            _asleepSince = _time.GetUtcNow();
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>
    /// The computer woke up. A paused countdown goes on with the time it had left, but at least
    /// <see cref="ResumeGrace"/>, so fresh readings decide whether it still runs out. One whose power action already ran
    /// (sleep or hibernate, a shutdown that failed, or test mode) is over, with <see cref="ShutdownCancelReason.Resumed"/>:
    /// the next readings decide afresh, so a computer woken while the UPS is still low is protected again.
    /// </summary>
    public void Resume()
    {
        PendingShutdown? changed = null;
        ShutdownCancellation? ended = null;
        lock (_sync)
        {
            if (_asleepSince is not { } since)
            {
                return;
            }

            _asleepSince = null;
            if (_pending is not { } pending)
            {
                return;
            }

            if (_executed)
            {
                ClearPendingLocked();
                ended = new ShutdownCancellation(pending, ShutdownCancelReason.Resumed);
            }
            else
            {
                // The time that was left when sleep began, from times taken before it, so a clock set while asleep
                // can't change it. (A countdown that started on the way to sleep has lost none.) It runs at least
                // ResumeGrace after waking: the first fresh reading must be able to call it off, as mains power may have
                // come back during sleep.
                var total = pending.Deadline - pending.StartedAt;
                var left = pending.Deadline - (pending.StartedAt > since ? pending.StartedAt : since);
                if (left < ResumeGrace)
                {
                    left = ResumeGrace;
                }

                var deadline = _time.GetUtcNow() + left;
                _pending = changed = pending with { StartedAt = deadline - (total > left ? total : left), Deadline = deadline };
                _timer?.Dispose();
                _timer = _time.CreateTimer(_ => OnDeadline(), null, left, Timeout.InfiniteTimeSpan);
            }
        }

        if (changed is not null)
        {
            CountdownChanged?.Invoke(this, changed);
        }

        if (ended is not null)
        {
            LogCancelled(ended.Pending.UpsTitle, ended.Reason);
            CountdownCancelled?.Invoke(this, ended);
        }
    }

    private void EvaluateAll(UpsProfile profile, UpsSnapshot snapshot, PowerSettings settings, ShutdownLimits limits,
        Action? beforeAnnounce)
    {
        Outcome outcome;
        lock (_sync)
        {
            var track = TrackLocked(profile);
            track.Profile = profile;
            var reason = ShutdownCancelReason.PowerRestored;
            if (snapshot.IsStale)
            {
                ArmServerLostLocked(profile, snapshot, limits);
                track.MakeUnknown(_time.GetUtcNow());
            }
            else
            {
                DisarmServerLostLocked(profile.Id);
                track.Fresh = true;
                if (snapshot.IsOnline && !snapshot.IsOnBattery)
                {
                    _cancelledByUser.Remove(profile.Id);
                }

                // A UPS stays down until it has recovered for good, so a runtime reading that rises and falls around a
                // limit can't stop and start the countdown.
                if (track.Down == ShutdownTrigger.ServerLost)
                {
                    track.Recover();
                    reason = ShutdownCancelReason.ServerReachable;
                }
                else if (track.Down is { } down && ShutdownPolicy.ShouldCancel(snapshot, down))
                {
                    track.Recover();
                }

                if (ShutdownPolicy.Evaluate(snapshot, limits) is var trigger and not ShutdownTrigger.None)
                {
                    track.MarkDown(trigger, IsSuppressedLocked(profile.Id, trigger));
                }
            }

            outcome = DecideAllLocked(settings, reason);
        }

        try
        {
            beforeAnnounce?.Invoke();
        }
        finally
        {
            Publish(outcome);
        }
    }

    /// <summary>Starts, upgrades or cancels the countdown from the state of every UPS (all mode).</summary>
    private Outcome DecideAllLocked(PowerSettings settings, ShutdownCancelReason reason)
    {
        var now = _time.GetUtcNow();
        var healthy = _tracks.Values.Any(t => t.Fresh && t.Down is null);
        var active = _tracks.Values.Where(t => t.Down is not null && !t.Suppressed).ToList();
        var strongest = active.FirstOrDefault(t => !ShutdownPolicy.CanBeCancelledByUser(t.Down!.Value)) ?? active.FirstOrDefault();

        if (_pending is { } pending)
        {
            if (healthy)
            {
                ClearPendingLocked();
                return new Outcome(Cancelled: new ShutdownCancellation(pending, reason));
            }

            if (pending.CanCancel && !_executed && strongest?.Down is { } stronger && !ShutdownPolicy.CanBeCancelledByUser(stronger))
            {
                // FSD or low battery arrived on one of them during a countdown the user could cancel.
                var profiles = active.Select(t => t.Profile).ToList();
                _pending = pending with
                {
                    ProfileId = strongest.Profile.Id,
                    UpsTitle = JoinTitles(profiles),
                    Trigger = stronger,
                    ProfileIds = [.. profiles.Select(p => p.Id)],
                };
                return new Outcome(Upgraded: _pending);
            }

            return default;
        }

        if (strongest is null || healthy)
        {
            return default;
        }

        // A UPS that has only just become unknown may be a healthy one that is a little slower to answer.
        var waitUntil = _tracks.Values
            .Where(t => !t.Fresh && t.Down is null && t.UnknownSince + UnknownGrace > now)
            .Select(t => (DateTimeOffset?)(t.UnknownSince + UnknownGrace))
            .Max();
        if (waitUntil is { } until)
        {
            _graceTimer?.Dispose();
            _graceTimer = _time.CreateTimer(_ => OnGraceOver(), null, until - now, Timeout.InfiniteTimeSpan);
            return default;
        }

        return new Outcome(Started: StartLocked(strongest.Profile, strongest.Down!.Value, settings, [.. active.Select(t => t.Profile)]));
    }

    private void OnGraceOver()
    {
        Outcome outcome = default;
        lock (_sync)
        {
            var settings = _settings();
            if (settings.Redundancy == PowerRedundancy.All)
            {
                outcome = DecideAllLocked(settings, ShutdownCancelReason.PowerRestored);
            }
        }

        Publish(outcome);
    }

    private UpsTrack TrackLocked(UpsProfile profile)
    {
        if (!_tracks.TryGetValue(profile.Id, out var track))
        {
            _tracks[profile.Id] = track = new UpsTrack(profile);
        }

        return track;
    }

    private static string JoinTitles(IEnumerable<UpsProfile> profiles) => string.Join(", ", profiles.Select(p => p.Title));

    /// <summary>Raises the events for a decision made under the lock, after it is released.</summary>
    private void Publish(Outcome outcome)
    {
        if (outcome.Cancelled is { } cancelled)
        {
            LogCancelled(cancelled.Pending.UpsTitle, cancelled.Reason);
            CountdownCancelled?.Invoke(this, cancelled);
        }

        if (outcome.Upgraded is { } upgraded)
        {
            LogUpgraded(upgraded.UpsTitle, upgraded.Trigger);
            CountdownChanged?.Invoke(this, upgraded);
        }

        if (outcome.Started is { } started)
        {
            Announce(started);
        }
    }

    private readonly record struct Outcome(
        PendingShutdown? Started = null,
        PendingShutdown? Upgraded = null,
        ShutdownCancellation? Cancelled = null);

    /// <summary>What all mode knows about one UPS that powers this computer.</summary>
    private sealed class UpsTrack(UpsProfile profile)
    {
        public UpsProfile Profile { get; set; } = profile;

        /// <summary>It has reported data that isn't stale since it last became unknown.</summary>
        public bool Fresh { get; set; }

        public DateTimeOffset UnknownSince { get; private set; } = DateTimeOffset.MinValue;

        /// <summary>The trigger that put it down; null while it is healthy or unknown.</summary>
        public ShutdownTrigger? Down { get; private set; }

        /// <summary>Down, but only by limits the user cancelled: it neither starts nor holds back a shutdown.</summary>
        public bool Suppressed { get; set; }

        /// <summary>
        /// Its monitor is starting again: unknown, with a fresh grace period, whatever it was before. Being down from
        /// before sleep or before a settings change no longer counts: the next reading decides. A user's Cancel still
        /// does, through the coordinator's list.
        /// </summary>
        public void Restart(DateTimeOffset now)
        {
            Fresh = false;
            UnknownSince = now;
            Down = null;
            Suppressed = false;
        }

        public void MakeUnknown(DateTimeOffset now)
        {
            if (Fresh || UnknownSince == DateTimeOffset.MinValue)
            {
                UnknownSince = now;
            }

            Fresh = false;
        }

        /// <summary>Marks it down, keeping the stronger of the old and new trigger.</summary>
        public void MarkDown(ShutdownTrigger trigger, bool suppressed)
        {
            if (Down is not { } current || (ShutdownPolicy.CanBeCancelledByUser(current) && !ShutdownPolicy.CanBeCancelledByUser(trigger)))
            {
                Down = trigger;
                Suppressed = suppressed;
            }
            else if (Suppressed && !suppressed)
            {
                Suppressed = false;
            }
        }

        public void Recover()
        {
            Down = null;
            Suppressed = false;
        }
    }

    private bool IsSuppressedLocked(Guid profileId, ShutdownTrigger trigger) =>
        _cancelledByUser.Contains(profileId) && ShutdownPolicy.CanBeCancelledByUser(trigger);

    private PendingShutdown StartLocked(UpsProfile profile, ShutdownTrigger trigger, PowerSettings settings,
        IReadOnlyList<UpsProfile>? all = null)
    {
        var now = _time.GetUtcNow();
        var delay = settings.Immediate ? TimeSpan.Zero : TimeSpan.FromSeconds(settings.CountdownSeconds);
        _pending = new PendingShutdown(
            profile.Id,
            all is null ? profile.Title : JoinTitles(all),
            trigger,
            now,
            now + delay,
            CanExtend: !settings.Immediate && settings.AllowExtension && settings.ExtensionSeconds > 0,
            all is null ? null : [.. all.Select(p => p.Id)]);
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

        // Arm the timer only after listeners know about the countdown, so they never see "execute" first. While the
        // computer is going to sleep, Resume arms it.
        lock (_sync)
        {
            if (ReferenceEquals(_pending, started) && !_executed && _asleepSince is null)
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
        Outcome outcome = default;
        lock (_sync)
        {
            if (!_lostTimers.Remove(profile.Id, out var timer))
            {
                return; // Disarmed while the callback was on its way.
            }

            timer.Dispose();
            var settings = _settings();
            if (settings.Redundancy == PowerRedundancy.All)
            {
                var track = TrackLocked(profile);
                track.MarkDown(ShutdownTrigger.ServerLost, IsSuppressedLocked(profile.Id, ShutdownTrigger.ServerLost));
                outcome = DecideAllLocked(settings, ShutdownCancelReason.PowerRestored);
            }
            else if (_pending is null && !IsSuppressedLocked(profile.Id, ShutdownTrigger.ServerLost))
            {
                started = StartLocked(profile, ShutdownTrigger.ServerLost, settings);
            }
        }

        if (started is not null)
        {
            Announce(started);
        }

        Publish(outcome);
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
            _graceTimer?.Dispose();
            _graceTimer = null;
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
