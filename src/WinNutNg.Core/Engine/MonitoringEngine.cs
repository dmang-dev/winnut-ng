using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NutSharp;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Control;
using WinNutNg.Core.History;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.Engine;

public sealed record MonitoringEngineOptions
{
    /// <summary>Carries out the power action. Defaults to <see cref="PowerActions.Execute"/>.</summary>
    public Action<PowerAction, bool>? ExecutePowerAction { get; init; }

    /// <summary>Whether this computer can sleep or hibernate. Defaults to <see cref="PowerActions.IsAvailable"/>.</summary>
    public Func<PowerAction, bool>? IsPowerActionAvailable { get; init; }

    /// <summary>Only log the power action, as in test mode (a debug build under the debugger).</summary>
    public bool SimulateOnly { get; init; }

    /// <summary>How long to wait for connections to close cleanly before the power action.</summary>
    public TimeSpan StopTimeoutBeforeAction { get; init; } = TimeSpan.FromSeconds(3);

    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Where the outage history is kept. Null keeps no history.</summary>
    public string? HistoryDirectory { get; init; }

    /// <summary>Refuse to run a program that anyone but administrators could change (service mode: it runs as SYSTEM).</summary>
    public bool RequireTrustedPrograms { get; init; }

    /// <summary>Runs event actions. Defaults to <see cref="ActionDispatcher.DefaultRunner"/>.</summary>
    public ActionRunner? ActionRunner { get; init; }

    /// <summary>An event as a sentence for <c>{message}</c>; the app gives its translated ones. Defaults to English.</summary>
    public Func<UpsEvent, string>? DescribeEvent { get; init; }

    /// <summary>
    /// This computer's Hyper-V, for <see cref="PowerSettings.VirtualMachines"/>; null where it isn't available or the
    /// engine can't control guests (the tray app, which isn't an administrator).
    /// </summary>
    public IHyperVHost? HyperV { get; init; }
}

/// <summary>
/// Runs one <see cref="UpsMonitor"/> per UPS, feeds their data to the <see cref="ShutdownCoordinator"/> and carries out
/// the power action. Used directly by the tray app, and by the Windows service on behalf of every session.
/// Thread-safe.
/// </summary>
public sealed partial class MonitoringEngine : IUpsEngine
{
    private readonly Lock _sync = new();
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private readonly MonitoringEngineOptions _options;
    private readonly ShutdownCoordinator _coordinator;
    private readonly TimeProvider _time;
    private readonly OutageRecorder? _recorder;
    private readonly SampleRecorder? _samples;
    private readonly EventJournal? _journal;
    private readonly EnergyMeter? _energy;
    private readonly BatteryReminder _batteryReminder;
    private readonly ReplaceBatteryMemory _replaceBattery;
    private readonly ActionDispatcher _actions;
    /// <summary>The last fresh reading of each UPS, for <see cref="UpsEventDetector"/>.</summary>
    private readonly Dictionary<Guid, UpsSnapshot> _lastSnapshots = [];
    private readonly Dictionary<Guid, MonitorState> _lastStates = [];
    private List<UpsMonitor> _monitors = [];
    private readonly BatteryTestScheduler _batteryTests;
    private readonly PowerScheduler _schedules;
    private PowerSettings _power;
    private readonly Lock _sleepSync = new();
    private volatile bool _suspended;
    private Task _stopping = Task.CompletedTask;
    private int _wakes;
    private bool _disposed;

