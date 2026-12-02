using System.Text;
using System.Text.Json;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.History;

/// <summary>
/// Outage history on disk: <c>history.jsonl</c> holds one finished outage per line, oldest first, and
/// <c>outage-current.json</c> the outages still going, so one cut short by a shutdown or a crash can be finished at the
/// next start. Not thread-safe; <see cref="OutageRecorder"/> serialises access.
/// </summary>
public sealed class HistoryStore(string directory)
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(5 * 365);

    private static readonly JsonSerializerOptions Json = new(SettingsStore.JsonOptions) { WriteIndented = false };

    public string HistoryPath { get; } = Path.Combine(directory, "history.jsonl");

    public string CurrentPath { get; } = Path.Combine(directory, "outage-current.json");

    public void Append(OutageRecord record)
    {
        Directory.CreateDirectory(directory);
        using var stream = new FileStream(HistoryPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.WriteLine(JsonSerializer.Serialize(record, Json));
    }

    /// <summary>Finished outages that started in the range, oldest first. Lines that can't be read are skipped.</summary>
    public List<OutageRecord> Read(DateTimeOffset? from = null, DateTimeOffset? to = null)
    {
        var records = new List<OutageRecord>();
        if (!File.Exists(HistoryPath))
        {
            return records;
        }

        using var stream = new FileStream(HistoryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (Parse(line) is { } record && (from is null || record.Start >= from) && (to is null || record.Start < to))
            {
                records.Add(record);
            }
        }

        return records;
    }

    /// <summary>Drops outages older than <see cref="Retention"/>. Rewrites the file only when there is something to drop.</summary>
    public int Trim(DateTimeOffset now)
    {
        var all = Read();
        var keep = all.Where(r => now - r.Start <= Retention).ToList();
        if (keep.Count == all.Count)
        {
            return 0;
        }

        var temp = HistoryPath + ".tmp";
        File.WriteAllLines(temp, keep.Select(r => JsonSerializer.Serialize(r, Json)), new UTF8Encoding(false));
        File.Move(temp, HistoryPath, overwrite: true);
        return all.Count - keep.Count;
    }

    public List<OutageRecord> ReadCurrent()
    {
        try
        {
            return File.Exists(CurrentPath)
                ? JsonSerializer.Deserialize<List<OutageRecord>>(File.ReadAllText(CurrentPath), Json) ?? []
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Saves the outages still going, or removes the file when there are none.</summary>
    public void WriteCurrent(IReadOnlyCollection<OutageRecord> open)
    {
        if (open.Count == 0)
        {
            File.Delete(CurrentPath);
            return;
        }

        Directory.CreateDirectory(directory);
        var temp = CurrentPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(open, Json));
        File.Move(temp, CurrentPath, overwrite: true);
    }

    private static OutageRecord? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<OutageRecord>(line, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
