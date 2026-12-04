using System.Text.Json;
using Microsoft.Extensions.Logging;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Nut;

namespace WinNutNg.Core.Control;

/// <summary>
/// Starts each UPS's scheduled battery test (<see cref="UpsProfile.BatteryTestDays"/>) during its hour
/// (<see cref="UpsProfile.BatteryTestHour"/>), but only while the UPS is connected, on mains, charged, and no shutdown
/// is pending. A test that couldn't start is tried again the next day. When each UPS was last tried is kept in a small
/// file, so a restart doesn't test again.
/// </summary>
public sealed partial class BatteryTestScheduler : IDisposable
{
    public const string FileName = "battery-tests.json";

    /// <summary>How often the schedule is checked.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(5);

    /// <summary>A test is started only with at least this charge, so the result means something and an outage after it finds a full battery.</summary>
    public const double MinimumCharge = 90;

    private readonly Func<IReadOnlyList<UpsInfo>> _upses;
    private readonly Func<bool> _shutdownPending;
    private readonly Func<UpsProfile, CancellationToken, Task<ControlResult>> _start;
    private readonly Action<UpsInfo, ControlResult> _report;
    private readonly TimeProvider _time;
    private readonly string? _path;
    private readonly ILogger _log;
    private readonly Dictionary<Guid, Attempt> _attempts;
    private readonly CancellationTokenSource _stop = new();
    private ITimer? _timer;
    private int _checking;

    public BatteryTestScheduler(Func<IReadOnlyList<UpsInfo>> upses, Func<bool> shutdownPending,
        Func<UpsProfile, CancellationToken, Task<ControlResult>> start, Action<UpsInfo, ControlResult> report,
        TimeProvider? time = null, string? path = null, ILogger? log = null)
    {
        _upses = upses;
        _shutdownPending = shutdownPending;
        _start = start;
        _report = report;
        _time = time ?? TimeProvider.System;
        _path = path;
        _log = log ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _attempts = Load(path);
    }

    /// <summary>When a UPS's test was last tried, and whether it started.</summary>
    public sealed record Attempt(DateTimeOffset Time, bool Started);

    public void Start() => _timer ??= _time.CreateTimer(_ => _ = CheckAsync(), null, CheckEvery, CheckEvery);

    public Attempt? LastAttempt(Guid profileId)
    {
        lock (_attempts)
        {
            return _attempts.GetValueOrDefault(profileId);
        }
    }

    /// <summary>Whether a UPS's test is due at <paramref name="now"/>, given the last attempt.</summary>
    public static bool IsDue(UpsProfile profile, DateTimeOffset now, Attempt? last)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.BatteryTestDays <= 0 || now.ToLocalTime().Hour != profile.BatteryTestHour)
        {
            return false;
        }

        // A little slack, so that a test that started late in its hour isn't a day late the next time.
        var interval = last is { Started: true } ? TimeSpan.FromDays(profile.BatteryTestDays) : TimeSpan.FromDays(1);
        return last is null || now - last.Time >= interval - TimeSpan.FromHours(2);
    }

    /// <summary>Whether the UPS is in a state to test its battery: connected, on mains, charged, and nothing pending.</summary>
    public static bool IsReady(UpsInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.State != MonitorState.Connected || info.Snapshot is not { IsStale: false } snapshot)
        {
            return false;
        }

        var status = snapshot.Status.Flags;
        const UpsStatusCodes busy = UpsStatusCodes.OnBattery | UpsStatusCodes.LowBattery | UpsStatusCodes.ForcedShutdown
                                    | UpsStatusCodes.Calibrating | UpsStatusCodes.Testing;
        return status.HasFlag(UpsStatusCodes.Online) && (status & busy) == 0 && snapshot.BatteryCharge is null or >= MinimumCharge;
    }

    /// <summary>Starts every test that is due and possible now. Runs once at a time.</summary>
    public async Task CheckAsync()
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1)
        {
            return;
        }

        try
        {
            foreach (var info in _upses())
            {
                var now = _time.GetUtcNow();
                if (_stop.IsCancellationRequested || !IsDue(info.Profile, now, LastAttempt(info.Profile.Id)))
                {
                    continue;
                }

                if (!IsReady(info) || _shutdownPending())
                {
                    LogNotReady(_log, info.Profile.Title);
                    continue;
                }

                ControlResult result;
                try
                {
                    result = await _start(info.Profile, _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }

                lock (_attempts)
                {
                    _attempts[info.Profile.Id] = new Attempt(now, result.Outcome != ControlOutcome.Failed);
                }

                Save();
                _report(info, result);
            }
        }
#pragma warning disable CA1031 // A failed check is logged; the next one comes in a few minutes.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCheckFailed(_log, ex);
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    private static Dictionary<Guid, Attempt> Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                return JsonSerializer.Deserialize<Dictionary<Guid, Attempt>>(File.ReadAllText(path)) ?? [];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Lost: at worst a UPS is tested once more than asked.
        }

        return [];
    }

    private void Save()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            string json;
            lock (_attempts)
            {
                json = JsonSerializer.Serialize(_attempts);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSaveFailed(_log, ex);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _stop.Cancel();
        _stop.Dispose();
    }

    [LoggerMessage(LogLevel.Information, "{Ups}: the scheduled battery test waits: the UPS isn't connected, on mains and charged, or a shutdown is pending")]
    private static partial void LogNotReady(ILogger logger, string ups);

    [LoggerMessage(LogLevel.Warning, "Checking the battery test schedule failed")]
    private static partial void LogCheckFailed(ILogger logger, Exception ex);

    [LoggerMessage(LogLevel.Warning, "Couldn't save when the battery tests ran")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex);
}
