using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.History;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.Tests;

public sealed class ChartAndEventLogTests : IDisposable
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-01T23:58:00Z", CultureInfo.InvariantCulture);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "winnutng-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(Start);
    private readonly UpsProfile _ups = new() { DisplayName = "Office", UpsName = "ups", Host = "nas", Port = 3493 };

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private UpsInfo Info(string status, double? charge = 100, MonitorState state = MonitorState.Connected, bool stale = false) =>
        new(_ups, state, ShutdownPolicyTests.Snap(status, charge, 1800) with { Timestamp = _time.GetUtcNow(), IsStale = stale },
            null, null, false, false);

    [Fact]
    public void A_sample_survives_its_line()
    {
        var sample = new Sample(Start, true, 87.5, 1234, 41, 229.9, 230.1, 512.25, 27.3);
        Assert.Equal(sample, Sample.Parse(sample.ToLine()));

        var sparse = new Sample(Start, false, Charge: 50);
        Assert.Equal("1796169480,0,50,,,,,,", sparse.ToLine());
        Assert.Equal(sparse, Sample.Parse(sparse.ToLine()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc,0")]
    [InlineData("1796169480,2,50")]
    [InlineData("1796169480")]
    public void Unreadable_sample_lines_are_skipped(string line) => Assert.Null(Sample.Parse(line));

    [Fact]
    public void Old_lines_with_fewer_fields_still_read()
    {
        var s = Sample.Parse("1796169480,1,50,600");
        Assert.NotNull(s);
        Assert.Equal(600, s.RuntimeSeconds);
        Assert.Null(s.Load);
    }

    [Fact]
    public void Buckets_average_and_keep_the_outage_and_the_gaps()
    {
        var from = Start;
        List<Sample> samples =
        [
            new(from.AddSeconds(10), false, 100, Load: 40),
            new(from.AddSeconds(70), false, 100, Load: 50),
            new(from.AddSeconds(130), true, 90, Load: 60),
            new(from.AddSeconds(140), false, 92, Load: 30),

            // Nothing for an hour.
            new(from.AddHours(1).AddSeconds(5), false, 95, Load: 30),
        ];

        // Two hours in 60 points: two-minute buckets.
        var series = Sample.Bucket(samples, from, from.AddHours(2), 60, TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromMinutes(2), series.Resolution);
        Assert.Equal(3, series.Samples.Count);
        Assert.Equal(45, series.Samples[0].Load);
        Assert.False(series.Samples[0].OnBattery);
        Assert.True(series.Samples[1].OnBattery);
        Assert.Equal(91, series.Samples[1].Charge);
        Assert.False(series.IsGap(series.Samples[0], series.Samples[1]));
        Assert.True(series.IsGap(series.Samples[1], series.Samples[2]));

        // A lone sample keeps its own time.
        Assert.Equal(from.AddHours(1).AddSeconds(5), series.Samples[2].Time);

        // The time on battery comes from the raw samples: 10 s, not a whole two-minute bucket.
        Assert.Equal(1, series.Outages);
        Assert.Equal(TimeSpan.FromSeconds(10), series.TimeOnBattery);
    }

    [Fact]
    public void Buckets_are_never_finer_than_the_sampling()
    {
        var series = Sample.Bucket([], Start, Start.AddMinutes(30), 1000, TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromMinutes(1), series.Resolution);
        Assert.Empty(series.Samples);
    }

    [Fact]
    public void Recorder_writes_a_sample_a_minute_on_mains_and_every_ten_seconds_on_battery()
    {
        var recorder = new SampleRecorder(new SampleStore(_directory), _time, NullLogger.Instance);
        for (var i = 0; i < 24; i++)
        {
            // Two minutes of readings every 5 s on mains.
            recorder.OnUpsChanged(Info("OL"));
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        recorder.OnUpsChanged(Info("OB DISCHRG", 99)); // At once, though the last sample is only 5 s old.
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            recorder.OnUpsChanged(Info("OB DISCHRG", 98));
        }

        // Neither stale nor disconnected readings count.
        _time.Advance(TimeSpan.FromSeconds(30));
        recorder.OnUpsChanged(Info("OB DISCHRG", 50, stale: true));
        recorder.OnUpsChanged(Info("OB DISCHRG", 50, MonitorState.Reconnecting));

        var raw = new SampleStore(_directory).Read(_ups.Id, Start, _time.GetUtcNow().AddSeconds(1));
        Assert.Equal(2 + 1 + 3, raw.Count);
        Assert.Equal([false, false, true, true, true, true], raw.Select(s => s.OnBattery));
        Assert.DoesNotContain(raw, s => s.Charge == 50);

        // The readings crossed midnight UTC: two day files, read as one.
        Assert.True(File.Exists(new SampleStore(_directory).FileFor(_ups.Id, new DateOnly(2026, 12, 1))));
        Assert.True(File.Exists(new SampleStore(_directory).FileFor(_ups.Id, new DateOnly(2026, 12, 2))));

        var series = recorder.Read(_ups.Id, Start, _time.GetUtcNow().AddSeconds(1), 1000);
        Assert.Equal(TimeSpan.FromMinutes(1), series.Resolution);
        Assert.Contains(series.Samples, s => s.OnBattery);
    }

    [Fact]
    public void Store_drops_old_days_and_the_oldest_when_too_large()
    {
        var store = new SampleStore(_directory);
        var other = Guid.NewGuid();
        for (var d = 0; d < 40; d++)
        {
            store.Append(_ups.Id, new Sample(Start.AddDays(-d), false, 100));
        }

        store.Append(other, new Sample(Start.AddDays(-39), false, 100));

        Assert.Equal(5, store.Trim(Start));
        Assert.Empty(store.Read(_ups.Id, Start.AddDays(-40), Start.AddDays(-35)));
        Assert.Equal(36, store.Read(_ups.Id, Start.AddDays(-40), Start.AddDays(1)).Count);

        // The other UPS's only day was too old: its folder goes too.
        Assert.False(Directory.Exists(Path.Combine(store.Root, other.ToString("N"))));

        // Over the size limit, the oldest days go first.
        var oneFile = new FileInfo(store.FileFor(_ups.Id, DateOnly.FromDateTime(Start.UtcDateTime))).Length;
        Assert.Equal(26, store.Trim(Start, maxBytes: oneFile * 10));
        Assert.Equal(10, store.Read(_ups.Id, Start.AddDays(-40), Start.AddDays(1)).Count);
        Assert.Single(store.Read(_ups.Id, Start.AddMinutes(-1), Start.AddMinutes(1)));
    }

    [Fact]
    public void Journal_keeps_events_and_reads_them_back()
    {
        var journal = new EventJournal(_directory, _time, NullLogger.Instance);
        var snapshot = ShutdownPolicyTests.Snap("OB DISCHRG", 64, 600);
        journal.Add(EventRecord.Of(new UpsEvent(UpsEventKind.OnBattery, _ups.Id, "Office", _time.GetUtcNow(), snapshot)));
        _time.Advance(TimeSpan.FromMinutes(1));
        journal.Add(EventRecord.Of(new ActionNotice(Guid.NewGuid(), "Tell me", UpsEventKind.OnBattery, "Office", ActionOutcome.Failed,
            "exit code 2\nlots of output", _ups.Id), _time.GetUtcNow()));
        _time.Advance(TimeSpan.FromMinutes(1));
        var pending = new PendingShutdown(_ups.Id, "Office", ShutdownTrigger.LowBatteryFlag, _time.GetUtcNow(), _time.GetUtcNow(), false);
        journal.Add(EventRecord.Of(new PowerActionNotice(pending, PowerAction.Hibernate, PowerActionOutcome.ShuttingDownInstead, "off"),
            _time.GetUtcNow()));

        var all = new EventJournal(_directory, _time, NullLogger.Instance).Read();
        Assert.Equal(3, all.Count);
        var e = all[0].ToUpsEvent();
        Assert.NotNull(e);
        Assert.Equal(UpsEventKind.OnBattery, e.Kind);
        Assert.Equal(64, e.Snapshot?.BatteryCharge);
        Assert.Equal(TimeSpan.FromSeconds(600), e.Snapshot?.BatteryRuntime);
        Assert.Equal(ActionOutcome.Failed, all[1].ActionOutcome);
        Assert.Equal("exit code 2", all[1].Detail);
        Assert.Equal(_ups.Id, all[1].ProfileId);
        Assert.Null(all[1].ToUpsEvent());
        Assert.Equal(PowerAction.Hibernate, all[2].PowerAction);
        Assert.Equal(PowerActionOutcome.ShuttingDownInstead, all[2].PowerOutcome);

        Assert.Equal(2, journal.Read(from: Start.AddSeconds(30)).Count);
        Assert.Single(journal.Read(to: Start.AddSeconds(30)));
    }

    [Fact]
    public void Journal_skips_lines_it_cannot_read_and_trims_to_size()
    {
        Directory.CreateDirectory(_directory);
        var journal = new EventJournal(_directory, _time, NullLogger.Instance, maxBytes: 4000);
        File.WriteAllText(journal.Path, "not json\n{\"time\":\"2026-12-01T00:00:00Z\",\"ups\":\"x\",\"event\":\"FromTheFuture\"}\n");
        for (var i = 0; i < 100; i++)
        {
            journal.Add(EventRecord.Of(new UpsEvent(UpsEventKind.ConnectionLost, _ups.Id, "Office", _time.GetUtcNow(), null, $"drop {i}")));
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        var kept = journal.Read();
        Assert.True(new FileInfo(journal.Path).Length <= 4000);
        Assert.InRange(kept.Count, 10, 99);
        Assert.Equal("drop 99", kept[^1].Detail);
    }

    [Fact]
    public void Journal_drops_records_past_a_year()
    {
        var journal = new EventJournal(_directory, _time, NullLogger.Instance);
        journal.Add(EventRecord.Of(new UpsEvent(UpsEventKind.OnBattery, _ups.Id, "Office", _time.GetUtcNow())));
        _time.Advance(TimeSpan.FromDays(366));
        journal.Add(EventRecord.Of(new UpsEvent(UpsEventKind.OnLine, _ups.Id, "Office", _time.GetUtcNow())));

        Assert.Equal([UpsEventKind.OnLine], journal.Read().Select(r => r.Event));
    }
}
