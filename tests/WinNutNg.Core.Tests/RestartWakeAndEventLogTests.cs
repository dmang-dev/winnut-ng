using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using NutSharp;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Control;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;
using WinNutNg.Testing;

namespace WinNutNg.Core.Tests;

/// <summary>3.9: starting again when the power returns, Wake-on-LAN and the Windows event log.</summary>
public sealed class RestartWakeAndEventLogTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private readonly FakeNutServer _nut = new();
    private readonly List<IAsyncDisposable> _cleanup = [];
    private FakeUps _ups = null!;

    public Task InitializeAsync()
    {
        _ups = _nut.AddUps("ups").WithTypicalVariables();
        _ups.Commands["shutdown.return"] = "Turn off the load and return when power is back";
        _ups.Set("ups.delay.shutdown", "20", "Interval to wait after shutdown with delay command (seconds)");
        _ups.Writable["ups.delay.shutdown"] = 0;
        _nut.Username = "admin";
        _nut.Password = "pw";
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
    }

    private UpsProfile Profile(string? username = "admin") => new()
    {
        DisplayName = "Office",
        Host = "127.0.0.1",
        Port = _nut.Port,
        UpsName = "ups",
        Username = username,
        Password = username is null ? null : "pw",
        PollIntervalSeconds = 0.05,
        ReturnAfterShutdown = true,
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

    [Fact]
    public async Task Power_return_sets_the_delay_then_asks_the_UPS()
    {
        var result = await PowerReturn.RequestAsync(Profile(), new Dictionary<string, string> { ["ups.delay.shutdown"] = "20" });

        Assert.Equal(new PowerReturnResult(true, 120, null), result);
        Assert.Equal("120", _ups["ups.delay.shutdown"]);
        Assert.Equal(["shutdown.return"], _ups.ExecutedCommands);
    }

    [Fact]
    public async Task Power_return_keeps_a_UPS_delay_that_is_long_enough_when_it_cant_be_set()
    {
        _ups.Writable.TryRemove("ups.delay.shutdown", out _);

        var alreadyRight = await PowerReturn.RequestAsync(Profile(), new Dictionary<string, string> { ["ups.delay.shutdown"] = "120" });
        var longer = await PowerReturn.RequestAsync(Profile(), new Dictionary<string, string> { ["ups.delay.shutdown"] = "180" });

        Assert.Equal(new PowerReturnResult(true, 120, null), alreadyRight);
        Assert.Equal(new PowerReturnResult(true, 180, null), longer);
        Assert.Equal(["shutdown.return", "shutdown.return"], _ups.ExecutedCommands);
    }

    [Fact]
    public async Task Power_return_isnt_asked_when_the_power_could_go_before_the_computer_is_off()
    {
        _ups.Writable.TryRemove("ups.delay.shutdown", out _);

        var tooShort = await PowerReturn.RequestAsync(Profile(), new Dictionary<string, string> { ["ups.delay.shutdown"] = "20" });
        var unknown = await PowerReturn.RequestAsync(Profile(), new Dictionary<string, string>());

        Assert.False(tooShort.Requested);
        Assert.Contains("is 20 s and couldn't be set to 120 s", tooShort.Problem, StringComparison.Ordinal);
        Assert.False(unknown.Requested);
        Assert.Contains("doesn't report its own", unknown.Problem, StringComparison.Ordinal);
        Assert.Empty(_ups.ExecutedCommands);
    }

    [Fact]
    public async Task Power_return_needs_a_login_allowed_the_command()
    {
        var noLogin = await PowerReturn.RequestAsync(Profile(username: null), null);
        _nut.Forbidden["shutdown.return"] = 0;
        var notAllowed = await PowerReturn.RequestAsync(Profile(), new Dictionary<string, string> { ["ups.delay.shutdown"] = "120" });

        Assert.False(noLogin.Requested);
        Assert.Contains("no login is stored", noLogin.Problem, StringComparison.Ordinal);
        Assert.False(notAllowed.Requested);
        Assert.Contains(PowerReturn.Permission, notAllowed.Problem, StringComparison.Ordinal);
        Assert.Empty(_ups.ExecutedCommands);
    }

    [Fact]
    public void Power_return_is_for_power_problems_that_leave_the_computer_off()
    {
        var now = DateTimeOffset.UtcNow;
        var outage = new PendingShutdown(Guid.NewGuid(), "Office", ShutdownTrigger.LowBatteryFlag, now, now, false);
        var scheduled = outage with { Trigger = ShutdownTrigger.Scheduled };

        Assert.True(PowerReturn.Suits(outage, PowerAction.Shutdown));
        Assert.True(PowerReturn.Suits(outage, PowerAction.Hibernate));
        Assert.False(PowerReturn.Suits(outage, PowerAction.Sleep));
        Assert.False(PowerReturn.Suits(scheduled, PowerAction.Shutdown));

        var on = new UpsProfile { ReturnAfterShutdown = true };
        var watched = new UpsProfile { ReturnAfterShutdown = true, PowersThisComputer = false };
        Assert.Equal([on], PowerReturn.Upses([on, watched, new UpsProfile()]));
    }

    [Fact]
    public async Task Engine_asks_the_UPS_to_return_before_the_power_action()
    {
        var commandsAtAction = new ConcurrentQueue<string[]>();
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1 }, options: new MonitoringEngineOptions
        {
            ExecutePowerAction = (_, _) => commandsAtAction.Enqueue([.. _ups.ExecutedCommands]),
            StopTimeoutBeforeAction = TimeSpan.FromMilliseconds(200),
        });
        _cleanup.Add(engine);
        var events = new ConcurrentQueue<UpsEvent>();
        engine.EventRaised += (_, e) => events.Enqueue(e);
        engine.Start();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");

        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await Until(() => !commandsAtAction.IsEmpty, "the power action");

        Assert.Equal(["shutdown.return"], Assert.Single(commandsAtAction));
        var requested = Assert.Single(events, e => e.Kind == UpsEventKind.PowerReturnRequested);
        Assert.Equal("120", requested.Detail);
        Assert.Equal("120", _ups["ups.delay.shutdown"]);
    }

    [Fact]
    public async Task Replace_battery_is_reported_once_not_after_each_settings_save_or_restart()
    {
        var history = Path.Combine(Path.GetTempPath(), "winnutng-tests", Guid.NewGuid().ToString("N"));
        try
        {
            _ups.Set("ups.status", "OL CHRG RB");
            var profile = Profile();
            var events = new ConcurrentQueue<UpsEvent>();
            int Count(UpsEventKind kind) => events.Count(e => e.Kind == kind);

            async Task<MonitoringEngine> StartAsync()
            {
                var started = new MonitoringEngine([profile], new PowerSettings(), options: new MonitoringEngineOptions { HistoryDirectory = history });
                started.EventRaised += (_, e) => events.Enqueue(e);
                started.Start();
                await Until(() => started.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");
                return started;
            }

            var engine = await StartAsync();
            await Until(() => Count(UpsEventKind.ReplaceBattery) == 1, "replace battery");

            // Saving the settings restarts the monitors; the flags it still has aren't news. Nor is on battery.
            _ups.Set("ups.status", "OB DISCHRG RB");
            await Until(() => Count(UpsEventKind.OnBattery) == 1, "on battery");
            await engine.ApplyAsync([profile], new PowerSettings());
            await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected again");
            await Task.Delay(500);
            Assert.Equal(1, Count(UpsEventKind.ReplaceBattery));
            Assert.Equal(1, Count(UpsEventKind.OnBattery));

            // Nor after a restart.
            _ups.Set("ups.status", "OL CHRG RB");
            await Until(() => Count(UpsEventKind.OnLine) == 1, "on line");
            await engine.DisposeAsync();
            engine = await StartAsync();
            _cleanup.Add(engine);
            await Task.Delay(500);
            Assert.Equal(1, Count(UpsEventKind.ReplaceBattery));

            // Once the flag has gone, it's news when it comes back.
            _ups.Set("ups.status", "OL CHRG");
            await Until(() => events.Any(e => e.Kind == UpsEventKind.ReplaceBattery && e.Cleared), "replace battery cleared");
            _ups.Set("ups.status", "OL CHRG RB");
            await Until(() => Count(UpsEventKind.ReplaceBattery) == 3, "replace battery again");
        }
        finally
        {
            foreach (var item in Enumerable.Reverse(_cleanup))
            {
                await item.DisposeAsync();
            }

            _cleanup.Clear();
            if (Directory.Exists(history))
            {
                Directory.Delete(history, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Ignored_flags_raise_no_event_and_starting_or_stopping_to_ignore_them_raises_none_either()
    {
        _ups.Set("ups.status", "OL CHRG RB ALARM");
        var profile = Profile();
        profile.IgnoredStatusFlags = "RB ALARM";
        var events = new ConcurrentQueue<UpsEvent>();
        var engine = new MonitoringEngine([profile], new PowerSettings());
        _cleanup.Add(engine);
        engine.EventRaised += (_, e) => events.Enqueue(e);
        engine.Start();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");

        var snapshot = engine.Upses[0].Snapshot!;
        Assert.Equal(UpsStatusCodes.Online | UpsStatusCodes.Charging, snapshot.Status.Flags);
        Assert.Equal(UpsStatusCodes.ReplaceBattery | UpsStatusCodes.Alarm, snapshot.IgnoredFlags);
        Assert.Equal("OL CHRG RB ALARM", snapshot.Status.Raw);

        // No longer ignored, then ignored again: the flags didn't come or go, so neither is reported.
        var showing = profile.Clone();
        showing.IgnoredStatusFlags = string.Empty;
        await engine.ApplyAsync([showing], new PowerSettings());
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot.IgnoredFlags: UpsStatusCodes.None }], "flags shown");
        await engine.ApplyAsync([profile], new PowerSettings());
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot.IgnoredFlags: not UpsStatusCodes.None }], "flags ignored");
        await Task.Delay(500);
        Assert.Empty(events);

        // What decides still counts.
        _ups.Set("ups.status", "OB DISCHRG RB ALARM");
        await Until(() => events.Any(e => e.Kind == UpsEventKind.OnBattery), "on battery");
        _ups.Set("ups.status", "OL CHRG RB ALARM");
        await Until(() => events.Any(e => e.Kind == UpsEventKind.OnLine), "on line");
        Assert.Equal([UpsEventKind.OnBattery, UpsEventKind.OnLine], events.Select(e => e.Kind));
    }

    [Fact]
    public async Task Engine_only_logs_the_return_in_test_mode_and_reports_a_failure()
    {
        var outcomes = new ConcurrentQueue<PowerActionOutcome>();
        var testMode = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1, TestMode = true },
            options: new MonitoringEngineOptions { ExecutePowerAction = (_, _) => { }, StopTimeoutBeforeAction = TimeSpan.FromMilliseconds(200) });
        _cleanup.Add(testMode);
        testMode.PowerActionReported += (_, n) => outcomes.Enqueue(n.Outcome);
        testMode.Start();
        await Until(() => testMode.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await Until(() => outcomes.Contains(PowerActionOutcome.Simulated), "the simulated power action");
        Assert.Empty(_ups.ExecutedCommands);
        await testMode.DisposeAsync();

        // Not allowed: reported, and the power action still goes ahead.
        _nut.Forbidden["shutdown.return"] = 0;
        _ups.Set("ups.status", "OL").Set("battery.charge", "100");
        var executed = 0;
        var engine = new MonitoringEngine([Profile()], new PowerSettings { CountdownSeconds = 1 },
            options: new MonitoringEngineOptions { ExecutePowerAction = (_, _) => Interlocked.Increment(ref executed), StopTimeoutBeforeAction = TimeSpan.FromMilliseconds(200) });
        _cleanup.Add(engine);
        var events = new ConcurrentQueue<UpsEvent>();
        engine.EventRaised += (_, e) => events.Enqueue(e);
        engine.Start();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await Until(() => Volatile.Read(ref executed) == 1, "the power action");

        var failed = Assert.Single(events, e => e.Kind == UpsEventKind.PowerReturnNotRequested);
        Assert.Contains(PowerReturn.Permission, failed.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("00:11:22:aa:bb:cc", "00:11:22:AA:BB:CC")]
    [InlineData("00-11-22-AA-BB-CC", "00:11:22:AA:BB:CC")]
    [InlineData("0011.22aa.bbcc", "00:11:22:AA:BB:CC")]
    [InlineData(" 001122AABBCC ", "00:11:22:AA:BB:CC")]
    [InlineData("00:11:22:AA:BB", null)]
    [InlineData("00:11:22:AA:BB:CG", null)]
    [InlineData("", null)]
    public void Mac_addresses_are_read_in_the_usual_forms(string text, string? expected) =>
        Assert.Equal(expected, WakeOnLanSender.NormalizeMac(text));

    [Fact]
    public void The_magic_packet_is_six_FF_bytes_then_the_address_sixteen_times()
    {
        var packet = WakeOnLanSender.MagicPacket("01-23-45-67-89-AB");

        Assert.Equal(102, packet.Length);
        Assert.All(packet[..6], b => Assert.Equal(0xFF, b));
        for (var i = 0; i < 16; i++)
        {
            Assert.Equal(new byte[] { 0x01, 0x23, 0x45, 0x67, 0x89, 0xAB }, packet[(6 + (i * 6))..(12 + (i * 6))]);
        }
    }

    [Theory]
    [InlineData("192.168.1.20", "255.255.255.0", "192.168.1.255")]
    [InlineData("10.1.2.3", "255.0.0.0", "10.255.255.255")]
    [InlineData("172.16.5.9", "255.255.252.0", "172.16.7.255")]
    [InlineData("192.168.1.20", "255.255.255.254", null)]
    [InlineData("192.168.1.20", "255.255.255.255", null)]
    public void Each_network_is_woken_on_its_broadcast_address(string address, string mask, string? expected) =>
        Assert.Equal(expected, WakeOnLanSender.BroadcastOf(IPAddress.Parse(address), IPAddress.Parse(mask))?.ToString());

    [Fact]
    public async Task Wake_on_LAN_sends_each_packet_three_times_to_the_address_given()
    {
        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
        var settings = new WakeOnLanActionSettings { MacAddresses = ["00:11:22:33:44:55", "66-77-88-99-aa-bb"], Address = "127.0.0.1", Port = port };
        new AppSettings { Actions = [new EventAction { Type = EventActionType.WakeOnLan, WakeOnLan = settings }] }.Normalize();

        var result = await WakeOnLanSender.SendAsync(settings, CancellationToken.None);

        Assert.Equal(ActionOutcome.Succeeded, result.Outcome);
        Assert.Contains("00:11:22:33:44:55, 66:77:88:99:AA:BB", result.Detail, StringComparison.Ordinal);
        var received = new List<byte[]>();
        using var cts = new CancellationTokenSource(Wait);
        while (received.Count < 6)
        {
            received.Add((await listener.ReceiveAsync(cts.Token)).Buffer);
        }

        Assert.Equal(3, received.Count(p => p.AsSpan().SequenceEqual(WakeOnLanSender.MagicPacket("00:11:22:33:44:55"))));
        Assert.Equal(3, received.Count(p => p.AsSpan().SequenceEqual(WakeOnLanSender.MagicPacket("66:77:88:99:AA:BB"))));
    }

    [Fact]
    public async Task Wake_on_LAN_without_a_valid_address_fails_and_isnt_run_in_test_mode_by_default()
    {
        var settings = new WakeOnLanActionSettings { MacAddresses = ["not a mac"] };
        var action = new EventAction { Type = EventActionType.WakeOnLan, WakeOnLan = settings };
        new AppSettings { Actions = [action] }.Normalize();

        Assert.Equal(["not", "a", "mac"], action.WakeOnLan.MacAddresses);
        Assert.Equal(ActionOutcome.Failed, (await WakeOnLanSender.SendAsync(settings, CancellationToken.None)).Outcome);
        Assert.False(EventAction.DefaultRunInTestMode(EventActionType.WakeOnLan));
        Assert.True(EventAction.DefaultRunInTestMode(EventActionType.Webhook));
    }

    [Fact]
    public void Event_log_entries_have_stable_ids_levels_and_English_text()
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();

        var onBattery = WindowsEventLog.Of(new UpsEvent(UpsEventKind.OnBattery, id, "Office", now));
        Assert.Equal(new EventLogEntry(1000, EventLogLevel.Warning, "Office: Power failure: running on battery (unknown charge, runtime unknown)."), onBattery);
        Assert.Equal((1001, EventLogLevel.Information), Pair(WindowsEventLog.Of(new UpsEvent(UpsEventKind.OnLine, id, "Office", now))));
        Assert.Equal((1002, EventLogLevel.Error), Pair(WindowsEventLog.Of(new UpsEvent(UpsEventKind.LowBattery, id, "Office", now))));
        Assert.Equal((1017, EventLogLevel.Error), Pair(WindowsEventLog.Of(new UpsEvent(UpsEventKind.PowerReturnNotRequested, id, "Office", now, Detail: "no"))));
        Assert.Contains("Reason: LowBatteryFlag.", WindowsEventLog.Of(new UpsEvent(UpsEventKind.ShutdownStarting, id, "Office", now, Detail: "LowBatteryFlag"))!.Message,
            StringComparison.Ordinal);
        Assert.Null(WindowsEventLog.Of(new UpsEvent(UpsEventKind.LowBattery, id, "Office", now, Cleared: true)));
        Assert.Null(WindowsEventLog.Of(new UpsEvent(UpsEventKind.Test, id, "Office", now)));

        var pending = new PendingShutdown(id, "Office", ShutdownTrigger.LowBatteryFlag, now, now, false);
        Assert.Equal(new EventLogEntry(2002, EventLogLevel.Warning, "This computer is going to shut down now. (Office, LowBatteryFlag)"),
            WindowsEventLog.Of(new PowerActionNotice(pending, PowerAction.Shutdown, PowerActionOutcome.Executing)));
        Assert.Equal((2004, EventLogLevel.Error),
            Pair(WindowsEventLog.Of(new PowerActionNotice(pending, PowerAction.Hibernate, PowerActionOutcome.ShuttingDownInstead))));

        Assert.Equal(new EventLogEntry(3001, EventLogLevel.Warning, "Action \"Wake the NAS\" failed (OnLine on Office): timed out"),
            WindowsEventLog.Of(new ActionNotice(id, "Wake the NAS", UpsEventKind.OnLine, "Office", ActionOutcome.Failed, "timed out")));
        Assert.Null(WindowsEventLog.Of(new ActionNotice(id, "Wake the NAS", UpsEventKind.OnLine, "Office", ActionOutcome.Succeeded)));
        Assert.Null(WindowsEventLog.Of(new ActionNotice(id, "Wake the NAS", UpsEventKind.Test, "Office", ActionOutcome.Failed)));

        static (int, EventLogLevel) Pair(EventLogEntry? entry) => (entry!.Id, entry.Level);
    }

    [Fact]
    public async Task The_event_log_follows_the_engine_while_it_is_turned_on()
    {
        var engine = new MonitoringEngine([Profile()], new PowerSettings { BatteryChargeFloorPercent = 0 },
            options: new MonitoringEngineOptions { ExecutePowerAction = (_, _) => { } });
        _cleanup.Add(engine);
        var entries = new ConcurrentQueue<EventLogEntry>();
        var enabled = true;
        using var log = new WindowsEventLog(engine, () => Volatile.Read(ref enabled), entries.Enqueue, NullLogger.Instance);
        engine.Start();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");

        _ups.Set("ups.status", "OB DISCHRG");
        await Until(() => entries.Any(e => e.Id == 1000), "on battery in the event log");
        Volatile.Write(ref enabled, false);
        _ups.Set("ups.status", "OL");
        await Until(() => engine.Upses is [{ Snapshot.Status: var s }] && !s.Has(NutSharp.UpsStatusCodes.OnBattery), "back on mains");
        await Task.Delay(200);

        Assert.DoesNotContain(entries, e => e.Id == 1001);
    }

    [Fact]
    public void Settings_keep_the_new_options_in_range()
    {
        var settings = new AppSettings { Ups = [new UpsProfile { ReturnDelaySeconds = 5 }, new UpsProfile { ReturnDelaySeconds = 5000 }] };
        settings.Normalize();

        Assert.Equal([UpsProfile.MinimumReturnDelaySeconds, UpsProfile.MaximumReturnDelaySeconds], settings.Ups.Select(u => u.ReturnDelaySeconds));
        Assert.False(new UpsProfile().ReturnAfterShutdown);
        Assert.True(new LoggingSettings().WriteEventLog);
    }
}