    public MonitoringEngine(IEnumerable<UpsProfile> profiles, PowerSettings power, ILoggerFactory? loggers = null,
        MonitoringEngineOptions? options = null, IEnumerable<EventAction>? actions = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        _power = power ?? throw new ArgumentNullException(nameof(power));
        _loggers = loggers ?? NullLoggerFactory.Instance;
        _log = _loggers.CreateLogger("WinNUT-ng.Engine");
        _options = options ?? new MonitoringEngineOptions();
        _time = _options.TimeProvider ?? TimeProvider.System;
        if (_options.HistoryDirectory is { } historyDirectory)
        {
            _recorder = new OutageRecorder(new HistoryStore(historyDirectory), _time, _loggers.CreateLogger<OutageRecorder>());
            _samples = new SampleRecorder(new SampleStore(historyDirectory), _time, _loggers.CreateLogger<SampleRecorder>());
            _journal = new EventJournal(historyDirectory, _time, _loggers.CreateLogger<EventJournal>());
            _energy = new EnergyMeter(_time, Path.Combine(historyDirectory, EnergyMeter.FileName), _loggers.CreateLogger<EnergyMeter>());
        }

        _batteryReminder = new BatteryReminder(_time,
            _options.HistoryDirectory is { } reminderDirectory ? Path.Combine(reminderDirectory, BatteryReminder.FileName) : null,
            _loggers.CreateLogger<BatteryReminder>());
        _replaceBattery = new ReplaceBatteryMemory(
            _options.HistoryDirectory is { } flagDirectory ? Path.Combine(flagDirectory, ReplaceBatteryMemory.FileName) : null,
            _loggers.CreateLogger<ReplaceBatteryMemory>());

        _actions = new ActionDispatcher(
            () => Power.TestMode || _options.SimulateOnly,
            id => Find(id)?.Profile is { } p ? $"{p.UpsName}@{p.Host}:{p.Port}" : string.Empty,
            _options.ActionRunner ?? ActionDispatcher.DefaultRunner(_options.RequireTrustedPrograms, time: _options.TimeProvider),
            _options.TimeProvider,
            _loggers.CreateLogger<ActionDispatcher>(),
            _options.DescribeEvent);
        _actions.SetActions(actions ?? []);
        _actions.ActionReported += (_, n) =>
        {
            // The Test button's runs are answered in the settings page; they aren't events.
            if (n.Event != UpsEventKind.Test)
            {
                _journal?.Add(EventRecord.Of(n, _time.GetUtcNow()));
            }

            ActionReported?.Invoke(this, n);
        };

        _coordinator = new ShutdownCoordinator(() => Power, _options.TimeProvider, _loggers.CreateLogger<ShutdownCoordinator>());
        _coordinator.CountdownStarted += (_, p) =>
        {
            CountdownStarted?.Invoke(this, p);
            var e = Raise(UpsEventKind.ShutdownStarting, p.ProfileId, p.UpsTitle, Find(p.ProfileId)?.Latest, p.Trigger.ToString());

            // In all mode the other UPSes that are down share the countdown: their outages record it too, but actions
            // run once.
            foreach (var other in p.Upses.Where(id => id != p.ProfileId))
            {
                _recorder?.OnEvent(e with { ProfileId = other, Snapshot = Find(other)?.Latest });
            }
        };
        _coordinator.CountdownChanged += (_, p) => CountdownChanged?.Invoke(this, p);
        _coordinator.CountdownCancelled += (_, c) =>
        {
            CountdownCancelled?.Invoke(this, c);
            if (c.Reason is ShutdownCancelReason.Resumed or ShutdownCancelReason.Superseded)
            {
                // Resumed: the power action ran. Superseded: a power event's countdown takes over at once. Either way
                // "shutdown cancelled" actions and history don't apply.
                return;
            }

            Raise(UpsEventKind.ShutdownCancelled, c.Pending.ProfileId, c.Pending.UpsTitle, Find(c.Pending.ProfileId)?.Latest,
                c.Reason.ToString());
        };
        _coordinator.ExecuteRequested += (_, p) => _ = ExecuteAsync(p);

        _monitors = Build(profiles);
        _coordinator.SetUpses(_monitors.Select(m => m.Profile));

        _batteryTests = new BatteryTestScheduler(
            () => Upses,
            () => _coordinator.Pending is not null,
            (profile, ct) => UpsControl.RunBatteryTestAsync(profile, _time, ct),
            (info, result) =>
            {
                LogBatteryTest(_log, info.Profile.Title, result.Outcome, result.Problem, result.Detail);
                if (result.Outcome == ControlOutcome.Failed)
                {
                    Raise(UpsEventKind.BatteryTestNotStarted, info.Profile.Id, info.Profile.Title, info.Snapshot,
                        UpsControl.Explain(result, UpsControl.BatteryTestPermission));
                }
                else
                {
                    Raise(UpsEventKind.BatteryTestStarted, info.Profile.Id, info.Profile.Title, info.Snapshot);
                }
            },
            _time,
            _options.HistoryDirectory is { } directory ? Path.Combine(directory, BatteryTestScheduler.FileName) : null,
            _loggers.CreateLogger<BatteryTestScheduler>());
        _batteryTests.Start();

        _schedules = new PowerScheduler(
            () => Power.Schedules,
            _coordinator.StartScheduled,
            _time,
            _options.HistoryDirectory is { } scheduleDirectory ? Path.Combine(scheduleDirectory, PowerScheduler.FileName) : null,
            _loggers.CreateLogger<PowerScheduler>());
        _schedules.Start();
    }

