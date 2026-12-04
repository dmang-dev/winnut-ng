using System.Globalization;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.Tests;

public sealed class ShutdownForecastTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T12:00:00Z", CultureInfo.InvariantCulture);

    private static UpsSnapshot OnBattery(double? charge, double? runtime, double minutesAgo) =>
        ShutdownPolicyTests.Snap("OB DISCHRG", charge, runtime) with { Timestamp = Now, OnBatterySince = Now.AddMinutes(-minutesAgo) };

    [Fact]
    public void Computer_goes_at_the_first_limit_plus_the_countdown()
    {
        var ups = new UpsProfile { ServerShutdownMinutes = 5 };
        var power = new PowerSettings { BatteryChargeFloorPercent = 0, RuntimeFloorSeconds = 120, OnBatteryLimitMinutes = 3, CountdownSeconds = 30 };

        // Time on battery: 3 min - 1 min = 2 min, sooner than runtime (20 min - 2 min).
        Assert.Equal(TimeSpan.FromSeconds(150), ShutdownForecast.ComputerTimeLeft(ups, OnBattery(80, 1200, 1), power, null, Now));
        Assert.Equal(TimeSpan.FromMinutes(4), ShutdownForecast.ServerTimeLeft(ups, OnBattery(80, 1200, 1), Now));

        // Runtime first.
        Assert.Equal(TimeSpan.FromSeconds(60 + 30), ShutdownForecast.ComputerTimeLeft(ups, OnBattery(80, 180, 1), power, null, Now));

        // The charge limit, from the runtime: 20 % of 1000 s left above a 40 % floor at 50 %.
        power = new PowerSettings { BatteryChargeFloorPercent = 40, RuntimeFloorSeconds = 0, CountdownSeconds = 0, Immediate = true };
        Assert.Equal(TimeSpan.FromSeconds(200), ShutdownForecast.ComputerTimeLeft(ups, OnBattery(50, 1000, 1), power, null, Now));
    }

    [Fact]
    public void Nothing_to_say_on_mains_or_without_a_limit_that_tells_when()
    {
        var ups = new UpsProfile { ServerShutdownMinutes = 5 };
        var power = new PowerSettings { BatteryChargeFloorPercent = 0, RuntimeFloorSeconds = 0, OnBatteryLimitMinutes = 0 };
        Assert.Null(ShutdownForecast.ComputerTimeLeft(ups, OnBattery(80, 1200, 1), power, null, Now));
        var online = ShutdownPolicyTests.Snap("OL", 100, 3000) with { Timestamp = Now };
        Assert.Null(ShutdownForecast.ComputerTimeLeft(ups, online, new PowerSettings(), null, Now));
        Assert.Null(ShutdownForecast.ServerTimeLeft(ups, online, Now));
        Assert.Null(ShutdownForecast.ServerTimeLeft(new UpsProfile(), OnBattery(80, 1200, 1), Now));

        // A UPS that only feeds other things.
        Assert.Null(ShutdownForecast.ComputerTimeLeft(new UpsProfile { PowersThisComputer = false }, OnBattery(80, 100, 1), new PowerSettings(), null, Now));

        // Past the server's time: zero, not negative.
        Assert.Equal(TimeSpan.Zero, ShutdownForecast.ServerTimeLeft(ups, OnBattery(80, 1200, 9), Now));
    }

    [Fact]
    public void A_countdown_under_way_is_what_is_left()
    {
        var ups = new UpsProfile();
        var pending = new PendingShutdown(ups.Id, "UPS", ShutdownTrigger.LowBatteryFlag, Now.AddSeconds(-10), Now.AddSeconds(20), true);
        Assert.Equal(TimeSpan.FromSeconds(20), ShutdownForecast.ComputerTimeLeft(ups, OnBattery(10, 60, 4), new PowerSettings(), pending, Now));
    }

    [Theory]
    [InlineData(0, 30, false, ServerOrderReason.NoTimeLimit, 3)]
    [InlineData(4, 30, false, ServerOrderReason.TooLate, 3)]
    [InlineData(3, 30, true, ServerOrderReason.TooLate, 2)]
    [InlineData(3, 30, false, null, 3)]
    [InlineData(4, 0, false, null, 4)]
    public void Settings_warn_when_the_server_may_go_first(int timeLimit, int countdown, bool extension, ServerOrderReason? expected, int most)
    {
        var ups = new UpsProfile { ServerShutdownMinutes = 5 };
        var power = new PowerSettings
        {
            CountdownSeconds = countdown,
            Immediate = countdown == 0,
            AllowExtension = extension,
            ExtensionSeconds = 60,
        };
        var limits = new ShutdownLimits { OnBatteryLimitMinutes = timeLimit };
        var problem = ShutdownForecast.CheckOrder(ups, power, limits);
        Assert.Equal(expected, problem?.Reason);
        if (problem is not null)
        {
            Assert.Equal(most, problem.MostMinutes);
        }

        Assert.Null(ShutdownForecast.CheckOrder(new UpsProfile(), power, limits));
        Assert.Null(ShutdownForecast.CheckOrder(new UpsProfile { ServerShutdownMinutes = 5, PowersThisComputer = false }, power, limits));
    }
}
