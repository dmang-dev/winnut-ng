using Microsoft.Extensions.Logging;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;
using NutSharp;

namespace WinNutNg.Core.History;

/// <summary>
/// Turns the engine's readings and events into outage records. An outage opens on <see cref="UpsEventKind.OnBattery"/>
/// and closes on the first reading without OB, on a shutdown, or when monitoring stops. The outages still going are
/// checkpointed, so one cut short by the computer shutting down is finished at the next start. Thread-safe; never throws
/// into the engine.
/// </summary>
public sealed partial class OutageRecorder : IDisposable
{
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TrimInterval = TimeSpan.FromDays(1);

    private readonly Lock _sync = new();
    private readonly HistoryStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Dictionary<Guid, OutageRecord> _open = [];
    private readonly Dictionary<Guid, int> _readings = [];
    private readonly Dictionary<Guid, string> _endpoints = [];
    private readonly HashSet<Guid> _gapDuringOutage = [];
    private DateTimeOffset _lastCheckpoint = DateTimeOffset.MinValue;
    private DateTimeOffset _lastTrim = DateTimeOffset.MinValue;
    private bool _disposed;

    public OutageRecorder(HistoryStore store, TimeProvider time, ILogger log)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        Safely(() =>
        {
            // Outages still open when WinNUT-ng last stopped: it never saw them end.
            foreach (var leftover in _store.ReadCurrent())
            {
                var executed = leftover.Shutdown == OutageShutdown.Executed;
                _store.Append(leftover with
                {
                    End = leftover.Updated,
                    EndedBy = executed ? OutageEnd.Shutdown : OutageEnd.Unknown,
                });
                LogRecovered(_log, leftover.Ups, leftover.Start);
            }

            _store.WriteCurrent([]);
            TrimIfDue();
        });
    }

    /// <summary>Finished outages that started in the range, then the ones still going.</summary>
    public IReadOnlyList<OutageRecord> Read(DateTimeOffset? from, DateTimeOffset? to)
    {
        lock (_sync)
        {
            var records = new List<OutageRecord>();
            Safely(() => records.AddRange(_store.Read(from, to)));
            records.AddRange(_open.Values.Where(r => (from is null || r.Start >= from) && (to is null || r.Start < to)));
            return records;
        }
    }

    public void OnUpsChanged(UpsInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            var id = info.Profile.Id;
            _endpoints[id] = $"{info.Profile.UpsName}@{info.Profile.Host}:{info.Profile.Port}";
            if (info.State == MonitorState.Stopped)
            {
                Close(id, OutageEnd.MonitoringStopped, _time.GetUtcNow());
                _readings.Remove(id);
                return;
            }

            if (info.Snapshot is not { IsStale: false } snapshot || snapshot.Status.Flags == UpsStatusCodes.None)
            {
                return;
            }

            _readings[id] = _readings.GetValueOrDefault(id) + 1;
            if (!_open.TryGetValue(id, out var open))
            {
                return;
            }

            if (!snapshot.Status.Flags.HasFlag(UpsStatusCodes.OnBattery))
            {
                Close(id, OutageEnd.PowerRestored, snapshot.Timestamp);
                return;
            }

            var updated = WithReading(open, snapshot);
            if (updated != open)
            {
                _open[id] = updated;
                Checkpoint(force: false);
            }
        }
    }

    public void OnEvent(UpsEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        lock (_sync)
        {
            if (_disposed || e.Cleared)
            {
                return;
            }

            switch (e.Kind)
            {
                case UpsEventKind.OnBattery when !_open.ContainsKey(e.ProfileId):
                    var start = e.Snapshot?.Timestamp ?? e.Time;
                    // The engine passes the reading on before the event it raises, so on battery at the first one is 1.
                    var flags = _readings.GetValueOrDefault(e.ProfileId) == 1
                        ? OutageNotes.StartedBeforeMonitoring
                        : OutageNotes.None;
                    var record = new OutageRecord
                    {
                        ProfileId = e.ProfileId,
                        Ups = e.UpsTitle,
                        UpsId = _endpoints.GetValueOrDefault(e.ProfileId, string.Empty),
                        Start = start,
                        Notes = flags,
                        EndedBy = OutageEnd.Ongoing,
                        Updated = start,
                    };
                    _open[e.ProfileId] = e.Snapshot is { } s ? WithReading(record, s) : record;
                    _gapDuringOutage.Remove(e.ProfileId);
                    LogOutageStarted(_log, e.UpsTitle);
                    Checkpoint(force: true);
                    break;
                case UpsEventKind.ConnectionLost when _open.ContainsKey(e.ProfileId):
                    _gapDuringOutage.Add(e.ProfileId);
                    break;
                case UpsEventKind.ShutdownStarting when _open.TryGetValue(e.ProfileId, out var open) && open.Countdown is null:
                    _open[e.ProfileId] = open with
                    {
                        Countdown = Enum.TryParse<ShutdownTrigger>(e.Detail, out var trigger) ? trigger : ShutdownTrigger.None,
                        Updated = e.Time,
                    };
                    Checkpoint(force: true);
                    break;
            }
        }
    }

    /// <summary>The computer is shutting down (or would, in test mode) during whatever outages are going.</summary>
    public void OnPowerAction(PowerActionNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        lock (_sync)
        {
            if (_disposed || _open.Count == 0 || notice.Outcome == PowerActionOutcome.Preparing)
            {
                return;
            }

            var now = _time.GetUtcNow();
            var shutdown = notice.Outcome switch
            {
                PowerActionOutcome.Simulated => OutageShutdown.Simulated,
                PowerActionOutcome.Executing or PowerActionOutcome.ShuttingDownInstead => OutageShutdown.Executed,
                _ => OutageShutdown.Failed,
            };

            foreach (var id in _open.Keys.ToList())
            {
                _open[id] = _open[id] with { Shutdown = shutdown, Updated = now };
                if (shutdown == OutageShutdown.Executed)
                {
                    // The computer is going down: finish the record now, while there is still time to write it.
                    Close(id, OutageEnd.Shutdown, now);
                }
            }

            Checkpoint(force: true);
        }
    }

    /// <summary>The UPS list was replaced. Outages of UPSes that are gone end; the others carry on.</summary>
    public void OnReconfigured(IEnumerable<Guid> profileIds)
    {
        lock (_sync)
        {
            var keep = profileIds.ToHashSet();
            foreach (var id in _open.Keys.Where(id => !keep.Contains(id)).ToList())
            {
                Close(id, OutageEnd.MonitoringStopped, _time.GetUtcNow());
            }

            // The new monitors start without history: the outages that carry on may end unseen between readings.
            _gapDuringOutage.UnionWith(_open.Keys);
            _readings.Clear();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            var now = _time.GetUtcNow();
            foreach (var id in _open.Keys.ToList())
            {
                Close(id, OutageEnd.MonitoringStopped, now);
            }

            _disposed = true;
        }
    }

    /// <summary>The record with a reading on battery added: the lowest values, the charge at both ends, the average load.</summary>
    private static OutageRecord WithReading(OutageRecord record, UpsSnapshot snapshot)
    {
        if (!snapshot.IsOnBattery)
        {
            return record;
        }

        var charge = snapshot.BatteryCharge is { } c && (record.LowestCharge is null || c < record.LowestCharge) ? c : record.LowestCharge;
        var runtime = snapshot.BatteryRuntime?.TotalSeconds is { } r && (record.LowestRuntimeSeconds is null || r < record.LowestRuntimeSeconds)
            ? r
            : record.LowestRuntimeSeconds;
        var updated = record with { LowestCharge = charge, LowestRuntimeSeconds = runtime };

        // The charge as the UPS reports it; one estimated from the battery voltage says too little about the battery.
        if (snapshot.BatteryCharge is { } reported && !snapshot.BatteryChargeEstimated)
        {
            updated = updated.StartCharge is null
                ? updated with { StartCharge = reported, StartChargeTime = snapshot.Timestamp, EndCharge = reported, EndChargeTime = snapshot.Timestamp }
                : updated with { EndCharge = reported, EndChargeTime = snapshot.Timestamp };
        }

        if (snapshot.Load is { } load && double.IsFinite(load))
        {
            var n = updated.LoadReadings + 1;
            updated = updated with { AverageLoad = (updated.AverageLoad ?? 0) + ((load - (updated.AverageLoad ?? 0)) / n), LoadReadings = n };
        }

        return updated == record ? record : updated with { Updated = snapshot.Timestamp };
    }

    private void Close(Guid id, OutageEnd endedBy, DateTimeOffset end)
    {
        if (!_open.Remove(id, out var record))
        {
            return;
        }

        var flags = record.Notes;
        if (endedBy == OutageEnd.PowerRestored && _gapDuringOutage.Remove(id))
        {
            flags |= OutageNotes.EndApproximate;
        }

        var finished = record with { End = end < record.Start ? record.Start : end, EndedBy = endedBy, Notes = flags, Updated = end };
        Safely(() =>
        {
            _store.Append(finished);
            TrimIfDue();
        });
        LogOutageEnded(_log, record.Ups, endedBy, finished.Duration ?? TimeSpan.Zero);
        Checkpoint(force: true);
    }

    private void Checkpoint(bool force)
    {
        var now = _time.GetUtcNow();
        if (!force && now - _lastCheckpoint < CheckpointInterval)
        {
            return;
        }

        _lastCheckpoint = now;
        var open = _open.Values.Select(r => r with { Updated = now }).ToList();
        Safely(() => _store.WriteCurrent(open));
    }

    private void TrimIfDue()
    {
        var now = _time.GetUtcNow();
        if (now - _lastTrim < TrimInterval)
        {
            return;
        }

        _lastTrim = now;
        if (_store.Trim(now) is > 0 and var dropped)
        {
            LogTrimmed(_log, dropped);
        }
    }

    private void Safely(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStoreFailed(_log, ex);
        }
    }

    [LoggerMessage(LogLevel.Information, "{Ups}: outage started")]
    private static partial void LogOutageStarted(ILogger logger, string ups);

    [LoggerMessage(LogLevel.Information, "{Ups}: outage ended ({EndedBy}) after {Duration}")]
    private static partial void LogOutageEnded(ILogger logger, string ups, OutageEnd endedBy, TimeSpan duration);

    [LoggerMessage(LogLevel.Information, "{Ups}: outage from {Start} was still open at the last stop; recorded with its last known time")]
    private static partial void LogRecovered(ILogger logger, string ups, DateTimeOffset start);

    [LoggerMessage(LogLevel.Information, "Dropped {Count} outages older than the retention period")]
    private static partial void LogTrimmed(ILogger logger, int count);

    [LoggerMessage(LogLevel.Warning, "Could not read or write the outage history")]
    private static partial void LogStoreFailed(ILogger logger, Exception ex);
}
