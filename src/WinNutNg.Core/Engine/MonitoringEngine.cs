using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.Engine;

public sealed class MonitoringEngineOptions
{
    /// <summary>Carries out the power action. Defaults to <see cref="PowerActions.Execute"/>.</summary>
    public Action<PowerAction, bool>? ExecutePowerAction { get; init; }

    /// <summary>Only log the power action, as in test mode (a debug build under the debugger).</summary>
    public bool SimulateOnly { get; init; }

    /// <summary>How long to wait for connections to close cleanly before the power action.</summary>
    public TimeSpan StopTimeoutBeforeAction { get; init; } = TimeSpan.FromSeconds(3);

    public TimeProvider? TimeProvider { get; init; }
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
    private List<UpsMonitor> _monitors = [];
    private PowerSettings _power;
    private bool _suspended;
    private bool _disposed;

    public MonitoringEngine(IEnumerable<UpsProfile> profiles, PowerSettings power, ILoggerFactory? loggers = null,
        MonitoringEngineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        _power = power ?? throw new ArgumentNullException(nameof(power));
        _loggers = loggers ?? NullLoggerFactory.Instance;
        _log = _loggers.CreateLogger("WinNUT-ng.Engine");
        _options = options ?? new MonitoringEngineOptions();

        _coordinator = new ShutdownCoordinator(() => Power, _options.TimeProvider, _loggers.CreateLogger<ShutdownCoordinator>());
        _coordinator.CountdownStarted += (_, p) => CountdownStarted?.Invoke(this, p);
        _coordinator.CountdownChanged += (_, p) => CountdownChanged?.Invoke(this, p);
        _coordinator.CountdownCancelled += (_, c) => CountdownCancelled?.Invoke(this, c);
        _coordinator.ExecuteRequested += (_, p) => _ = ExecuteAsync(p);

        _monitors = Build(profiles);
    }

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

    /// <summary>Starts every monitor. Call once after subscribing to the events.</summary>
    public void Start()
    {
        foreach (var monitor in Monitors())
        {
            monitor.Start();
        }
    }

    /// <summary>Replaces the UPS list and power settings, restarting every monitor.</summary>
    public async Task ApplyAsync(IEnumerable<UpsProfile> profiles, PowerSettings power)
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
        }

        await StopAllAsync(old).ConfigureAwait(false);
        Reconfigured?.Invoke(this, EventArgs.Empty);
        if (!_suspended)
        {
            Start();
        }
    }

    /// <summary>The computer is going to sleep: close the connections so nothing acts on data from before it.</summary>
    public async Task SuspendAsync()
    {
        _suspended = true;
        LogSuspend(_log);
        await Task.WhenAll(Monitors().Select(m => m.StopAsync())).ConfigureAwait(false);
    }

    public void Resume()
    {
        if (!_suspended)
        {
            return;
        }

        _suspended = false;
        LogResume(_log);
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

        await StopAllAsync(monitors).ConfigureAwait(false);
        _coordinator.Dispose();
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

        // Decide on the monitor thread, before anyone else hears about the data, so a slow listener can't delay it.
        _coordinator.Evaluate(monitor.Profile, snapshot);
        UpsChanged?.Invoke(this, UpsInfo.Of(monitor, snapshot));
    }

    private void OnStateChanged(object? sender, MonitorState state)
    {
        var monitor = (UpsMonitor)sender!;
        switch (state)
        {
            case MonitorState.Reconnecting or MonitorState.Faulted:
                _coordinator.ReportConnectionLost(monitor.Profile, monitor.Latest);
                break;
            case MonitorState.Stopped:
                _coordinator.ReportMonitorStopped(monitor.Profile.Id);
                break;
        }

        UpsChanged?.Invoke(this, UpsInfo.Of(monitor) with { State = state });
    }

    private async Task ExecuteAsync(PendingShutdown pending)
    {
        var power = Power;
        if (power.TestMode || _options.SimulateOnly)
        {
            LogSimulated(_log, power.Action, pending.UpsTitle);
            PowerActionReported?.Invoke(this, new PowerActionNotice(pending, power.Action, PowerActionOutcome.Simulated));
            return;
        }

        LogExecuting(_log, power.Action, pending.UpsTitle, pending.Trigger);
        PowerActionReported?.Invoke(this, new PowerActionNotice(pending, power.Action, PowerActionOutcome.Executing));

        // Close our sessions cleanly first so upsd sees this client leave, but never let that delay the shutdown much.
        // A timeout or a failed stop is ignored: shutting down matters more than a tidy goodbye.
        await Task.WhenAll(Monitors().Select(m => m.StopAsync()))
            .WaitAsync(_options.StopTimeoutBeforeAction)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            (_options.ExecutePowerAction ?? PowerActions.Execute)(power.Action, power.ForceCloseApplications);
        }
#pragma warning disable CA1031 // Last resort: report it; there is nothing else to do.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogPowerActionFailed(_log, ex, power.Action);
            PowerActionReported?.Invoke(this, new PowerActionNotice(pending, power.Action, PowerActionOutcome.Failed, ex.Message));
        }
    }

    [LoggerMessage(LogLevel.Information, "System is suspending; pausing monitors")]
    private static partial void LogSuspend(ILogger logger);

    [LoggerMessage(LogLevel.Information, "System resumed; restarting monitors")]
    private static partial void LogResume(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "Test mode: would {Action} now because of {Ups}")]
    private static partial void LogSimulated(ILogger logger, PowerAction action, string ups);

    [LoggerMessage(LogLevel.Critical, "Executing {Action} because of {Ups} ({Trigger})")]
    private static partial void LogExecuting(ILogger logger, PowerAction action, string ups, ShutdownTrigger trigger);

    [LoggerMessage(LogLevel.Critical, "Power action {Action} failed")]
    private static partial void LogPowerActionFailed(ILogger logger, Exception ex, PowerAction action);
}
