using Microsoft.Extensions.Logging;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.History;

/// <summary>
/// Writes chart samples from the engine's readings: one a minute on mains, one every 10 seconds on battery, and one at
/// once when the UPS goes on battery or back. Only fresh readings of a connected UPS count, so the chart shows a gap
/// while there were none. Thread-safe; never throws into the engine.
/// </summary>
public sealed partial class SampleRecorder
{
    public static readonly TimeSpan OnMainsInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan OnBatteryInterval = TimeSpan.FromSeconds(10);

    /// <summary>The finest bucket a chart is drawn with: the interval on mains.</summary>
    public static readonly TimeSpan Finest = OnMainsInterval;

    private static readonly TimeSpan TrimInterval = TimeSpan.FromHours(6);

    private readonly Lock _sync = new();
    private readonly SampleStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Dictionary<Guid, Sample> _last = [];
    private DateTimeOffset _lastTrim = DateTimeOffset.MinValue;
    private bool _failed;

    public SampleRecorder(SampleStore store, TimeProvider time, ILogger log)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public void OnUpsChanged(UpsInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info is not { State: MonitorState.Connected, Snapshot: { IsStale: false } snapshot })
        {
            return;
        }

        lock (_sync)
        {
            var now = _time.GetUtcNow();
            var id = info.Profile.Id;
            if (_last.TryGetValue(id, out var last) && last.OnBattery == snapshot.IsOnBattery
                && now - last.Time < (snapshot.IsOnBattery ? OnBatteryInterval : OnMainsInterval)
                && now >= last.Time)
            {
                return;
            }

            var sample = Sample.From(snapshot, now);
            _last[id] = sample;
            Safely(() =>
            {
                _store.Append(id, sample);
                if (now - _lastTrim >= TrimInterval)
                {
                    _lastTrim = now;
                    if (_store.Trim(now) is > 0 and var deleted)
                    {
                        LogTrimmed(_log, deleted);
                    }
                }
            });
        }
    }

    /// <summary>The samples of one UPS in the range, in at most about <paramref name="maxPoints"/> buckets.</summary>
    public SampleSeries Read(Guid profileId, DateTimeOffset from, DateTimeOffset to, int maxPoints)
    {
        lock (_sync)
        {
            List<Sample> samples = [];
            Safely(() => samples = _store.Read(profileId, from, to));
            return Sample.Bucket(samples, from, to, Math.Clamp(maxPoints, 10, 5000), Finest);
        }
    }

    private void Safely(Action action)
    {
        try
        {
            action();
            _failed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Said once until it works again; a full disk would otherwise fill the log every minute.
            if (!_failed)
            {
                LogStoreFailed(_log, ex);
                _failed = true;
            }
        }
    }

    [LoggerMessage(LogLevel.Information, "Deleted {Count} days of chart samples (older than the retention period, or over the size limit)")]
    private static partial void LogTrimmed(ILogger logger, int count);

    [LoggerMessage(LogLevel.Warning, "Could not read or write the chart samples")]
    private static partial void LogStoreFailed(ILogger logger, Exception ex);
}
