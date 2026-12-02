using System.Globalization;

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
}

/// <summary>Fills in values many UPSes do not report, using the same rules as WinNUT-Client 2.x.</summary>
public static class PowerEstimator
{
    public const double PowerFactor = 0.8;

    public static (double? Watts, PowerMethod Method) EstimateOutputPower(IReadOnlyDictionary<string, string> v)
    {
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
            if (Number(v, "ups.realpower.nominal") is { } realNominal)
            {
                return (realNominal * load / 100.0, PowerMethod.NominalRealPowerTimesLoad);
            }

            if (Number(v, "ups.power.nominal") is { } apparentNominal)
            {
                return (apparentNominal * PowerFactor * load / 100.0, PowerMethod.NominalApparentPowerTimesLoad);
            }

            if (Number(v, "input.current.nominal") is { } currentNominal && Number(v, "input.voltage.nominal") is { } voltageNominal)
            {
                return (currentNominal * voltageNominal * PowerFactor * load / 100.0, PowerMethod.NominalInputTimesLoad);
            }
        }

        if (Number(v, "output.current") is { } current && Number(v, "output.voltage") is { } voltage)
        {
            return (current * voltage * PowerFactor, PowerMethod.OutputCurrentTimesVoltage);
        }

        return (null, PowerMethod.Unavailable);
    }

    /// <summary>Rough charge for lead-acid batteries from voltage, assuming 12 V blocks (11.6 V empty, 13.6 V full).</summary>
    public static double? EstimateChargeFromVoltage(double batteryVoltage)
    {
        var blocks = Math.Floor(batteryVoltage / 12);
        if (blocks < 1)
        {
            return null;
        }

        var charge = Math.Floor((batteryVoltage - (11.6 * blocks)) / (0.02 * blocks));
        return Math.Clamp(charge, 0, 100);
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
