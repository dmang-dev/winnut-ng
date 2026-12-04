using System.Globalization;

namespace WinNutNg.Core.Demo;

/// <summary>
/// The simulated UPS of demo mode: a 900 W line-interactive UPS that loses power every few minutes. Its battery drains
/// fast enough to reach the default shutdown limit (30 %) and start the countdown, then the power comes back and the
/// battery recharges. The readings are a function of the time since the demo started, so they can be tested.
/// </summary>
public static class DemoUps
{
    public const string Name = "demo";

    public const string Description = "Simulated UPS (demo mode)";

    /// <summary>How long the power stays on at the start of each cycle.</summary>
    public static readonly TimeSpan OnlineTime = TimeSpan.FromSeconds(45);

    /// <summary>How long each power cut lasts.</summary>
    public static readonly TimeSpan OutageTime = TimeSpan.FromSeconds(100);

    /// <summary>Charge lost per second on battery: from full to the default 30 % limit in 40 seconds.</summary>
    public const double DrainPerSecond = 1.75;

    public const double RechargePerSecond = 1.0;

    /// <summary>The lowest charge it goes down to, so the runtime limit (2 minutes) isn't reached first.</summary>
    public const double MinimumCharge = 6;

    /// <summary>The UPS reports low battery (LB) at this charge, as <c>battery.charge.low</c> says.</summary>
    public const double LowBatteryCharge = 10;

    private const double FullRuntimeSeconds = 2460;
    private const double TypicalLoad = 23;

    private static double LowestCharge => Math.Max(100 - (DrainPerSecond * OutageTime.TotalSeconds), MinimumCharge);

    /// <summary>One whole cycle: power on, power cut, recharge.</summary>
    public static TimeSpan Cycle => OnlineTime + OutageTime + TimeSpan.FromSeconds((100 - LowestCharge) / RechargePerSecond);

    /// <summary>The UPS's variables <paramref name="elapsed"/> after the demo started.</summary>
    public static IReadOnlyDictionary<string, string> At(TimeSpan elapsed)
    {
        var total = Math.Max(elapsed.TotalSeconds, 0);
        var t = total % Cycle.TotalSeconds;
        var onBattery = false;
        double charge;
        if (t < OnlineTime.TotalSeconds)
        {
            charge = 100;
        }
        else if (t < (OnlineTime + OutageTime).TotalSeconds)
        {
            onBattery = true;
            charge = Math.Max(100 - (DrainPerSecond * (t - OnlineTime.TotalSeconds)), MinimumCharge);
        }
        else
        {
            charge = Math.Min(LowestCharge + (RechargePerSecond * (t - (OnlineTime + OutageTime).TotalSeconds)), 100);
        }

        // A load that moves a little, so the gauges look alive.
        var load = Math.Round(TypicalLoad + (3 * Math.Sin(total / 7)));
        var runtime = FullRuntimeSeconds * (charge / 100) * (TypicalLoad / load);
        var status = onBattery
            ? charge <= LowBatteryCharge ? "OB DISCHRG LB" : "OB DISCHRG"
            : charge < 100 ? "OL CHRG" : "OL";

        return new Dictionary<string, string>(Static, StringComparer.Ordinal)
        {
            ["ups.status"] = status,
            ["ups.load"] = Number(load, 0),
            ["battery.charge"] = Number(Math.Floor(charge), 0),
            ["battery.runtime"] = Number(Math.Round(runtime), 0),
            ["battery.voltage"] = Number(22.8 + (4.5 * charge / 100), 1),
            ["input.voltage"] = onBattery ? "0.0" : Number(230 + (1.5 * Math.Sin(total / 11)), 1),
            ["output.voltage"] = Number(onBattery ? 228 : 230, 1),
        };
    }

    /// <summary>The descriptions upsd gives for the variables, as for a real UPS.</summary>
    public static string? Describe(string variable) => Descriptions.GetValueOrDefault(variable);

    private static string Number(double value, int decimals) => value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private static readonly Dictionary<string, string> Static = new(StringComparer.Ordinal)
    {
        ["device.mfr"] = "WinNUT-ng",
        ["device.model"] = "Demo UPS 1500",
        ["device.serial"] = "DEMO0001",
        ["device.type"] = "ups",
        ["ups.mfr"] = "WinNUT-ng",
        ["ups.model"] = "Demo UPS 1500",
        ["ups.serial"] = "DEMO0001",
        ["ups.firmware"] = "1.0",
        ["ups.realpower.nominal"] = "900",
        ["ups.beeper.status"] = "enabled",
        ["battery.charge.low"] = Number(LowBatteryCharge, 0),
        ["battery.runtime.low"] = "120",
        ["battery.voltage.nominal"] = "24.0",
        ["battery.type"] = "PbAc",
        ["input.voltage.nominal"] = "230",
        ["input.frequency"] = "50.0",
        ["output.frequency.nominal"] = "50",
        ["driver.name"] = "winnut-ng-demo",
        ["driver.version"] = "1.0",
    };

    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.Ordinal)
    {
        ["device.mfr"] = "Device manufacturer",
        ["device.model"] = "Device model",
        ["device.serial"] = "Device serial number",
        ["device.type"] = "Device type",
        ["ups.mfr"] = "UPS manufacturer",
        ["ups.model"] = "UPS model",
        ["ups.serial"] = "UPS serial number",
        ["ups.firmware"] = "UPS firmware",
        ["ups.status"] = "UPS status",
        ["ups.load"] = "Load on UPS (percent)",
        ["ups.realpower.nominal"] = "UPS real power rating (W)",
        ["ups.beeper.status"] = "UPS beeper status",
        ["battery.charge"] = "Battery charge (percent)",
        ["battery.charge.low"] = "Remaining battery level when UPS switches to LB (percent)",
        ["battery.runtime"] = "Battery runtime (seconds)",
        ["battery.runtime.low"] = "Remaining battery runtime when UPS switches to LB (seconds)",
        ["battery.voltage"] = "Battery voltage (V)",
        ["battery.voltage.nominal"] = "Nominal battery voltage (V)",
        ["battery.type"] = "Battery chemistry",
        ["input.voltage"] = "Input voltage (V)",
        ["input.voltage.nominal"] = "Nominal input voltage (V)",
        ["input.frequency"] = "Input line frequency (Hz)",
        ["output.voltage"] = "Output voltage (V)",
        ["output.frequency.nominal"] = "Nominal output frequency (Hz)",
        ["driver.name"] = "Driver name",
        ["driver.version"] = "Driver version",
    };
}
