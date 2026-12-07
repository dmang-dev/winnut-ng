using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.History;

/// <summary>Where a battery's date came from.</summary>
public enum BatteryDateSource
{
    /// <summary>Entered in Settings.</summary>
    User,

    /// <summary>The UPS's <c>battery.date</c>, usually when the battery was installed.</summary>
    Ups,

    /// <summary>The UPS's <c>battery.mfr.date</c>, when the battery was made.</summary>
    Manufactured,
}

/// <summary>A battery's date and where it came from.</summary>
public sealed record BatteryDate(DateOnly Date, BatteryDateSource Source)
{
    /// <summary>When the battery reaches <paramref name="years"/>; null when there is no reminder.</summary>
    public DateOnly? ReplaceBy(int years) => years > 0 ? Date.AddYears(years) : null;

    /// <summary>Whole months since the date, never negative.</summary>
    public int MonthsOld(DateOnly today) =>
        Math.Max(0, ((today.Year - Date.Year) * 12) + today.Month - Date.Month - (today.Day < Date.Day ? 1 : 0));
}

/// <summary>
/// The same outage load, a month or more apart, with the charge falling faster the second time: a sign, not proof, that
/// the battery holds less than it did.
/// </summary>
/// <param name="Earlier">The earliest comparable outage.</param>
/// <param name="Latest">The latest one that says anything.</param>
public sealed record DrainComparison(OutageRecord Earlier, OutageRecord Latest)
{
    /// <summary>How many times as fast the charge fell in <see cref="Latest"/> as in <see cref="Earlier"/>.</summary>
    public double Ratio => Latest.ChargeFallPerMinute!.Value / Earlier.ChargeFallPerMinute!.Value;
}

/// <summary>The battery's age, and what the outages say about how it holds up.</summary>
public static class BatteryHealth
{
    /// <summary>An outage says something about the battery only with readings this far apart...</summary>
    public static readonly TimeSpan MinimumSpan = TimeSpan.FromMinutes(3);

    /// <summary>...a fall of at least this many points...</summary>
    public const double MinimumFall = 3;

    /// <summary>...from at least this charge, so outages start from about the same place...</summary>
    public const double MinimumStartCharge = 80;

    /// <summary>...and a load of at least this, since a nearly idle UPS hardly drains.</summary>
    public const double MinimumLoad = 5;

    /// <summary>Outages compared are at least this far apart: batteries don't age in days.</summary>
    public static readonly TimeSpan MinimumApart = TimeSpan.FromDays(30);

    private static readonly string[] DateFormats =
        ["yyyy/MM/dd", "yyyy-MM-dd", "yyyy.MM.dd", "yyyyMMdd", "MM/dd/yy", "MM/dd/yyyy", "dd.MM.yyyy", "yyyy/M/d", "M/d/yyyy"];

    /// <summary>
    /// A date as UPSes report it: ISO (2024-05-14), with slashes (2024/05/14) or APC's month first (05/14/24). Null for
    /// anything else, for "not set" placeholders, and for dates before 1990 or in the future.
    /// </summary>
    public static DateOnly? ParseDate(string? text, DateOnly today)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text)
            || !DateOnly.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return null;
        }

        return date.Year >= 1990 && date <= today.AddDays(1) ? date : null;
    }

    /// <summary>APC's <c>battery.date</c> on a UPS where nobody set it.</summary>
    public static readonly DateOnly ApcUnsetDate = new(2001, 9, 25);

    /// <summary>
    /// The date entered in Settings, else the UPS's battery date, else its manufacturing date; null if none. The UPS's
    /// battery date is passed over when it is APC's "not set" date or earlier than the battery or the UPS was made.
    /// </summary>
    public static BatteryDate? DateOf(UpsProfile profile, IReadOnlyDictionary<string, string>? variables, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.BatteryDate is { } entered)
        {
            return new BatteryDate(entered, BatteryDateSource.User);
        }

        var made = ParseDate(variables?.GetValueOrDefault("battery.mfr.date"), today);
        var upsMade = ParseDate(variables?.GetValueOrDefault("ups.mfr.date"), today);
        if (ParseDate(variables?.GetValueOrDefault("battery.date"), today) is { } installed
            && installed != ApcUnsetDate && !(installed < made) && !(installed < upsMade))
        {
            return new BatteryDate(installed, BatteryDateSource.Ups);
        }

        return made is { } date ? new BatteryDate(date, BatteryDateSource.Manufactured) : null;
    }

    /// <summary>Whether an outage's readings say anything about the battery (see the minimums above).</summary>
    public static bool IsTelling(OutageRecord outage)
    {
        ArgumentNullException.ThrowIfNull(outage);
        return outage is { StartCharge: >= MinimumStartCharge, AverageLoad: >= MinimumLoad, StartChargeTime: { } from, EndChargeTime: { } to }
            && to - from >= MinimumSpan
            && outage.StartCharge - outage.EndCharge >= MinimumFall;
    }

    /// <summary>Whether two average loads are close enough to compare: within 5 points or a quarter, whichever is more.</summary>
    public static bool SimilarLoad(double a, double b) => Math.Abs(a - b) <= Math.Max(5, 0.25 * Math.Max(a, b));

    /// <summary>
    /// The latest telling outage of <paramref name="profileId"/> beside the earliest one at a similar load at least
    /// <see cref="MinimumApart"/> before it; null when there is no such pair.
    /// </summary>
    public static DrainComparison? CompareDrain(IEnumerable<OutageRecord> outages, Guid profileId)
    {
        ArgumentNullException.ThrowIfNull(outages);
        var telling = outages.Where(o => o.ProfileId == profileId && IsTelling(o)).OrderBy(o => o.Start).ToList();
        if (telling.Count < 2)
        {
            return null;
        }

        var latest = telling[^1];
        var earlier = telling.FirstOrDefault(o => latest.Start - o.Start >= MinimumApart && SimilarLoad(o.AverageLoad!.Value, latest.AverageLoad!.Value));
        return earlier is null ? null : new DrainComparison(earlier, latest);
    }
}

