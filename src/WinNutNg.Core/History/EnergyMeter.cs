using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.History;

/// <summary>The energy one UPS delivered on one local day.</summary>
/// <param name="Estimated">Some of it came from watts worked out from the load and rated power, not measured by the UPS.</param>
public sealed record EnergyDay(Guid ProfileId, DateOnly Day, double WattHours, bool Estimated);

/// <summary>
/// Adds up the energy each UPS delivers from the watts in its readings: between two fresh readings at most
/// <see cref="MaxGap"/> apart, the average of their watts times the time between them. Nothing is counted across a gap,
/// so time without readings counts as unknown, not as zero or as the last value. Kept per local day for
/// <see cref="KeepDays"/> days, plus a total that only grows, in <c>energy.json</c>, saved every few minutes and when
/// it stops. Thread-safe; never throws into the engine.
/// </summary>
public sealed partial class EnergyMeter : IDisposable
{
    public const string FileName = "energy.json";

    /// <summary>Two readings further apart than this aren't joined: what happened between them is unknown.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(2);

    /// <summary>Two years of days, so a month can be compared with the same month a year before.</summary>
    public const int KeepDays = 731;

    private static readonly TimeSpan SaveInterval = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly Lock _sync = new();
    private readonly TimeProvider _time;
    private readonly string? _path;
    private readonly ILogger _log;
    private readonly Dictionary<Guid, UpsEnergy> _data;
    private readonly Dictionary<Guid, (DateTimeOffset Time, double Watts, bool Estimated)> _last = [];
    private DateTimeOffset _lastSave;
    private bool _dirty;
    private bool _failed;

    public EnergyMeter(TimeProvider time, string? path, ILogger log)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _path = path;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _data = Load(path);
        _lastSave = _time.GetUtcNow();
    }

    public void OnUpsChanged(UpsInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        lock (_sync)
        {
            var id = info.Profile.Id;
            if (info is not { State: MonitorState.Connected, Snapshot: { IsStale: false, OutputPower: { } watts } snapshot }
                || !double.IsFinite(watts) || watts < 0)
            {
                // A gap starts: the next reading begins afresh.
                _last.Remove(id);
                return;
            }

            var now = _time.GetUtcNow();
            var estimated = !snapshot.PowerMethod.IsMeasured();
            if (_last.TryGetValue(id, out var previous) && now > previous.Time && now - previous.Time <= MaxGap)
            {
                var wattHours = (previous.Watts + watts) / 2 * (now - previous.Time).TotalHours;
                Add(id, Today(now), wattHours, estimated || previous.Estimated);
            }

            _last[id] = (now, watts, estimated);
            if (_dirty && now - _lastSave >= SaveInterval)
            {
                Save(now);
            }
        }
    }

    /// <summary>The days since <paramref name="since"/> (local), oldest first, every UPS.</summary>
    public IReadOnlyList<EnergyDay> Read(DateOnly since)
    {
        lock (_sync)
        {
            var days = new List<EnergyDay>();
            foreach (var (id, ups) in _data)
            {
                foreach (var (key, day) in ups.Days)
                {
                    if (ParseDay(key) is { } date && date >= since)
                    {
                        days.Add(new EnergyDay(id, date, day.Wh, day.Estimated));
                    }
                }
            }

            days.Sort((a, b) => a.Day != b.Day ? a.Day.CompareTo(b.Day) : a.ProfileId.CompareTo(b.ProfileId));
            return days;
        }
    }

    /// <summary>
    /// Everything counted for the UPS so far, in watt-hours; it only grows (unless the file is lost). Null before the
    /// first count.
    /// </summary>
    public double? Total(Guid profileId)
    {
        lock (_sync)
        {
            return _data.TryGetValue(profileId, out var ups) ? ups.TotalWh : null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_dirty)
            {
                Save(_time.GetUtcNow());
            }
        }
    }

    private DateOnly Today(DateTimeOffset now) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _time.LocalTimeZone).DateTime);

    private void Add(Guid id, DateOnly day, double wattHours, bool estimated)
    {
        if (!_data.TryGetValue(id, out var ups))
        {
            _data[id] = ups = new UpsEnergy();
        }

        var key = Key(day);
        if (!ups.Days.TryGetValue(key, out var entry))
        {
            ups.Days[key] = entry = new DayEnergy();
        }

        entry.Wh += wattHours;
        entry.Estimated |= estimated;
        ups.TotalWh += wattHours;
        _dirty = true;
    }

    private void Save(DateTimeOffset now)
    {
        _lastSave = now;
        var oldest = Today(now).AddDays(-KeepDays);
        foreach (var ups in _data.Values)
        {
            foreach (var key in ups.Days.Keys.Where(k => ParseDay(k) is not { } d || d < oldest).ToList())
            {
                ups.Days.Remove(key);
            }
        }

        if (_path is null)
        {
            _dirty = false;
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_data, Json));
            File.Move(temp, _path, overwrite: true);
            _dirty = false;
            _failed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Said once until it works again; the counts stay in memory meanwhile.
            if (!_failed)
            {
                LogSaveFailed(_log, ex);
                _failed = true;
            }
        }
    }

    private static Dictionary<Guid, UpsEnergy> Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                return JsonSerializer.Deserialize<Dictionary<Guid, UpsEnergy>>(File.ReadAllText(path), Json) ?? [];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Lost: counting starts again; Home Assistant takes a total that drops as a new start.
        }

        return [];
    }

    private static string Key(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly? ParseDay(string key) =>
        DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    internal sealed class UpsEnergy
    {
        public double TotalWh { get; set; }

        public Dictionary<string, DayEnergy> Days { get; set; } = [];
    }

    internal sealed class DayEnergy
    {
        public double Wh { get; set; }

        public bool Estimated { get; set; }
    }

    [LoggerMessage(LogLevel.Warning, "Could not save the energy counts")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex);
}
