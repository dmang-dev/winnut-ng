using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using WinNutNg.Core.Control;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;
using WinNutNg.Nut;
using WinNutNg.Service;
using WinNutNg.Testing;

namespace WinNutNg.Core.Tests;

/// <summary>Instant commands and writable variables: on their own, through the engine, and through the service.</summary>
public sealed class ControlTests : IAsyncLifetime
{
    private readonly FakeNutServer _nut = new();
    private FakeUps _ups = null!;

    public Task InitializeAsync()
    {
        _ups = _nut.AddUps("ups").WithTypicalVariables();
        _ups.Commands["load.off"] = "Turn off the load immediately";
        _ups.Commands["calibrate.start"] = "Start runtime calibration";
        _ups.Commands["test.battery.start.deep"] = "Start a deep battery test";
        _ups.Commands["load.off.delay"] = "Turn off the load with a delay (seconds)";
        _ups.Commands["shutdown.stop"] = "Stop a shutdown in progress";
        _nut.Username = "admin";
        _nut.Password = "pw";
        _nut.Start();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _nut.DisposeAsync().AsTask();

    private UpsProfile Profile(string? username = "admin", string? password = "pw") =>
        new() { Host = "127.0.0.1", Port = _nut.Port, UpsName = "ups", Username = username, Password = password };

    [Theory]
    [InlineData("load.off", CommandRisk.CutsPower)]
    [InlineData("load.off.delay", CommandRisk.CutsPower)]
    [InlineData("outlet.2.load.off", CommandRisk.CutsPower)]
    [InlineData("outlet.1.load.cycle", CommandRisk.CutsPower)]
    [InlineData("shutdown.return", CommandRisk.CutsPower)]
    [InlineData("shutdown.stayoff", CommandRisk.CutsPower)]
    [InlineData("outlet.1.shutdown.return", CommandRisk.CutsPower)]
    [InlineData("shutdown.stop", CommandRisk.None)]
    [InlineData("load.on", CommandRisk.None)]
    [InlineData("load.on.delay", CommandRisk.None)]
    [InlineData("calibrate.start", CommandRisk.DrainsBattery)]
    [InlineData("test.battery.start.deep", CommandRisk.DrainsBattery)]
    [InlineData("test.battery.start.quick", CommandRisk.None)]
    [InlineData("beeper.disable", CommandRisk.None)]
    public void Commands_that_cut_the_power_or_drain_the_battery_are_marked(string command, CommandRisk risk) =>
        Assert.Equal(risk, UpsControl.RiskOf(command));

    [Fact]
    public async Task Commands_are_listed_common_first_with_descriptions()
    {
        var commands = await UpsControl.ListCommandsAsync(Profile(null, null));

        Assert.Equal(
            ["test.battery.start.quick", "test.battery.start.deep", "beeper.enable", "beeper.disable", "calibrate.start",
             "load.off", "load.off.delay", "shutdown.stop"],
            commands.Select(c => c.Name));
        Assert.Equal("Start a quick battery test", commands[0].Description);
        Assert.True(commands[0].IsCommon);
        Assert.False(commands.Single(c => c.Name == "load.off").IsCommon);
        Assert.True(commands.Single(c => c.Name == "load.off.delay").TakesDelay);
        Assert.Equal(CommandRisk.CutsPower, commands.Single(c => c.Name == "load.off").Risk);
    }

    [Fact]
    public async Task A_command_is_tracked_until_the_UPS_has_carried_it_out()
    {
        var result = await UpsControl.RunCommandAsync(Profile(), "test.battery.start.quick", null, null);

        Assert.Equal(new ControlResult(ControlOutcome.Succeeded), result);
        Assert.Equal(["test.battery.start.quick"], _ups.ExecutedCommands);
    }

    [Fact]
    public async Task A_command_the_UPS_failed_says_so()
    {
        _nut.TrackingResult = _ => "ERR FAILED";

        var result = await UpsControl.RunCommandAsync(Profile(), "beeper.disable", null, null);

        Assert.Equal((ControlOutcome.Failed, ControlProblem.UpsFailed), (result.Outcome, result.Problem));
    }

    [Fact]
    public async Task Without_tracking_a_command_is_only_known_to_be_sent()
    {
        _nut.SupportsTracking = false;

        var result = await UpsControl.RunCommandAsync(Profile(), "load.off.delay", " 120 ", null);

        Assert.Equal(new ControlResult(ControlOutcome.Sent), result);
        Assert.Equal(["load.off.delay 120"], _ups.ExecutedCommands);
    }

    [Fact]
    public async Task A_command_the_UPS_never_reports_on_is_sent_after_the_wait()
    {
        _nut.TrackingResult = _ => "PENDING";
        var time = new ManualTime();
        var run = UpsControl.RunCommandAsync(Profile(), "beeper.disable", null, null, time);

        while (!run.IsCompleted)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        Assert.Equal(new ControlResult(ControlOutcome.Sent), await run);
    }

    [Fact]
    public async Task Permission_problems_say_what_is_missing()
    {
        _nut.Forbidden["load.off"] = 0;

        var noLogin = await UpsControl.RunCommandAsync(Profile(null, null), "beeper.disable", null, null);
        var noPassword = await UpsControl.RunCommandAsync(Profile("admin", null), "beeper.disable", null, null);
        var wrongPassword = await UpsControl.RunCommandAsync(Profile("admin", "nope"), "beeper.disable", null, null);
        var notGranted = await UpsControl.RunCommandAsync(Profile(), "load.off", null, null);
        var unknown = await UpsControl.RunCommandAsync(Profile(), "beeper.explode", null, null);

        Assert.Equal(ControlProblem.LoginNeeded, noLogin.Problem);
        Assert.Equal(ControlProblem.LoginNeeded, noPassword.Problem);
        Assert.Equal(ControlProblem.NotPermitted, wrongPassword.Problem);
        Assert.Equal(ControlProblem.NotPermitted, notGranted.Problem);
        Assert.Equal(ControlProblem.NotSupported, unknown.Problem);
        Assert.All([noLogin, noPassword, wrongPassword, notGranted, unknown], r => Assert.Equal(ControlOutcome.Failed, r.Outcome));
        Assert.Empty(_ups.ExecutedCommands);
    }

    [Fact]
    public async Task A_typed_login_is_used_instead_of_the_stored_one()
    {
        var result = await UpsControl.RunCommandAsync(Profile("monuser", "secret"), "beeper.disable", null, new ControlLogin("admin", "pw"));

        Assert.Equal(ControlOutcome.Succeeded, result.Outcome);
    }

    [Fact]
    public async Task An_unreachable_server_is_reported_with_the_reason()
    {
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();

        var result = await UpsControl.RunCommandAsync(new UpsProfile { Host = "127.0.0.1", Port = port, UpsName = "ups" }, "beeper.disable", null, null);

        Assert.Equal(ControlProblem.Unreachable, result.Problem);
        Assert.Contains("refused the connection", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Writable_variables_come_with_what_they_accept()
    {
        AddWritable();

        var writable = await UpsControl.ListWritableAsync(Profile(null, null));

        Assert.Equal(["battery.charge.low", "input.sensitivity", "ups.delay.shutdown", "ups.id"], writable.Select(w => w.Name));
        var sensitivity = writable.Single(w => w.Name == "input.sensitivity");
        Assert.Equal((VariableKind.Choice, "medium"), (sensitivity.Kind, sensitivity.Value));
        Assert.Equal(["low", "medium", "high"], sensitivity.Choices);
        var delay = writable.Single(w => w.Name == "ups.delay.shutdown");
        Assert.Equal([new ValueRange("0", "600")], delay.Ranges);
        Assert.Equal("Interval to wait after shutdown with delay command (seconds)", delay.Description);
        Assert.Equal((VariableKind.Text, 8), (writable.Single(w => w.Name == "ups.id").Kind, writable.Single(w => w.Name == "ups.id").MaxLength));
        Assert.Equal(VariableKind.Number, writable.Single(w => w.Name == "battery.charge.low").Kind);
    }

    [Fact]
    public async Task Changing_a_variable_checks_the_value_and_the_permission()
    {
        AddWritable();

        var changed = await UpsControl.SetVariableAsync(Profile(), "input.sensitivity", "high", null);
        var invalid = await UpsControl.SetVariableAsync(Profile(), "input.sensitivity", "extreme", null);
        var readOnly = await UpsControl.SetVariableAsync(Profile(), "battery.charge", "50", null);
        _nut.Forbidden["SET"] = 0;
        var notGranted = await UpsControl.SetVariableAsync(Profile(), "ups.id", "Rack", null);

        Assert.Equal(ControlOutcome.Succeeded, changed.Outcome);
        Assert.Equal("high", _ups["input.sensitivity"]);
        Assert.Equal(ControlProblem.InvalidValue, invalid.Problem);
        Assert.Equal(ControlProblem.ReadOnly, readOnly.Problem);
        Assert.Equal(ControlProblem.NotPermitted, notGranted.Problem);
        Assert.Equal("Office", _ups["ups.id"]);
    }

    [Fact]
    public async Task Through_the_service_only_an_administrator_may_use_its_login()
    {
        var data = Path.Combine(Path.GetTempPath(), "winnutng-tests", Guid.NewGuid().ToString("N"));
        var pipe = "WinNUT-ng-test-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(data);
        var profile = Profile("admin", null);
        new SettingsStore(Path.Combine(data, "settings.json")).Save(new AppSettings { Ups = [profile] });
        AddWritable();
        try
        {
            await using var host = new ServiceHost(new ServiceHostOptions
            {
                DataDirectory = data,
                SecureDataDirectory = false,
                PipeName = pipe,
                Version = "9.9.9-test",
                Engine = new MonitoringEngineOptions { ExecutePowerAction = (_, _) => { } },
                IsAdministrator = _ => false,
                Loggers = NullLoggerFactory.Instance,
            });
            host.Start();
            await using var client = new EngineClient(pipe, requireService: false);
            client.Start();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!client.IsConnected && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.Contains("test.battery.start.quick", (await client.ListCommandsAsync(profile.Id)).Select(c => c.Name));
            Assert.Equal(["low", "medium", "high"], (await client.ListWritableAsync(profile.Id)).Single(w => w.Name == "input.sensitivity").Choices);

            var stored = await client.RunCommandAsync(profile.Id, "beeper.disable", null, null);
            var typed = await client.RunCommandAsync(profile.Id, "beeper.disable", null, new ControlLogin("admin", "pw"));
            var set = await client.SetVariableAsync(profile.Id, "ups.id", "Rack", new ControlLogin("admin", "pw"));

            Assert.Equal(ControlProblem.AdministratorNeeded, stored.Problem);
            Assert.Equal(ControlOutcome.Succeeded, typed.Outcome);
            Assert.Equal(ControlOutcome.Succeeded, set.Outcome);
            Assert.Equal(["beeper.disable"], _ups.ExecutedCommands);
            Assert.Equal("Rack", _ups["ups.id"]);
        }
        finally
        {
            try
            {
                Directory.Delete(data, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Theory]
    [InlineData(VariableKind.Number, "12.5", ValueProblem.None)]
    [InlineData(VariableKind.Number, "-3", ValueProblem.None)]
    [InlineData(VariableKind.Number, "1,5", ValueProblem.NotANumber)]
    [InlineData(VariableKind.Number, "1e3", ValueProblem.NotANumber)]
    [InlineData(VariableKind.Range, "600", ValueProblem.None)]
    [InlineData(VariableKind.Range, "900", ValueProblem.None)]
    [InlineData(VariableKind.Range, "601", ValueProblem.OutOfRange)]
    [InlineData(VariableKind.Choice, "high", ValueProblem.None)]
    [InlineData(VariableKind.Choice, "High", ValueProblem.NotAChoice)]
    [InlineData(VariableKind.Text, "12345678", ValueProblem.None)]
    [InlineData(VariableKind.Text, "123456789", ValueProblem.TooLong)]
    public void Values_are_checked_before_they_are_sent(VariableKind kind, string value, ValueProblem problem)
    {
        var variable = new WritableVariable("x", "", null, kind, 8, ["low", "high"], [new ValueRange("0", "600"), new ValueRange("900", "900")]);

        Assert.Equal(problem, UpsControl.CheckValue(variable, value));
    }

    [Fact]
    public void A_scheduled_test_is_due_in_its_hour_after_its_interval()
    {
        var profile = new UpsProfile { BatteryTestDays = 30, BatteryTestHour = 10 };
        var ten = new DateTimeOffset(2026, 12, 4, 10, 20, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 4, 10, 20, 0)));

        Assert.True(BatteryTestScheduler.IsDue(profile, ten, null));
        Assert.False(BatteryTestScheduler.IsDue(profile, ten.AddHours(1), null));
        Assert.False(BatteryTestScheduler.IsDue(profile, ten, new(ten.AddDays(-29), true)));
        Assert.True(BatteryTestScheduler.IsDue(profile, ten, new(ten.AddDays(-30).AddMinutes(40), true)));

        // One that couldn't start is tried again the next day.
        Assert.True(BatteryTestScheduler.IsDue(profile, ten, new(ten.AddDays(-1), false)));
        Assert.False(BatteryTestScheduler.IsDue(profile, ten, new(ten.AddMinutes(-15), false)));
        Assert.False(BatteryTestScheduler.IsDue(new UpsProfile { BatteryTestDays = 0, BatteryTestHour = 10 }, ten, null));
    }

    [Fact]
    public async Task The_scheduler_tests_only_a_ready_UPS_and_remembers_it()
    {
        var path = Path.Combine(Path.GetTempPath(), "winnutng-tests", Guid.NewGuid().ToString("N"), BatteryTestScheduler.FileName);
        var hour = DateTime.Now.Hour;
        var ready = Info(new UpsProfile { DisplayName = "Ready", BatteryTestDays = 7, BatteryTestHour = hour }, "OL", "100");
        var onBattery = Info(new UpsProfile { DisplayName = "On battery", BatteryTestDays = 7, BatteryTestHour = hour }, "OB DISCHRG", "100");
        var low = Info(new UpsProfile { DisplayName = "Charging", BatteryTestDays = 7, BatteryTestHour = hour }, "OL CHRG", "60");
        var refused = Info(new UpsProfile { DisplayName = "Refused", BatteryTestDays = 7, BatteryTestHour = hour }, "OL", "95");
        var off = Info(new UpsProfile { DisplayName = "Off", BatteryTestHour = hour }, "OL", "100");
        var started = new List<string>();
        var reported = new List<(string, ControlOutcome)>();
        var pending = false;

        BatteryTestScheduler Scheduler() => new(() => [ready, onBattery, low, refused, off], () => pending,
            (p, _) =>
            {
                started.Add(p.Title);
                return Task.FromResult(p.Title == "Refused" ? ControlResult.Failed(ControlProblem.NotPermitted) : new ControlResult(ControlOutcome.Succeeded));
            },
            (i, r) => reported.Add((i.Profile.Title, r.Outcome)), path: path);

        try
        {
            pending = true;
            using (var first = Scheduler())
            {
                await first.CheckAsync();
                Assert.Empty(started);

                pending = false;
                await first.CheckAsync();
                await first.CheckAsync();
            }

            Assert.Equal(["Ready", "Refused"], started);
            Assert.Equal([("Ready", ControlOutcome.Succeeded), ("Refused", ControlOutcome.Failed)], reported);

            using var restarted = Scheduler();
            await restarted.CheckAsync();
            Assert.Equal(2, started.Count);
            Assert.True(restarted.LastAttempt(ready.Profile.Id)!.Started);
            Assert.False(restarted.LastAttempt(refused.Profile.Id)!.Started);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }

        static UpsInfo Info(UpsProfile profile, string status, string charge) =>
            new(profile, MonitorState.Connected,
                UpsSnapshot.FromVariables("ups", new Dictionary<string, string> { ["ups.status"] = status, ["battery.charge"] = charge }, DateTimeOffset.UtcNow),
                null, null, false, false);
    }

    [Theory]
    [InlineData("No test initiated", "Done and passed", "Done and passed")]
    [InlineData("In progress", "Done and warning", "Done and warning")]
    [InlineData("Done and passed", "In progress", null)]
    [InlineData("Done and passed", "Done and passed", null)]
    [InlineData(null, "Done and passed", "Done and passed")]
    [InlineData("Done and passed", "No test initiated", null)]
    public void A_finished_battery_test_is_reported_once(string? before, string after, string? expected)
    {
        UpsSnapshot Snapshot(string? result) => UpsSnapshot.FromVariables("ups",
            result is null ? new Dictionary<string, string> { ["ups.status"] = "OL" } : new Dictionary<string, string> { ["ups.status"] = "OL", ["ups.test.result"] = result },
            DateTimeOffset.UtcNow);

        Assert.Equal(expected, UpsEventDetector.DetectTestResult(Snapshot(before), Snapshot(after)));
        Assert.Null(UpsEventDetector.DetectTestResult(null, Snapshot(after)));
    }

    private void AddWritable()
    {
        _ups.Set("input.sensitivity", "medium", "Input power sensitivity");
        _ups.Set("ups.delay.shutdown", "20", "Interval to wait after shutdown with delay command (seconds)");
        _ups.Set("ups.id", "Office", "UPS system identifier");
        foreach (var name in new[] { "input.sensitivity", "ups.delay.shutdown", "ups.id" })
        {
            _ups.Writable[name] = 0;
        }

        _ups.Types["input.sensitivity"] = "RW ENUM";
        _ups.Enums["input.sensitivity"] = ["low", "medium", "high"];
        _ups.Types["ups.delay.shutdown"] = "RW RANGE";
        _ups.Ranges["ups.delay.shutdown"] = [("0", "600")];
        _ups.Types["ups.id"] = "RW STRING:8";
    }

    /// <summary>A clock the test moves by hand.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        private readonly List<(DateTimeOffset Due, TaskCompletionSource Done)> _timers = [];

        public override DateTimeOffset GetUtcNow()
        {
            lock (_timers)
            {
                return _now;
            }
        }

        public void Advance(TimeSpan by)
        {
            List<TaskCompletionSource> due;
            lock (_timers)
            {
                _now += by;
                due = _timers.Where(t => t.Due <= _now).Select(t => t.Done).ToList();
                _timers.RemoveAll(t => t.Due <= _now);
            }

            foreach (var d in due)
            {
                d.TrySetResult();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
        {
            private int _generation;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var generation = Interlocked.Increment(ref _generation);
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    return true;
                }

                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (owner._timers)
                {
                    owner._timers.Add((owner._now + dueTime, done));
                }

                done.Task.ContinueWith(_ =>
                {
                    if (Volatile.Read(ref _generation) == generation)
                    {
                        callback(state);
                    }
                }, TaskScheduler.Default);
                return true;
            }

            public void Dispose() => Interlocked.Increment(ref _generation);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
