using Microsoft.Extensions.Time.Testing;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.Tests;

public class ShutdownPolicyTests
{
    private static readonly PowerSettings Defaults = new() { BatteryChargeFloorPercent = 30, RuntimeFloorSeconds = 120 };

    internal static UpsSnapshot Snap(string status, double? charge = null, double? runtime = null)
    {
        var vars = new Dictionary<string, string> { ["ups.status"] = status };
        if (charge is not null)
        {
            vars["battery.charge"] = charge.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (runtime is not null)
        {
            vars["battery.runtime"] = runtime.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return UpsSnapshot.FromVariables("ups", vars, DateTimeOffset.UnixEpoch);
    }

    [Theory]
    [InlineData("OL CHRG", 10.0, 30.0, ShutdownTrigger.None)]            // low numbers but on mains: never
    [InlineData("OB DISCHRG", 80.0, 2000.0, ShutdownTrigger.None)]
    [InlineData("OB DISCHRG", 30.0, 2000.0, ShutdownTrigger.ChargeBelowThreshold)]
    [InlineData("OB DISCHRG", 80.0, 120.0, ShutdownTrigger.RuntimeBelowThreshold)]
    [InlineData("OB LB", 80.0, 2000.0, ShutdownTrigger.LowBatteryFlag)]
    [InlineData("OL FSD", 100.0, 3000.0, ShutdownTrigger.ForcedShutdown)] // appeared while watching
    [InlineData("OB", null, null, ShutdownTrigger.None)]                 // nothing to judge by
    [InlineData("OB", 0.0, 0.0, ShutdownTrigger.None)]                   // 0 is not "at or below" a limit that is off
    public void Evaluates_thresholds(string status, double? charge, double? runtime, ShutdownTrigger expected)
    {
        var settings = charge == 0 ? new PowerSettings { BatteryChargeFloorPercent = 0, RuntimeFloorSeconds = 0 } : Defaults;
        Assert.Equal(expected, ShutdownPolicy.Evaluate(Snap(status, charge, runtime), settings));
    }

    [Fact]
    public void Fsd_already_set_on_mains_at_start_is_ignored_until_the_ups_goes_on_battery()
    {
        var leftOver = Snap("OL FSD", 100, 3000) with { ForcedShutdownAtStart = true };
        Assert.Equal(ShutdownTrigger.None, ShutdownPolicy.Evaluate(leftOver, Defaults));

        var onBattery = Snap("OB FSD", 100, 3000) with { ForcedShutdownAtStart = true };
        Assert.Equal(ShutdownTrigger.ForcedShutdown, ShutdownPolicy.Evaluate(onBattery, Defaults));
    }

    [Fact]
    public void A_limit_of_zero_is_off()
    {
        var settings = new PowerSettings { BatteryChargeFloorPercent = 0, RuntimeFloorSeconds = 0 };

        Assert.Equal(ShutdownTrigger.None, ShutdownPolicy.Evaluate(Snap("OB DISCHRG", 0, 0), settings));
        Assert.Equal(ShutdownTrigger.LowBatteryFlag, ShutdownPolicy.Evaluate(Snap("OB LB", 0, 0), settings));
    }

    [Fact]
    public void Estimated_values_only_count_when_trusted()
    {
        var estimated = Snap("OB DISCHRG", 10, 30) with { BatteryChargeEstimated = true, BatteryRuntimeEstimated = true };

        Assert.Equal(ShutdownTrigger.None, ShutdownPolicy.Evaluate(estimated, Defaults));
        Assert.Equal(ShutdownTrigger.ChargeBelowThreshold,
            ShutdownPolicy.Evaluate(estimated, new PowerSettings { TrustEstimatedValues = true }));
        Assert.Equal(ShutdownTrigger.RuntimeBelowThreshold,
            ShutdownPolicy.Evaluate(estimated with { BatteryChargeEstimated = false, BatteryCharge = 90 }, new PowerSettings { TrustEstimatedValues = true }));
    }

    [Theory]
    [InlineData(10, 9.9, ShutdownTrigger.None)]
    [InlineData(10, 10, ShutdownTrigger.TimeOnBattery)]
    [InlineData(0, 600, ShutdownTrigger.None)]          // off
    public void Time_on_battery(int limitMinutes, double minutesOnBattery, ShutdownTrigger expected)
    {
        var snap = Snap("OB DISCHRG", 90, 3000);
        snap = snap with { OnBatterySince = snap.Timestamp - TimeSpan.FromMinutes(minutesOnBattery) };

        Assert.Equal(expected, ShutdownPolicy.Evaluate(snap, new PowerSettings { OnBatteryLimitMinutes = limitMinutes }));
    }

    [Fact]
    public void Only_the_users_own_limits_can_be_cancelled_by_hand()
    {
        Assert.False(ShutdownPolicy.CanBeCancelledByUser(ShutdownTrigger.ForcedShutdown));
        Assert.False(ShutdownPolicy.CanBeCancelledByUser(ShutdownTrigger.LowBatteryFlag));
        Assert.True(ShutdownPolicy.CanBeCancelledByUser(ShutdownTrigger.ChargeBelowThreshold));
        Assert.True(ShutdownPolicy.CanBeCancelledByUser(ShutdownTrigger.RuntimeBelowThreshold));
        Assert.True(ShutdownPolicy.CanBeCancelledByUser(ShutdownTrigger.TimeOnBattery));
        Assert.True(ShutdownPolicy.CanBeCancelledByUser(ShutdownTrigger.ServerLost));
    }

    [Fact]
    public void Flags_can_be_turned_off()
    {
        var settings = new PowerSettings { RespectForcedShutdown = false, ShutdownOnLowBatteryFlag = false };

        Assert.Equal(ShutdownTrigger.None, ShutdownPolicy.Evaluate(Snap("OL FSD", 100), settings));
        Assert.Equal(ShutdownTrigger.None, ShutdownPolicy.Evaluate(Snap("OB LB", 90, 3000), settings));
    }

    [Fact]
    public void Stale_data_never_triggers()
    {
        Assert.Equal(ShutdownTrigger.None, ShutdownPolicy.Evaluate(Snap("OB LB", 5, 10) with { IsStale = true }, Defaults));
    }

    [Fact]
    public void Returning_power_cancels_unless_forced()
    {
        Assert.True(ShutdownPolicy.ShouldCancel(Snap("OL CHRG"), ShutdownTrigger.ChargeBelowThreshold));
        Assert.False(ShutdownPolicy.ShouldCancel(Snap("OL CHRG FSD"), ShutdownTrigger.ForcedShutdown));
        Assert.True(ShutdownPolicy.ShouldCancel(Snap("OL CHRG"), ShutdownTrigger.ForcedShutdown)); // the flag cleared
        Assert.False(ShutdownPolicy.ShouldCancel(Snap("OB"), ShutdownTrigger.ChargeBelowThreshold));
        Assert.True(ShutdownPolicy.ShouldCancel(Snap("CAL DISCHRG"), ShutdownTrigger.TimeOnBattery)); // CAL for OL
        Assert.False(ShutdownPolicy.ShouldCancel(Snap("OB CAL DISCHRG"), ShutdownTrigger.TimeOnBattery));
        Assert.False(ShutdownPolicy.ShouldCancel(Snap("OL") with { IsStale = true }, ShutdownTrigger.ChargeBelowThreshold));
    }
}

public class ShutdownCoordinatorTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly PowerSettings _settings = new() { CountdownSeconds = 30, AllowExtension = true, ExtensionSeconds = 60 };
    private readonly UpsProfile _ups = new() { UpsName = "ups", Host = "nas" };
    private readonly List<string> _events = [];
    private readonly ShutdownCoordinator _sut;

    public ShutdownCoordinatorTests()
    {
        _sut = new ShutdownCoordinator(() => _settings, _time);
        _sut.CountdownStarted += (_, p) => _events.Add($"started:{p.Trigger}");
        _sut.CountdownChanged += (_, _) => _events.Add("changed");
        _sut.CountdownCancelled += (_, c) => _events.Add($"cancelled:{c.Reason}");
        _sut.ExecuteRequested += (_, _) => _events.Add("execute");
    }

    private void Feed(string status, double? charge = null, UpsProfile? profile = null) =>
        _sut.Evaluate(profile ?? _ups, ShutdownPolicyTests.Snap(status, charge));

    [Fact]
    public void Executes_once_when_the_countdown_runs_out()
    {
        Feed("OB", 20);
        _time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(["started:ChargeBelowThreshold"], _events);

        _time.Advance(TimeSpan.FromSeconds(1));
        Feed("OB", 15);
        _time.Advance(TimeSpan.FromSeconds(60));

        Assert.Equal(["started:ChargeBelowThreshold", "execute"], _events);
        Assert.True(_sut.HasExecuted);
    }

    [Fact]
    public void Mains_reported_as_calibrating_calls_the_countdown_off()
    {
        // NUT's onlinedischarge_calibration: the UPS comes back from battery as CAL DISCHRG, never OL.
        Feed("OB CHRG", 20);
        _time.Advance(TimeSpan.FromSeconds(10));
        Feed("CAL DISCHRG", 20);
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(["started:ChargeBelowThreshold", "cancelled:PowerRestored"], _events);
        Assert.False(_sut.HasExecuted);
    }

    [Fact]
    public void A_countdown_pauses_while_the_computer_sleeps()
    {
        _settings.CountdownSeconds = 120;
        Feed("OB", 20);
        _time.Advance(TimeSpan.FromSeconds(30));
        _sut.Suspend();
        _time.Advance(TimeSpan.FromHours(2)); // Windows timers don't count sleep; the fake clock does
        _sut.Resume();

        Assert.Equal(["started:ChargeBelowThreshold", "changed"], _events);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromSeconds(90), _sut.Pending!.Deadline);
        Assert.Equal(TimeSpan.FromSeconds(120), _sut.Pending.Deadline - _sut.Pending.StartedAt);
        _time.Advance(TimeSpan.FromSeconds(89));
        Assert.DoesNotContain("execute", _events);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["started:ChargeBelowThreshold", "changed", "execute"], _events);
    }

    [Fact]
    public void After_waking_a_countdown_leaves_time_for_a_fresh_reading_to_call_it_off()
    {
        Feed("OB", 20);
        _time.Advance(TimeSpan.FromSeconds(28));
        _sut.Suspend();
        _time.Advance(TimeSpan.FromHours(8));
        _sut.Resume();

        Assert.Equal(_time.GetUtcNow() + ShutdownCoordinator.ResumeGrace, _sut.Pending!.Deadline);
        _time.Advance(TimeSpan.FromSeconds(10)); // reconnecting after waking
        Feed("OL", 60);                           // mains came back while it slept
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(["started:ChargeBelowThreshold", "changed", "cancelled:PowerRestored"], _events);
    }

    [Fact]
    public void Postponing_after_sleep_adds_to_the_time_that_was_left()
    {
        _settings.CountdownSeconds = 120;
        Feed("OB", 20);
        _time.Advance(TimeSpan.FromSeconds(30));
        _sut.Suspend();
        _time.Advance(TimeSpan.FromHours(2));
        _sut.Resume();

        Assert.True(_sut.Extend());
        _time.Advance(TimeSpan.FromSeconds(149));
        Assert.DoesNotContain("execute", _events);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Contains("execute", _events);
    }

    [Fact]
    public void An_fsd_countdown_gets_no_extra_time_after_waking()
    {
        Feed("OB FSD", 90);
        _time.Advance(TimeSpan.FromSeconds(25));
        _sut.Suspend();
        _time.Advance(TimeSpan.FromHours(1));
        _sut.Resume();

        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromSeconds(5), _sut.Pending!.Deadline);
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(["started:ForcedShutdown", "changed", "execute"], _events);
    }

    [Fact]
    public void Waking_after_the_power_action_lets_a_new_countdown_start()
    {
        // The action was Sleep or Hibernate (or a shutdown that failed), and the UPS is still low on waking.
        Feed("OB", 20);
        _time.Advance(TimeSpan.FromSeconds(30));
        _sut.Suspend();
        _time.Advance(TimeSpan.FromMinutes(10));
        _sut.Resume();

        Assert.Null(_sut.Pending);
        Assert.False(_sut.HasExecuted);
        Feed("OB", 15);
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(["started:ChargeBelowThreshold", "execute", "cancelled:Resumed", "started:ChargeBelowThreshold", "execute"], _events);
    }

    [Fact]
    public void Resume_without_sleep_changes_nothing()
    {
        Feed("OB", 20);
        _sut.Resume();
        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(["started:ChargeBelowThreshold", "execute"], _events);
    }

    [Fact]
    public void Power_returning_cancels_the_countdown()
    {
        Feed("OB", 20);
        _time.Advance(TimeSpan.FromSeconds(10));
        Feed("OL CHRG", 21);
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(["started:ChargeBelowThreshold", "cancelled:PowerRestored"], _events);
        Assert.Null(_sut.Pending);
    }

    [Fact]
    public void Forced_shutdown_is_not_cancelled_by_mains_power()
    {
        Feed("OB FSD", 100);
        Feed("OL FSD", 100);
        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(["started:ForcedShutdown", "execute"], _events);
    }

    [Fact]
    public void Forced_shutdown_is_cancelled_when_the_flag_clears_on_mains()
    {
        Feed("OL FSD", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        Feed("OL", 100);
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(["started:ForcedShutdown", "cancelled:PowerRestored"], _events);
    }

    [Fact]
    public void User_cancel_silences_own_limits_until_mains_returns_but_not_low_battery()
    {
        Feed("OB", 20);
        Assert.True(_sut.Pending!.CanCancel);
        Assert.True(_sut.Cancel());
        Assert.False(_sut.Cancel());

        Feed("OB", 15);                 // still below the limit: stays quiet
        _time.Advance(TimeSpan.FromMinutes(1));
        Feed("OB LB", 10);              // the UPS itself says it's dying: act
        Assert.Equal(["started:ChargeBelowThreshold", "cancelled:User", "started:LowBatteryFlag"], _events);
        Assert.False(_sut.Pending!.CanCancel);
        Assert.False(_sut.Cancel());
    }

    [Fact]
    public void Low_battery_during_a_cancellable_countdown_takes_it_over()
    {
        Feed("OB", 20);
        _time.Advance(TimeSpan.FromSeconds(10));
        Feed("OB LB", 15);
        _time.Advance(TimeSpan.FromSeconds(20));

        Assert.Equal(["started:ChargeBelowThreshold", "changed", "execute"], _events); // same deadline
        Assert.Equal(ShutdownTrigger.LowBatteryFlag, _sut.Pending!.Trigger);
        Assert.False(_sut.Cancel());
    }

    [Fact]
    public void After_mains_returns_the_limits_apply_again()
    {
        Feed("OB", 20);
        _sut.Cancel();
        Feed("OL CHRG", 25);
        Feed("OB", 20);

        Assert.Equal(["started:ChargeBelowThreshold", "cancelled:User", "started:ChargeBelowThreshold"], _events);
    }

    [Fact]
    public void Server_lost_on_battery_starts_a_countdown_after_the_grace_period()
    {
        _settings.ServerLostSeconds = 60;
        var last = ShutdownPolicyTests.Snap("OB DISCHRG", 80);
        _sut.Evaluate(_ups, last);

        _sut.ReportConnectionLost(_ups, last);
        _sut.ReportConnectionLost(_ups, last); // repeated reports don't restart the grace period
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Empty(_events);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["started:ServerLost"], _events);
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(["started:ServerLost", "execute"], _events);
    }

    [Fact]
    public void Stale_data_on_battery_counts_as_server_lost()
    {
        _settings.ServerLostSeconds = 60;
        Feed("OB DISCHRG", 80);
        _sut.Evaluate(_ups, ShutdownPolicyTests.Snap("OB DISCHRG", 80) with { IsStale = true });
        _time.Advance(TimeSpan.FromSeconds(60));

        Assert.Equal(["started:ServerLost"], _events);
    }

    [Fact]
    public void Server_answering_again_disarms_the_fail_safe_or_cancels_its_countdown()
    {
        _settings.ServerLostSeconds = 60;
        var last = ShutdownPolicyTests.Snap("OB DISCHRG", 80);

        _sut.ReportConnectionLost(_ups, last);
        _time.Advance(TimeSpan.FromSeconds(30));
        Feed("OB DISCHRG", 80);         // back before the grace period ended
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(_events);

        _sut.ReportConnectionLost(_ups, last);
        _time.Advance(TimeSpan.FromSeconds(60));
        Feed("OB DISCHRG", 79);         // back during the countdown
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(["started:ServerLost", "cancelled:ServerReachable"], _events);
    }

    [Fact]
    public void Server_lost_needs_the_option_on_battery_and_a_running_monitor()
    {
        var onBattery = ShutdownPolicyTests.Snap("OB DISCHRG", 80);

        _sut.ReportConnectionLost(_ups, onBattery);                              // option off
        _time.Advance(TimeSpan.FromMinutes(10));

        _settings.ServerLostSeconds = 60;
        _sut.ReportConnectionLost(_ups, ShutdownPolicyTests.Snap("OL", 100));    // was on mains: a server reboot
        _time.Advance(TimeSpan.FromMinutes(10));

        _sut.ReportConnectionLost(_ups, onBattery);
        _sut.ReportMonitorStopped(_ups.Id);                                       // sleep or disconnect
        _time.Advance(TimeSpan.FromMinutes(10));

        Assert.Empty(_events);
    }

    [Fact]
    public void A_ups_with_its_own_limits_triggers_at_them_while_another_uses_the_defaults()
    {
        var own = new UpsProfile { UpsName = "rack", Host = "nas", Limits = new ShutdownLimits { BatteryChargeFloorPercent = 60, RuntimeFloorSeconds = 0 } };

        Feed("OB", 50);                 // above the default 30 %
        Assert.Empty(_events);
        Feed("OB", 50, own);            // at or below its own 60 %
        Assert.Equal(["started:ChargeBelowThreshold"], _events);
        Assert.Equal(own.Id, _sut.Pending!.ProfileId);
    }

    [Fact]
    public void Own_limits_can_turn_off_what_the_defaults_act_on()
    {
        var own = new UpsProfile { Limits = new ShutdownLimits { BatteryChargeFloorPercent = 0, ShutdownOnLowBatteryFlag = false } };

        Feed("OB LB", 10, own);
        Assert.Empty(_events);
        Feed("OB LB", 10);
        Assert.Equal(["started:LowBatteryFlag"], _events);
    }

    [Fact]
    public void Server_lost_uses_the_ups_s_own_grace_period()
    {
        _settings.ServerLostSeconds = 0; // off by default
        var own = new UpsProfile { Limits = new ShutdownLimits { ServerLostSeconds = 20 } };
        var last = ShutdownPolicyTests.Snap("OB DISCHRG", 80);

        _sut.ReportConnectionLost(_ups, last);
        _sut.ReportConnectionLost(own, last);
        _time.Advance(TimeSpan.FromSeconds(20));

        Assert.Equal(["started:ServerLost"], _events);
        Assert.Equal(own.Id, _sut.Pending!.ProfileId);
    }

    [Fact]
    public void Extension_postpones_once()
    {
        Feed("OB", 20);
        _time.Advance(TimeSpan.FromSeconds(20));

        Assert.True(_sut.Extend());
        Assert.False(_sut.Extend());
        _time.Advance(TimeSpan.FromSeconds(60));
        Assert.DoesNotContain("execute", _events);

        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(["started:ChargeBelowThreshold", "changed", "execute"], _events);
    }

    [Fact]
    public void Immediate_mode_skips_the_countdown()
    {
        _settings.Immediate = true;
        Feed("OB LB", 50);
        _time.Advance(TimeSpan.Zero);

        Assert.Equal(["started:LowBatteryFlag", "execute"], _events);
        Assert.False(_sut.Pending!.CanExtend);
    }

    [Fact]
    public void Execute_now_skips_the_rest_and_never_fires_twice()
    {
        Feed("OB", 20);
        _sut.ExecuteNow();
        _sut.ExecuteNow();
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(["started:ChargeBelowThreshold", "execute"], _events);
    }

    [Fact]
    public void Ups_that_does_not_power_this_computer_is_ignored()
    {
        var other = new UpsProfile { UpsName = "lab", PowersThisComputer = false };

        Feed("OB LB", 1, other);
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Empty(_events);
    }

    [Fact]
    public void Only_the_triggering_ups_can_cancel()
    {
        var second = new UpsProfile { UpsName = "second" };
        Feed("OB", 20);
        Feed("OL", 100, second);
        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(["started:ChargeBelowThreshold", "execute"], _events);
    }
}

