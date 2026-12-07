using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WinNutNg.Core.Engine;
using WinNutNg.Core.History;
using WinNutNg.Core.Integrations;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Tests;

/// <summary>3.8: energy per day, the battery's age and reminder, and how the charge falls from outage to outage.</summary>
public sealed class BatteryAndEnergyTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 6);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "winnutng-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-06T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly UpsProfile _ups = new() { DisplayName = "Office", UpsName = "ups", Host = "nas" };

    public BatteryAndEnergyTests() => _time.SetLocalTimeZone(TimeZoneInfo.Utc);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private string EnergyPath => Path.Combine(_directory, EnergyMeter.FileName);

    private UpsInfo Info(Dictionary<string, string> variables, MonitorState state = MonitorState.Connected, bool stale = false) =>
        new(_ups, state, UpsSnapshot.FromVariables("ups", variables, _time.GetUtcNow()) with { IsStale = stale }, null, null, false, false);

    private static Dictionary<string, string> Watts(double watts) =>
        new() { ["ups.status"] = "OL", ["ups.realpower"] = watts.ToString(CultureInfo.InvariantCulture) };

    private static Dictionary<string, string> Load(double load) =>
        new() { ["ups.status"] = "OL", ["ups.load"] = load.ToString(CultureInfo.InvariantCulture), ["ups.realpower.nominal"] = "1000" };

    [Fact]
    public void Energy_is_the_average_watts_times_the_time_between_readings()
    {
        using var meter = new EnergyMeter(_time, EnergyPath, NullLogger.Instance);
        meter.OnUpsChanged(Info(Watts(100)));
        _time.Advance(TimeSpan.FromMinutes(1));
        meter.OnUpsChanged(Info(Watts(300)));
        _time.Advance(TimeSpan.FromMinutes(1));
        meter.OnUpsChanged(Info(Watts(300)));

        // (100 + 300) / 2 W for a minute, then 300 W for a minute: 3.33 + 5 Wh.
        var day = Assert.Single(meter.Read(Today));
        Assert.Equal(Today, day.Day);
        Assert.Equal(25.0 / 3, day.WattHours, 6);
        Assert.False(day.Estimated);
        Assert.Equal(25.0 / 3, meter.Total(_ups.Id)!.Value, 6);
        Assert.Null(meter.Total(Guid.NewGuid()));
    }

    [Fact]
    public void Nothing_is_counted_across_a_gap_a_stale_reading_or_a_lost_connection()
    {
        using var meter = new EnergyMeter(_time, null, NullLogger.Instance);
        meter.OnUpsChanged(Info(Watts(600)));
        _time.Advance(TimeSpan.FromMinutes(3));
        meter.OnUpsChanged(Info(Watts(600)));
        Assert.Empty(meter.Read(Today));

        _time.Advance(TimeSpan.FromSeconds(10));
        meter.OnUpsChanged(Info(Watts(600), stale: true));
        _time.Advance(TimeSpan.FromSeconds(10));
        meter.OnUpsChanged(Info(Watts(600)));
        Assert.Empty(meter.Read(Today));

        _time.Advance(TimeSpan.FromSeconds(10));
        meter.OnUpsChanged(Info(Watts(600), MonitorState.Reconnecting));
        _time.Advance(TimeSpan.FromSeconds(10));
        meter.OnUpsChanged(Info(Watts(600)));
        Assert.Empty(meter.Read(Today));

        _time.Advance(TimeSpan.FromSeconds(6));
        meter.OnUpsChanged(Info(Watts(600)));
        Assert.Equal(1, Assert.Single(meter.Read(Today)).WattHours, 6);
    }

    [Fact]
    public void Watts_worked_out_from_the_load_mark_the_day_estimated()
    {
        using var meter = new EnergyMeter(_time, null, NullLogger.Instance);
        meter.OnUpsChanged(Info(Load(20)));
        _time.Advance(TimeSpan.FromMinutes(1));
        meter.OnUpsChanged(Info(Load(20)));

        var day = Assert.Single(meter.Read(Today));
        Assert.True(day.Estimated);
        Assert.Equal(200.0 / 60, day.WattHours, 6);
    }

    [Fact]
    public void Days_are_local_and_the_counts_survive_a_restart()
    {
        _time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("plus14", TimeSpan.FromHours(14), "plus14", "plus14"));
        using (var meter = new EnergyMeter(_time, EnergyPath, NullLogger.Instance))
        {
            meter.OnUpsChanged(Info(Watts(60)));
            _time.Advance(TimeSpan.FromMinutes(1));
            meter.OnUpsChanged(Info(Watts(60)));
        }

        // 10:00 UTC is already the next day at UTC+14.
        using var again = new EnergyMeter(_time, EnergyPath, NullLogger.Instance);
        var day = Assert.Single(again.Read(Today));
        Assert.Equal(Today.AddDays(1), day.Day);
        Assert.Equal(1, day.WattHours, 6);
        Assert.Equal(1, again.Total(_ups.Id)!.Value, 6);
    }

    [Fact]
    public void A_damaged_energy_file_starts_afresh()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(EnergyPath, "{ not json");
        using var meter = new EnergyMeter(_time, EnergyPath, NullLogger.Instance);
        Assert.Empty(meter.Read(DateOnly.MinValue));
    }

    [Theory]
    [InlineData("2024/05/14", 2024, 5, 14)]
    [InlineData("2024-05-14", 2024, 5, 14)]
    [InlineData("05/14/24", 2024, 5, 14)]
    [InlineData("05/14/2024", 2024, 5, 14)]
    [InlineData("20240514", 2024, 5, 14)]
    [InlineData(" 2024.05.14 ", 2024, 5, 14)]
    public void Battery_dates_are_read_as_upses_report_them(string text, int year, int month, int day) =>
        Assert.Equal(new DateOnly(year, month, day), BatteryHealth.ParseDate(text, Today));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not set")]
    [InlineData("1980/00/00")]
    [InlineData("1980/01/01")]
    [InlineData("2030/01/01")]
    public void Placeholders_and_impossible_battery_dates_are_ignored(string? text) => Assert.Null(BatteryHealth.ParseDate(text, Today));

    [Fact]
    public void A_battery_date_earlier_than_the_ups_or_apcs_unset_date_is_passed_over()
    {
        // An APC Back-UPS that nobody set: battery.date is 2001/09/25 whatever the battery's age.
        var apc = new Dictionary<string, string>
        {
            ["battery.date"] = "2001/09/25", ["battery.mfr.date"] = "2024/10/08", ["ups.mfr.date"] = "2024/10/08",
        };
        Assert.Equal(new BatteryDate(new DateOnly(2024, 10, 8), BatteryDateSource.Manufactured), BatteryHealth.DateOf(_ups, apc, Today));
        Assert.Null(BatteryHealth.DateOf(_ups, new Dictionary<string, string> { ["battery.date"] = "2001/09/25" }, Today));

        var beforeTheUps = new Dictionary<string, string> { ["battery.date"] = "2019/01/01", ["ups.mfr.date"] = "2021/06/01" };
        Assert.Null(BatteryHealth.DateOf(_ups, beforeTheUps, Today));
        var beforeTheBattery = new Dictionary<string, string> { ["battery.date"] = "2022/01/01", ["battery.mfr.date"] = "2022/03/01" };
        Assert.Equal(BatteryDateSource.Manufactured, BatteryHealth.DateOf(_ups, beforeTheBattery, Today)!.Source);

        // A real date, set when the battery was changed: later than both.
        apc["battery.date"] = "2025/02/14";
        Assert.Equal(new BatteryDate(new DateOnly(2025, 2, 14), BatteryDateSource.Ups), BatteryHealth.DateOf(_ups, apc, Today));
        apc["battery.date"] = "2024/10/08";
        Assert.Equal(BatteryDateSource.Ups, BatteryHealth.DateOf(_ups, apc, Today)!.Source);
    }

    [Fact]
    public void Replace_battery_is_news_once_until_the_flag_goes_away_even_after_a_restart()
    {
        var path = Path.Combine(_directory, ReplaceBatteryMemory.FileName);
        var memory = new ReplaceBatteryMemory(path, NullLogger.Instance);
        Assert.True(memory.Report(_ups.Id));
        Assert.False(memory.Report(_ups.Id));
        Assert.True(memory.Report(Guid.NewGuid()));

        memory = new ReplaceBatteryMemory(path, NullLogger.Instance);
        Assert.False(memory.Report(_ups.Id));
        memory.Forget(_ups.Id);
        memory = new ReplaceBatteryMemory(path, NullLogger.Instance);
        Assert.True(memory.Report(_ups.Id));

        File.WriteAllText(path, "{ damaged");
        Assert.True(new ReplaceBatteryMemory(path, NullLogger.Instance).Report(_ups.Id));
    }

    [Fact]
    public void The_entered_date_wins_then_the_battery_date_then_the_manufacturing_date()
    {
        var both = new Dictionary<string, string> { ["battery.date"] = "2023/03/01", ["battery.mfr.date"] = "2022/11/20" };
        Assert.Equal(new BatteryDate(new DateOnly(2023, 3, 1), BatteryDateSource.Ups), BatteryHealth.DateOf(_ups, both, Today));
        Assert.Equal(new BatteryDate(new DateOnly(2022, 11, 20), BatteryDateSource.Manufactured),
            BatteryHealth.DateOf(_ups, new Dictionary<string, string> { ["battery.mfr.date"] = "2022/11/20" }, Today));
        Assert.Null(BatteryHealth.DateOf(_ups, null, Today));

        _ups.BatteryDate = new DateOnly(2025, 1, 10);
        var entered = BatteryHealth.DateOf(_ups, both, Today)!;
        Assert.Equal(BatteryDateSource.User, entered.Source);
        Assert.Equal(22, entered.MonthsOld(Today));
        Assert.Equal(new DateOnly(2029, 1, 10), entered.ReplaceBy(4));
        Assert.Null(entered.ReplaceBy(0));
    }

    [Fact]
    public void The_reminder_comes_once_then_every_30_days_and_again_for_a_new_date()
    {
        var path = Path.Combine(_directory, BatteryReminder.FileName);
        var variables = new Dictionary<string, string> { ["battery.date"] = "2022/10/01" };
        _ups.BatteryReplaceYears = 5;
        var reminder = new BatteryReminder(_time, path, NullLogger.Instance);
        Assert.Null(reminder.Check(_ups, variables)); // 4 years old.

        _ups.BatteryReplaceYears = 4; // A change is looked at at once.
        Assert.Equal(new DateOnly(2022, 10, 1), reminder.Check(_ups, variables)?.Date);
        _time.Advance(TimeSpan.FromHours(2));
        Assert.Null(reminder.Check(_ups, variables));

        // Nor after a restart.
        reminder = new BatteryReminder(_time, path, NullLogger.Instance);
        Assert.Null(reminder.Check(_ups, variables));

        _time.Advance(BatteryReminder.Every);
        Assert.NotNull(reminder.Check(_ups, variables));

        // A new battery entered: not due. One entered as old as the reminder age: due at once.
        _ups.BatteryDate = new DateOnly(2026, 11, 1);
        Assert.Null(reminder.Check(_ups, variables));
        _ups.BatteryDate = new DateOnly(2020, 1, 1);
        Assert.Equal(BatteryDateSource.User, reminder.Check(_ups, variables)?.Source);

        _ups.BatteryReplaceYears = 0;
        _time.Advance(TimeSpan.FromDays(60));
        Assert.Null(reminder.Check(_ups, variables));
    }

    private OutageRecord Outage(DateTimeOffset start, double startCharge, double endCharge, double minutes, double load) => new()
    {
        ProfileId = _ups.Id,
        Start = start,
        End = start.AddMinutes(minutes),
        StartCharge = startCharge,
        StartChargeTime = start,
        EndCharge = endCharge,
        EndChargeTime = start.AddMinutes(minutes),
        AverageLoad = load,
        LoadReadings = 10,
    };

    [Fact]
    public void Only_outages_long_and_deep_enough_say_something_about_the_battery()
    {
        var start = _time.GetUtcNow();
        Assert.True(BatteryHealth.IsTelling(Outage(start, 100, 90, 5, 30)));
        Assert.False(BatteryHealth.IsTelling(Outage(start, 100, 99, 5, 30)));  // Hardly fell.
        Assert.False(BatteryHealth.IsTelling(Outage(start, 100, 90, 2, 30)));  // Too short.
        Assert.False(BatteryHealth.IsTelling(Outage(start, 60, 50, 5, 30)));   // Started half empty.
        Assert.False(BatteryHealth.IsTelling(Outage(start, 100, 90, 5, 2)));   // Nearly no load.
        Assert.False(BatteryHealth.IsTelling(new OutageRecord { ProfileId = _ups.Id, Start = start }));
        Assert.Equal(2, Outage(start, 100, 90, 5, 30).ChargeFallPerMinute!.Value, 6);
    }

    [Fact]
    public void The_latest_outage_is_compared_with_the_earliest_at_a_similar_load_a_month_before()
    {
        var now = _time.GetUtcNow();
        var outages = new List<OutageRecord>
        {
            Outage(now.AddDays(-200), 100, 90, 10, 60),  // Load too different.
            Outage(now.AddDays(-120), 100, 90, 10, 32),  // 1 % a minute.
            Outage(now.AddDays(-60), 100, 85, 10, 28),
            Outage(now.AddDays(-10), 100, 90, 4, 30),    // Too close to the latest.
            Outage(now, 100, 80, 10, 30) with { ProfileId = Guid.NewGuid() }, // Another UPS.
            Outage(now.AddDays(-1), 100, 85, 10, 30),   // 1.5 % a minute.
        };

        var comparison = BatteryHealth.CompareDrain(outages, _ups.Id)!;
        Assert.Equal(now.AddDays(-120), comparison.Earlier.Start);
        Assert.Equal(now.AddDays(-1), comparison.Latest.Start);
        Assert.Equal(1.5, comparison.Ratio, 6);

        Assert.Null(BatteryHealth.CompareDrain(outages.Take(1), _ups.Id));
        Assert.Null(BatteryHealth.CompareDrain([outages[3], outages[5]], _ups.Id));
        Assert.True(BatteryHealth.SimilarLoad(40, 49));
        Assert.False(BatteryHealth.SimilarLoad(10, 20));
    }

    [Fact]
    public void An_outage_keeps_the_reported_charge_at_both_ends_and_the_average_load()
    {
        using var recorder = new OutageRecorder(new HistoryStore(_directory), _time, NullLogger.Instance);
        UpsSnapshot Reading(string status, double charge, double load, bool estimated = false) =>
            UpsSnapshot.FromVariables("ups", new Dictionary<string, string>
            {
                ["ups.status"] = status,
                ["battery.charge"] = charge.ToString(CultureInfo.InvariantCulture),
                ["ups.load"] = load.ToString(CultureInfo.InvariantCulture),
            }, _time.GetUtcNow()) with { BatteryChargeEstimated = estimated };

        void Feed(UpsSnapshot s) => recorder.OnUpsChanged(new UpsInfo(_ups, MonitorState.Connected, s, null, null, false, false));

        Feed(Reading("OL", 100, 20));
        var start = Reading("OB", 99, 30);
        Feed(start);
        recorder.OnEvent(new UpsEvent(UpsEventKind.OnBattery, _ups.Id, _ups.Title, _time.GetUtcNow(), start));
        _time.Advance(TimeSpan.FromMinutes(2));
        Feed(Reading("OB", 95, 40));
        _time.Advance(TimeSpan.FromMinutes(2));
        Feed(Reading("OB", 50, 50, estimated: true)); // An estimate doesn't move the end.
        Feed(Reading("OL", 91, 10));

        var outage = Assert.Single(recorder.Read(null, null));
        Assert.Equal(99, outage.StartCharge);
        Assert.Equal(95, outage.EndCharge);
        Assert.Equal(TimeSpan.FromMinutes(2), outage.EndChargeTime - outage.StartChargeTime);
        Assert.Equal(2, outage.ChargeFallPerMinute!.Value, 6);
        Assert.Equal(40, outage.AverageLoad!.Value, 6); // 30, 40 and 50 on battery; the reading on mains doesn't count.
        Assert.Equal(3, outage.LoadReadings);
    }

    [Fact]
    public void Energy_goes_to_home_assistant_as_a_growing_total_and_to_prometheus_as_a_counter()
    {
        var snapshot = UpsSnapshot.FromVariables("ups", Watts(250), _time.GetUtcNow());
        var report = new UpsReport(_ups, "office", MonitorState.Connected, snapshot, null, null, 12_345.6);
        var state = new IntegrationState([report], new ComputerReport(ComputerState.Idle, PowerAction.Shutdown, null, null), _time.GetUtcNow());

        var values = JsonDocument.Parse(MqttPayloads.Ups(report)).RootElement;
        Assert.Equal(12.346, values.GetProperty("energy").GetDouble());
        var topics = new MqttTopics("winnut-ng", "pc", "homeassistant");
        var (_, _, config) = Assert.Single(MqttPayloads.UpsDiscovery(report, topics, "test"), d => d.Key == "energy");
        var discovery = JsonDocument.Parse(config).RootElement;
        Assert.Equal("energy", discovery.GetProperty("device_class").GetString());
        Assert.Equal("total_increasing", discovery.GetProperty("state_class").GetString());
        Assert.Equal("kWh", discovery.GetProperty("unit_of_measurement").GetString());
        Assert.DoesNotContain(MqttPayloads.UpsDiscovery(report with { EnergyWattHours = null }, topics, "test"), d => d.Key == "energy");

        var text = MetricsFormatter.Format(state, "test", "pc");
        Assert.Contains("# TYPE winnutng_ups_energy_joules_total counter\n", text, StringComparison.Ordinal);
        Assert.Contains("winnutng_ups_energy_joules_total{ups=\"ups\",server=\"nas:3493\",name=\"Office\"} 44444160\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE winnutng_ups_connected gauge\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_keep_the_battery_and_energy_values_in_range()
    {
        var settings = new AppSettings
        {
            Ups = [new UpsProfile { BatteryReplaceYears = 99 }],
            Display = new DisplaySettings { EnergyPrice = -1, EnergyCurrency = "  EUR-and-more  " },
        }.Normalize();
        Assert.Equal(20, settings.Ups[0].BatteryReplaceYears);
        Assert.Null(settings.Display.EnergyPrice);
        Assert.Equal("EUR-and-", settings.Display.EnergyCurrency);

        var json = JsonSerializer.Serialize(new UpsProfile { BatteryDate = new DateOnly(2024, 5, 14) }, SettingsStore.JsonOptions);
        Assert.Equal(new DateOnly(2024, 5, 14), JsonSerializer.Deserialize<UpsProfile>(json, SettingsStore.JsonOptions)!.BatteryDate);
    }
}
