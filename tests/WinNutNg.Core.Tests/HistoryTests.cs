using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WinNutNg.Core.Engine;
using WinNutNg.Core.History;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.Tests;

public sealed class HistoryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "winnutng-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T12:00:00Z", CultureInfo.InvariantCulture));
    private readonly UpsProfile _ups = new() { DisplayName = "Office", UpsName = "ups", Host = "nas", Port = 3493 };
    private readonly HistoryStore _store;

    public HistoryTests()
    {
        _store = new HistoryStore(_directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private OutageRecorder NewRecorder() => new(_store, _time, NullLogger.Instance);

    private UpsSnapshot Reading(string status, double? charge = null, double? runtime = null) =>
        ShutdownPolicyTests.Snap(status, charge, runtime) with { Timestamp = _time.GetUtcNow() };

    private void Feed(OutageRecorder recorder, UpsSnapshot? previous, UpsSnapshot snapshot)
    {
        recorder.OnUpsChanged(new UpsInfo(_ups, MonitorState.Connected, snapshot, null, null, false, false));
        foreach (var kind in UpsEventDetector.Detect(previous, snapshot))
        {
            recorder.OnEvent(new UpsEvent(kind, _ups.Id, _ups.Title, _time.GetUtcNow(), snapshot));
        }
    }

    private void Advance(int seconds) => _time.Advance(TimeSpan.FromSeconds(seconds));

    [Fact]
    public void Outage_runs_from_on_battery_to_the_first_reading_on_mains()
    {
        using var recorder = NewRecorder();
        var online = Reading("OL", 100, 3000);
        Feed(recorder, null, online);
        Advance(5);
        var start = _time.GetUtcNow();
        var onBattery = Reading("OB DISCHRG", 90, 2000);
        Feed(recorder, online, onBattery);

        Assert.Equal(OutageEnd.Ongoing, Assert.Single(recorder.Read(null, null)).EndedBy);

        Advance(30);
        var lower = Reading("OB DISCHRG", 60, 900);
        Feed(recorder, onBattery, lower);
        Advance(30);
        var higher = Reading("OB DISCHRG", 70, 1200);
        Feed(recorder, lower, higher);
        Advance(30);
        var end = _time.GetUtcNow();
        Feed(recorder, higher, Reading("OL CHRG", 71, 1300));

        var outage = Assert.Single(_store.Read());
        Assert.Equal(start, outage.Start);
        Assert.Equal(end, outage.End);
        Assert.Equal(TimeSpan.FromSeconds(90), outage.Duration);
        Assert.Equal(60, outage.LowestCharge);
        Assert.Equal(900, outage.LowestRuntimeSeconds);
        Assert.Equal(OutageEnd.PowerRestored, outage.EndedBy);
        Assert.Equal(OutageNotes.None, outage.Notes);
        Assert.Equal(OutageShutdown.None, outage.Shutdown);
        Assert.Equal("ups@nas:3493", outage.UpsId);
        Assert.Equal("Office", outage.Ups);
        Assert.False(File.Exists(_store.CurrentPath));
    }

    [Fact]
    public void Outage_already_going_at_the_first_reading_is_marked()
    {
        using var recorder = NewRecorder();
        var first = Reading("OB DISCHRG", 80);
        Feed(recorder, null, first);
        Advance(10);
        Feed(recorder, first, Reading("OL"));

        Assert.Equal(OutageNotes.StartedBeforeMonitoring, Assert.Single(_store.Read()).Notes);
    }

    [Fact]
    public void Lost_connection_during_an_outage_makes_the_end_approximate()
    {
        using var recorder = NewRecorder();
        var online = Reading("OL");
        Feed(recorder, null, online);
        var onBattery = Reading("OB");
        Feed(recorder, online, onBattery);
        recorder.OnEvent(new UpsEvent(UpsEventKind.ConnectionLost, _ups.Id, _ups.Title, _time.GetUtcNow()));
        Advance(60);
        Feed(recorder, null, Reading("OL"));

        Assert.Equal(OutageNotes.EndApproximate, Assert.Single(_store.Read()).Notes);
    }

    [Fact]
    public void Countdown_and_test_mode_shutdown_are_noted_and_the_outage_carries_on()
    {
        using var recorder = NewRecorder();
        var online = Reading("OL");
        Feed(recorder, null, online);
        var onBattery = Reading("OB LB", 20);
        Feed(recorder, online, onBattery);
        recorder.OnEvent(new UpsEvent(UpsEventKind.ShutdownStarting, _ups.Id, _ups.Title, _time.GetUtcNow(), Detail: nameof(ShutdownTrigger.LowBatteryFlag)));
        recorder.OnPowerAction(Notice(PowerActionOutcome.Simulated));

        var open = Assert.Single(recorder.Read(null, null));
        Assert.Equal(OutageEnd.Ongoing, open.EndedBy);
        Assert.Equal(ShutdownTrigger.LowBatteryFlag, open.Countdown);
        Assert.Equal(OutageShutdown.Simulated, open.Shutdown);

        Advance(20);
        Feed(recorder, onBattery, Reading("OL"));
        var outage = Assert.Single(_store.Read());
        Assert.Equal(OutageEnd.PowerRestored, outage.EndedBy);
        Assert.Equal(OutageShutdown.Simulated, outage.Shutdown);
    }

    [Fact]
    public void Real_shutdown_finishes_the_outage_at_once()
    {
        using var recorder = NewRecorder();
        var online = Reading("OL");
        Feed(recorder, null, online);
        Feed(recorder, online, Reading("OB LB", 5));
        Advance(40);
        recorder.OnPowerAction(Notice(PowerActionOutcome.Executing));

        var outage = Assert.Single(_store.Read());
        Assert.Equal(OutageEnd.Shutdown, outage.EndedBy);
        Assert.Equal(OutageShutdown.Executed, outage.Shutdown);
        Assert.Equal(TimeSpan.FromSeconds(40), outage.Duration);
        Assert.False(File.Exists(_store.CurrentPath));
    }

    [Fact]
    public void Outage_cut_short_by_a_crash_is_finished_at_the_next_start()
    {
        var recorder = NewRecorder(); // never disposed: the process "dies"
        var online = Reading("OL");
        Feed(recorder, null, online);
        var onBattery = Reading("OB", 90);
        Feed(recorder, online, onBattery);
        Advance(15);
        var lastCheckpoint = _time.GetUtcNow();
        Feed(recorder, onBattery, Reading("OB", 80)); // a new low, and the checkpoint is due
        Advance(5);
        Feed(recorder, onBattery, Reading("OB", 79)); // too soon to write again

        Assert.True(File.Exists(_store.CurrentPath));
        Assert.Empty(_store.Read());

        Advance(3600);
        using var next = NewRecorder();
        var outage = Assert.Single(_store.Read());
        Assert.Equal(OutageEnd.Unknown, outage.EndedBy);
        Assert.Equal(lastCheckpoint, outage.End);
        Assert.Equal(80, outage.LowestCharge);
        Assert.False(File.Exists(_store.CurrentPath));
    }

    [Fact]
    public void Stopping_monitoring_or_removing_the_ups_ends_the_outage()
    {
        using (var recorder = NewRecorder())
        {
            var online = Reading("OL");
            Feed(recorder, null, online);
            Feed(recorder, online, Reading("OB"));
            recorder.OnUpsChanged(new UpsInfo(_ups, MonitorState.Stopped, null, null, null, false, false));

            Feed(recorder, null, online);
            Feed(recorder, online, Reading("OB"));
            recorder.OnReconfigured([Guid.NewGuid()]);

            Feed(recorder, null, online);
            Feed(recorder, online, Reading("OB"));
        } // closing WinNUT-ng

        Assert.Equal([OutageEnd.MonitoringStopped, OutageEnd.MonitoringStopped, OutageEnd.MonitoringStopped],
            _store.Read().Select(r => r.EndedBy));
    }

    [Fact]
    public void Store_reads_a_range_skips_damaged_lines_and_drops_old_outages()
    {
        var now = _time.GetUtcNow();
        Outage(now.AddDays(-6 * 365));
        Outage(now.AddDays(-40));
        File.AppendAllText(_store.HistoryPath, "{not json\n\n");
        Outage(now.AddDays(-2));

        Assert.Equal(3, _store.Read().Count);
        Assert.Single(_store.Read(now.AddDays(-30), null));
        Assert.Single(_store.Read(now.AddDays(-50), now.AddDays(-30)));

        Assert.Equal(1, _store.Trim(now));
        Assert.Equal(2, _store.Read().Count);
        Assert.Equal(0, _store.Trim(now));
    }

    [Fact]
    public void Csv_uses_local_iso_times_and_invariant_numbers()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test");
        var start = _time.GetUtcNow();
        var finished = new OutageRecord
        {
            Ups = "Office, rack 2",
            UpsId = "ups@nas:3493",
            Start = start,
            End = start.AddSeconds(95.4),
            LowestCharge = 61.5,
            LowestRuntimeSeconds = 1234.6,
            Countdown = ShutdownTrigger.ChargeBelowThreshold,
            Shutdown = OutageShutdown.Simulated,
            EndedBy = OutageEnd.PowerRestored,
            Notes = OutageNotes.StartedBeforeMonitoring | OutageNotes.EndApproximate,
            StartCharge = 98,
            StartChargeTime = start,
            EndCharge = 80,
            EndChargeTime = start.AddSeconds(90),
            AverageLoad = 33.333,
            LoadReadings = 9,
        };
        var ongoing = new OutageRecord { Ups = "Lab", Start = start, EndedBy = OutageEnd.Ongoing };

        var lines = OutageCsv.Write([finished, ongoing], zone).Split("\r\n");

        Assert.Equal(OutageCsv.Header, lines[0]);
        Assert.Equal("\"Office, rack 2\",ups@nas:3493,2026-12-01T14:00:00+02:00,2026-12-01T14:01:35+02:00,95,61.5,1235,"
            + "ChargeBelowThreshold,Simulated,PowerRestored,\"StartedBeforeMonitoring, EndApproximate\",98,80,33.3,12", lines[1]);
        Assert.Equal("Lab,,2026-12-01T14:00:00+02:00,,,,,,,Ongoing,,,,,", lines[2]);
        Assert.Equal(string.Empty, lines[3]);
    }

    private void Outage(DateTimeOffset start) => _store.Append(new OutageRecord
    {
        ProfileId = _ups.Id,
        Ups = _ups.Title,
        Start = start,
        End = start.AddMinutes(3),
        EndedBy = OutageEnd.PowerRestored,
        Updated = start.AddMinutes(3),
    });

    private PowerActionNotice Notice(PowerActionOutcome outcome) => new(
        new PendingShutdown(_ups.Id, _ups.Title, ShutdownTrigger.LowBatteryFlag, _time.GetUtcNow(), _time.GetUtcNow(), false),
        PowerAction.Shutdown,
        outcome);
}
