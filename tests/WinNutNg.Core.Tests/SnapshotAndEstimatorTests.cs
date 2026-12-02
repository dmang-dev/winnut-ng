using WinNutNg.Core.Monitoring;
using WinNutNg.Nut;

namespace WinNutNg.Core.Tests;

public class SnapshotAndEstimatorTests
{
    private static UpsSnapshot Snap(params (string Key, string Value)[] vars) =>
        UpsSnapshot.FromVariables("ups", vars.ToDictionary(v => v.Key, v => v.Value), DateTimeOffset.UnixEpoch);

    [Fact]
    public void Reads_well_known_values_with_device_fallbacks()
    {
        var s = Snap(
            ("device.mfr", "Eaton"), ("device.model", "5E 1100i"), ("ups.serial", "G123"),
            ("ups.status", "OL CHRG"), ("battery.charge", "87"), ("battery.runtime", "1500"),
            ("input.voltage", "229.5"), ("input.frequency", "49.9"), ("output.voltage", "230"),
            ("ups.load", "40"), ("battery.voltage", "13.4"));

        Assert.Equal("Eaton", s.Manufacturer);
        Assert.Equal("5E 1100i", s.Model);
        Assert.Equal("G123", s.Serial);
        Assert.True(s.IsOnline);
        Assert.Equal(87, s.BatteryCharge);
        Assert.False(s.BatteryChargeEstimated);
        Assert.Equal(TimeSpan.FromSeconds(1500), s.BatteryRuntime);
        Assert.Equal(229.5, s.InputVoltage);
        Assert.Equal(49.9, s.InputFrequency);
    }

