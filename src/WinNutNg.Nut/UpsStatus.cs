namespace WinNutNg.Nut;

/// <summary>Flags parsed from the <c>ups.status</c> variable.</summary>
[Flags]
public enum UpsStatusCodes
{
    None = 0,
    Online = 1 << 0,            // OL
    OnBattery = 1 << 1,         // OB
    LowBattery = 1 << 2,        // LB
    HighBattery = 1 << 3,       // HB
    ReplaceBattery = 1 << 4,    // RB
    Charging = 1 << 5,          // CHRG
    Discharging = 1 << 6,       // DISCHRG
    Bypass = 1 << 7,            // BYPASS
    Calibrating = 1 << 8,       // CAL
    Off = 1 << 9,               // OFF
    Overloaded = 1 << 10,       // OVER
    Trimming = 1 << 11,         // TRIM
    Boosting = 1 << 12,         // BOOST
    ForcedShutdown = 1 << 13,   // FSD
    Alarm = 1 << 14,            // ALARM
    Testing = 1 << 15,          // TEST
    Eco = 1 << 16,              // ECO
}

/// <summary>A parsed <c>ups.status</c> value. Unknown tokens are kept instead of failing the parse.</summary>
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

    public static UpsStatus Empty { get; } = new(UpsStatusCodes.None, string.Empty, []);

    public bool Has(UpsStatusCodes flag) => (Flags & flag) == flag;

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

    public override string ToString() => Raw;
}