    [LoggerMessage(LogLevel.Information, "{Ups}: scheduled battery test: {Outcome} {Problem} {Detail}")]
    private static partial void LogBatteryTest(ILogger logger, string ups, ControlOutcome outcome, ControlProblem problem, string? detail);

    public IReadOnlyList<UpsInfo> Upses
    {
        get
        {
            lock (_sync)
            {
                return [.. _monitors.Select(m => UpsInfo.Of(m))];
            }
        }
    }

    public PowerSettings Power
    {
        get
        {
            lock (_sync)
            {
                return _power;
            }
        }
    }

    public PendingShutdown? Pending => _coordinator.Pending;

    public event EventHandler<UpsInfo>? UpsChanged;

    public event EventHandler? Reconfigured;

    public event EventHandler<PendingShutdown>? CountdownStarted;

    public event EventHandler<PendingShutdown>? CountdownChanged;

    public event EventHandler<ShutdownCancellation>? CountdownCancelled;

    public event EventHandler<PowerActionNotice>? PowerActionReported;

    public event EventHandler<UpsEvent>? EventRaised;

    public event EventHandler<ActionNotice>? ActionReported;

    /// <summary>Starts every monitor. Call once after subscribing to the events.</summary>
    public void Start()
    {
        foreach (var monitor in Monitors())
        {
            monitor.Start();
        }
    }

    /// <summary>Replaces the UPS list, power settings and (unless null) the actions, restarting every monitor.</summary>
    public async Task ApplyAsync(IEnumerable<UpsProfile> profiles, PowerSettings power, IEnumerable<EventAction>? actions = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(power);

        List<UpsMonitor> old;
        List<UpsMonitor> fresh = Build(profiles);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            old = _monitors;
            _monitors = fresh;
            _power = power;

            // A UPS still reached the same way keeps its last reading, so saving the settings doesn't report its flags
            // (on battery, replace battery...) as if they had just appeared.
            foreach (var id in _lastSnapshots.Keys.ToList())
            {
                if (old.FirstOrDefault(m => m.Profile.Id == id)?.Profile is not { } before
                    || fresh.FirstOrDefault(m => m.Profile.Id == id)?.Profile is not { } after
                    || !SameUps(before, after))
                {
                    _lastSnapshots.Remove(id);
                }
            }

            _lastStates.Clear();
        }

        _recorder?.OnReconfigured(fresh.Select(m => m.Profile.Id));
        if (actions is not null)
        {
            _actions.SetActions(actions);
        }

