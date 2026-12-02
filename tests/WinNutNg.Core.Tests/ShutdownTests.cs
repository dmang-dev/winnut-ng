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
    [InlineData("OL FSD", 100.0, 3000.0, ShutdownTrigger.ForcedShutdown)]
    [InlineData("OB", null, null, ShutdownTrigger.None)]                 // nothing to judge by
    public void Evaluates_thresholds(string status, double? charge, double? runtime, ShutdownTrigger expected)
    {
        Assert.Equal(expected, ShutdownPolicy.Evaluate(Snap(status, charge, runtime), Defaults));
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
        Assert.False(ShutdownPolicy.ShouldCancel(Snap("OL CHRG"), ShutdownTrigger.ForcedShutdown));
        Assert.False(ShutdownPolicy.ShouldCancel(Snap("OB"), ShutdownTrigger.ChargeBelowThreshold));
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
        _sut.CountdownCancelled += (_, _) => _events.Add("cancelled");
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
    public void Power_returning_cancels_the_countdown()
    {
        Feed("OB", 20);
        _time.Advance(TimeSpan.FromSeconds(10));
        Feed("OL CHRG", 21);
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(["started:ChargeBelowThreshold", "cancelled"], _events);
        Assert.Null(_sut.Pending);
    }

    [Fact]
    public void Forced_shutdown_is_not_cancelled_by_mains_power()
    {
        Feed("OL FSD", 100);
        Feed("OL", 100);
        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(["started:ForcedShutdown", "execute"], _events);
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