public class AllModeCoordinatorTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly PowerSettings _settings = new() { Redundancy = PowerRedundancy.All, CountdownSeconds = 30 };
    private readonly UpsProfile _a = new() { DisplayName = "A" };
    private readonly UpsProfile _b = new() { DisplayName = "B" };
    private readonly List<string> _events = [];
    private readonly ShutdownCoordinator _sut;

    public AllModeCoordinatorTests()
    {
        _sut = new ShutdownCoordinator(() => _settings, _time);
        _sut.CountdownStarted += (_, p) => _events.Add($"started:{p.Trigger}");
        _sut.CountdownChanged += (_, p) => _events.Add($"changed:{p.Trigger}");
        _sut.CountdownCancelled += (_, c) => _events.Add($"cancelled:{c.Reason}");
        _sut.ExecuteRequested += (_, _) => _events.Add("execute");
        _sut.SetUpses([_a, _b]);
    }

    private void Feed(UpsProfile ups, string status, double? charge = null, double? runtime = null) =>
        _sut.Evaluate(ups, ShutdownPolicyTests.Snap(status, charge, runtime));

    [Fact]
    public void Waking_on_battery_after_the_power_action_shuts_down_again_when_both_are_still_low()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OB", 25);
        _time.Advance(TimeSpan.FromSeconds(30));

        // What the engine does around sleep: stop the monitors, and start them again on waking.
        _sut.Suspend();
        _sut.ReportMonitorStopped(_a.Id);
        _sut.ReportMonitorStopped(_b.Id);
        _time.Advance(TimeSpan.FromMinutes(10));
        _sut.Resume();
        _sut.ReportMonitorStarting(_a.Id);
        _sut.ReportMonitorStarting(_b.Id);
        Feed(_a, "OB", 15);
        Feed(_b, "OB", 18);
        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(["started:ChargeBelowThreshold", "execute", "cancelled:Resumed", "started:ChargeBelowThreshold", "execute"], _events);
    }

    [Fact]
    public void After_waking_a_countdown_is_cancelled_as_soon_as_one_ups_reports_on_mains()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OB", 25);
        _time.Advance(TimeSpan.FromSeconds(25));
        _sut.Suspend();
        _sut.ReportMonitorStopped(_a.Id);
        _sut.ReportMonitorStopped(_b.Id);
        _time.Advance(TimeSpan.FromHours(8));
        _sut.Resume();
        _sut.ReportMonitorStarting(_a.Id);
        _sut.ReportMonitorStarting(_b.Id);
        _time.Advance(TimeSpan.FromSeconds(10));
        Feed(_b, "OL", 80);
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(["started:ChargeBelowThreshold", "changed:ChargeBelowThreshold", "cancelled:PowerRestored"], _events);
    }

    [Fact]
    public void One_low_while_the_other_is_on_mains_does_nothing()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OL", 100);
        _time.Advance(TimeSpan.FromMinutes(5));
        Feed(_a, "OB", 10);

        Assert.Empty(_events);
    }

    [Fact]
    public void One_low_while_the_other_is_on_battery_above_its_limits_does_nothing()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OB", 80);
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.Empty(_events);
    }

    [Fact]
    public void Both_low_starts_one_countdown_for_both()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OB", 25);

        Assert.Equal(["started:ChargeBelowThreshold"], _events);
        Assert.Equal([_a.Id, _b.Id], _sut.Pending!.Upses);
        Assert.Equal("A, B", _sut.Pending.UpsTitle);
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(["started:ChargeBelowThreshold", "execute"], _events);
    }

    [Fact]
    public void A_ups_that_never_answers_holds_back_only_for_the_grace_period()
    {
        Feed(_a, "OB", 20);
        _time.Advance(ShutdownCoordinator.UnknownGrace - TimeSpan.FromSeconds(1));
        Assert.Empty(_events);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["started:ChargeBelowThreshold"], _events);
        Assert.Equal([_a.Id], _sut.Pending!.Upses);
    }

    [Fact]
    public void A_healthy_ups_that_is_lost_stops_holding_back_after_the_grace_period()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OL", 100);
        _time.Advance(TimeSpan.FromMinutes(5));
        _sut.ReportConnectionLost(_b, ShutdownPolicyTests.Snap("OL", 100));
        _time.Advance(ShutdownCoordinator.UnknownGrace - TimeSpan.FromSeconds(1));
        Assert.Empty(_events);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["started:ChargeBelowThreshold"], _events);
    }

    [Fact]
    public void Both_lost_on_mains_does_nothing()
    {
        Feed(_a, "OL", 100);
        Feed(_b, "OL", 100);
        _sut.ReportConnectionLost(_a, ShutdownPolicyTests.Snap("OL", 100));
        _sut.ReportConnectionLost(_b, ShutdownPolicyTests.Snap("OL", 100));
        _time.Advance(TimeSpan.FromMinutes(10));

        Assert.Empty(_events);
    }

    [Fact]
    public void One_coming_back_on_mains_cancels_the_countdown()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OB", 20);
        _time.Advance(TimeSpan.FromSeconds(10));
        Feed(_b, "OL CHRG", 21);
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(["started:ChargeBelowThreshold", "cancelled:PowerRestored"], _events);
    }

    [Fact]
    public void A_ups_stays_down_while_its_runtime_rises_on_battery()
    {
        Feed(_a, "OB", 80, 100);  // runtime under the default 120 s
        Feed(_b, "OB", 20);
        Feed(_a, "OB", 80, 400);  // the load dropped: more runtime, but still on battery
        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(["started:RuntimeBelowThreshold", "execute"], _events);
    }

    [Fact]
    public void Fsd_on_one_ups_waits_for_the_other()
    {
        Feed(_a, "OB FSD", 100);
        Feed(_b, "OL", 100);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(_events);

        Feed(_b, "OB", 20);
        Assert.Equal(["started:ForcedShutdown"], _events);
        Assert.False(_sut.Pending!.CanCancel);
    }

    [Fact]
    public void Low_battery_on_one_ups_takes_over_a_cancellable_countdown()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OB", 20);
        Feed(_b, "OB LB", 10);

        Assert.Equal(["started:ChargeBelowThreshold", "changed:LowBatteryFlag"], _events);
        Assert.Equal(_b.Id, _sut.Pending!.ProfileId);
        Assert.False(_sut.Cancel());
    }

    [Fact]
    public void Cancel_silences_both_until_one_reports_low_battery()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OB", 20);
        Assert.True(_sut.Cancel());

        Feed(_a, "OB", 15);
        Feed(_b, "OB", 15);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(["started:ChargeBelowThreshold", "cancelled:User"], _events);

        Feed(_a, "OB LB", 10);
        Assert.Equal(["started:ChargeBelowThreshold", "cancelled:User", "started:LowBatteryFlag"], _events);
        Assert.Equal([_a.Id], _sut.Pending!.Upses);
    }

    [Fact]
    public void A_lost_ups_comes_back_and_cancels_as_server_reachable()
    {
        _settings.ServerLostSeconds = 60;
        Feed(_a, "OB", 80);
        Feed(_b, "OB", 80);
        _sut.ReportConnectionLost(_a, ShutdownPolicyTests.Snap("OB", 80));
        _time.Advance(TimeSpan.FromSeconds(60));
        Assert.Empty(_events);  // B still carries it

        Feed(_b, "OB", 20);
        Assert.Equal(["started:ServerLost"], _events);
        Feed(_a, "OB", 79);
        Assert.Equal(["started:ServerLost", "cancelled:ServerReachable"], _events);
    }

    [Fact]
    public void A_settings_change_gives_every_ups_a_new_grace_period()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OL", 100);
        _sut.SetUpses([_a, _b]);  // monitors restart
        Feed(_a, "OB", 20);       // A answers first
        _time.Advance(TimeSpan.FromSeconds(5));
        Feed(_b, "OL", 100);
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.Empty(_events);
    }

    [Fact]
    public void Cancel_also_covers_a_ups_that_went_down_during_the_countdown()
    {
        Feed(_a, "OB", 20);
        _time.Advance(ShutdownCoordinator.UnknownGrace);  // B hasn't answered: the countdown names only A
        Assert.Equal([_a.Id], _sut.Pending!.Upses);
        Feed(_b, "OB", 20);                                // B answers, down too

        Assert.True(_sut.Cancel());
        Feed(_a, "OB", 19);
        Feed(_b, "OB", 19);
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(["started:ChargeBelowThreshold", "cancelled:User"], _events);
    }

    [Fact]
    public void After_sleep_every_ups_gets_a_new_grace_period_and_its_old_state_is_forgotten()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OL", 100);
        _sut.ReportMonitorStopped(_a.Id);  // the computer goes to sleep
        _sut.ReportMonitorStopped(_b.Id);
        _time.Advance(TimeSpan.FromHours(1));

        _sut.ReportMonitorStarting(_a.Id);  // and wakes up during an outage
        _sut.ReportMonitorStarting(_b.Id);
        Feed(_a, "OB", 20);                  // A answers first
        Assert.Empty(_events);
        _time.Advance(TimeSpan.FromSeconds(2));
        Feed(_b, "OB", 90);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(_events);
    }

    [Fact]
    public void Being_down_before_a_restart_does_not_count_while_nothing_answers()
    {
        Feed(_a, "OB", 20);
        Feed(_b, "OL", 100);
        _sut.ReportMonitorStopped(_a.Id);
        _sut.ReportMonitorStopped(_b.Id);
        _time.Advance(TimeSpan.FromHours(1));
        _sut.ReportMonitorStarting(_a.Id);
        _sut.ReportMonitorStarting(_b.Id);

        // The network isn't back yet: neither server answers, so there is nothing to act on.
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(_events);
    }
}