        // Only once the old monitors are quiet: one of them reporting in between would bring back the track of a UPS
        // that is gone or no longer powers this computer.
        await StopAllAsync(old).ConfigureAwait(false);
        _coordinator.SetUpses(fresh.Select(m => m.Profile));
        Reconfigured?.Invoke(this, EventArgs.Empty);
        if (!_suspended)
        {
            Start();
        }
    }

    /// <summary>The computer is going to sleep: close the connections so nothing acts on data from before it.</summary>
    public async Task SuspendAsync()
    {
        lock (_sleepSync)
        {
            if (_suspended)
            {
                return;
            }

            _suspended = true;
        }

        LogSuspend(_log);
        _coordinator.Suspend();
        var stopping = Task.WhenAll(Monitors().Select(m => m.StopAsync()));
        _stopping = stopping;
        await stopping.ConfigureAwait(false);
    }

    public void Resume()
    {
        lock (_sleepSync)
        {
            if (!_suspended)
            {
                return;
            }

            _suspended = false;
        }

        LogResume(_log);
        Interlocked.Increment(ref _wakes);

        // Windows may have gone to sleep before the monitors finished stopping: let them, so an old loop can't report
        // "stopped" over a new one.
        try
        {
            _stopping.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // A monitor that failed to stop is replaced by Start below.
        }

        _coordinator.Resume();
        Start();
    }

    public Task StartMonitorAsync(Guid profileId)
    {
        Find(profileId)?.Start();
        return Task.CompletedTask;
    }

    public Task StopMonitorAsync(Guid profileId) => Find(profileId)?.StopAsync() ?? Task.CompletedTask;

    public async Task ReconnectAsync(Guid profileId)
    {
        if (Find(profileId) is { } monitor)
        {
            await monitor.StopAsync().ConfigureAwait(false);
            monitor.Start();
        }
    }

    public Task<bool> ExtendAsync() => Task.FromResult(_coordinator.Extend());

    public Task<bool> CancelCountdownAsync() => Task.FromResult(_coordinator.Cancel());

    public Task ExecuteNowAsync()
    {
        _coordinator.ExecuteNow();
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetDescriptionsAsync(Guid profileId, IReadOnlyCollection<string> variables,
        CancellationToken cancellationToken = default)
    {
        var monitor = Find(profileId) ?? throw new InvalidOperationException("No such UPS.");
        return await monitor.GetDescriptionsAsync(variables, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<UpsCommandInfo>> ListCommandsAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        UpsControl.ListCommandsAsync(ProfileOf(profileId), cancellationToken);

    public Task<IReadOnlyList<WritableVariable>> ListWritableAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        UpsControl.ListWritableAsync(ProfileOf(profileId), cancellationToken);

    public async Task<ControlResult> RunCommandAsync(Guid profileId, string command, string? value, ControlLogin? login,
        CancellationToken cancellationToken = default)
    {
        var profile = ProfileOf(profileId);
        var result = await UpsControl.RunCommandAsync(profile, command, value, login, _time, cancellationToken).ConfigureAwait(false);
        LogControl(_log, profile.Title, value is null ? command : $"{command} {value}", result.Outcome, result.Problem, result.Detail);
        return result;
    }

    public async Task<ControlResult> SetVariableAsync(Guid profileId, string variable, string value, ControlLogin? login,
        CancellationToken cancellationToken = default)
    {
        var profile = ProfileOf(profileId);
        var result = await UpsControl.SetVariableAsync(profile, variable, value, login, _time, cancellationToken).ConfigureAwait(false);
        LogControl(_log, profile.Title, $"SET {variable} {value}", result.Outcome, result.Problem, result.Detail);
        return result;
    }

    private UpsProfile ProfileOf(Guid profileId) => Find(profileId)?.Profile ?? throw new InvalidOperationException("No such UPS.");

    [LoggerMessage(LogLevel.Information, "{Ups}: {Command}: {Outcome} {Problem} {Detail}")]
    private static partial void LogControl(ILogger logger, string ups, string command, ControlOutcome outcome, ControlProblem problem, string? detail);

    /// <summary>How long the Test button waits for an action, retries included.</summary>
    public static readonly TimeSpan TestTimeLimit = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The Test button: runs <paramref name="action"/> now with the <see cref="UpsEventKind.Test"/> event and the latest
    /// reading of its first UPS, whatever its events, delay or test-mode setting.
    /// </summary>
    public async Task<ActionNotice> TestActionAsync(EventAction action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        var monitor = action.Ups.Select(Find).FirstOrDefault(m => m is not null) ?? Monitors().FirstOrDefault();
        var e = new UpsEvent(UpsEventKind.Test, monitor?.Profile.Id ?? Guid.Empty, monitor?.Profile.Title ?? "WinNUT-ng",
            _time.GetUtcNow(), monitor?.Latest);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TestTimeLimit);
        return await _actions.RunNowAsync(action, e, limit.Token).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<OutageRecord>> GetHistoryAsync(DateTimeOffset? since = null, DateTimeOffset? until = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(_recorder?.Read(since, until) ?? []);

    public Task<IReadOnlyList<EventRecord>> GetEventsAsync(DateTimeOffset? since = null, DateTimeOffset? until = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<EventRecord>>(_journal?.Read(since, until) ?? []);

    public Task<SampleSeries> GetSamplesAsync(Guid profileId, DateTimeOffset since, DateTimeOffset until, int maxPoints,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(_samples?.Read(profileId, since, until, maxPoints) ?? SampleSeries.Empty);

    public Task<IReadOnlyList<EnergyDay>> GetEnergyAsync(DateOnly since, CancellationToken cancellationToken = default) =>
        Task.FromResult(_energy?.Read(since) ?? []);

    public double? EnergyTotal(Guid profileId) => _energy?.Total(profileId);

    public async ValueTask DisposeAsync()
    {
        List<UpsMonitor> monitors;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            monitors = _monitors;
            _monitors = [];
        }

        _batteryTests.Dispose();
        _schedules.Dispose();
        _actions.Dispose();
        await StopAllAsync(monitors).ConfigureAwait(false);
        _coordinator.Dispose();
        _recorder?.Dispose();
        _energy?.Dispose();
    }

    private List<UpsMonitor> Build(IEnumerable<UpsProfile> profiles)
    {
        var monitors = new List<UpsMonitor>();
        foreach (var profile in profiles)
        {
            var monitor = new UpsMonitor(profile, _loggers.CreateLogger($"Ups.{profile.UpsName}"), _options.TimeProvider);
            monitor.SnapshotReceived += OnSnapshot;
            monitor.StateChanged += OnStateChanged;
            monitors.Add(monitor);
        }

        return monitors;
    }

    private async Task StopAllAsync(List<UpsMonitor> monitors)
    {
        foreach (var monitor in monitors)
        {
            monitor.SnapshotReceived -= OnSnapshot;
            monitor.StateChanged -= OnStateChanged;
            _coordinator.ReportMonitorStopped(monitor.Profile.Id);
        }

        await Task.WhenAll(monitors.Select(m => m.StopAsync())).ConfigureAwait(false);
    }

    private List<UpsMonitor> Monitors()
    {
        lock (_sync)
        {
            return [.. _monitors];
        }
    }

    private static bool SameUps(UpsProfile a, UpsProfile b) =>
        string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port
        && string.Equals(a.UpsName, b.UpsName, StringComparison.Ordinal);

    private UpsMonitor? Find(Guid id)
    {
        lock (_sync)
        {
            return _monitors.FirstOrDefault(m => m.Profile.Id == id);
        }
    }

    private void OnSnapshot(object? sender, UpsSnapshot snapshot)
    {
        var monitor = (UpsMonitor)sender!;
        UpsSnapshot? previous;
        lock (_sync)
        {
            // Events compare with the last fresh reading: a stale one says nothing about the flags, so a UPS that stays on
            // battery through a stale spell mustn't go "on battery" again, and power that came back during one must
            // still be reported.
            _lastSnapshots.TryGetValue(monitor.Profile.Id, out previous);

            // Compared as if it had ignored what this reading ignores, so starting or stopping to ignore a flag doesn't
            // report it as ended or begun.
            previous = previous?.Ignoring(monitor.Profile.IgnoredFlags);
            if (!snapshot.IsStale)
            {
                _lastSnapshots[monitor.Profile.Id] = snapshot;
            }
        }

        // Decide on the monitor thread, before anyone else hears about the data, so a slow listener can't delay it. The
        // reading and its events go out before the decision is announced, so that the outage the reading starts is
        // open when its countdown starts, and actions and the Activity list see "on battery" before "countdown".
        _coordinator.Evaluate(monitor.Profile, snapshot, () =>
        {
            var info = UpsInfo.Of(monitor, snapshot);
            _recorder?.OnUpsChanged(info);
            _samples?.OnUpsChanged(info);
            _energy?.OnUpsChanged(info);
            UpsChanged?.Invoke(this, info);

            if (!snapshot.IsStale && snapshot.Status.Flags != UpsStatusCodes.None && !snapshot.Status.Has(UpsStatusCodes.ReplaceBattery))
            {
                _replaceBattery.Forget(monitor.Profile.Id);
            }

            foreach (var kind in UpsEventDetector.Detect(previous, snapshot))
            {
                // A UPS that keeps saying "replace battery" (some say it for no reason) is reported once, not after every
                // reconnect or restart.
                if (kind == UpsEventKind.ReplaceBattery && !_replaceBattery.Report(monitor.Profile.Id))
                {
                    continue;
                }

                Raise(kind, monitor.Profile.Id, monitor.Profile.Title, snapshot);
            }

            foreach (var kind in UpsEventDetector.DetectCleared(previous, snapshot))
            {
                Raise(kind, monitor.Profile.Id, monitor.Profile.Title, snapshot, cleared: true);
            }

            if (UpsEventDetector.DetectTestResult(previous, snapshot) is { } testResult)
            {
                Raise(UpsEventKind.BatteryTestResult, monitor.Profile.Id, monitor.Profile.Title, snapshot, testResult);
            }

            if (!snapshot.IsStale && _batteryReminder.Check(monitor.Profile, snapshot.Variables) is { } due)
            {
                Raise(UpsEventKind.BatteryAgeReached, monitor.Profile.Id, monitor.Profile.Title, snapshot,
                    due.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            }
        });
    }

    private void OnStateChanged(object? sender, MonitorState state)
    {
        var monitor = (UpsMonitor)sender!;
        MonitorState before;
        lock (_sync)
        {
            _lastStates.TryGetValue(monitor.Profile.Id, out before);
            _lastStates[monitor.Profile.Id] = state;
        }

        switch (state)
        {
            case MonitorState.Connecting:
                _coordinator.ReportMonitorStarting(monitor.Profile.Id);
                break;
            case MonitorState.Reconnecting or MonitorState.Faulted:
                _coordinator.ReportConnectionLost(monitor.Profile, monitor.Latest);
                break;
            case MonitorState.Stopped:
                _coordinator.ReportMonitorStopped(monitor.Profile.Id);
                break;
        }

        var info = UpsInfo.Of(monitor) with { State = state };
        _recorder?.OnUpsChanged(info);
        _energy?.OnUpsChanged(info);
        UpsChanged?.Invoke(this, info);

        if (state == MonitorState.Reconnecting && before == MonitorState.Connected)
        {
            Raise(UpsEventKind.ConnectionLost, monitor.Profile.Id, monitor.Profile.Title, monitor.Latest, monitor.LastError);
        }
        else if (state == MonitorState.Connected && before == MonitorState.Reconnecting)
        {
            Raise(UpsEventKind.ConnectionRestored, monitor.Profile.Id, monitor.Profile.Title, monitor.Latest);
        }
    }

    private UpsEvent Raise(UpsEventKind kind, Guid profileId, string title, UpsSnapshot? snapshot, string? detail = null, bool cleared = false)
    {
        var e = new UpsEvent(kind, profileId, title, _time.GetUtcNow(), snapshot, detail, cleared);
        _recorder?.OnEvent(e);
        if (!cleared)
        {
            _journal?.Add(EventRecord.Of(e));
        }

        EventRaised?.Invoke(this, e);
        _actions.OnEvent(e);
        return e;
    }

    private void Report(PowerActionNotice notice)
    {
        _recorder?.OnPowerAction(notice);
        _journal?.Add(EventRecord.Of(notice, _time.GetUtcNow()));
        PowerActionReported?.Invoke(this, notice);
    }

    private async Task ExecuteAsync(PendingShutdown pending)
    {
        // Once the countdown has run out the action goes ahead, even if power comes back meanwhile, unless the computer
        // sleeps and wakes first: then this countdown is over, and the readings after waking decide.
        var wakes = Volatile.Read(ref _wakes);
        var power = Power;
        var action = pending.ActionOr(power.Action);
        var before = Raise(UpsEventKind.BeforeShutdown, pending.ProfileId, pending.UpsTitle, Find(pending.ProfileId)?.Latest,
            pending.Trigger.ToString());

        // The pre-shutdown programs ("command file"): wait for the ones that asked, up to their time limit, then go ahead
        // whatever they did. A failure is reported by the dispatcher and never stops the power action. Hyper-V guests are
        // saved or shut down meanwhile, also up to their time limit.
        var (count, done) = _actions.RunBeforeShutdown(before);
        var guests = StopGuestsAsync(power, action);
        if (count > 0 || guests is not null)
        {
            if (count > 0)
            {
                LogPreShutdown(_log, count);
            }

            Report(new PowerActionNotice(pending, action, PowerActionOutcome.Preparing));
            await Task.WhenAll(done, guests ?? Task.CompletedTask).ConfigureAwait(false);
            power = Power;
        }

        if (Volatile.Read(ref _wakes) != wakes)
        {
            LogCalledOff(_log, action, pending.UpsTitle);
            return;
        }

        var available = (_options.IsPowerActionAvailable ?? PowerActions.IsAvailable)(action);
        var final = available ? action : PowerAction.Shutdown;
        var returning = PowerReturn.Suits(pending, final) ? PowerReturn.Upses(Monitors().Select(m => m.Profile)) : [];
        if (power.TestMode || _options.SimulateOnly)
        {
            foreach (var profile in returning)
            {
                LogPowerReturnSimulated(_log, profile.Title, profile.ReturnDelaySeconds);
            }

            LogSimulated(_log, final, pending.UpsTitle);
            Report(new PowerActionNotice(pending, final, PowerActionOutcome.Simulated));
            return;
        }

        // While the network is still up and the monitors connected. A UPS that can't be asked is reported, and the power
        // action goes ahead regardless.
        if (returning.Count > 0)
        {
            await RequestPowerReturnAsync(returning).ConfigureAwait(false);
        }

        // Close our sessions cleanly first so upsd sees this client leave, but never let that delay the shutdown much.
        // A timeout or a failed stop is ignored: shutting down matters more than a tidy goodbye.
        await Task.WhenAll(Monitors().Select(m => m.StopAsync()))
            .WaitAsync(_options.StopTimeoutBeforeAction)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (Volatile.Read(ref _wakes) != wakes)
        {
            LogCalledOff(_log, action, pending.UpsTitle);
            if (!_suspended)
            {
                Start(); // The stop above may have come after waking restarted them.
            }

            return;
        }

        // Only now, so history and the app never hear of an action that was then called off.
        var execute = _options.ExecutePowerAction ?? PowerActions.Execute;
        if (!available)
        {
            // Hibernation turned off, or no sleep state: running on until the battery is empty is worse than shutting down.
            LogUnavailable(_log, action);
            ShutDownInstead(pending, action, power, execute, error: null);
            return;
        }

        LogExecuting(_log, action, pending.UpsTitle, pending.Trigger);
        Report(new PowerActionNotice(pending, action, PowerActionOutcome.Executing));
        try
        {
            execute(action, power.ForceCloseApplications);
        }
#pragma warning disable CA1031 // Last resort: report it; there is nothing else to do.
        catch (Exception ex) when (action is PowerAction.Sleep or PowerAction.Hibernate)
        {
            LogFallingBack(_log, ex, action);
            ShutDownInstead(pending, action, power, execute, ex.Message);
        }
        catch (Exception ex)
        {
            LogPowerActionFailed(_log, ex, action);
            Report(new PowerActionNotice(pending, action, PowerActionOutcome.Failed, ex.Message));
        }
    }

    /// <summary>Asks each UPS to turn its output off and on again when mains returns, all at once, within a time limit.</summary>
    private async Task RequestPowerReturnAsync(IReadOnlyList<UpsProfile> upses)
    {
        using var limit = new CancellationTokenSource(PowerReturn.TimeLimit, _time);
        await Task.WhenAll(upses.Select(async profile =>
        {
            var latest = Find(profile.Id)?.Latest;
            PowerReturnResult result;
            try
            {
                result = await PowerReturn.RequestAsync(profile, latest?.Variables, _time, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = new(false, null, "the NUT server didn't answer in time.");
            }
#pragma warning disable CA1031 // Nothing may stop the power action.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                result = new(false, null, ex.Message);
            }

            if (result.Requested)
            {
                LogPowerReturnRequested(_log, profile.Title, result.DelaySeconds ?? profile.ReturnDelaySeconds);
                Raise(UpsEventKind.PowerReturnRequested, profile.Id, profile.Title, latest,
                    (result.DelaySeconds ?? profile.ReturnDelaySeconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                LogPowerReturnFailed(_log, profile.Title, result.Problem);
                Raise(UpsEventKind.PowerReturnNotRequested, profile.Id, profile.Title, latest, result.Problem);
            }
        })).ConfigureAwait(false);
    }

    [LoggerMessage(LogLevel.Warning, "{Ups}: asked the UPS to turn its output off in {Seconds} s and on again when mains returns")]
    private static partial void LogPowerReturnRequested(ILogger logger, string ups, int seconds);

    [LoggerMessage(LogLevel.Error, "{Ups}: couldn't ask the UPS to turn on again when mains returns: {Problem}")]
    private static partial void LogPowerReturnFailed(ILogger logger, string ups, string? problem);

    /// <summary>
    /// Saves or shuts down the Hyper-V guests the settings ask for, before anything but sleep; null when there is nothing
    /// to do. Test mode only says which guests it would stop. Never throws: Hyper-V stops what is left during shutdown.
    /// </summary>
    private Task? StopGuestsAsync(PowerSettings power, PowerAction action)
    {
        if (!power.VirtualMachines.Enabled || action == PowerAction.Sleep || _options.HyperV is not { } hyperV)
        {
            return null;
        }

        var settings = power.VirtualMachines;
        if (power.TestMode || _options.SimulateOnly)
        {
            return Task.Run(() =>
            {
                try
                {
                    var names = VirtualMachineStopper.Chosen(hyperV.Running(), settings).Select(v => v.Name).ToList();
                    LogGuestsSimulated(_log, settings.Action, names.Count == 0 ? "(none running)" : string.Join(", ", names));
                }
#pragma warning disable CA1031 // Only a log line in test mode.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    LogGuestsSimulated(_log, settings.Action, ex.Message);
                }
            });
        }

        return VirtualMachineStopper.StopAsync(hyperV, settings, _log, _time);
    }

    [LoggerMessage(LogLevel.Warning, "Test mode: would {Action} these Hyper-V guests: {Names}")]
    private static partial void LogGuestsSimulated(ILogger logger, VirtualMachineAction action, string names);

    [LoggerMessage(LogLevel.Warning, "Test mode: would ask {Ups} to turn its output off in {Seconds} s and on again when mains returns")]
    private static partial void LogPowerReturnSimulated(ILogger logger, string ups, int seconds);

    private void ShutDownInstead(PendingShutdown pending, PowerAction action, PowerSettings power, Action<PowerAction, bool> execute,
        string? error)
    {
        Report(new PowerActionNotice(pending, action, PowerActionOutcome.ShuttingDownInstead, error));
        try
        {
            execute(PowerAction.Shutdown, power.ForceCloseApplications);
        }
        catch (Exception ex)
        {
            LogPowerActionFailed(_log, ex, PowerAction.Shutdown);
            Report(new PowerActionNotice(pending, PowerAction.Shutdown, PowerActionOutcome.Failed, ex.Message));
        }
#pragma warning restore CA1031
    }

    [LoggerMessage(LogLevel.Critical, "This computer can't {Action}; shutting down instead")]
    private static partial void LogUnavailable(ILogger logger, PowerAction action);

    [LoggerMessage(LogLevel.Critical, "{Action} failed; shutting down instead")]
    private static partial void LogFallingBack(ILogger logger, Exception ex, PowerAction action);

    [LoggerMessage(LogLevel.Information, "System is suspending; pausing monitors")]
    private static partial void LogSuspend(ILogger logger);

    [LoggerMessage(LogLevel.Information, "System resumed; restarting monitors")]
    private static partial void LogResume(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "Running {Count} pre-shutdown programs before the power action")]
    private static partial void LogPreShutdown(ILogger logger, int count);

    [LoggerMessage(LogLevel.Warning, "Test mode: would {Action} now because of {Ups}")]
    private static partial void LogSimulated(ILogger logger, PowerAction action, string ups);

    [LoggerMessage(LogLevel.Critical, "Executing {Action} because of {Ups} ({Trigger})")]
    private static partial void LogExecuting(ILogger logger, PowerAction action, string ups, ShutdownTrigger trigger);

    [LoggerMessage(LogLevel.Warning, "Called off {Action} for {Ups}: the computer slept and woke before it ran")]
    private static partial void LogCalledOff(ILogger logger, PowerAction action, string ups);

    [LoggerMessage(LogLevel.Critical, "Power action {Action} failed")]
    private static partial void LogPowerActionFailed(ILogger logger, Exception ex, PowerAction action);
}
