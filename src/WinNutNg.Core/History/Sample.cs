using System.Globalization;
using System.Text;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.History;

/// <summary>One reading of a UPS for the chart. Values the UPS doesn't report are null.</summary>
public sealed record Sample(
    DateTimeOffset Time,
    bool OnBattery,
    double? Charge = null,
    double? RuntimeSeconds = null,
    double? Load = null,
    double? InputVoltage = null,
    double? OutputVoltage = null,
    double? Power = null,
    double? BatteryVoltage = null)
{
    public static Sample From(UpsSnapshot snapshot, DateTimeOffset time)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new(time, snapshot.IsOnBattery, snapshot.BatteryCharge, snapshot.BatteryRuntime?.TotalSeconds, snapshot.Load,
            snapshot.InputVoltage, snapshot.OutputVoltage, snapshot.OutputPower, snapshot.BatteryVoltage);
    }

    /// <summary>
    /// One line of a sample file: Unix seconds, 1 on battery or 0, then the values, empty when unknown. Invariant
    /// culture, no quoting needed.
    /// </summary>
    public string ToLine()
    {
        var sb = new StringBuilder(64);
        sb.Append(Time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)).Append(',').Append(OnBattery ? '1' : '0');
        foreach (var v in new[] { Charge, RuntimeSeconds, Load, InputVoltage, OutputVoltage, Power, BatteryVoltage })
        {
            sb.Append(',');
            if (v is { } value && double.IsFinite(value))
            {
                sb.Append(Math.Round(value, 2).ToString(CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    /// <summary>Reads a line from <see cref="ToLine"/>; null for a line that can't be read. Missing trailing fields are null.</summary>
    public static Sample? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var f = line.Split(',');
        if (f.Length < 2 || !long.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            || f[1] is not ("0" or "1"))
        {
            return null;
        }

        double? At(int i) => i < f.Length && double.TryParse(f[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        try
        {
            return new(DateTimeOffset.FromUnixTimeSeconds(seconds), f[1] == "1", At(2), At(3), At(4), At(5), At(6), At(7), At(8));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>
    /// At most about <paramref name="maxPoints"/> samples for the range: the averages of equal time buckets, at least
    /// <paramref name="finest"/> wide. A bucket counts as on battery if any of its samples was. Empty buckets are left
    /// out, so the chart can show the gaps.
    /// </summary>
    public static SampleSeries Bucket(IEnumerable<Sample> samples, DateTimeOffset from, DateTimeOffset to, int maxPoints, TimeSpan finest)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var span = to - from;
        var width = TimeSpan.FromTicks(Math.Max(finest.Ticks, span.Ticks / Math.Max(1, maxPoints)));
        var buckets = new SortedDictionary<long, List<Sample>>();
        var onBattery = TimeSpan.Zero;
        var outages = 0;
        Sample? previous = null;
        foreach (var s in samples)
        {
            if (s.Time < from || s.Time >= to)
            {
                continue;
            }

            // Time on battery from the raw samples, which buckets would round up: each one on battery counts until the
            // next, at most a minute, and an outage starts where the one before was on mains or long ago.
            if (previous is { OnBattery: true })
            {
                onBattery += TimeSpan.FromTicks(Math.Min((s.Time - previous.Time).Ticks, TimeSpan.FromMinutes(1).Ticks));
            }

            if (s.OnBattery && (previous is null || !previous.OnBattery || s.Time - previous.Time > TimeSpan.FromMinutes(3)))
            {
                outages++;
            }

            previous = s;

            var index = (s.Time - from).Ticks / width.Ticks;
            if (!buckets.TryGetValue(index, out var list))
            {
                buckets[index] = list = [];
            }

            list.Add(s);
        }

        static double? Average(List<Sample> list, Func<Sample, double?> pick)
        {
            double sum = 0;
            var n = 0;
            foreach (var s in list)
            {
                if (pick(s) is { } v)
                {
                    sum += v;
                    n++;
                }
            }

            return n == 0 ? null : sum / n;
        }

        var result = new List<Sample>(buckets.Count);
        foreach (var (index, list) in buckets)
        {
            // One sample stays as it is; a bucket of several is placed at its middle.
            var time = list.Count == 1 ? list[0].Time : from + TimeSpan.FromTicks((index * width.Ticks) + (width.Ticks / 2));
            result.Add(new Sample(time, list.Exists(s => s.OnBattery),
                Average(list, s => s.Charge), Average(list, s => s.RuntimeSeconds), Average(list, s => s.Load),
                Average(list, s => s.InputVoltage), Average(list, s => s.OutputVoltage), Average(list, s => s.Power),
                Average(list, s => s.BatteryVoltage)));
        }

        return new SampleSeries(width, result) { TimeOnBattery = onBattery, Outages = outages };
    }
}

/// <summary>
/// Samples for a chart, oldest first. Two neighbours more than about two <see cref="Resolution"/>s apart have a gap
/// between them: nothing was recorded.
/// </summary>
public sealed record SampleSeries(TimeSpan Resolution, IReadOnlyList<Sample> Samples)
{
    /// <summary>
    /// Whether nothing was recorded between two neighbouring samples. Samples are written about once a minute, a few
    /// seconds late each time, so a bucket can come out empty now and then without a real gap.
    /// </summary>
    public bool IsGap(Sample earlier, Sample later)
    {
        ArgumentNullException.ThrowIfNull(earlier);
        ArgumentNullException.ThrowIfNull(later);
        return later.Time - earlier.Time > (Resolution * 2.5) + TimeSpan.FromSeconds(90);
    }

    public static SampleSeries Empty { get; } = new(TimeSpan.FromMinutes(1), []);

    /// <summary>How long the UPS was on battery in the range, from the samples before averaging.</summary>
    public TimeSpan TimeOnBattery { get; init; }

    /// <summary>How many times it went on battery in the range (one already on battery at the start counts).</summary>
    public int Outages { get; init; }
}
