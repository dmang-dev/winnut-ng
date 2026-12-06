using System.Globalization;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Monitoring;

/// <summary>Which variables the output power figure came from.</summary>
public enum PowerMethod
{
    Unavailable,

    /// <summary><c>output.realpower</c> as reported.</summary>
    OutputRealPower,

    /// <summary><c>ups.realpower</c> as reported.</summary>
    UpsRealPower,

    /// <summary><c>ups.realpower.nominal</c> × <c>ups.load</c>.</summary>
    NominalRealPowerTimesLoad,

    /// <summary><c>ups.power.nominal</c> (VA) × power factor × <c>ups.load</c>.</summary>
    NominalApparentPowerTimesLoad,

    /// <summary><c>input.current.nominal</c> × <c>input.voltage.nominal</c> × power factor × <c>ups.load</c>.</summary>
    NominalInputTimesLoad,

    /// <summary><c>output.current</c> × <c>output.voltage</c> × power factor.</summary>
    OutputCurrentTimesVoltage,

    /// <summary>The user's rated watts × <c>ups.load</c>.</summary>
    UserNominalRealPowerTimesLoad,

    /// <summary>The user's rated VA × power factor × <c>ups.load</c>.</summary>
    UserNominalApparentPowerTimesLoad,
}

/// <summary>Fills in values many UPSes do not report, using the same rules as WinNUT-Client 2.x.</summary>
public static class PowerEstimator
{
    public const double PowerFactor = 0.8;

    /// <summary>Whether the watts were reported by the UPS rather than worked out from the load and rated values.</summary>
    public static bool IsMeasured(this PowerMethod method) => method is PowerMethod.OutputRealPower or PowerMethod.UpsRealPower;

    /// <summary>
    /// Output power: measured if the UPS reports it, else from the rated values (the user's before the UPS's) and the
    /// load, else from output current and voltage.
    /// </summary>
    public static (double? Watts, PowerMethod Method) EstimateOutputPower(IReadOnlyDictionary<string, string> v, PowerOverrides? overrides = null)
    {
        var powerFactor = overrides?.PowerFactor ?? PowerFactor;
        if (Number(v, "output.realpower") is { } outputReal)
        {
            return (outputReal, PowerMethod.OutputRealPower);
        }

        if (Number(v, "ups.realpower") is { } upsReal)
        {
            return (upsReal, PowerMethod.UpsRealPower);
        }

        if (Number(v, "ups.load") is { } load)
        {
            if (overrides?.NominalWatts is { } userWatts)
            {
                return (userWatts * load / 100.0, PowerMethod.UserNominalRealPowerTimesLoad);
            }

            if (overrides?.NominalVa is { } userVa)
            {
                return (userVa * powerFactor * load / 100.0, PowerMethod.UserNominalApparentPowerTimesLoad);
            }

            if (Number(v, "ups.realpower.nominal") is { } realNominal)
            {
                return (realNominal * load / 100.0, PowerMethod.NominalRealPowerTimesLoad);
            }

            if (Number(v, "ups.power.nominal") is { } apparentNominal)
            {
                return (apparentNominal * powerFactor * load / 100.0, PowerMethod.NominalApparentPowerTimesLoad);
            }

            if (Number(v, "input.current.nominal") is { } currentNominal && Number(v, "input.voltage.nominal") is { } voltageNominal)
            {
                return (currentNominal * voltageNominal * powerFactor * load / 100.0, PowerMethod.NominalInputTimesLoad);
            }
        }

        if (Number(v, "output.current") is { } current && Number(v, "output.voltage") is { } voltage)
        {
            return (current * voltage * powerFactor, PowerMethod.OutputCurrentTimesVoltage);
        }

        return (null, PowerMethod.Unavailable);
    }

    /// <summary>
    /// Rough charge from battery voltage, linear between <paramref name="empty"/> and <paramref name="full"/>. A limit
    /// that isn't given is guessed for lead-acid 12 V blocks: 11.6 V empty and 13.6 V full per block.
    /// </summary>
    public static double? EstimateChargeFromVoltage(double batteryVoltage, double? empty = null, double? full = null)
    {
        if (empty is null || full is null)
        {
            var blocks = Math.Floor(batteryVoltage / 12);
            if (blocks < 1)
            {
                return null;
            }

            empty ??= 11.6 * blocks;
            full ??= 13.6 * blocks;
        }

        if (full <= empty)
        {
            return null;
        }

        var charge = Math.Floor((batteryVoltage - empty.Value) * 100 / (full.Value - empty.Value));
        return Math.Clamp(charge, 0, 100);
    }

    /// <summary>
    /// The voltage limits for <see cref="EstimateChargeFromVoltage"/>: the user's, then <c>battery.voltage.low</c> and
    /// <c>battery.voltage.high</c> if the UPS reports a sensible pair; null for a limit to be guessed.
    /// </summary>
    public static (double? Empty, double? Full) BatteryVoltageLimits(IReadOnlyDictionary<string, string> v, PowerOverrides? overrides = null)
    {
        double? empty = overrides?.BatteryVoltageEmpty;
        double? full = overrides?.BatteryVoltageFull;
        if (Number(v, "battery.voltage.low") is { } low and > 0 && Number(v, "battery.voltage.high") is { } high && high > low)
        {
            empty ??= low;
            full ??= high;
        }

        return (empty, full);
    }

    /// <summary>Rough runtime from battery capacity (Ah), charge and load when the UPS does not report it.</summary>
    public static TimeSpan? EstimateRuntime(double outputVoltage, double batteryVoltage, double capacityAh, double chargePercent, double loadPercent)
    {
        if (outputVoltage <= 0 || batteryVoltage <= 0 || capacityAh <= 0 || chargePercent < 0)
        {
            return null;
        }

        var derating = loadPercent switch
        {
            >= 76 => 0.4,
            >= 51 => 0.3,
            _ => 0.5,
        };

        var load = loadPercent > 0 ? loadPercent : 0.1;
        var batteryCurrent = outputVoltage * load / (batteryVoltage * 100);
        var seconds = Math.Floor(capacityAh * 0.6 * chargePercent * (1 - derating) * 3600 / (batteryCurrent * 100));
        return seconds is >= 0 and < 7 * 86_400 ? TimeSpan.FromSeconds(seconds) : null;
    }

    public static double? Number(IReadOnlyDictionary<string, string> variables, string name) =>
        variables.TryGetValue(name, out var raw)
        && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && double.IsFinite(value)
            ? value
            : null;
}
