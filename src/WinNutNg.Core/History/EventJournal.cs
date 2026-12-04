using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.History;

/// <summary>
/// The event log on disk: <c>events.jsonl</c>, one <see cref="EventRecord"/> per line, oldest first. Kept for
/// <see cref="Retention"/>, and trimmed to the newest records when the file grows past <see cref="MaxBytes"/> (a server
/// that drops the connection every few seconds would otherwise fill it). Thread-safe; never throws into the engine.
/// </summary>
public sealed partial class EventJournal
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(365);

    public const long MaxBytes = 20L * 1024 * 1024;

    private static readonly TimeSpan TrimInterval = TimeSpan.FromHours(6);
    private static readonly JsonSerializerOptions Json = new(SettingsStore.JsonOptions) { WriteIndented = false };
    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly Lock _sync = new();
    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly long _maxBytes;
    private DateTimeOffset _lastTrim = DateTimeOffset.MinValue;
    private bool _failed;

    public EventJournal(string directory, TimeProvider time, ILogger log, long maxBytes = MaxBytes)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _maxBytes = maxBytes;
        Path = System.IO.Path.Combine(directory, "events.jsonl");
    }

    public string Path { get; }

    public void Add(EventRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_sync)
        {
            Safely(() =>
            {
                Directory.CreateDirectory(_directory);
                using (var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read))
                using (var writer = new StreamWriter(stream, Utf8))
                {
                    writer.WriteLine(JsonSerializer.Serialize(record, Json));
                }

                var now = _time.GetUtcNow();
                if (now - _lastTrim >= TrimInterval || new FileInfo(Path).Length > _maxBytes)
                {
                    _lastTrim = now;
                    Trim(now);
                }
            });
        }
    }

    /// <summary>The records in the range, oldest first. Lines that can't be read (from a newer version, say) are skipped.</summary>
    public List<EventRecord> Read(DateTimeOffset? from = null, DateTimeOffset? to = null)
    {
        lock (_sync)
        {
            var records = new List<EventRecord>();
            Safely(() => records = ReadAll(from, to));
            return records;
        }
    }

    private List<EventRecord> ReadAll(DateTimeOffset? from, DateTimeOffset? to)
    {
        var records = new List<EventRecord>();
        if (!File.Exists(Path))
        {
            return records;
        }

        using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (Parse(line) is { } r && (from is null || r.Time >= from) && (to is null || r.Time < to))
            {
                records.Add(r);
            }
        }

        return records;
    }

    /// <summary>Drops records past the retention, then the oldest until the file is at most three quarters of the limit.</summary>
    private void Trim(DateTimeOffset now)
    {
        if (!File.Exists(Path))
        {
            return;
        }

        var lines = File.ReadAllLines(Path, Encoding.UTF8);
        var keep = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            if (Parse(line) is { } r && now - r.Time <= Retention)
            {
                keep.Add(line);
            }
        }

        long size = keep.Sum(l => (long)Utf8.GetByteCount(l) + 2);
        var skip = 0;
        while (size > _maxBytes * 3 / 4 && skip < keep.Count)
        {
            size -= Utf8.GetByteCount(keep[skip]) + 2;
            skip++;
        }

        if (skip == 0 && keep.Count == lines.Length)
        {
            return;
        }

        var temp = Path + ".tmp";
        File.WriteAllLines(temp, keep.Skip(skip), Utf8);
        File.Move(temp, Path, overwrite: true);
        LogTrimmed(_log, lines.Length - keep.Count + skip);
    }

    private static EventRecord? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<EventRecord>(line, Json);
        }
        catch (JsonException)
        {
            return null;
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
            if (!_failed)
            {
                LogStoreFailed(_log, ex);
                _failed = true;
            }
        }
    }

    [LoggerMessage(LogLevel.Information, "Dropped {Count} old entries from the event log")]
    private static partial void LogTrimmed(ILogger logger, int count);

    [LoggerMessage(LogLevel.Warning, "Could not read or write the event log")]
    private static partial void LogStoreFailed(ILogger logger, Exception ex);
}
