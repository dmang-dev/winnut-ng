using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Shutdown;

/// <summary>
/// Starts the countdown of each <see cref="PowerSchedule"/> at its time, in local time, on its days. A schedule runs at
/// most once a day, and only within <see cref="Window"/> of its time: a computer that was off or asleep then doesn't
/// shut down late, when it may be in use. The day each one last ran is kept in a small file, so a restart that a
/// schedule itself caused can't start it again.
/// </summary>
public sealed partial class PowerScheduler : IDisposable
{
    public const string FileName = "schedules.json";

    /// <summary>How often the time is checked.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(15);

    /// <summary>How late a schedule may still start.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    private readonly Func<IReadOnlyList<PowerSchedule>> _schedules;
    private readonly Func<PowerSchedule, bool> _start;
    private readonly TimeProvider _time;
    private readonly string? _path;
    private readonly ILogger _log;
    private readonly Dictionary<Guid, string> _lastRun;
    private readonly Lock _sync = new();
    private ITimer? _timer;

    /// <param name="schedules">The schedules as they are now (they change with the settings).</param>
    /// <param name="start">Starts a schedule's countdown; false when another countdown is running.</param>
    public PowerScheduler(Func<IReadOnlyList<PowerSchedule>> schedules, Func<PowerSchedule, bool> start,
        TimeProvider? time = null, string? path = null, ILogger? log = null)
    {
        _schedules = schedules ?? throw new ArgumentNullException(nameof(schedules));
        _start = start ?? throw new ArgumentNullException(nameof(start));
        _time = time ?? TimeProvider.System;
        _path = path;
        _log = log ?? NullLogger.Instance;
        _lastRun = Load(path);
    }

    public void Start() => _timer ??= _time.CreateTimer(_ => Check(), null, CheckEvery, CheckEvery);

    /// <summary>Starts every schedule that is due now. Called by the timer; public for tests.</summary>
    public void Check()
    {
        var now = _time.GetUtcNow();
        var zone = _time.LocalTimeZone;
        IReadOnlyList<PowerSchedule> schedules;
        try
        {
            schedules = _schedules();
        }
#pragma warning disable CA1031 // A settings change racing with the timer: try again at the next tick.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCheckFailed(_log, ex);
            return;
        }

        foreach (var schedule in schedules.Where(s => s.Enabled))
        {
            if (Due(schedule, now, zone) is not { } due)
            {
                continue;
            }

            var day = due.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            lock (_sync)
            {
                if (_lastRun.TryGetValue(schedule.Id, out var last) && last == day)
                {
                    continue;
                }

                _lastRun[schedule.Id] = day;
                Save();
            }

            if (_start(schedule))
            {
                LogStarted(_log, schedule.Action, schedule.Hour, schedule.Minute);
            }
            else
            {
                LogSkipped(_log, schedule.Action, schedule.Hour, schedule.Minute);
            }
        }
    }

    /// <summary>
    /// The local time of the schedule's last occurrence if it was within <see cref="Window"/> before
    /// <paramref name="now"/>; otherwise null. Looks at yesterday too, for a schedule just before midnight.
    /// </summary>
    public static DateTimeOffset? Due(PowerSchedule schedule, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(zone);
        var local = TimeZoneInfo.ConvertTime(now, zone);
        foreach (var date in new[] { local.Date, local.Date.AddDays(-1) })
        {
            if (!schedule.Days.Contains(date.DayOfWeek))
            {
                continue;
            }

            var at = date.AddHours(schedule.Hour).AddMinutes(schedule.Minute);
            if (zone.IsInvalidTime(at))
            {
                continue; // Skipped by the change to summer time.
            }

            var occurrence = new DateTimeOffset(at, zone.GetUtcOffset(at));
            if (occurrence <= now && now - occurrence < Window)
            {
                return occurrence;
            }
        }

        return null;
    }

    /// <summary>The next time <paramref name="schedule"/> runs after <paramref name="now"/>, for display; null if never.</summary>
    public static DateTimeOffset? Next(PowerSchedule schedule, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(zone);
        if (!schedule.Enabled || schedule.Days.Count == 0)
        {
            return null;
        }

        var local = TimeZoneInfo.ConvertTime(now, zone).Date;
        for (var i = 0; i <= 8; i++)
        {
            var date = local.AddDays(i);
            var at = date.AddHours(schedule.Hour).AddMinutes(schedule.Minute);
            if (schedule.Days.Contains(date.DayOfWeek) && !zone.IsInvalidTime(at))
            {
                var occurrence = new DateTimeOffset(at, zone.GetUtcOffset(at));
                if (occurrence > now)
                {
                    return occurrence;
                }
            }
        }

        return null;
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
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_lastRun));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSaveFailed(_log, ex);
        }
    }

    private static Dictionary<Guid, string> Load(string? path)
    {
        if (path is null || !File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<Guid, string>>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }

    [LoggerMessage(LogLevel.Warning, "Scheduled {Action} at {Hour:00}:{Minute:00}: countdown started")]
    private static partial void LogStarted(ILogger logger, Platform.PowerAction action, int hour, int minute);

    [LoggerMessage(LogLevel.Information, "Scheduled {Action} at {Hour:00}:{Minute:00} skipped: another countdown is running")]
    private static partial void LogSkipped(ILogger logger, Platform.PowerAction action, int hour, int minute);

    [LoggerMessage(LogLevel.Warning, "Couldn't read the schedules")]
    private static partial void LogCheckFailed(ILogger logger, Exception ex);

    [LoggerMessage(LogLevel.Warning, "Couldn't save when the schedules last ran")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex);
}
