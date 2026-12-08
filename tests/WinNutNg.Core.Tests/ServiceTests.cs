using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NutSharp;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.History;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;
using WinNutNg.Service;
using WinNutNg.Testing;

namespace WinNutNg.Core.Tests;

/// <summary>The engine on its own, and the service host serving it to apps over a real named pipe.</summary>
public sealed class ServiceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private readonly FakeNutServer _nut = new();
    private readonly string _dataDirectory = Path.Combine(Path.GetTempPath(), "winnutng-tests", Guid.NewGuid().ToString("N"));
    private readonly string _pipeName = "WinNUT-ng-test-" + Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<(PowerAction Action, bool Force)> _executed = new();
    private readonly ConcurrentQueue<ActionContext> _actionRuns = new();
    private readonly ConcurrentQueue<EventAction> _actionsRun = new();
    private readonly List<IAsyncDisposable> _cleanup = [];
    private FakeUps _ups = null!;

    public Task InitializeAsync()
    {
        _ups = _nut.AddUps("ups").WithTypicalVariables();
        _nut.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var item in Enumerable.Reverse(_cleanup))
        {
            await item.DisposeAsync();
        }

        await _nut.DisposeAsync();
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private UpsProfile Profile() => new() { Host = "127.0.0.1", Port = _nut.Port, UpsName = "ups", PollIntervalSeconds = 0.05 };

    private MonitoringEngineOptions EngineOptions() => new()
    {
        ExecutePowerAction = (action, force) => _executed.Enqueue((action, force)),
        StopTimeoutBeforeAction = TimeSpan.FromMilliseconds(200),
        ActionRunner = (action, context, _) =>
        {
            _actionsRun.Enqueue(action);
            _actionRuns.Enqueue(context);
            return Task.FromResult(new ActionResult(ActionOutcome.Succeeded, "ran"));
        },
    };

    private static async Task Until(Func<bool> condition, string what)
    {
        using var cts = new CancellationTokenSource(Wait);
        while (!condition())
        {
            if (cts.IsCancellationRequested)
            {
                Assert.Fail($"Timed out waiting for: {what}");
            }

            await Task.Delay(20);
        }
    }

    private ServiceHost StartHost(PowerSettings? power = null, bool admin = false, Action<UpsProfile>? configure = null,
        List<EventAction>? actions = null, IEnumerable<UpsProfile>? more = null, bool autoUpdate = false, bool mayUpdate = false)
    {
        var profile = Profile();
        configure?.Invoke(profile);
        Directory.CreateDirectory(_dataDirectory);
        new SettingsStore(Path.Combine(_dataDirectory, "settings.json")).Save(new AppSettings
        {
            Ups = [profile, .. more ?? []],
            Power = power ?? new PowerSettings(),
            Actions = actions ?? [],
        });

        var host = new ServiceHost(new ServiceHostOptions
        {
            DataDirectory = _dataDirectory,
            SecureDataDirectory = false,
            PipeName = _pipeName,
            Version = "9.9.9-test",
            Engine = EngineOptions(),
            IsAdministrator = _ => admin,
            MayInstallUpdates = _ => mayUpdate,
            Loggers = NullLoggerFactory.Instance,
            AutoUpdate = autoUpdate,
        });
        host.Start();
        _cleanup.Add(host);
        return host;
    }

    private async Task<EngineClient> ConnectAsync()
    {
        var client = new EngineClient(_pipeName, requireService: false);
        _cleanup.Add(client);
        client.Start();
        await Until(() => client.IsConnected, "the app to connect to the service");
        return client;
    }

    [Fact]
    public async Task Engine_reports_data_and_carries_out_the_power_action()
    {
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1 }, options: EngineOptions());
        _cleanup.Add(engine);
        var changes = new ConcurrentQueue<UpsInfo>();
        var notices = new ConcurrentQueue<PowerActionNotice>();
        engine.UpsChanged += (_, i) => changes.Enqueue(i);
        engine.PowerActionReported += (_, n) => notices.Enqueue(n);
        engine.Start();

        await Until(() => changes.Any(i => i is { State: MonitorState.Connected, Snapshot.BatteryCharge: 100 }), "connected with data");

        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await Until(() => !_executed.IsEmpty, "the power action");

        Assert.Equal((PowerAction.Shutdown, true), _executed.Single());
        var notice = Assert.Single(notices);
        Assert.Equal(PowerActionOutcome.Executing, notice.Outcome);
        Assert.Equal(ShutdownTrigger.LowBatteryFlag, notice.Pending.Trigger);
    }

    [Fact]
    public async Task Engine_in_test_mode_only_reports_the_action()
    {
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1, TestMode = true }, options: EngineOptions());
        _cleanup.Add(engine);
        var notices = new ConcurrentQueue<PowerActionNotice>();
        engine.PowerActionReported += (_, n) => notices.Enqueue(n);
        engine.Start();
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");

        await Until(() => !notices.IsEmpty, "the simulated action");

        Assert.Equal(PowerActionOutcome.Simulated, notices.Single().Outcome);
        Assert.Empty(_executed);
    }

    [Fact]
    public async Task Waking_on_battery_after_going_to_sleep_for_the_ups_goes_to_sleep_again()
    {
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1, Action = PowerAction.Sleep },
            options: EngineOptions());
        _cleanup.Add(engine);
        var started = 0;
        var cancelled = new ConcurrentQueue<ShutdownCancellation>();
        var events = new ConcurrentQueue<UpsEvent>();
        engine.CountdownStarted += (_, _) => Interlocked.Increment(ref started);
        engine.CountdownCancelled += (_, c) => cancelled.Enqueue(c);
        engine.EventRaised += (_, e) => events.Enqueue(e);
        engine.Start();
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await Until(() => _executed.Count == 1, "going to sleep");

        // Windows reports the sleep the engine asked for, then wakes the computer while the UPS is still low.
        await engine.SuspendAsync();
        engine.Resume();
        await Until(() => _executed.Count == 2, "going to sleep again");

        Assert.Equal(2, started);
        Assert.Equal(ShutdownCancelReason.Resumed, Assert.Single(cancelled).Reason);
        Assert.DoesNotContain(events, e => e.Kind == UpsEventKind.ShutdownCancelled); // it ran; nothing was cancelled
    }

    [Fact]
    public async Task A_power_action_that_sleep_and_waking_overtook_is_called_off()
    {
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var action = new EventAction { Name = "Save the VMs", Events = [UpsEventKind.BeforeShutdown], Program = { Path = @"C:\tools\save.cmd" } };
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1 }, options: EngineOptions() with
        {
            ActionRunner = async (_, _, _) =>
            {
                started.TrySetResult();
                await release.Task;
                return new ActionResult(ActionOutcome.Succeeded);
            },
        }, actions: [action]);
        _cleanup.Add(engine);
        var cancelled = new ConcurrentQueue<ShutdownCancellation>();
        var outcomes = new ConcurrentQueue<PowerActionOutcome>();
        engine.CountdownCancelled += (_, c) => cancelled.Enqueue(c);
        engine.PowerActionReported += (_, n) => outcomes.Enqueue(n.Outcome);
        engine.Start();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await started.Task.WaitAsync(Wait);

        // The computer sleeps while the pre-shutdown program runs, and wakes after mains power came back.
        await engine.SuspendAsync();
        _ups.Set("ups.status", "OL CHRG").Set("battery.charge", "40");
        engine.Resume();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot.IsOnline: true }], "back on mains");
        release.SetResult();
        await Task.Delay(500);

        Assert.Empty(_executed);
        Assert.Equal([PowerActionOutcome.Preparing], outcomes); // history and the app never heard "executing"
        Assert.Equal(ShutdownCancelReason.Resumed, Assert.Single(cancelled).Reason);
        Assert.Equal(MonitorState.Connected, engine.Upses.Single().State);
    }

    [Fact]
    public async Task A_countdown_that_ran_out_goes_ahead_when_power_returns_during_the_programs()
    {
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var action = new EventAction { Name = "Save the VMs", Events = [UpsEventKind.BeforeShutdown], Program = { Path = @"C:\tools\save.cmd" } };
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1 }, options: EngineOptions() with
        {
            ActionRunner = async (_, _, _) =>
            {
                started.TrySetResult();
                await release.Task;
                return new ActionResult(ActionOutcome.Succeeded);
            },
        }, actions: [action]);
        _cleanup.Add(engine);
        engine.Start();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await started.Task.WaitAsync(Wait);

        // Mains flickers back while the programs shut things down: they have done their work, so finish the job.
        _ups.Set("ups.status", "OL CHRG").Set("battery.charge", "9");
        await Until(() => engine.Upses is [{ Snapshot.IsOnline: true }], "back on mains");
        release.SetResult();

        await Until(() => !_executed.IsEmpty, "the power action");
    }

    [Fact]
    public async Task A_computer_that_cant_hibernate_shuts_down_instead()
    {
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1, Action = PowerAction.Hibernate },
            options: EngineOptions() with { IsPowerActionAvailable = a => a != PowerAction.Hibernate });
        _cleanup.Add(engine);
        var notices = new ConcurrentQueue<PowerActionNotice>();
        engine.PowerActionReported += (_, n) => notices.Enqueue(n);
        engine.Start();
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");

        await Until(() => !_executed.IsEmpty, "the power action");

        Assert.Equal((PowerAction.Shutdown, true), _executed.Single());
        var notice = Assert.Single(notices);
        Assert.Equal((PowerAction.Hibernate, PowerActionOutcome.ShuttingDownInstead, null), (notice.Action, notice.Outcome, notice.Error));
    }

    [Fact]
    public async Task A_ups_with_its_own_action_hibernates_while_the_default_is_to_shut_down()
    {
        var profile = Profile();
        profile.Action = PowerAction.Hibernate;
        var engine = new MonitoringEngine([profile], new PowerSettings { CountdownSeconds = 1, Action = PowerAction.Shutdown },
            options: EngineOptions() with { IsPowerActionAvailable = _ => true });
        _cleanup.Add(engine);
        engine.Start();
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");

        await Until(() => !_executed.IsEmpty, "the power action");

        Assert.Equal((PowerAction.Hibernate, true), _executed.Single());
    }

    [Fact]
    public async Task A_computer_that_fails_to_sleep_shuts_down_instead()
    {
        var tried = new ConcurrentQueue<PowerAction>();
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1, Action = PowerAction.Sleep },
            options: EngineOptions() with
            {
                IsPowerActionAvailable = _ => true,
                ExecutePowerAction = (action, _) =>
                {
                    tried.Enqueue(action);
                    if (action == PowerAction.Sleep)
                    {
                        throw new System.ComponentModel.Win32Exception(50); // ERROR_NOT_SUPPORTED
                    }
                },
            });
        _cleanup.Add(engine);
        var notices = new ConcurrentQueue<PowerActionNotice>();
        engine.PowerActionReported += (_, n) => notices.Enqueue(n);
        engine.Start();
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");

        await Until(() => tried.Count == 2, "a shutdown after the failed sleep");

        Assert.Equal([PowerAction.Sleep, PowerAction.Shutdown], tried);
        Assert.Equal([PowerActionOutcome.Executing, PowerActionOutcome.ShuttingDownInstead], notices.Select(n => n.Outcome));
        Assert.NotNull(notices.Last().Error);
    }

    [Fact]
    public async Task Test_mode_says_a_computer_that_cant_hibernate_would_shut_down()
    {
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1, Action = PowerAction.Hibernate, TestMode = true },
            options: EngineOptions() with { IsPowerActionAvailable = a => a != PowerAction.Hibernate });
        _cleanup.Add(engine);
        var notices = new ConcurrentQueue<PowerActionNotice>();
        engine.PowerActionReported += (_, n) => notices.Enqueue(n);
        engine.Start();
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");

        await Until(() => !notices.IsEmpty, "the simulated action");

        Assert.Equal((PowerAction.Shutdown, PowerActionOutcome.Simulated), (notices.Single().Action, notices.Single().Outcome));
        Assert.Empty(_executed);
    }

    [Fact]
    public async Task Engine_apply_replaces_the_ups_list()
    {
        var engine = new MonitoringEngine([Profile()], new PowerSettings(), options: EngineOptions());
        _cleanup.Add(engine);
        var reconfigured = 0;
        engine.Reconfigured += (_, _) => Interlocked.Increment(ref reconfigured);
        engine.Start();

        var second = Profile();
        second.DisplayName = "Second";
        await engine.ApplyAsync([Profile(), second], new PowerSettings { BatteryChargeFloorPercent = 50 });

        Assert.Equal(1, reconfigured);
        Assert.Equal(2, engine.Upses.Count);
        Assert.Equal(50, engine.Power.BatteryChargeFloorPercent);
        await Until(() => engine.Upses.All(u => u.State == MonitorState.Connected), "both connected");
    }

    [Fact]
    public async Task Engine_raises_power_connection_and_countdown_events()
    {
        var engine = new MonitoringEngine([Profile()], new PowerSettings { BatteryChargeFloorPercent = 30, CountdownSeconds = 600 },
            options: EngineOptions());
        _cleanup.Add(engine);
        var events = new ConcurrentQueue<UpsEvent>();
        engine.EventRaised += (_, e) => events.Enqueue(e);
        engine.Start();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");
        Assert.Empty(events);

        _ups.Set("ups.status", "OB DISCHRG").Set("battery.charge", "50");
        await Until(() => events.Any(e => e.Kind == UpsEventKind.OnBattery), "on battery");

        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "20");
        await Until(() => events.Any(e => e.Kind == UpsEventKind.ShutdownStarting), "the countdown");
        await Until(() => events.Any(e => e.Kind == UpsEventKind.LowBattery && !e.Cleared), "low battery");

        _ups.Set("ups.status", "OL CHRG").Set("battery.charge", "21");
        await Until(() => events.Any(e => e.Kind == UpsEventKind.OnLine), "power back");
        await Until(() => events.Any(e => e.Kind == UpsEventKind.ShutdownCancelled), "the countdown cancelled");
        Assert.Contains(events, e => e is { Kind: UpsEventKind.LowBattery, Cleared: true });

        _nut.DropAllConnections();
        await Until(() => events.Any(e => e.Kind == UpsEventKind.ConnectionLost), "connection lost");
        await Until(() => events.Any(e => e.Kind == UpsEventKind.ConnectionRestored), "connection restored");

        var first = events.First(e => e.Kind == UpsEventKind.OnBattery);
        Assert.Equal(engine.Upses[0].Profile.Id, first.ProfileId);
        Assert.Equal(50, first.Snapshot?.BatteryCharge);
        Assert.Equal(nameof(ShutdownTrigger.LowBatteryFlag), events.First(e => e.Kind == UpsEventKind.ShutdownStarting).Detail);
        Assert.Equal(nameof(ShutdownCancelReason.PowerRestored), events.First(e => e.Kind == UpsEventKind.ShutdownCancelled).Detail);
        Assert.Empty(_executed);
    }

    [Fact]
    public async Task Stale_data_neither_repeats_nor_hides_power_events()
    {
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 600 }, options: EngineOptions());
        _cleanup.Add(engine);
        var events = new ConcurrentQueue<UpsEvent>();
        engine.EventRaised += (_, e) => events.Enqueue(e);
        engine.Start();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");

        _ups.Set("ups.status", "OB DISCHRG").Set("battery.charge", "80");
        await Until(() => events.Any(e => e.Kind == UpsEventKind.OnBattery), "on battery");

        // Still on battery after a stale spell: not a second power failure.
        _ups.DataStale = true;
        await Until(() => engine.Upses[0].Snapshot?.IsStale == true, "stale");
        _ups.DataStale = false;
        _ups.Set("battery.charge", "79");
        await Until(() => engine.Upses[0].Snapshot is { IsStale: false, BatteryCharge: 79 }, "fresh again");

        // Mains back while the data was stale: still reported.
        _ups.DataStale = true;
        await Until(() => engine.Upses[0].Snapshot?.IsStale == true, "stale again");
        _ups.Set("ups.status", "OL CHRG");
        _ups.DataStale = false;
        await Until(() => events.Any(e => e.Kind == UpsEventKind.OnLine), "power back");

        Assert.Single(events, e => e.Kind == UpsEventKind.OnBattery);
    }

    [Fact]
    public async Task Engine_raises_before_shutdown_ahead_of_the_power_action()
    {
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1 }, options: EngineOptions());
        _cleanup.Add(engine);
        var events = new ConcurrentQueue<UpsEvent>();
        engine.EventRaised += (_, e) => events.Enqueue(e);
        engine.Start();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");

        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await Until(() => !_executed.IsEmpty, "the power action");
        Assert.Contains(events, e => e.Kind == UpsEventKind.BeforeShutdown);
    }

    [Fact]
    public async Task Power_action_waits_for_the_pre_shutdown_program()
    {
        var order = new ConcurrentQueue<string>();
        var action = new EventAction { Name = "Save the VMs", Events = [UpsEventKind.BeforeShutdown], Program = { Path = @"C:\tools\save.cmd" } };
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1 }, options: EngineOptions() with
        {
            ExecutePowerAction = (_, _) => order.Enqueue("power action"),
            ActionRunner = async (a, context, ct) =>
            {
                order.Enqueue("program started");
                await Task.Delay(500, ct);
                order.Enqueue("program finished");
                return new ActionResult(ActionOutcome.Succeeded);
            },
        }, actions: [action]);
        _cleanup.Add(engine);
        var outcomes = new ConcurrentQueue<PowerActionOutcome>();
        engine.PowerActionReported += (_, n) => outcomes.Enqueue(n.Outcome);
        engine.Start();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");

        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await Until(() => order.Contains("power action"), "the power action");

        Assert.Equal(["program started", "program finished", "power action"], order);
        Assert.Equal([PowerActionOutcome.Preparing, PowerActionOutcome.Executing], outcomes);
    }

    [Fact]
    public async Task Apps_get_the_service_events()
    {
        StartHost();
        var client = await ConnectAsync();
        var events = new ConcurrentQueue<UpsEvent>();
        client.EventRaised += (_, e) => events.Enqueue(e);
        await Until(() => client.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "data over the pipe");

        _ups.Set("ups.status", "OB DISCHRG").Set("battery.charge", "64");
        await Until(() => events.Any(e => e.Kind == UpsEventKind.OnBattery), "the event over the pipe");
        var e = events.First(e => e.Kind == UpsEventKind.OnBattery);
        Assert.Equal(64, e.Snapshot?.BatteryCharge);
        Assert.Equal(client.Upses[0].Profile.Id, e.ProfileId);
    }

    [Theory]
    [InlineData(PowerRedundancy.Any)]
    [InlineData(PowerRedundancy.All)]
    public async Task A_reading_that_goes_on_battery_and_starts_the_countdown_is_reported_in_that_order(PowerRedundancy redundancy)
    {
        // Low already at the first reading on battery: the outage must be open when its countdown starts.
        StartHost(new PowerSettings { CountdownSeconds = 600, Redundancy = redundancy });
        var client = await ConnectAsync();
        var events = new ConcurrentQueue<UpsEvent>();
        var heard = new ConcurrentQueue<string>();
        client.EventRaised += (_, e) => events.Enqueue(e);
        client.EventRaised += (_, e) => heard.Enqueue(e.Kind.ToString());
        client.CountdownStarted += (_, _) => heard.Enqueue("countdown window");
        await Until(() => client.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "data over the pipe");

        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await Until(() => events.Any(e => e.Kind == UpsEventKind.ShutdownStarting), "the countdown");

        var outage = Assert.Single(await client.GetHistoryAsync());
        Assert.Equal(OutageEnd.Ongoing, outage.EndedBy);
        Assert.Equal(ShutdownTrigger.LowBatteryFlag, outage.Countdown);
        Assert.Equal(
            [nameof(UpsEventKind.OnBattery), nameof(UpsEventKind.LowBattery), "countdown window", nameof(UpsEventKind.ShutdownStarting)],
            heard.Take(4));
    }

    [Fact]
    public async Task Service_runs_actions_and_an_administrator_can_change_them()
    {
        var action = new EventAction { Name = "Tell me", Events = [UpsEventKind.OnBattery], Program = { Path = @"C:\tools\notify.cmd" } };
        StartHost(admin: true, actions: [action]);
        var client = await ConnectAsync();
        var notices = new ConcurrentQueue<ActionNotice>();
        client.ActionReported += (_, n) => notices.Enqueue(n);
        await Until(() => client.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "data over the pipe");

        _ups.Set("ups.status", "OB DISCHRG");
        await Until(() => notices.Any(n => n.ActionId == action.Id && n.Outcome == ActionOutcome.Succeeded), "the action's result over the pipe");
        Assert.Equal($"ups@127.0.0.1:{_nut.Port}", Assert.Single(_actionRuns).UpsId);
        Assert.Equal("ran", notices.Single().Detail);
        Assert.Equal(client.Upses[0].Profile.Id, notices.Single().ProfileId);

        var settings = await client.GetSettingsAsync();
        var copy = Assert.Single(settings.Actions);
        Assert.Equal(@"C:\tools\notify.cmd", copy.Program.Path);
        copy.Events = [UpsEventKind.ReplaceBattery];
        await client.SetSettingsAsync(settings, new Dictionary<Guid, string>());

        // Saving restarts the monitors; a flag that is there at the first reading counts as appearing.
        _ups.Set("ups.status", "OL RB");
        await Until(() => _actionRuns.Any(c => c.Event.Kind == UpsEventKind.ReplaceBattery), "the changed action");
        Assert.Equal([UpsEventKind.ReplaceBattery], new SettingsStore(Path.Combine(_dataDirectory, "settings.json")).Load().Actions.Single().Events);
    }

    [Fact]
    public async Task Apps_read_the_service_outage_history()
    {
        StartHost();
        var client = await ConnectAsync();
        await Until(() => client.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "data over the pipe");

        _ups.Set("ups.status", "OB DISCHRG").Set("battery.charge", "64");
        await Until(() => client.Upses[0].Snapshot?.BatteryCharge == 64, "on battery");
        var ongoing = Assert.Single(await client.GetHistoryAsync());
        Assert.Equal(OutageEnd.Ongoing, ongoing.EndedBy);

        _ups.Set("ups.status", "OL CHRG").Set("battery.charge", "65");
        await Until(() => client.Upses[0].Snapshot?.BatteryCharge == 65, "power back");
        var outage = Assert.Single(await client.GetHistoryAsync(since: DateTimeOffset.UtcNow.AddHours(-1)));
        Assert.Equal(OutageEnd.PowerRestored, outage.EndedBy);
        Assert.Equal(64, outage.LowestCharge);
        Assert.Empty(await client.GetHistoryAsync(since: DateTimeOffset.UtcNow.AddHours(1)));
        Assert.True(File.Exists(Path.Combine(_dataDirectory, "history.jsonl")));
    }

    [Fact]
    public async Task Apps_read_the_service_event_log_and_chart_samples()
    {
        StartHost();
        var client = await ConnectAsync();
        await Until(() => client.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "data over the pipe");
        var id = client.Upses[0].Profile.Id;

        _ups.Set("ups.status", "OB DISCHRG").Set("battery.charge", "64");
        await Until(() => client.Upses[0].Snapshot?.BatteryCharge == 64, "on battery");
        _ups.Set("ups.status", "OL CHRG").Set("battery.charge", "65");
        await Until(() => client.Upses[0].Snapshot?.BatteryCharge == 65, "power back");

        var events = await client.GetEventsAsync(since: DateTimeOffset.UtcNow.AddHours(-1));
        Assert.Equal([UpsEventKind.OnBattery, UpsEventKind.OnLine], events.Select(e => e.Event));
        Assert.Equal(64, events[0].Charge);
        Assert.Equal(id, events[0].ProfileId);
        Assert.Empty(await client.GetEventsAsync(since: DateTimeOffset.UtcNow.AddHours(1)));

        // The first reading, going on battery and coming back are each sampled at once.
        var series = await client.GetSamplesAsync(id, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddMinutes(1), 1000);
        Assert.Contains(series.Samples, s => s.OnBattery);
        Assert.Equal(TimeSpan.FromMinutes(1), series.Resolution);
        Assert.Empty((await client.GetSamplesAsync(Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, 100)).Samples);

        // Energy is counted from the watts between readings, and read over the pipe; the total stays in the service.
        _ups.Set("ups.realpower", "360");
        var today = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
        await Until(() => client.GetEnergyAsync(today).GetAwaiter().GetResult() is [{ WattHours: > 0 }, ..], "energy over the pipe");
        Assert.Equal(id, (await client.GetEnergyAsync(today))[0].ProfileId);
        Assert.Null(client.EnergyTotal(id));
    }

    [Fact]
    public async Task App_sees_the_service_state_and_live_updates()
    {
        StartHost();
        var client = await ConnectAsync();

        Assert.Equal("9.9.9-test", client.ServiceVersion);
        Assert.False(client.IsAdministrator);
        await Until(() => client.Upses is [{ State: MonitorState.Connected, Snapshot.BatteryCharge: 100 }], "data over the pipe");

        _ups.Set("battery.charge", "77");
        await Until(() => client.Upses[0].Snapshot?.BatteryCharge == 77, "an update over the pipe");

        // Passwords never go to an app.
        Assert.Null(client.Upses[0].Profile.ProtectedPassword);
    }

    [Fact]
    public async Task Every_app_sees_the_countdown_and_any_user_can_cancel_their_own_limits()
    {
        var host = StartHost(new PowerSettings { BatteryChargeFloorPercent = 30, CountdownSeconds = 600 });
        var first = await ConnectAsync();
        var second = await ConnectAsync();
        var started = new ConcurrentQueue<PendingShutdown>();
        var cancelled = new ConcurrentQueue<ShutdownCancellation>();
        first.CountdownStarted += (_, p) => started.Enqueue(p);
        second.CountdownStarted += (_, p) => started.Enqueue(p);
        second.CountdownCancelled += (_, c) => cancelled.Enqueue(c);

        _ups.Set("ups.status", "OB DISCHRG").Set("battery.charge", "20");
        await Until(() => started.Count == 2, "both apps to see the countdown");
        Assert.All(started, p => Assert.Equal(ShutdownTrigger.ChargeBelowThreshold, p.Trigger));
        Assert.NotNull(first.Pending);

        Assert.True(await first.ExtendAsync());
        Assert.True(await first.CancelCountdownAsync());

        await Until(() => !cancelled.IsEmpty, "the other app to hear about the cancel");
        Assert.Equal(ShutdownCancelReason.User, cancelled.Single().Reason);
        Assert.Null(host.Engine.Pending);
        Assert.Empty(_executed);
    }

    [Fact]
    public async Task With_redundant_upses_the_countdown_waits_for_both_and_names_them()
    {
        var second = _nut.AddUps("ups2").WithTypicalVariables();
        var other = Profile();
        other.UpsName = "ups2";
        var host = StartHost(new PowerSettings { Redundancy = PowerRedundancy.All, BatteryChargeFloorPercent = 30, CountdownSeconds = 600 },
            more: [other]);
        var client = await ConnectAsync();

        _ups.Set("ups.status", "OB DISCHRG").Set("battery.charge", "20");
        await Until(() => client.Upses.Any(u => u.Snapshot?.BatteryCharge == 20), "the first UPS to run low");
        await Task.Delay(500);
        Assert.Null(client.Pending);  // the second one still carries the computer

        second.Set("ups.status", "OB DISCHRG").Set("battery.charge", "25");
        await Until(() => client.Pending is not null, "the countdown");
        Assert.Equal(2, client.Pending!.Upses.Count);
        Assert.Contains(other.Id, client.Pending.Upses);
        Assert.Equal(host.Engine.Pending!.UpsTitle, client.Pending.UpsTitle);
    }

    [Fact]
    public async Task App_that_connects_mid_countdown_is_told_about_it()
    {
        StartHost(new PowerSettings { BatteryChargeFloorPercent = 30, CountdownSeconds = 600 });
        _ups.Set("ups.status", "OB DISCHRG").Set("battery.charge", "20");
        var early = await ConnectAsync();
        await Until(() => early.Pending is not null, "the countdown");

        var late = new EngineClient(_pipeName, requireService: false);
        _cleanup.Add(late);
        var started = new ConcurrentQueue<PendingShutdown>();
        late.CountdownStarted += (_, p) => started.Enqueue(p);
        late.Start();

        await Until(() => !started.IsEmpty, "the late app to get the countdown");
        Assert.Equal(early.Pending, late.Pending);
    }

    [Fact]
    public async Task An_administrator_sets_automatic_updates_and_an_older_app_leaves_them_alone()
    {
        var host = StartHost(admin: true);
        var client = await ConnectAsync();
        var settings = await client.GetSettingsAsync();
        Assert.False(settings.AutoUpdate?.Enabled);

        settings.AutoUpdate = new AutoUpdateSettings { Enabled = true, Hour = 4 };
        await client.SetSettingsAsync(settings, new Dictionary<Guid, string>());
        Assert.True(host.Settings.AutoUpdate.Enabled);
        Assert.Equal(4, host.Settings.AutoUpdate.Hour);

        // An app from before automatic updates sends no such section, which keeps the service's.
        var again = await client.GetSettingsAsync();
        Assert.Equal(4, again.AutoUpdate?.Hour);
        again.AutoUpdate = null;
        await client.SetSettingsAsync(again, new Dictionary<Guid, string>());
        Assert.True(host.Settings.AutoUpdate.Enabled);
    }

    [Fact]
    public async Task The_service_publishes_to_mqtt_with_a_password_it_keeps_to_itself()
    {
        await using var broker = new FakeMqttBroker { Username = "ha", Password = "s3cret" }.Start();
        var host = StartHost(admin: true);
        var client = await ConnectAsync();
        var settings = await client.GetSettingsAsync();
        Assert.False(settings.Integrations?.Mqtt.Enabled);

        settings.Integrations = new IntegrationSettings
        {
            Mqtt = new MqttSettings { Enabled = true, Host = "127.0.0.1", Port = broker.Port, Username = "ha" },
        };
        await client.SetSettingsAsync(settings, new Dictionary<Guid, string>(),
            new Dictionary<string, string> { [Integrations.IntegrationSecrets.MqttPasswordKey] = "s3cret" });

        // Encrypted for the machine, used, and never handed back.
        Assert.StartsWith("m:", host.Settings.Integrations.Mqtt.ProtectedPassword, StringComparison.Ordinal);
        await Until(() => broker.Retained.Keys.Any(k => k.Contains("/ups/", StringComparison.Ordinal)), "the service to publish");
        Assert.Equal("s3cret", broker.Connects.Last().Password);
        var again = await client.GetSettingsAsync();
        Assert.Equal(ServiceProtocol.StoredPasswordMarker, again.Integrations!.Mqtt.ProtectedPassword);

        // Saved again without retyping it: the password stays. An older app (no section) leaves it all alone.
        again.Integrations.Mqtt.IntervalSeconds = 30;
        await client.SetSettingsAsync(again, new Dictionary<Guid, string>());
        Assert.Equal(30, host.Settings.Integrations.Mqtt.IntervalSeconds);
        Assert.StartsWith("m:", host.Settings.Integrations.Mqtt.ProtectedPassword, StringComparison.Ordinal);
        again.Integrations = null;
        await client.SetSettingsAsync(again, new Dictionary<Guid, string>());
        Assert.True(host.Settings.Integrations.Mqtt.Enabled);

        // Stopping the service says "offline".
        await host.DisposeAsync();
        _cleanup.Remove(host);
        Assert.Contains(broker.Retained, pair => pair.Key.EndsWith("/status", StringComparison.Ordinal) && pair.Value == "offline");
    }

    [Fact]
    public async Task Apps_are_told_when_the_service_installs_an_update()
    {
        var host = StartHost();
        var client = await ConnectAsync();
        string? installing = null;
        client.UpdateInstalling += (_, version) => installing = version;

        host.Server.NotifyUpdating("9.9.10");

        await Until(() => installing == "9.9.10", "the notice to reach the app");
    }

    [Fact]
    public async Task A_service_that_finds_its_update_installed_clears_it_away()
    {
        var update = Path.Combine(_dataDirectory, "update");
        var marker = Path.Combine(_dataDirectory, "update-pending.json");
        Directory.CreateDirectory(update);
        await File.WriteAllTextAsync(Path.Combine(update, "WinNUT-ng-9.9.9-test-x64.msi"), "msi");
        await File.WriteAllTextAsync(marker, """{"Version":"9.9.9-test","Sessions":[],"Log":"install.log"}""");

        StartHost(autoUpdate: true);

        await Until(() => !File.Exists(marker), "the pending update to be finished");
        await Until(() => !Directory.Exists(update), "the installer to be cleared away");
    }

    [Fact]
    public async Task Update_now_through_a_service_that_doesnt_install_updates_says_so()
    {
        // A console run or a test, or a service older than this request: the app then installs as in tray mode.
        StartHost(mayUpdate: true);
        var client = await ConnectAsync();

        var refused = await Assert.ThrowsAsync<ServiceRequestException>(() => client.InstallUpdateAsync("10.0.0"));
        Assert.True(refused.IsUnsupported);
        Assert.False(refused.IsDenied);
    }

    [Fact]
    public async Task Update_now_through_the_service_needs_an_administrators_account()
    {
        StartHost(autoUpdate: true, mayUpdate: false);
        var client = await ConnectAsync();

        var refused = await Assert.ThrowsAsync<ServiceRequestException>(() => client.InstallUpdateAsync("10.0.0"));
        Assert.True(refused.IsDenied);
    }

    [Fact]
    public async Task Update_now_waits_while_a_ups_is_on_battery()
    {
        // Refused before anything is downloaded, so this needs no network.
        _ups.Set("ups.status", "OB DISCHRG");
        StartHost(autoUpdate: true, mayUpdate: true);
        var client = await ConnectAsync();
        await Until(() => client.Upses is [{ Snapshot.IsOnBattery: true }], "on battery");

        var refused = await Assert.ThrowsAsync<ServiceRequestException>(() => client.InstallUpdateAsync("10.0.0"));
        Assert.False(refused.IsDenied || refused.IsUnsupported);
        Assert.Contains("on battery", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_need_an_administrator()
    {
        StartHost();
        var client = await ConnectAsync();

        var get = await Assert.ThrowsAsync<ServiceRequestException>(() => client.GetSettingsAsync());
        var set = await Assert.ThrowsAsync<ServiceRequestException>(() => client.SetSettingsAsync(new ServiceSettings(), new Dictionary<Guid, string>()));
        var test = await Assert.ThrowsAsync<ServiceRequestException>(() => client.TestActionAsync(new EventAction { Name = "Sneaky" }));

        var export = await Assert.ThrowsAsync<ServiceRequestException>(() => client.ExportSecretsAsync(new AppSettings(), "correct horse battery"));

        Assert.True(get.IsDenied);
        Assert.True(set.IsDenied);
        Assert.True(test.IsDenied);
        Assert.True(export.IsDenied);
        Assert.Empty(_actionRuns);
    }

    [Fact]
    public async Task An_export_gets_the_stored_secrets_still_in_the_window_and_the_typed_ones_encrypted()
    {
        var action = new EventAction { Name = "Hook", Type = EventActionType.Webhook, Events = [UpsEventKind.OnBattery] };
        action.Webhook.ProtectedUrl = SecretProtector.ProtectForMachine("https://hooks.example.test/hook/STORED");
        action.Webhook.ProtectedHeaders = SecretProtector.ProtectForMachine("Authorization: Bearer REMOVED");
        StartHost(admin: true, configure: p => p.ProtectedPassword = SecretProtector.ProtectForMachine("ups-secret"), actions: [action]);
        var client = await ConnectAsync();

        // As the settings window has them: the password and URL marked as stored, the headers cleared, a mail password typed.
        var remote = await client.GetSettingsAsync();
        var working = new AppSettings { Ups = remote.Ups, Actions = remote.Actions };
        working.Actions[0].Webhook.ProtectedHeaders = null;
        var mail = new EventAction { Name = "Mail", Type = EventActionType.Email, Events = [UpsEventKind.OnBattery] };
        mail.Email.Password = "typed-secret";
        working.Actions.Add(mail);

        var encrypted = await client.ExportSecretsAsync(working, "correct horse battery");
        var secrets = SettingsTransfer.Decrypt(encrypted!, "correct horse battery");

        Assert.Equal(new Dictionary<string, string>
        {
            [SettingsTransfer.UpsPasswordKey(working.Ups[0].Id)] = "ups-secret",
            [$"{action.Id}:webhook.url"] = "https://hooks.example.test/hook/STORED",
            [$"{mail.Id}:email.password"] = "typed-secret",
        }, secrets);

        // Nothing to export: nothing to encrypt.
        Assert.Null(await client.ExportSecretsAsync(new AppSettings(), "correct horse battery"));
    }

    [Fact]
    public async Task The_test_button_runs_an_unsaved_action_with_the_stored_secrets()
    {
        var saved = new EventAction { Name = "Hook", Type = EventActionType.Webhook, Events = [UpsEventKind.OnBattery] };
        var host = StartHost(admin: true);
        var client = await ConnectAsync();
        await Until(() => client.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "data over the pipe");
        var settings = await client.GetSettingsAsync();
        settings.Actions = [saved];
        await client.SetSettingsAsync(settings, new Dictionary<Guid, string>(), new Dictionary<string, string>
        {
            [$"{saved.Id}:webhook.url"] = "https://hooks.example.test/hook/SECRET",
        });

        // As the settings window has it: the URL only marked as stored, the headers just typed in, the name changed.
        var edited = Assert.Single((await client.GetSettingsAsync()).Actions);
        edited.Name = "Hook (edited)";
        edited.Webhook.Headers = "Authorization: Bearer typed";
        var notice = await client.TestActionAsync(edited);

        Assert.Equal(ActionOutcome.Succeeded, notice.Outcome);
        Assert.Equal("Hook (edited)", notice.ActionName);
        Assert.Equal(UpsEventKind.Test, notice.Event);
        var context = Assert.Single(_actionRuns);
        Assert.True(context.IsTest);
        Assert.Equal(UpsEventKind.Test, context.Event.Kind);
        Assert.NotNull(context.Event.Snapshot);
        var ran = Assert.Single(_actionsRun);
        Assert.Equal("https://hooks.example.test/hook/SECRET", ran.Webhook.Url);
        Assert.Equal("Authorization: Bearer typed", ran.Webhook.Headers);

        // Testing saves nothing.
        Assert.Equal("Hook", host.Settings.Actions[0].Name);
        Assert.Null(host.Settings.Actions[0].Webhook.ProtectedHeaders);
    }

    [Fact]
    public async Task Administrator_changes_settings_and_the_password_is_kept_for_the_machine()
    {
        var host = StartHost(admin: true);
        var client = await ConnectAsync();
        var reconfigured = 0;
        client.Reconfigured += (_, _) => Interlocked.Increment(ref reconfigured);
        var settings = await client.GetSettingsAsync();
        var id = settings.Ups[0].Id;
        Assert.Null(settings.Ups[0].ProtectedPassword);

        settings.Ups[0].DisplayName = "Rack";
        settings.Ups[0].Username = "monuser";
        settings.Power.BatteryChargeFloorPercent = 45;
        await client.SetSettingsAsync(settings, new Dictionary<Guid, string> { [id] = "secret" });

        await Until(() => reconfigured > 0 && client.Upses is [{ Profile.DisplayName: "Rack" }], "the new settings to reach the app");
        Assert.Equal(45, client.Power.BatteryChargeFloorPercent);
        Assert.Equal("secret", host.Settings.Ups[0].Password);
        var onDisk = await File.ReadAllTextAsync(Path.Combine(_dataDirectory, "settings.json"));
        Assert.Contains("\"protectedPassword\": \"m:", onDisk, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", onDisk, StringComparison.Ordinal);

        // Read back, the password is only marked as stored; sending the marker back keeps it.
        var again = await client.GetSettingsAsync();
        Assert.Equal(ServiceProtocol.StoredPasswordMarker, again.Ups[0].ProtectedPassword);
        again.Power.BatteryChargeFloorPercent = 40;
        await client.SetSettingsAsync(again, new Dictionary<Guid, string>());
        Assert.Equal("secret", host.Settings.Ups[0].Password);

        // Anything else, such as a value encrypted for some user, clears it.
        again.Ups[0].ProtectedPassword = SecretProtector.Protect("for-a-user");
        await client.SetSettingsAsync(again, new Dictionary<Guid, string>());
        Assert.Null(host.Settings.Ups[0].ProtectedPassword);
    }

    [Fact]
    public async Task A_password_the_service_cant_decrypt_is_reported_kept_and_replaceable()
    {
        var host = StartHost(admin: true, configure: p =>
        {
            p.Username = "monuser";
            p.ProtectedPassword = SettingsTests.ForeignSecret(machine: true);
        });
        var client = await ConnectAsync();

        // The monitor says so instead of logging in with no password, and keeps monitoring.
        await Until(() => client.Upses is [{ LastError: ErrorText.PasswordUnreadable, Snapshot: not null }], "the warning to reach the app");

        // Settings show it as unreadable, not as stored; sent back unchanged, it is kept and goes on being reported.
        var settings = await client.GetSettingsAsync();
        Assert.Equal(ServiceProtocol.UnreadableSecretMarker, settings.Ups[0].ProtectedPassword);
        Assert.True(settings.Ups[0].PasswordUnreadable);
        var unreadable = host.Settings.Ups[0].ProtectedPassword;
        await client.SetSettingsAsync(settings, new Dictionary<Guid, string>());
        Assert.Equal(unreadable, host.Settings.Ups[0].ProtectedPassword);

        // A new password replaces it.
        await client.SetSettingsAsync(settings, new Dictionary<Guid, string> { [settings.Ups[0].Id] = "new" });
        Assert.Equal("new", host.Settings.Ups[0].Password);
        Assert.Equal(ServiceProtocol.StoredPasswordMarker, (await client.GetSettingsAsync()).Ups[0].ProtectedPassword);
    }

    [Fact]
    public async Task An_action_secret_the_service_cant_decrypt_is_marked_as_unreadable()
    {
        var action = new EventAction { Name = "Hook", Type = EventActionType.Webhook, Events = [UpsEventKind.OnBattery] };
        action.Webhook.ProtectedUrl = SettingsTests.ForeignSecret(machine: true);
        var host = StartHost(admin: true, actions: [action]);
        var client = await ConnectAsync();

        var settings = await client.GetSettingsAsync();
        Assert.Equal(ServiceProtocol.UnreadableSecretMarker, settings.Actions[0].Webhook.ProtectedUrl);
        await client.SetSettingsAsync(settings, new Dictionary<Guid, string>());
        Assert.Equal(action.Webhook.ProtectedUrl, host.Settings.Actions[0].Webhook.ProtectedUrl);
    }

    [Fact]
    public async Task Webhook_secrets_are_masked_kept_and_replaced_like_passwords()
    {
        var action = new EventAction { Name = "Hook", Type = EventActionType.Webhook, Events = [UpsEventKind.OnBattery] };
        var host = StartHost(admin: true);
        var client = await ConnectAsync();
        var settings = await client.GetSettingsAsync();
        settings.Actions = [action];
        await client.SetSettingsAsync(settings, new Dictionary<Guid, string>(), new Dictionary<string, string>
        {
            [$"{action.Id}:webhook.url"] = "https://hooks.example.test/hook/SECRET-TOKEN",
            [$"{action.Id}:webhook.headers"] = "Authorization: Bearer SECRET-BEARER",
        });

        var stored = Assert.Single(host.Settings.Actions).Webhook;
        Assert.Equal("https://hooks.example.test/hook/SECRET-TOKEN", stored.Url);
        Assert.Equal("Authorization: Bearer SECRET-BEARER", stored.Headers);
        Assert.StartsWith("m:", stored.ProtectedUrl, StringComparison.Ordinal);
        var onDisk = await File.ReadAllTextAsync(Path.Combine(_dataDirectory, "settings.json"));
        Assert.DoesNotContain("SECRET", onDisk, StringComparison.Ordinal);

        // Read back, both are only marked as stored; sending the markers back keeps them.
        var again = await client.GetSettingsAsync();
        var hook = Assert.Single(again.Actions).Webhook;
        Assert.Equal(ServiceProtocol.StoredPasswordMarker, hook.ProtectedUrl);
        Assert.Equal(ServiceProtocol.StoredPasswordMarker, hook.ProtectedHeaders);
        again.Actions[0].Name = "Renamed";
        await client.SetSettingsAsync(again, new Dictionary<Guid, string>());
        Assert.Equal("Renamed", host.Settings.Actions[0].Name);
        Assert.Equal("https://hooks.example.test/hook/SECRET-TOKEN", host.Settings.Actions[0].Webhook.Url);

        // A new URL replaces the old one; the headers, still marked, stay.
        await client.SetSettingsAsync(again, new Dictionary<Guid, string>(), new Dictionary<string, string>
        {
            [$"{action.Id}:webhook.url"] = "https://hooks.example.test/hook/NEW",
        });
        Assert.Equal("https://hooks.example.test/hook/NEW", host.Settings.Actions[0].Webhook.Url);
        Assert.Equal("Authorization: Bearer SECRET-BEARER", host.Settings.Actions[0].Webhook.Headers);

        // An empty value clears it, and so does one encrypted for some user, which the service can't read.
        again.Actions[0].Webhook.ProtectedHeaders = SecretProtector.Protect("for-a-user");
        await client.SetSettingsAsync(again, new Dictionary<Guid, string>(), new Dictionary<string, string>
        {
            [$"{action.Id}:webhook.url"] = "",
        });
        Assert.Null(host.Settings.Actions[0].Webhook.ProtectedUrl);
        Assert.Null(host.Settings.Actions[0].Webhook.ProtectedHeaders);
    }

    [Fact]
    public async Task App_reports_the_service_gone_and_reconnects_when_it_returns()
    {
        var host = StartHost(new PowerSettings { BatteryChargeFloorPercent = 30, CountdownSeconds = 600 });
        var client = await ConnectAsync();
        var cancelled = new ConcurrentQueue<ShutdownCancellation>();
        client.CountdownCancelled += (_, c) => cancelled.Enqueue(c);
        _ups.Set("ups.status", "OB DISCHRG").Set("battery.charge", "20");
        await Until(() => client.Pending is not null, "the countdown");

        _cleanup.Remove(host);
        await host.DisposeAsync();

        await Until(() => !cancelled.IsEmpty, "the app to notice");
        Assert.False(client.IsConnected);
        Assert.Equal(ShutdownCancelReason.ServiceStopped, cancelled.Single().Reason);
        Assert.All(client.Upses, u => Assert.Equal(EngineClient.ServiceUnreachableMessage, u.LastError));
        await Assert.ThrowsAsync<ServiceRequestException>(() => client.ExtendAsync());

        StartHost();
        await Until(() => client.IsConnected, "the app to reconnect");
    }

    [Fact]
    public async Task Garbage_and_overlong_lines_are_dropped_without_hurting_others()
    {
        StartHost();
        var good = await ConnectAsync();

        await using (var raw = new System.IO.Pipes.NamedPipeClientStream(".", _pipeName,
            System.IO.Pipes.PipeAccessRights.ReadData | System.IO.Pipes.PipeAccessRights.WriteData,
            System.IO.Pipes.PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification,
            HandleInheritability.None))
        {
            await raw.ConnectAsync(5_000);
            var junk = System.Text.Encoding.UTF8.GetBytes(new string('x', ServiceProtocol.MaxLineLength + 10));
            try
            {
                await raw.WriteAsync(junk);
            }
            catch (IOException)
            {
                // The service may hang up before we finish.
            }
        }

        _ups.Set("battery.charge", "55");
        await Until(() => good.Upses[0].Snapshot?.BatteryCharge == 55, "the good app to keep getting updates");
    }

    [Fact]
    public void Snapshot_survives_the_wire()
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ups.status"] = "OB DISCHRG RB ALARM",
            ["battery.voltage"] = "24.1",
            ["battery.runtime"] = "900",
            ["ups.load"] = "40",
            ["ups.realpower.nominal"] = "900",
        };
        var overrides = new PowerOverrides { NominalWatts = 1200, BatteryVoltageEmpty = 21, BatteryVoltageFull = 27 };
        var original = UpsSnapshot.FromVariables("ups", variables, DateTimeOffset.UtcNow, overrides)
            .Ignoring(UpsStatusCodes.ReplaceBattery | UpsStatusCodes.Alarm) with
        {
            IsStale = true,
            OnBatterySince = DateTimeOffset.UtcNow.AddMinutes(-3),
            ForcedShutdownAtStart = true,
        };

        var json = JsonSerializer.Serialize(SnapshotDto.Of(original), ServiceProtocol.Json);
        var copy = JsonSerializer.Deserialize<SnapshotDto>(json, ServiceProtocol.Json)!.ToSnapshot();

        Assert.Equal(original.BatteryCharge, copy.BatteryCharge);
        Assert.True(copy.BatteryChargeEstimated);
        Assert.Equal(original.BatteryRuntime, copy.BatteryRuntime);
        Assert.Equal(original.OutputPower, copy.OutputPower);
        Assert.Equal(480, copy.OutputPower);                  // your 1200 W × 40 %, not the UPS's 900 W
        Assert.Equal(51, copy.BatteryCharge);                 // between your 21 and 27 V, not the 12 V-block guess
        Assert.Equal(PowerMethod.UserNominalRealPowerTimesLoad, copy.PowerMethod);
        Assert.Equal(original.Status.Flags, copy.Status.Flags);
        Assert.Equal(UpsStatusCodes.ReplaceBattery | UpsStatusCodes.Alarm, copy.IgnoredFlags);
        Assert.Equal("OB DISCHRG RB ALARM", copy.Status.Raw);
        Assert.Equal(original.OnBatterySince, copy.OnBatterySince);
        Assert.True(copy.IsStale);
        Assert.True(copy.ForcedShutdownAtStart);
    }

    [Fact]
    public void Machine_secrets_are_marked_and_read_back()
    {
        var machine = SecretProtector.ProtectForMachine("pw")!;
        var user = SecretProtector.Protect("pw")!;

        Assert.StartsWith("m:", machine, StringComparison.Ordinal);
        Assert.DoesNotContain(':', user);
        Assert.Equal("pw", SecretProtector.Unprotect(machine));
        Assert.Equal("pw", SecretProtector.Unprotect(user));
        Assert.Null(SecretProtector.Unprotect(ServiceProtocol.StoredPasswordMarker));
    }
}
