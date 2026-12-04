using System.Collections.Concurrent;

namespace WinNutNg.Testing;

/// <summary>One UPS served by <see cref="FakeNutServer"/>.</summary>
public sealed class FakeUps
{
    public FakeUps(string name, string description = "")
    {
        Name = name;
        Description = description;
    }

    public string Name { get; }

    public string Description { get; set; }

    public ConcurrentDictionary<string, string> Variables { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, string> Descriptions { get; } = new(StringComparer.Ordinal);

    /// <summary>Instant commands, name to description.</summary>
    public ConcurrentDictionary<string, string> Commands { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, byte> Writable { get; } = new(StringComparer.Ordinal);

    /// <summary>What <c>GET TYPE</c> answers after the variable name, such as <c>RW ENUM</c>; by default NUMBER, with RW if writable.</summary>
    public ConcurrentDictionary<string, string> Types { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, string[]> Enums { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, (string Min, string Max)[]> Ranges { get; } = new(StringComparer.Ordinal);

    public ConcurrentQueue<string> ExecutedCommands { get; } = new();

    /// <summary>When set, data queries answer <c>ERR DATA-STALE</c>.</summary>
    public bool DataStale { get; set; }

    /// <summary>When cleared, data queries answer <c>ERR DRIVER-NOT-CONNECTED</c>.</summary>
    public bool DriverConnected { get; set; } = true;

    public string this[string variable]
    {
        get => Variables[variable];
        set => Variables[variable] = value;
    }

    public FakeUps Set(string variable, string value, string? description = null)
    {
        Variables[variable] = value;
        if (description is not null)
        {
            Descriptions[variable] = description;
        }

        return this;
    }

    public FakeUps Remove(string variable)
    {
        Variables.TryRemove(variable, out _);
        return this;
    }

    /// <summary>Seeds the variables a typical 230 V line-interactive UPS reports.</summary>
    public FakeUps WithTypicalVariables(string model = "Back-UPS Pro 1500")
    {
        Set("device.mfr", "American Power Conversion", "Device manufacturer");
        Set("device.model", model, "Device model");
        Set("device.serial", "3B1234X56789", "Device serial number");
        Set("device.type", "ups", "Device type");
        Set("ups.mfr", "American Power Conversion", "UPS manufacturer");
        Set("ups.model", model, "UPS model");
        Set("ups.serial", "3B1234X56789", "UPS serial number");
        Set("ups.firmware", "950.e3 .D", "UPS firmware");
        Set("ups.status", "OL CHRG", "UPS status");
        Set("ups.load", "23", "Load on UPS (percent)");
        Set("ups.realpower.nominal", "900", "UPS real power rating (W)");
        Set("ups.beeper.status", "enabled", "UPS beeper status");
        Set("battery.charge", "100", "Battery charge (percent)");
        Set("battery.charge.low", "10", "Remaining battery level when UPS switches to LB (percent)");
        Set("battery.runtime", "2460", "Battery runtime (seconds)");
        Set("battery.runtime.low", "120", "Remaining battery runtime when UPS switches to LB (seconds)");
        Set("battery.voltage", "27.3", "Battery voltage (V)");
        Set("battery.voltage.nominal", "24.0", "Nominal battery voltage (V)");
        Set("battery.type", "PbAc", "Battery chemistry");
        Set("input.voltage", "231.0", "Input voltage (V)");
        Set("input.voltage.nominal", "230", "Nominal input voltage (V)");
        Set("input.frequency", "50.0", "Input line frequency (Hz)");
        Set("output.voltage", "230.0", "Output voltage (V)");
        Set("output.frequency.nominal", "50", "Nominal output frequency (Hz)");
        Set("driver.name", "usbhid-ups", "Driver name");
        Set("driver.version", "2.8.2", "Driver version - NUT release");

        Commands["beeper.disable"] = "Disable the UPS beeper";
        Commands["beeper.enable"] = "Enable the UPS beeper";
        Commands["test.battery.start.quick"] = "Start a quick battery test";
        Writable["battery.charge.low"] = 0;
        return this;
    }
}
