using Microsoft.Extensions.Time.Testing;
using WinNutNg.Core.Demo;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;
using WinNutNg.Nut;

namespace WinNutNg.Core.Tests;

public sealed class DemoTests
{
    private static UpsSnapshot At(double seconds) =>
        UpsSnapshot.FromVariables(DemoUps.Name, DemoUps.At(TimeSpan.FromSeconds(seconds)), DateTimeOffset.UnixEpoch);

    private static double OutageStart => DemoUps.OnlineTime.TotalSeconds;

    [Fact]
    public void The_power_is_on_at_first()
    {
        var s = At(1);
        Assert.False(s.IsOnBattery);
        Assert.Equal(100, s.BatteryCharge);
        Assert.Equal(ShutdownTrigger.None, ShutdownPolicy.Evaluate(s, new PowerSettings()));
    }

    [Fact]
    public void The_power_cut_reaches_the_default_charge_limit_and_the_runtime_limit_only_later()
    {
        var defaults = new PowerSettings();
        Assert.True(At(OutageStart + 1).IsOnBattery);
        Assert.Equal(ShutdownTrigger.None, ShutdownPolicy.Evaluate(At(OutageStart + 30), defaults));

        // Full to 30 % in 40 seconds, so the countdown (30 seconds) ends while the power is still out.
        var limit = At(OutageStart + 41);
        Assert.Equal(ShutdownTrigger.ChargeBelowThreshold, ShutdownPolicy.Evaluate(limit, defaults));
        Assert.True(limit.BatteryRuntime > TimeSpan.FromSeconds(defaults.RuntimeFloorSeconds));
        Assert.True(41 + defaults.CountdownSeconds < DemoUps.OutageTime.TotalSeconds);

        var low = At(OutageStart + DemoUps.OutageTime.TotalSeconds - 1);
        Assert.True(low.Status.Has(UpsStatusCodes.LowBattery));
        Assert.Equal(DemoUps.MinimumCharge, low.BatteryCharge);
    }

    [Fact]
    public void The_power_comes_back_the_battery_recharges_and_the_cycle_starts_again()
    {
        var back = At(OutageStart + DemoUps.OutageTime.TotalSeconds + 1);
        Assert.False(back.IsOnBattery);
        Assert.True(back.Status.Has(UpsStatusCodes.Charging));
        Assert.True(back.BatteryCharge < 100);

        var next = At(DemoUps.Cycle.TotalSeconds + 1);
        Assert.False(next.IsOnBattery);
        Assert.Equal(100, next.BatteryCharge);
        Assert.True(At(DemoUps.Cycle.TotalSeconds + OutageStart + 1).IsOnBattery);
    }

    [Fact]
    public async Task The_demo_server_answers_like_upsd_and_follows_the_clock()
    {
        var time = new FakeTimeProvider();
        await using var server = new DemoServer(time).Start();
        await using var client = await NutClient.ConnectAsync(new NutClientOptions { Host = "127.0.0.1", Port = server.Port });

        var upses = await client.ListUpsAsync();
        Assert.Equal(DemoUps.Name, Assert.Single(upses).Name);
        await client.AuthenticateAsync("anyone", "anything");
        await client.LoginAsync(DemoUps.Name);

        Assert.Equal("OL", await client.GetVariableAsync(DemoUps.Name, "ups.status"));
        Assert.Equal("Battery charge (percent)", await client.GetVariableDescriptionAsync(DemoUps.Name, "battery.charge"));

        time.Advance(DemoUps.OnlineTime + TimeSpan.FromSeconds(10));
        var variables = await client.ListVariablesAsync(DemoUps.Name);
        Assert.Equal("OB DISCHRG", variables["ups.status"]);
        Assert.Equal("0.0", variables["input.voltage"]);
        await Assert.ThrowsAsync<NutException>(() => client.RunCommandAsync(DemoUps.Name, "beeper.disable"));
    }

    [Fact]
    public void Demo_settings_watch_the_demo_server_in_test_mode_and_reach_nothing_outside()
    {
        var settings = DemoMode.CreateSettings(40000, "de", AppTheme.Dark);
        var ups = Assert.Single(settings.Ups);
        Assert.Equal(("127.0.0.1", 40000, DemoUps.Name), (ups.Host, ups.Port, ups.UpsName));
        Assert.True(settings.Power.TestMode);
        Assert.False(settings.Updates.CheckOnStartup);
        Assert.False(settings.General.StartWithWindows);
        Assert.Equal(("de", AppTheme.Dark), (settings.General.Language, settings.General.Theme));
    }
}
