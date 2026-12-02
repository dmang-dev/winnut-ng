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
    bool CanExtend);

/// <summary>
/// Feeds snapshots from every UPS that powers this computer through <see cref="ShutdownPolicy"/> and runs the
/// countdown. Raises <see cref="ExecuteRequested"/> exactly once per triggered shutdown. Thread-safe.
/// </summary>
public sealed partial class ShutdownCoordinator : IDisposable
{
    private readonly Lock _sync = new();
    private readonly Func<PowerSettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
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

    /// <summary>The deadline moved (the user extended it).</summary>
    public event EventHandler<PendingShutdown>? CountdownChanged;

    public event EventHandler<PendingShutdown>? CountdownCancelled;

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
        PendingShutdown? started = null;
        PendingShutdown? cancelled = null;

        lock (_sync)
        {
            if (_pending is { } pending)
            {
                if (pending.ProfileId == profile.Id && ShutdownPolicy.ShouldCancel(snapshot, pending.Trigger))
                {
                    _timer?.Dispose();
                    _timer = null;
                    _pending = null;
                    _executed = false;
                    cancelled = pending;
                }
            }
            else
            {
                var trigger = ShutdownPolicy.Evaluate(snapshot, settings);
                if (trigger != ShutdownTrigger.None)
                {
                    var now = _time.GetUtcNow();
                    var delay = settings.Immediate ? TimeSpan.Zero : TimeSpan.FromSeconds(settings.CountdownSeconds);
                    _pending = started = new PendingShutdown(
                        profile.Id,
                        profile.Title,
                        trigger,
                        now,
                        now + delay,
                        CanExtend: !settings.Immediate && settings.AllowExtension && settings.ExtensionSeconds > 0);
                    _executed = false;
                }
            }
        }

        if (started is not null)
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

        if (cancelled is not null)
        {
            LogCancelled(cancelled.UpsTitle);
            CountdownCancelled?.Invoke(this, cancelled);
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

    /// <summary>Skips the rest of the countdown.</summary>
    public void ExecuteNow() => OnDeadline();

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
        }
    }

    [LoggerMessage(LogLevel.Warning, "{Ups}: shutdown condition {Trigger} met; acting in {Seconds:0} s")]
    private partial void LogStarted(string ups, ShutdownTrigger trigger, double seconds);

    [LoggerMessage(LogLevel.Warning, "{Ups}: power restored; shutdown cancelled")]
    private partial void LogCancelled(string ups);

    [LoggerMessage(LogLevel.Information, "Shutdown postponed until {Deadline}")]
    private partial void LogExtended(DateTimeOffset deadline);

    [LoggerMessage(LogLevel.Critical, "{Ups}: executing power action ({Trigger})")]
    private partial void LogExecuting(string ups, ShutdownTrigger trigger);
}
