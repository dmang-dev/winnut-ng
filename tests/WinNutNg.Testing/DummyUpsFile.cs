namespace WinNutNg.Testing;

/// <summary>
/// A dummy-ups file from tests/nut, read as NUT's dummy-ups plays it: <c>name: value</c> lines that add to what came
/// before, and <c>TIMER</c> lines that wait. The same files drive a real upsd in the real-server tests.
/// </summary>
public sealed class DummyUpsFile
{
    private DummyUpsFile(IReadOnlyList<Reading> steps) => Steps = steps;

    /// <summary>What the UPS reports at each point, and how long that lasts before the next.</summary>
    public IReadOnlyList<Reading> Steps { get; }

    /// <summary>A file from tests/nut, which is copied next to the tests.</summary>
    public static DummyUpsFile Load(string name)
    {
        var steps = new List<Reading>();
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        var changed = false;

        foreach (var raw in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "nut", name)))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("TIMER ", StringComparison.Ordinal))
            {
                steps.Add(new Reading(new Dictionary<string, string>(current, StringComparer.Ordinal),
                    TimeSpan.FromSeconds(double.Parse(line[6..], System.Globalization.CultureInfo.InvariantCulture))));
                changed = false;
                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                throw new FormatException($"{name}: not a variable or TIMER line: {raw}");
            }

            var value = line[(colon + 1)..].Trim();
            current[line[..colon].Trim()] = value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
            changed = true;
        }

        if (changed || steps.Count == 0)
        {
            steps.Add(new Reading(current, TimeSpan.Zero));
        }

        return new DummyUpsFile(steps);
    }

    public sealed record Reading(IReadOnlyDictionary<string, string> Variables, TimeSpan Wait)
    {
        public string Status => Variables.GetValueOrDefault("ups.status") ?? string.Empty;
    }
}
