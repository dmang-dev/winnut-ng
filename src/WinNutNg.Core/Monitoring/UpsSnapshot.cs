using NutSharp;
using WinNutNg.Core.Settings;
using static WinNutNg.Core.Monitoring.PowerEstimator;

namespace WinNutNg.Core.Monitoring;

/// <summary>Everything known about a UPS at one moment, derived from one <c>LIST VAR</c> reply.</summary>
public sealed record UpsSnapshot
{
    public required string UpsName { get; init; }

    public required DateTimeOffset Timestamp { get; init; }

    public required IReadOnlyDictionary<string, string> Variables { get; init; }

    /// <summary>The server answered DATA-STALE or DRIVER-NOT-CONNECTED; values are from the last good reading.</summary>
    public bool IsStale { get; init; }

    /// <summary>
    /// The UPS's status, without the flags in <see cref="IgnoredFlags"/>, so nothing acts on those. <see cref="UpsStatus.Raw"/>
    /// and <see cref="Variables"/> keep everything the UPS sent.
    /// </summary>
    public UpsStatus Status { get; init; } = UpsStatus.Empty;

    /// <summary>Flags the UPS reported that this UPS's settings ignore (<see cref="UpsProfile.IgnoredStatusFlags"/>).</summary>
    public UpsStatusCodes IgnoredFlags { get; init; }

    public string? Manufacturer { get; init; }

    public string? Model { get; init; }

    public string? Serial { get; init; }

    public string? Firmware { get; init; }

    public double? BatteryCharge { get; init; }

    public bool BatteryChargeEstimated { get; init; }

    public double? BatteryVoltage { get; init; }

    public TimeSpan? BatteryRuntime { get; init; }

    public bool BatteryRuntimeEstimated { get; init; }

    public double? InputVoltage { get; init; }

    public double? InputFrequency { get; init; }

    public double? OutputVoltage { get; init; }

    public double? Load { get; init; }

    public double? OutputPower { get; init; }

    public PowerMethod PowerMethod { get; init; }

    public double? InputVoltageNominal { get; init; }

    public double? BatteryVoltageNominal { get; init; }

    public double? FrequencyNominal { get; init; }

    public double? RealPowerNominal { get; init; }

    /// <summary>When the monitor first saw this UPS on battery in the current outage; null while on mains.</summary>
    public DateTimeOffset? OnBatterySince { get; init; }

    /// <summary>
    /// FSD was already set, with the UPS on mains, when monitoring started, and hasn't cleared since. Such a flag is
    /// most likely left over from an earlier event, so it isn't acted on unless the UPS goes on battery.
    /// </summary>
    public bool ForcedShutdownAtStart { get; init; }

    public bool IsOnBattery => Status.Has(UpsStatusCodes.OnBattery);

    /// <summary>
    /// On mains: <c>OL</c>, or <c>CAL</c> without <c>OB</c>. A calibration runs only with mains present, and NUT's
    /// <c>onlinedischarge_calibration</c> option reports <c>CAL</c> in place of <c>OL</c> for a UPS that says it is
    /// discharging while on mains. Without this, such a UPS would never be seen back on mains after an outage.
    /// </summary>
    public bool IsOnline => Status.Has(UpsStatusCodes.Online) || (Status.Has(UpsStatusCodes.Calibrating) && !IsOnBattery);

    /// <summary>This reading with the flags in <paramref name="ignored"/> ignored, in place of any it ignored before.</summary>
    public UpsSnapshot Ignoring(UpsStatusCodes ignored)
    {
        var reported = Status.Flags | IgnoredFlags;
        return this with { Status = Status with { Flags = reported & ~ignored }, IgnoredFlags = reported & ignored };
    }

    /// <summary>The user's rated values that went into the estimates, kept so a copy rebuilt from the variables matches.</summary>
    public PowerOverrides? Overrides { get; init; }

    public static UpsSnapshot FromVariables(string upsName, IReadOnlyDictionary<string, string> v, DateTimeOffset timestamp,
        PowerOverrides? overrides = null)
    {
        var batteryVoltage = Number(v, "battery.voltage");
        var outputVoltage = Number(v, "output.voltage");
        var load = Number(v, "ups.load");

        var charge = Number(v, "battery.charge");
        var chargeEstimated = false;
        if (charge is not (>= 0 and <= 100))
        {
            var (empty, full) = BatteryVoltageLimits(v, overrides);
            charge = batteryVoltage is > 0 ? EstimateChargeFromVoltage(batteryVoltage.Value, empty, full) : null;
            chargeEstimated = charge is not null;
        }

        TimeSpan? runtime = Number(v, "battery.runtime") is { } seconds and >= 0 ? TimeSpan.FromSeconds(seconds) : null;
        var runtimeEstimated = false;
        if (runtime is null && outputVoltage is { } ov && batteryVoltage is { } bv && Number(v, "battery.capacity") is { } cap && charge is { } c)
        {
            runtime = EstimateRuntime(ov, bv, cap, c, load ?? 0);
            runtimeEstimated = runtime is not null;
        }

        var (power, method) = EstimateOutputPower(v, overrides);

        return new UpsSnapshot
        {
            UpsName = upsName,
            Timestamp = timestamp,
            Variables = v,
            Status = UpsStatus.Parse(v.GetValueOrDefault("ups.status")),
            Manufacturer = Text(v, "ups.mfr", "device.mfr"),
            Model = Text(v, "ups.model", "device.model"),
            Serial = Text(v, "ups.serial", "device.serial"),
            Firmware = Text(v, "ups.firmware"),
            BatteryCharge = charge,
            BatteryChargeEstimated = chargeEstimated,
            BatteryVoltage = batteryVoltage,
            BatteryRuntime = runtime,
            BatteryRuntimeEstimated = runtimeEstimated,
            InputVoltage = Number(v, "input.voltage"),
            InputFrequency = Number(v, "input.frequency") ?? Number(v, "output.frequency"),
            OutputVoltage = outputVoltage,
            Load = load,
            OutputPower = power is { } p ? Math.Round(p, 1) : null,
            PowerMethod = method,
            InputVoltageNominal = Number(v, "input.voltage.nominal") ?? Number(v, "output.voltage.nominal"),
            BatteryVoltageNominal = Number(v, "battery.voltage.nominal"),
            FrequencyNominal = Number(v, "input.frequency.nominal") ?? Number(v, "output.frequency.nominal"),
            RealPowerNominal = Number(v, "ups.realpower.nominal"),
            Overrides = overrides,
        };
    }

    private static string? Text(IReadOnlyDictionary<string, string> v, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            if (v.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }
}
