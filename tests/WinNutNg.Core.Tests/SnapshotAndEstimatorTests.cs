using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using NutSharp;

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

    private static UpsSnapshot Snap(PowerOverrides overrides, params (string Key, string Value)[] vars) =>
        UpsSnapshot.FromVariables("ups", vars.ToDictionary(v => v.Key, v => v.Value), DateTimeOffset.UnixEpoch, overrides);

    [Fact]
    public void Your_rated_watts_and_va_replace_the_ups_s_rated_values()
    {
        (string, string)[] vars = [("ups.load", "50"), ("ups.realpower.nominal", "900"), ("ups.power.nominal", "1500")];

        var watts = Snap(new PowerOverrides { NominalWatts = 1000, NominalVa = 2000 }, vars);
        Assert.Equal(500, watts.OutputPower);
        Assert.Equal(PowerMethod.UserNominalRealPowerTimesLoad, watts.PowerMethod);

        var va = Snap(new PowerOverrides { NominalVa = 1500, PowerFactor = 0.6 }, vars);
        Assert.Equal(450, va.OutputPower);
        Assert.Equal(PowerMethod.UserNominalApparentPowerTimesLoad, va.PowerMethod);
    }

    [Fact]
    public void Measured_watts_beat_your_rated_values()
    {
        var s = Snap(new PowerOverrides { NominalWatts = 1000 }, ("ups.load", "50"), ("ups.realpower", "321"));

        Assert.Equal(321, s.OutputPower);
        Assert.Equal(PowerMethod.UpsRealPower, s.PowerMethod);
    }

    [Fact]
    public void Your_power_factor_applies_to_the_ups_s_rated_va()
    {
        var s = Snap(new PowerOverrides { PowerFactor = 0.6 }, ("ups.load", "50"), ("ups.power.nominal", "1500"));

        Assert.Equal(450, s.OutputPower);
        Assert.Equal(PowerMethod.NominalApparentPowerTimesLoad, s.PowerMethod);
    }

    [Theory]
    [InlineData(null, null, 12.5, 45.0)]   // guessed 11.6 to 13.6 V
    [InlineData(10.5, 13.0, 12.0, 60.0)]   // yours
    [InlineData(10.5, null, 12.0, 48.0)]   // yours for empty, the reported 13.6 V (battery.voltage.high) for full
    public void Charge_from_voltage_uses_your_limits_then_the_ups_s_then_a_guess(double? empty, double? full, double volts, double expected)
    {
        var overrides = new PowerOverrides { BatteryVoltageEmpty = empty, BatteryVoltageFull = full };
        var vars = new List<(string, string)> { ("battery.voltage", volts.ToString(System.Globalization.CultureInfo.InvariantCulture)) };
        if (empty is not null && full is null)
        {
            vars.Add(("battery.voltage.low", "11.0"));
            vars.Add(("battery.voltage.high", "13.6"));
        }

        var s = Snap(overrides, [.. vars]);

        Assert.Equal(expected, s.BatteryCharge);
        Assert.True(s.BatteryChargeEstimated);
    }

    [Fact]
    public void A_reported_low_and_high_voltage_pair_replaces_the_guess_but_not_a_nonsense_one()
    {
        Assert.Equal(51, Snap(("battery.voltage", "25.1"), ("battery.voltage.low", "21.0"), ("battery.voltage.high", "29.0")).BatteryCharge);
        Assert.Equal(47, Snap(("battery.voltage", "25.1"), ("battery.voltage.low", "29.0"), ("battery.voltage.high", "21.0")).BatteryCharge); // 23.2 to 27.2 V
    }

    [Fact]
    public void Nonsense_overrides_are_dropped_and_an_empty_set_is_removed()
    {
        var settings = new AppSettings
        {
            Ups =
            [
                new UpsProfile { Power = new PowerOverrides { NominalWatts = -5, PowerFactor = 1.5, BatteryVoltageEmpty = 13, BatteryVoltageFull = 12 } },
                new UpsProfile { Power = new PowerOverrides { NominalVa = 1500, PowerFactor = 0.9 } },
            ],
        }.Normalize();

        Assert.Null(settings.Ups[0].Power);
        Assert.Equal(1500, settings.Ups[1].Power!.NominalVa);
        Assert.Equal(0.9, settings.Ups[1].Power!.PowerFactor);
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
    public void Calibrating_without_on_battery_counts_as_mains_power()
    {
        // An APC Back-UPS behind NUT's onlinedischarge_calibration: CAL in place of OL, before and after an outage.
        var before = Snap(("ups.status", "ALARM CAL DISCHRG RB"));
        var onBattery = Snap(("ups.status", "OB CHRG"));
        var back = Snap(("ups.status", "CAL DISCHRG"));

        Assert.True(before.IsOnline);
        Assert.False(onBattery.IsOnline);
        Assert.True(back.IsOnline);
        Assert.False(Snap(("ups.status", "OB CAL DISCHRG")).IsOnline);
        Assert.False(Snap(("ups.status", "DISCHRG")).IsOnline);

        Assert.Equal([UpsEventKind.OnBattery], UpsEventDetector.Detect(before, onBattery));
        Assert.Equal([UpsEventKind.OnLine], UpsEventDetector.Detect(onBattery, back));
        Assert.Empty(UpsEventDetector.Detect(back, Snap(("ups.status", "OL CHRG"))));
        Assert.Empty(UpsEventDetector.Detect(before, back));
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
