using System.Collections.Concurrent;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Testing;

namespace WinNutNg.Core.Tests;

public sealed class UpsMonitorTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly FakeNutServer _server = new();
    private readonly ConcurrentQueue<UpsSnapshot> _snapshots = new();
    private readonly ConcurrentQueue<MonitorState> _states = new();
    private FakeUps _ups = null!;
    private UpsMonitor? _monitor;

    public Task InitializeAsync()
    {
        _ups = _server.AddUps("ups").WithTypicalVariables();
        _server.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_monitor is not null)
        {
            await _monitor.DisposeAsync();
        }

        await _server.DisposeAsync();
    }

    private UpsMonitor StartMonitor(Action<UpsProfile>? configure = null, TimeProvider? time = null, Action<UpsMonitor>? tune = null)
    {
        var profile = new UpsProfile { Host = "127.0.0.1", Port = _server.Port, UpsName = "ups", PollIntervalSeconds = 0.05 };
        configure?.Invoke(profile);
        _monitor = new UpsMonitor(profile, timeProvider: time)
        {
            InitialRetryDelay = TimeSpan.FromMilliseconds(100),
            StaleRetryDelay = TimeSpan.FromMilliseconds(20),
        };
        tune?.Invoke(_monitor);
        _monitor.SnapshotReceived += (_, s) => _snapshots.Enqueue(s);
        _monitor.StateChanged += (_, s) => _states.Enqueue(s);
        _monitor.Start();
        return _monitor;
    }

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
    public async Task Connects_and_publishes_snapshots_from_one_list_per_poll()
    {
        var monitor = StartMonitor();

        await Until(() => _snapshots.Count >= 3, "three snapshots");

        Assert.Equal(MonitorState.Connected, monitor.State);
        Assert.Equal(100, monitor.Latest!.BatteryCharge);
        Assert.Equal(207, monitor.Latest.OutputPower); // 900 W nominal × 23 %
        Assert.StartsWith("Network UPS Tools", monitor.ServerVersion);
        Assert.DoesNotContain(_server.ReceivedCommands, c => c.StartsWith("GET VAR", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Picks_up_status_changes()
    {
        StartMonitor();
        await Until(() => !_snapshots.IsEmpty, "first snapshot");

        _ups.Set("ups.status", "OB DISCHRG").Set("battery.charge", "64");

        await Until(() => _monitor!.Latest is { IsOnBattery: true, BatteryCharge: 64 }, "on battery");
    }

    [Fact]
    public async Task Reconnects_after_the_server_drops_the_connection()
    {
        StartMonitor();
        await Until(() => _monitor!.State == MonitorState.Connected, "connected");

        _server.DropAllConnections();

        await Until(() => _states.Contains(MonitorState.Reconnecting), "reconnecting");
        await Until(() => _monitor!.State == MonitorState.Connected && _server.ConnectionCount >= 2, "reconnected");
    }

    [Fact]
    public async Task Logs_in_as_a_client_when_credentials_are_set()
    {
        _server.Username = "mon";
        _server.Password = "secret pw";

        var monitor = StartMonitor(p =>
        {
            p.Username = "mon";
            p.Password = "secret pw";
        });

        await Until(() => monitor.State == MonitorState.Connected, "connected");
        Assert.True(monitor.IsLoggedIn);
        Assert.Equal(1, _server.Logins["ups"]);
    }

    [Fact]
    public async Task Bad_credentials_still_monitor_but_report_the_problem()
    {
        _server.Username = "mon";
        _server.Password = "right";

        var monitor = StartMonitor(p =>
        {
            p.Username = "mon";
            p.Password = "wrong";
        });

        await Until(() => _snapshots.Count >= 3, "snapshots");
        Assert.False(monitor.IsLoggedIn);
        Assert.Contains("rejected user 'mon'", monitor.LastError, StringComparison.Ordinal); // not wiped by good polls
    }

    [Fact]
    public async Task A_throwing_subscriber_does_not_break_the_connection()
    {
        var monitor = StartMonitor();
        monitor.SnapshotReceived += (_, _) => throw new InvalidOperationException("bug in a handler");

        await Until(() => _snapshots.Count >= 5, "five snapshots");

        Assert.Equal(MonitorState.Connected, monitor.State);
        Assert.Equal(1, _server.ConnectionCount);
    }

    [Fact]
    public async Task Tracks_time_on_battery()
    {
        StartMonitor();
        await Until(() => !_snapshots.IsEmpty, "first snapshot");
        Assert.Null(_monitor!.Latest!.OnBatterySince);

        _ups.Set("ups.status", "OB DISCHRG");
        await Until(() => _monitor.Latest!.OnBatterySince is not null, "on battery");
        var since = _monitor.Latest!.OnBatterySince;
        _snapshots.Clear();
        await Until(() => _snapshots.Count >= 3, "more snapshots");
        Assert.Equal(since, _monitor.Latest!.OnBatterySince);

        _ups.Set("ups.status", "OL CHRG");
        await Until(() => _monitor.Latest!.IsOnline, "back on mains");
        Assert.Null(_monitor.Latest!.OnBatterySince);
    }

    [Fact]
    public async Task Flags_an_fsd_that_was_already_set_on_mains_until_it_clears()
    {
        _ups.Set("ups.status", "OL FSD");
        StartMonitor();
        await Until(() => !_snapshots.IsEmpty, "first snapshot");
        Assert.True(_monitor!.Latest!.ForcedShutdownAtStart);

        _ups.Set("ups.status", "OL");
        await Until(() => !_monitor.Latest!.ForcedShutdownAtStart, "flag cleared");

        _ups.Set("ups.status", "OL FSD");   // set again while we watch: real
        await Until(() => _monitor.Latest!.Status.Has(WinNutNg.Nut.UpsStatusCodes.ForcedShutdown), "FSD again");
        Assert.False(_monitor.Latest!.ForcedShutdownAtStart);
    }

    [Fact]
    public async Task Reconnects_quietly_when_the_clock_jumps()
    {
        var clock = new ShiftableTimeProvider();
        var monitor = StartMonitor(time: clock);
        await Until(() => monitor.State == MonitorState.Connected, "connected");

        clock.Offset = TimeSpan.FromHours(2); // as after sleep with no resume event
        await Until(() => _server.ConnectionCount >= 2, "a new connection");
        await Until(() => !_snapshots.IsEmpty && _snapshots.Last().Timestamp > DateTimeOffset.UtcNow.AddHours(1), "a snapshot after it");

        Assert.DoesNotContain(MonitorState.Reconnecting, _states);
        Assert.Equal(MonitorState.Connected, monitor.State);
    }

    [Fact]
    public async Task Brief_stale_data_is_retried_before_it_is_reported()
    {
        StartMonitor(tune: m => m.StaleRetryDelay = TimeSpan.FromSeconds(1));
        await Until(() => !_snapshots.IsEmpty, "first snapshot");

        _ups.DataStale = true;
        await Task.Delay(100);
        _ups.DataStale = false;
        _snapshots.Clear();
        await Until(() => _snapshots.Count >= 5, "more snapshots");

        Assert.DoesNotContain(_snapshots, s => s.IsStale);
    }

    [Fact]
    public async Task Stale_data_is_flagged_without_dropping_the_connection()
    {
        StartMonitor();
        await Until(() => !_snapshots.IsEmpty, "first snapshot");

        _ups.DataStale = true;

        await Until(() => _monitor!.Latest is { IsStale: true }, "stale snapshot");
        Assert.Equal(MonitorState.Connected, _monitor!.State);
        Assert.Contains("stale", _monitor.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(100, _monitor.Latest!.BatteryCharge); // last good values kept

        _ups.DataStale = false;
        await Until(() => _monitor.Latest is { IsStale: false }, "fresh again");
    }

    [Fact]
    public async Task Unknown_ups_without_auto_reconnect_ends_faulted_with_a_helpful_message()
    {
        var monitor = StartMonitor(p =>
        {
            p.UpsName = "nope";
            p.AutoReconnect = false;
        });

        await Until(() => monitor.State == MonitorState.Faulted, "faulted");
        Assert.Contains("no UPS named 'nope'", monitor.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stop_closes_the_connection_politely()
    {
        var monitor = StartMonitor();
        await Until(() => monitor.State == MonitorState.Connected, "connected");

        await monitor.StopAsync();

        Assert.Equal(MonitorState.Stopped, monitor.State);
        Assert.Contains("LOGOUT", _server.ReceivedCommands);
    }
}

/// <summary>The system clock plus an offset that a test can move, to fake a jump in wall-clock time.</summary>
internal sealed class ShiftableTimeProvider : TimeProvider
{
    public TimeSpan Offset { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}
