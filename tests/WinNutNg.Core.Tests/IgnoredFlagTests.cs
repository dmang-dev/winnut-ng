using NutSharp;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Testing;

namespace WinNutNg.Core.Tests;

/// <summary>Status flags a UPS's settings ignore (<see cref="UpsProfile.IgnoredStatusFlags"/>).</summary>
public class IgnoredFlagTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static UpsSnapshot Reading(string status, params (string Name, string Value)[] more)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["ups.status"] = status };
        foreach (var (name, value) in more)
        {
            variables[name] = value;
        }

        return UpsSnapshot.FromVariables("ups", variables, Now);
    }

    [Fact]
    public void Only_flags_that_decide_nothing_can_be_ignored()
    {
        Assert.Equal(UpsStatusCodes.ReplaceBattery | UpsStatusCodes.Alarm, StatusFlagFilter.Parse("OL OB LB FSD CAL RB alarm nonsense"));
        Assert.Equal(UpsStatusCodes.None, StatusFlagFilter.Parse(null));
        Assert.Equal("RB ALARM DISCHRG", StatusFlagFilter.Format(StatusFlagFilter.Parse("DISCHRG ALARM RB OB")));
        Assert.Equal(string.Empty, StatusFlagFilter.Format(UpsStatusCodes.Online | UpsStatusCodes.ForcedShutdown));
    }

    [Fact]
    public void Settings_keep_only_flags_that_can_be_ignored()
    {
        var settings = new AppSettings { Ups = [new UpsProfile { IgnoredStatusFlags = "ob rb  LB alarm" }] };

        settings.Normalize();

        Assert.Equal("RB ALARM", settings.Ups[0].IgnoredStatusFlags);
        Assert.Equal(UpsStatusCodes.ReplaceBattery | UpsStatusCodes.Alarm, settings.Ups[0].IgnoredFlags);
    }

    [Fact]
    public void An_ignored_flag_leaves_the_status_but_not_what_the_ups_sent()
    {
        var reading = Reading("ALARM CAL DISCHRG RB").Ignoring(UpsStatusCodes.ReplaceBattery | UpsStatusCodes.Alarm);

        Assert.Equal(UpsStatusCodes.Calibrating | UpsStatusCodes.Discharging, reading.Status.Flags);
        Assert.Equal(UpsStatusCodes.ReplaceBattery | UpsStatusCodes.Alarm, reading.IgnoredFlags);
        Assert.Equal("ALARM CAL DISCHRG RB", reading.Status.Raw);
        Assert.Equal("ALARM CAL DISCHRG RB", reading.Variables["ups.status"]);
        Assert.True(reading.IsOnline);

        // Ignoring something else replaces what was ignored; a flag the UPS didn't send isn't made up.
        var again = reading.Ignoring(UpsStatusCodes.Alarm | UpsStatusCodes.Overloaded);
        Assert.Equal(UpsStatusCodes.Calibrating | UpsStatusCodes.Discharging | UpsStatusCodes.ReplaceBattery, again.Status.Flags);
        Assert.Equal(UpsStatusCodes.Alarm, again.IgnoredFlags);
        Assert.Equal(reading.Status.Flags | reading.IgnoredFlags, reading.Ignoring(UpsStatusCodes.None).Status.Flags);
    }

    [Fact]
    public void The_office_outage_with_RB_and_ALARM_ignored_is_only_the_power_failing_and_returning()
    {
        var events = new List<string>();
        UpsSnapshot? previous = null;
        foreach (var step in DummyUpsFile.Load("office-outage.seq").Steps)
        {
            var snapshot = UpsSnapshot.FromVariables("office", step.Variables, Now)
                .Ignoring(StatusFlagFilter.Parse("RB ALARM"));
            events.AddRange(UpsEventDetector.Detect(previous, snapshot).Select(e => $"{e}"));
            events.AddRange(UpsEventDetector.DetectCleared(previous, snapshot).Select(e => $"{e} cleared"));
            previous = snapshot;
        }

        Assert.Equal(["OnBattery", "OnLine"], events);
    }

    [Fact]
    public void A_ups_that_says_it_has_no_battery_while_charged_contradicts_itself()
    {
        (string, string)[] office = [("ups.alarm", "No battery installed!"), ("battery.charge", "96")];

        Assert.True(StatusFlagFilter.ContradictsItself(Reading("ALARM CAL DISCHRG RB", office)));
        Assert.True(StatusFlagFilter.ContradictsItself(Reading("ALARM CAL DISCHRG RB", office).Ignoring(UpsStatusCodes.Alarm)));

        // Not once both flags are ignored, nor for a battery that really is empty or missing, nor without the alarm.
        Assert.False(StatusFlagFilter.ContradictsItself(Reading("ALARM CAL DISCHRG RB", office).Ignoring(StatusFlagFilter.Parse("RB ALARM"))));
        Assert.False(StatusFlagFilter.ContradictsItself(Reading("OL ALARM RB", ("ups.alarm", "No battery installed!"), ("battery.charge", "0"))));
        Assert.False(StatusFlagFilter.ContradictsItself(Reading("OL ALARM RB", ("ups.alarm", "No battery installed!"))));
        Assert.False(StatusFlagFilter.ContradictsItself(Reading("OL RB", ("battery.charge", "96"))));
        Assert.False(StatusFlagFilter.ContradictsItself(Reading("OL ALARM", ("ups.alarm", "Overload!"), ("battery.charge", "96"))));
        Assert.False(StatusFlagFilter.ContradictsItself(Reading("ALARM CAL DISCHRG RB", office) with { IsStale = true }));
    }

    [Fact]
    public void Knows_a_ups_read_through_winhid()
    {
        Assert.True(StatusFlagFilter.IsReadThroughWinhid(Reading("OL", ("driver.version.usb", "winhid-0.11 (Windows HID API)"))));
        Assert.True(StatusFlagFilter.IsReadThroughWinhid(Reading("OL", ("driver.flag.winhid", "enabled"))));
        Assert.False(StatusFlagFilter.IsReadThroughWinhid(Reading("OL", ("driver.version.usb", "libusb-1.0.27 (API: 0x100010a)"))));
        Assert.False(StatusFlagFilter.IsReadThroughWinhid(Reading("OL")));
    }
}
