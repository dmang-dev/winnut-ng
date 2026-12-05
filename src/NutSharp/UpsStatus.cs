namespace NutSharp;

/// <summary>Flags parsed from the <c>ups.status</c> variable.</summary>
[Flags]
public enum UpsStatusCodes
{
    /// <summary>No known flag.</summary>
    None = 0,

    /// <summary><c>OL</c>: on mains power.</summary>
    Online = 1 << 0,

    /// <summary><c>OB</c>: on battery.</summary>
    OnBattery = 1 << 1,

    /// <summary><c>LB</c>: the battery is low; upsmon shuts down when this comes with <c>OB</c>.</summary>
    LowBattery = 1 << 2,

    /// <summary><c>HB</c>: the battery voltage is high.</summary>
    HighBattery = 1 << 3,

    /// <summary><c>RB</c>: the battery needs replacing.</summary>
    ReplaceBattery = 1 << 4,

    /// <summary><c>CHRG</c>: the battery is charging.</summary>
    Charging = 1 << 5,

    /// <summary><c>DISCHRG</c>: the battery is discharging.</summary>
    Discharging = 1 << 6,

    /// <summary><c>BYPASS</c>: the load is fed through the bypass, unprotected.</summary>
    Bypass = 1 << 7,

    /// <summary><c>CAL</c>: a runtime calibration is running.</summary>
    Calibrating = 1 << 8,

    /// <summary><c>OFF</c>: the UPS output is off.</summary>
    Off = 1 << 9,

    /// <summary><c>OVER</c>: the UPS is overloaded.</summary>
    Overloaded = 1 << 10,

    /// <summary><c>TRIM</c>: lowering a high input voltage.</summary>
    Trimming = 1 << 11,

    /// <summary><c>BOOST</c>: raising a low input voltage.</summary>
    Boosting = 1 << 12,

    /// <summary><c>FSD</c>: the primary upsmon has ordered a forced shutdown.</summary>
    ForcedShutdown = 1 << 13,

    /// <summary><c>ALARM</c>: the UPS reports an alarm (see <c>ups.alarm</c>).</summary>
    Alarm = 1 << 14,

    /// <summary><c>TEST</c>: a battery test is running.</summary>
    Testing = 1 << 15,

    /// <summary><c>ECO</c>: in an energy-saving mode.</summary>
    Eco = 1 << 16,
}

/// <summary>A parsed <c>ups.status</c> value. Unknown tokens are kept instead of failing the parse.</summary>
/// <param name="Flags">The flags this client knows.</param>
/// <param name="Raw">The value as the server sent it, trimmed.</param>
/// <param name="UnknownTokens">Tokens this client does not know, in order.</param>
public readonly record struct UpsStatus(UpsStatusCodes Flags, string Raw, IReadOnlyList<string> UnknownTokens)
{
    private static readonly Dictionary<string, UpsStatusCodes> TokenMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OL"] = UpsStatusCodes.Online,
        ["OB"] = UpsStatusCodes.OnBattery,
        ["LB"] = UpsStatusCodes.LowBattery,
        ["HB"] = UpsStatusCodes.HighBattery,
        ["RB"] = UpsStatusCodes.ReplaceBattery,
        ["CHRG"] = UpsStatusCodes.Charging,
        ["DISCHRG"] = UpsStatusCodes.Discharging,
        ["BYPASS"] = UpsStatusCodes.Bypass,
        ["CAL"] = UpsStatusCodes.Calibrating,
        ["OFF"] = UpsStatusCodes.Off,
        ["OVER"] = UpsStatusCodes.Overloaded,
        ["TRIM"] = UpsStatusCodes.Trimming,
        ["BOOST"] = UpsStatusCodes.Boosting,
        ["FSD"] = UpsStatusCodes.ForcedShutdown,
        ["ALARM"] = UpsStatusCodes.Alarm,
        ["TEST"] = UpsStatusCodes.Testing,
        ["ECO"] = UpsStatusCodes.Eco,
    };

    /// <summary>No status: no flags, an empty raw value.</summary>
    public static UpsStatus Empty { get; } = new(UpsStatusCodes.None, string.Empty, []);

    /// <summary>Whether every flag in <paramref name="flag"/> is set.</summary>
    public bool Has(UpsStatusCodes flag) => (Flags & flag) == flag;

    /// <summary>Parses a <c>ups.status</c> value such as <c>"OB DISCHRG LB"</c>; null or blank gives <see cref="Empty"/>.</summary>
    public static UpsStatus Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Empty;
        }

        var flags = UpsStatusCodes.None;
        List<string>? unknown = null;
        foreach (var token in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (TokenMap.TryGetValue(token, out var flag))
            {
                flags |= flag;
            }
            else
            {
                (unknown ??= []).Add(token);
            }
        }

        return new UpsStatus(flags, raw.Trim(), (IReadOnlyList<string>?)unknown ?? []);
    }

    /// <summary>The value as the server sent it.</summary>
    public override string ToString() => Raw;
}
