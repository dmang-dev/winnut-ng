using System.Globalization;
using NutSharp;

namespace WinNutNg.Core.Monitoring;

/// <summary>
/// The status flags a UPS can be told to ignore (<see cref="Settings.UpsProfile.IgnoredStatusFlags"/>), for a UPS or
/// driver that reports them wrongly. Only flags that decide nothing: OL, OB, LB, FSD and CAL say whether the UPS is on
/// battery and when to shut down, so they always count.
/// </summary>
public static class StatusFlagFilter
{
    /// <summary>The flags that can be ignored, by their NUT names, in the order Settings shows them.</summary>
    public static IReadOnlyList<IgnorableFlag> Ignorable { get; } =
    [
        new("RB", UpsStatusCodes.ReplaceBattery),
        new("ALARM", UpsStatusCodes.Alarm),
        new("OVER", UpsStatusCodes.Overloaded),
        new("BYPASS", UpsStatusCodes.Bypass),
        new("CHRG", UpsStatusCodes.Charging),
        new("DISCHRG", UpsStatusCodes.Discharging),
    ];

    /// <summary>All the flags in <see cref="Ignorable"/>.</summary>
    public static UpsStatusCodes IgnorableMask { get; } = Ignorable.Aggregate(UpsStatusCodes.None, (all, f) => all | f.Flag);

    /// <summary>The flags a setting such as <c>"RB ALARM"</c> ignores. Names that aren't flags, or can't be ignored, count for nothing.</summary>
    public static UpsStatusCodes Parse(string? setting) => UpsStatus.Parse(setting).Flags & IgnorableMask;

    /// <summary>The setting for <paramref name="flags"/>, such as <c>"RB ALARM"</c>, in the order of <see cref="Ignorable"/>.</summary>
    public static string Format(UpsStatusCodes flags) =>
        string.Join(' ', Ignorable.Where(f => (flags & f.Flag) != 0).Select(f => f.Token));

    /// <summary>
    /// The UPS says its battery is missing (<c>ups.alarm</c> "No battery installed!") while it reports the battery's
    /// charge, and still counts RB or ALARM. Some drivers misread a UPS's flags this way: NUT's winhid driver up to 2.8.5,
    /// with APC Back-UPS models (nut#3717).
    /// </summary>
    public static bool ContradictsItself(UpsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return !snapshot.IsStale
            && (snapshot.Status.Flags & (UpsStatusCodes.ReplaceBattery | UpsStatusCodes.Alarm)) != 0
            && snapshot.Variables.TryGetValue("ups.alarm", out var alarm)
            && alarm.Contains("no battery", StringComparison.OrdinalIgnoreCase)
            && snapshot.Variables.TryGetValue("battery.charge", out var charge)
            && double.TryParse(charge, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) && percent > 0;
    }

    /// <summary>The UPS is read through NUT for Windows' winhid backend, which misreads some UPSes' flags until NUT 2.8.6.</summary>
    public static bool IsReadThroughWinhid(UpsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Variables.ContainsKey("driver.flag.winhid")
            || snapshot.Variables.GetValueOrDefault("driver.version.usb")?.StartsWith("winhid", StringComparison.OrdinalIgnoreCase) == true;
    }
}

/// <summary>A status flag that can be ignored, and its NUT name.</summary>
public sealed record IgnorableFlag(string Token, UpsStatusCodes Flag);
