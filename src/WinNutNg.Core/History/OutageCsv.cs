using System.Globalization;
using System.Text;

namespace WinNutNg.Core.History;

/// <summary>
/// Outage history as CSV for a spreadsheet: invariant culture, times in local ISO 8601 with their offset, enum names
/// (not translated) so the file reads the same whatever language WinNUT-ng is in.
/// </summary>
public static class OutageCsv
{
    public const string Header =
        "ups,ups_id,start,end,duration_s,lowest_charge_pct,lowest_runtime_s,countdown,shutdown,ended_by,notes,"
        + "start_charge_pct,end_charge_pct,average_load_pct,charge_fall_pct_per_min";

    public static string Write(IEnumerable<OutageRecord> records, TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        zone ??= TimeZoneInfo.Local;
        var sb = new StringBuilder(Header).Append("\r\n");
        foreach (var r in records)
        {
            sb.AppendJoin(',',
                Quote(r.Ups),
                Quote(r.UpsId),
                Time(r.Start, zone),
                r.End is { } end ? Time(end, zone) : string.Empty,
                r.Duration is { } d ? Math.Round(d.TotalSeconds).ToString(CultureInfo.InvariantCulture) : string.Empty,
                Number(r.LowestCharge),
                Number(r.LowestRuntimeSeconds is { } s ? Math.Round(s) : null),
                r.Countdown is { } c and not Shutdown.ShutdownTrigger.None ? c.ToString() : string.Empty,
                r.Shutdown == OutageShutdown.None ? string.Empty : r.Shutdown.ToString(),
                r.EndedBy.ToString(),
                r.Notes == OutageNotes.None ? string.Empty : Quote(r.Notes.ToString()),
                Number(r.StartCharge),
                Number(r.EndCharge),
                Number(r.AverageLoad is { } load ? Math.Round(load, 1) : null),
                Number(r.ChargeFallPerMinute is { } fall ? Math.Round(fall, 3) : null)).Append("\r\n");
        }

        return sb.ToString();
    }

    private static string Time(DateTimeOffset time, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(time, zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static string Number(double? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    private static string Quote(string value) =>
        value.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
}
