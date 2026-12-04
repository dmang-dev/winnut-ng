using System.Globalization;
using System.Text;

namespace WinNutNg.Core.History;

/// <summary>
/// Chart samples on disk: <c>samples\&lt;UPS id&gt;\yyyy-MM-dd.csv</c>, one file per UPS and UTC day, one
/// <see cref="Sample.ToLine"/> per line. Whole days are dropped once they are older than <see cref="Retention"/>, or
/// while all of them together are larger than <see cref="MaxBytes"/>. Not thread-safe; <see cref="SampleRecorder"/>
/// serialises access.
/// </summary>
public sealed class SampleStore(string directory)
{
    /// <summary>A month for the chart, and a few days to spare.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(35);

    /// <summary>A UPS writes about 2 MB a month; this leaves room for many.</summary>
    public const long MaxBytes = 100L * 1024 * 1024;

    private static readonly UTF8Encoding Utf8 = new(false);

    public string Root { get; } = Path.Combine(directory, "samples");

    public string FileFor(Guid profileId, DateOnly day) =>
        Path.Combine(Root, profileId.ToString("N"), day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".csv");

    public void Append(Guid profileId, Sample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        var path = FileFor(profileId, DateOnly.FromDateTime(sample.Time.UtcDateTime));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, Utf8);
        writer.WriteLine(sample.ToLine());
    }

    /// <summary>The samples of one UPS in the range, oldest first. Lines that can't be read are skipped.</summary>
    public List<Sample> Read(Guid profileId, DateTimeOffset from, DateTimeOffset to)
    {
        var samples = new List<Sample>();
        if (to <= from)
        {
            return samples;
        }

        var first = DateOnly.FromDateTime(from.UtcDateTime);
        var last = DateOnly.FromDateTime(to.UtcDateTime);
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            var path = FileFor(profileId, day);
            if (!File.Exists(path))
            {
                continue;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (Sample.Parse(line) is { } s && s.Time >= from && s.Time < to)
                {
                    samples.Add(s);
                }
            }
        }

        // A clock set back can leave lines out of order within a day.
        samples.Sort((a, b) => a.Time.CompareTo(b.Time));
        return samples;
    }

    /// <summary>Deletes day files past the retention, then the oldest ones while the total is too large. Returns how many.</summary>
    public int Trim(DateTimeOffset now, long maxBytes = MaxBytes)
    {
        if (!Directory.Exists(Root))
        {
            return 0;
        }

        var oldest = DateOnly.FromDateTime((now - Retention).UtcDateTime);
        var files = new List<(FileInfo File, DateOnly Day)>();
        foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*.csv", SearchOption.AllDirectories))
        {
            if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day))
            {
                files.Add((file, day));
            }
        }

        var deleted = 0;
        var total = files.Sum(f => f.File.Length);
        foreach (var (file, day) in files.OrderBy(f => f.Day))
        {
            if (day >= oldest && total <= maxBytes)
            {
                break;
            }

            total -= file.Length;
            file.Delete();
            deleted++;
        }

        // Folders of UPSes that are gone, once their last day has expired.
        foreach (var folder in new DirectoryInfo(Root).EnumerateDirectories())
        {
            if (!folder.EnumerateFileSystemInfos().Any())
            {
                folder.Delete();
            }
        }

        return deleted;
    }
}
