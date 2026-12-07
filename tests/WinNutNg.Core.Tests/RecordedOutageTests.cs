using Microsoft.Extensions.Time.Testing;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;
using WinNutNg.Testing;

namespace WinNutNg.Core.Tests;

/// <summary>
/// Outages recorded from real UPSes (tests/nut), replayed reading by reading. The real-server tests play the same
/// files through dummy-ups and a real upsd.
/// </summary>
public class RecordedOutageTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-06T21:06:34-08:00", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void The_office_ups_reads_as_one_outage_with_power_restored_while_it_reports_calibrating()
    {
        var steps = DummyUpsFile.Load("office-outage.seq").Steps;
        var events = new List<string>();
        UpsSnapshot? previous = null;
        var time = Start;

        foreach (var step in steps)
        {
            var snapshot = UpsSnapshot.FromVariables("office", step.Variables, time);
            events.AddRange(UpsEventDetector.Detect(previous, snapshot).Select(e => $"{step.Status}: {e}"));
            events.AddRange(UpsEventDetector.DetectCleared(previous, snapshot).Select(e => $"{step.Status}: {e} cleared"));
            previous = snapshot;
            time += step.Wait;
        }

        // One power failure and one return, though the status flickers between OB CHRG and OB CHRG DISCHRG and never
        // says OL. RB comes and goes with winhid's misread bits (nut#3717), so it is reported at the start and again after.
        Assert.Equal(
        [
            "ALARM CAL DISCHRG RB: ReplaceBattery",
            "ALARM OB CHRG RB: OnBattery",
            "OB CHRG: ReplaceBattery cleared",
            "CAL DISCHRG: OnLine",
            "ALARM CAL DISCHRG RB: ReplaceBattery",
        ], events);
    }

    [Fact]
    public void The_office_ups_on_mains_reads_as_online_and_on_battery_as_not()
    {
        foreach (var step in DummyUpsFile.Load("office-outage.seq").Steps)
        {
            var snapshot = UpsSnapshot.FromVariables("office", step.Variables, Start);
            var onBattery = step.Status.Contains("OB", StringComparison.Ordinal);

            Assert.True(snapshot.IsOnline != onBattery, $"{step.Status}: online {snapshot.IsOnline}");
            Assert.Equal(onBattery, snapshot.IsOnBattery);
        }
    }

    [Fact]
    public void A_countdown_started_in_the_office_outage_is_called_off_when_the_power_returns()
    {
        var clock = new FakeTimeProvider(Start);
        // A charge limit that the recorded outage reaches (it fell to 88 %), with a countdown longer than the rest of it.
        var settings = new PowerSettings { BatteryChargeFloorPercent = 90, CountdownSeconds = 600 };
        var ups = new UpsProfile { UpsName = "office", Host = "nut" };
        var log = new List<string>();
        var sut = new ShutdownCoordinator(() => settings, clock);
        sut.CountdownStarted += (_, p) => log.Add($"started:{p.Trigger}");
        sut.CountdownCancelled += (_, c) => log.Add($"cancelled:{c.Reason}");
        sut.ExecuteRequested += (_, _) => log.Add("execute");

        foreach (var step in DummyUpsFile.Load("office-outage.seq").Steps)
        {
            sut.Evaluate(ups, UpsSnapshot.FromVariables("office", step.Variables, clock.GetUtcNow()));
            clock.Advance(step.Wait);
        }

        Assert.Equal(["started:ChargeBelowThreshold", "cancelled:PowerRestored"], log);
        Assert.False(sut.HasExecuted);
    }

    [Fact]
    public void Reads_a_dummy_ups_file_as_dummy_ups_plays_it()
    {
        var steps = DummyUpsFile.Load("office-outage.seq").Steps;

        Assert.Equal(13, steps.Count);
        Assert.Equal("American Power Conversion", steps[0].Variables["device.mfr"]);
        Assert.Equal("ALARM OB CHRG RB", steps[1].Status);
        Assert.Equal("120.0", steps[1].Variables["input.voltage"]); // carried over until a later line changes it
        Assert.Equal("0.0", steps[2].Variables["input.voltage"]);
        Assert.Equal(TimeSpan.FromSeconds(3), steps[0].Wait);
    }
}
