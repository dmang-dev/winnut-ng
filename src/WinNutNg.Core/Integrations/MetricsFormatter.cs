using System.Globalization;
using System.Text;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.Integrations;

/// <summary>
/// The Prometheus text format (0.0.4). The UPS values use the names of the widely used nut_exporter, so its scrape
/// jobs and Grafana dashboards work as they are: every numeric NUT variable as <c>network_ups_tools_&lt;variable&gt;</c>
/// (dots as underscores), <c>network_ups_tools_ups_status{flag}</c> and <c>network_ups_tools_device_info</c>, each with
/// the <c>ups</c> label, plus <c>server</c> and <c>name</c>. WinNUT-ng's own, such as this computer's shutdown state,
/// start with <c>winnutng_</c>.
/// </summary>
public static class MetricsFormatter
{
    /// <summary>The flags nut_exporter reports by default, 1 when set and 0 when not.</summary>
    public static readonly string[] StatusFlags =
        ["OL", "OB", "LB", "HB", "RB", "CHRG", "DISCHRG", "BYPASS", "CAL", "OFF", "OVER", "TRIM", "BOOST", "FSD", "SD"];

    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    public static string Format(IntegrationState state, string version, string computer)
    {
        ArgumentNullException.ThrowIfNull(state);
        var families = new SortedDictionary<string, Family>(StringComparer.Ordinal);

        void Add(string name, string help, string labels, double value) =>
            (families.TryGetValue(name, out var f) ? f : families[name] = new Family(help)).Lines.Add($"{name}{labels} {Number(value)}");

        Add("winnutng_info", "WinNUT-ng's version and this computer's name.", Labels(("version", version), ("computer", computer)), 1);
        foreach (var name in Enum.GetValues<ComputerState>())
        {
            Add("winnutng_shutdown_state", "This computer's shutdown state: 1 for the current one.",
                Labels(("state", IntegrationState.StateName(name))), state.Computer.State == name ? 1 : 0);
        }

        if (state.Computer.TimeLeft is { } left)
        {
            Add("winnutng_shutdown_seconds_left", "Seconds until the shutdown countdown runs out.", string.Empty, Math.Round(left.TotalSeconds));
        }

        foreach (var ups in state.Upses)
        {
            var labels = Labels(("ups", ups.Profile.UpsName), ("server", $"{ups.Profile.Host}:{ups.Profile.Port}"), ("name", ups.Name));
            Add("winnutng_ups_connected", "1 while WinNUT-ng has fresh readings from the UPS.", labels, ups.IsConnected ? 1 : 0);
            Add("winnutng_ups_powers_this_computer", "1 for a UPS that can shut this computer down.", labels,
                ups.Profile.PowersThisComputer ? 1 : 0);
            if (ups.ComputerLeft is { } pc)
            {
                Add("winnutng_ups_computer_seconds_left", "About how long until this computer's power action, while on battery.",
                    labels, Math.Round(pc.TotalSeconds));
            }

            if (ups.EnergyWattHours is { } energy)
            {
                Add("winnutng_ups_energy_joules_total", "Energy the UPS delivered since WinNUT-ng started counting, from its watts.",
                    labels, Math.Round(energy * 3600));
            }

            if (ups.ServerLeft is { } server)
            {
                Add("winnutng_ups_server_seconds_left", "About how long until the NUT server shuts itself down, while on battery.",
                    labels, Math.Round(server.TotalSeconds));
            }

            if (!ups.IsConnected || ups.Snapshot is not { } s)
            {
                continue;
            }

            if (s.OnBatterySince is { } since && s.IsOnBattery)
            {
                Add("winnutng_ups_on_battery_seconds", "How long the UPS has been on battery.", labels,
                    Math.Max(0, Math.Round((state.Time - since).TotalSeconds)));
            }

            if (s.OutputPower is { } watts)
            {
                Add("winnutng_ups_power_watts", "The load in watts: measured when the UPS reports it, else estimated.",
                    Labels(("ups", ups.Profile.UpsName), ("server", $"{ups.Profile.Host}:{ups.Profile.Port}"), ("name", ups.Name),
                        ("method", s.PowerMethod.IsMeasured() ? "measured" : "estimated")), Math.Round(watts, 1));
            }

            var tokens = new HashSet<string>(s.Status.Raw.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            foreach (var flag in StatusFlags)
            {
                Add("network_ups_tools_ups_status", "UPS status flag: 1 when set.",
                    Labels(("ups", ups.Profile.UpsName), ("server", $"{ups.Profile.Host}:{ups.Profile.Port}"), ("name", ups.Name), ("flag", flag)),
                    tokens.Contains(flag) ? 1 : 0);
            }

            var device = new List<(string, string)> { ("ups", ups.Profile.UpsName), ("server", $"{ups.Profile.Host}:{ups.Profile.Port}"), ("name", ups.Name) };
            foreach (var (key, value) in s.Variables.Where(v => v.Key.StartsWith("device.", StringComparison.Ordinal)).OrderBy(v => v.Key, StringComparer.Ordinal))
            {
                if (key != "device.uptime")
                {
                    device.Add((MetricName(key["device.".Length..]), value));
                }
            }

            Add("network_ups_tools_device_info", "UPS device information.", Labels([.. device]), 1);

            foreach (var (key, value) in s.Variables)
            {
                if (IsValue(key) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
                {
                    Add($"network_ups_tools_{MetricName(key)}", $"Value of the {key} variable from Network UPS Tools.", labels, number);
                }
            }
        }

        var text = new StringBuilder();
        foreach (var (name, family) in families)
        {
            text.Append("# HELP ").Append(name).Append(' ').Append(family.Help).Append('\n');
            text.Append("# TYPE ").Append(name).Append(name.EndsWith("_total", StringComparison.Ordinal) ? " counter\n" : " gauge\n");
            foreach (var line in family.Lines)
            {
                text.Append(line).Append('\n');
            }
        }

        return text.ToString();
    }

    // Serials, ids and dates can look like numbers but aren't measurements.
    private static bool IsValue(string key) =>
        !key.StartsWith("device.", StringComparison.Ordinal)
        && !key.EndsWith(".serial", StringComparison.Ordinal)
        && !key.EndsWith(".id", StringComparison.Ordinal)
        && !key.EndsWith(".date", StringComparison.Ordinal)
        && !key.Contains(".firmware", StringComparison.Ordinal)
        && !key.EndsWith(".version", StringComparison.Ordinal);

    /// <summary>A NUT variable as a metric or label name: anything but letters, digits and '_' becomes '_'.</summary>
    public static string MetricName(string key)
    {
        var builder = new StringBuilder(key.Length);
        foreach (var c in key)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');
        }

        if (builder.Length == 0 || char.IsAsciiDigit(builder[0]))
        {
            builder.Insert(0, '_');
        }

        return builder.ToString();
    }

    private static string Labels(params (string Name, string Value)[] labels)
    {
        if (labels.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder("{");
        for (var i = 0; i < labels.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(labels[i].Name).Append("=\"");
            foreach (var c in labels[i].Value)
            {
                builder.Append(c switch
                {
                    '\\' => "\\\\",
                    '"' => "\\\"",
                    '\n' => "\\n",
                    _ => c.ToString(),
                });
            }

            builder.Append('"');
        }

        return builder.Append('}').ToString();
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private sealed record Family(string Help)
    {
        public List<string> Lines { get; } = [];
    }
}