/// <summary>
/// Which UPSes have had their "replace battery" (RB) flag reported, so that a flag that stays on is reported once: not
/// again after every reconnect or restart. Forgotten when the flag goes away, so it is reported if it comes back. Kept
/// in a small file when given a path. Thread-safe.
/// </summary>
public sealed partial class ReplaceBatteryMemory
{
    public const string FileName = "replace-battery.json";

    private readonly Lock _sync = new();
    private readonly string? _path;
    private readonly ILogger _log;
    private readonly HashSet<Guid> _reported;

    public ReplaceBatteryMemory(string? path, ILogger log)
    {
        _path = path;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _reported = Load(path);
    }

    /// <summary>Whether the UPS's RB flag is news: true the first time, false while it is remembered.</summary>
    public bool Report(Guid profileId)
    {
        lock (_sync)
        {
            if (!_reported.Add(profileId))
            {
                return false;
            }

            Save();
            return true;
        }
    }

    /// <summary>The UPS's flag is off: the next time it is on, it is news again.</summary>
    public void Forget(Guid profileId)
    {
        lock (_sync)
        {
            if (_reported.Remove(profileId))
            {
                Save();
            }
        }
    }

    private void Save()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_reported));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSaveFailed(_log, ex);
        }
    }

    private static HashSet<Guid> Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                return JsonSerializer.Deserialize<HashSet<Guid>>(File.ReadAllText(path)) ?? [];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Lost: at worst the flag is reported once more.
        }

        return [];
    }

    [LoggerMessage(LogLevel.Warning, "Could not save which UPSes' replace-battery flag was reported")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex);
}

/// <summary>
/// Says when a UPS's battery has reached the replacement age set for it: once, then every 30 days until its date
/// changes. What was said is kept in a small file, so a restart doesn't say it again. Thread-safe.
/// </summary>
public sealed partial class BatteryReminder
{
    public const string FileName = "battery-reminders.json";

    public static readonly TimeSpan Every = TimeSpan.FromDays(30);

    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(1);

    private readonly Lock _sync = new();
    private readonly TimeProvider _time;
    private readonly string? _path;
    private readonly ILogger _log;
    private readonly Dictionary<Guid, Reminded> _reminded;
    private readonly Dictionary<Guid, (DateTimeOffset Time, int Years, DateOnly? Entered)> _checked = [];

    public BatteryReminder(TimeProvider time, string? path, ILogger log)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _path = path;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _reminded = Load(path);
    }

    /// <summary>When a UPS's battery was last said to be due, and its date then.</summary>
    public sealed record Reminded(DateOnly Date, DateTimeOffset Time);

    /// <summary>
    /// The battery's date when it is time to say it is due, otherwise null. Looks at most once an hour per UPS, or at
    /// once after its settings change.
    /// </summary>
    public BatteryDate? Check(UpsProfile profile, IReadOnlyDictionary<string, string>? variables)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.BatteryReplaceYears <= 0)
        {
            return null;
        }

        var now = _time.GetUtcNow();
        lock (_sync)
        {
            if (_checked.TryGetValue(profile.Id, out var last) && now - last.Time < CheckEvery && now >= last.Time
                && last.Years == profile.BatteryReplaceYears && last.Entered == profile.BatteryDate)
            {
                return null;
            }

            _checked[profile.Id] = (now, profile.BatteryReplaceYears, profile.BatteryDate);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _time.LocalTimeZone).DateTime);
            if (BatteryHealth.DateOf(profile, variables, today) is not { } date || date.ReplaceBy(profile.BatteryReplaceYears) > today)
            {
                return null;
            }

            if (_reminded.TryGetValue(profile.Id, out var said) && said.Date == date.Date && now - said.Time < Every && now >= said.Time)
            {
                return null;
            }

            _reminded[profile.Id] = new Reminded(date.Date, now);
            Save();
            return date;
        }
    }

    private void Save()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_reminded));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSaveFailed(_log, ex);
        }
    }

    private static Dictionary<Guid, Reminded> Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                return JsonSerializer.Deserialize<Dictionary<Guid, Reminded>>(File.ReadAllText(path)) ?? [];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Lost: at worst a reminder comes once more.
        }

        return [];
    }

    [LoggerMessage(LogLevel.Warning, "Could not save when battery reminders were last given")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex);
}