    [Fact]
    public void Parses_numbers_with_invariant_culture_regardless_of_thread_culture()
    {
        var original = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            Assert.Equal(229.5, Snap(("input.voltage", "229.5")).InputVoltage);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = original;
        }
    }

    [Fact]
    public void Missing_frequency_stays_missing_instead_of_showing_a_made_up_nominal_value()
    {
        Assert.Null(Snap(("input.voltage", "230"), ("output.frequency.nominal", "50")).InputFrequency);
    }

    [Theory]
    [InlineData(new[] { "output.realpower", "312", "ups.realpower", "999" }, 312.0, PowerMethod.OutputRealPower)]
    [InlineData(new[] { "ups.realpower", "200" }, 200.0, PowerMethod.UpsRealPower)]
    [InlineData(new[] { "ups.realpower.nominal", "900", "ups.load", "25" }, 225.0, PowerMethod.NominalRealPowerTimesLoad)]
    [InlineData(new[] { "ups.power.nominal", "1500", "ups.load", "50" }, 600.0, PowerMethod.NominalApparentPowerTimesLoad)]
    [InlineData(new[] { "input.current.nominal", "5", "input.voltage.nominal", "230", "ups.load", "50" }, 460.0, PowerMethod.NominalInputTimesLoad)]
    [InlineData(new[] { "output.current", "2", "output.voltage", "230" }, 368.0, PowerMethod.OutputCurrentTimesVoltage)]
    [InlineData(new[] { "ups.load", "50" }, null, PowerMethod.Unavailable)]
    public void Picks_the_best_available_power_source(string[] pairs, double? watts, PowerMethod method)
    {
        var vars = Enumerable.Range(0, pairs.Length / 2).ToDictionary(i => pairs[i * 2], i => pairs[(i * 2) + 1]);

        var (w, m) = PowerEstimator.EstimateOutputPower(vars);

        Assert.Equal(method, m);
        Assert.Equal(watts, w is null ? null : Math.Round(w.Value, 1));
    }

    [Theory]
    [InlineData(27.0, 95.0)]   // 2 × 12 V blocks
    [InlineData(13.6, 100.0)]
    [InlineData(11.6, 0.0)]    // below one block → nothing to estimate... handled by caller
    [InlineData(12.0, 20.0)]
    public void Estimates_charge_from_battery_voltage(double volts, double expected)
    {
        Assert.Equal(volts < 12 ? null : expected, PowerEstimator.EstimateChargeFromVoltage(volts));
    }

    [Fact]
    public void Out_of_range_charge_is_replaced_by_voltage_estimate()
    {
        var s = Snap(("battery.charge", "255"), ("battery.voltage", "27.0"));

        Assert.Equal(95, s.BatteryCharge);
        Assert.True(s.BatteryChargeEstimated);
    }

    [Fact]
    public void Estimates_runtime_when_ups_does_not_report_it()
    {
        var s = Snap(("output.voltage", "230"), ("battery.voltage", "24"), ("battery.capacity", "9"),
            ("battery.charge", "100"), ("ups.load", "30"));

        Assert.True(s.BatteryRuntimeEstimated);
        Assert.NotNull(s.BatteryRuntime);
        Assert.InRange(s.BatteryRuntime!.Value.TotalMinutes, 10, 300);
    }

    [Fact]
    public void Detects_power_events_between_snapshots()
    {
        var online = Snap(("ups.status", "OL CHRG"));
        var onBattery = Snap(("ups.status", "OB DISCHRG"));
        var low = Snap(("ups.status", "OB LB"));

        Assert.Empty(UpsEventDetector.Detect(null, online));
        Assert.Equal([UpsEventKind.OnBattery], UpsEventDetector.Detect(online, onBattery));
        Assert.Equal([UpsEventKind.LowBattery], UpsEventDetector.Detect(onBattery, low));
        Assert.Equal([UpsEventKind.OnLine], UpsEventDetector.Detect(low, online));
        Assert.Empty(UpsEventDetector.Detect(online, online with { IsStale = true }));
    }

    [Fact]
    public void Detects_conditions_that_end()
    {
        var onBattery = Snap(("ups.status", "OB DISCHRG"));
        var low = Snap(("ups.status", "OB LB RB"));
        var online = Snap(("ups.status", "OL CHRG RB"));

        Assert.Empty(UpsEventDetector.DetectCleared(null, low));
        Assert.Empty(UpsEventDetector.DetectCleared(onBattery, low));
        Assert.Equal([UpsEventKind.LowBattery], UpsEventDetector.DetectCleared(low, online));
        Assert.Equal([UpsEventKind.ReplaceBattery], UpsEventDetector.DetectCleared(online, Snap(("ups.status", "OL"))));

        // A stale reading says nothing about what ended.
        Assert.Empty(UpsEventDetector.DetectCleared(low, online with { IsStale = true }));
        Assert.Empty(UpsEventDetector.DetectCleared(low with { IsStale = true }, online));
    }

    [Fact]
    public void Unknown_status_tokens_do_not_break_the_snapshot()
    {
        var s = Snap(("ups.status", "OL WAIT"));

        Assert.Equal(UpsStatusCodes.Online, s.Status.Flags);
    }
}

public class ErrorTextTests
{
    private static string Describe(NutErrorCode code, string? username = null) =>
        ErrorText.Describe(new NutException(code, "LIST VAR ups", "ERR " + code), new Settings.UpsProfile { UpsName = "ups", Username = username });

    [Fact]
    public void Access_denied_points_at_the_synology_allow_list()
    {
        Assert.Contains("Permitted DiskStation Devices", Describe(NutErrorCode.AccessDenied), StringComparison.Ordinal);
        Assert.Contains("refused this computer", Describe(NutErrorCode.AccessDenied), StringComparison.Ordinal);

        var withUser = Describe(NutErrorCode.AccessDenied, "monuser");
        Assert.Contains("rejected user 'monuser'", withUser, StringComparison.Ordinal);
        Assert.Contains("Permitted DiskStation Devices", withUser, StringComparison.Ordinal);

        Assert.DoesNotContain("DiskStation", Describe(NutErrorCode.InvalidPassword, "monuser"), StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_ups_suggests_discover()
    {
        Assert.Contains("Discover", Describe(NutErrorCode.UnknownUps), StringComparison.Ordinal);
    }
}
