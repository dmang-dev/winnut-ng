using System.Globalization;
using System.Text;
using System.Text.Json;

namespace WinNutNg.Core.Integrations;

/// <summary>
/// The state of every UPS and of this computer as one JSON document, for scripts: <c>WinNUT-ng.exe --status</c> reads it
/// from the running app or service, and the Prometheus listener serves it at <c>/status.json</c>. Each UPS and the
/// computer have the fields of their MQTT messages.
/// </summary>
public static class StatusReport
{
    /// <summary>Every UPS that matters is on mains.</summary>
    public const int OnMains = 0;

    /// <summary>A UPS that matters is on battery.</summary>
    public const int OnBattery = 1;

    /// <summary>A UPS that matters reports low battery, or this computer is counting down or shutting down.</summary>
    public const int Critical = 2;

    /// <summary>A UPS that matters can't be reached, or no UPS is set up.</summary>
    public const int NoConnection = 3;

    /// <summary>Neither the app nor the service answered (<c>--status</c> only).</summary>
    public const int NotRunning = 4;

    /// <summary>
    /// The exit code for <paramref name="state"/>. The UPSes that matter are the ones powering this computer, or every one
    /// when none does. The worst wins, in the order low battery or shutdown, then on battery, then no connection.
    /// </summary>
    public static int ExitCode(IntegrationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var powering = state.Upses.Where(u => u.Profile.PowersThisComputer).ToList();
        var upses = powering.Count > 0 ? powering : state.Upses;
        if (state.Computer.State != ComputerState.Idle || upses.Any(u => u.LowBattery))
        {
            return Critical;
        }

        if (upses.Any(u => u.OnBattery))
        {
            return OnBattery;
        }

        return upses.Count == 0 || upses.Any(u => !u.IsConnected) ? NoConnection : OnMains;
    }

    public static string Json(IntegrationState state, string version, string computerName)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("computer_name", computerName);
            w.WriteString("version", version);
            w.WriteString("time", state.Time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
            w.WriteNumber("exit_code", ExitCode(state));
            w.WritePropertyName("computer");
            w.WriteRawValue(MqttPayloads.Computer(state.Computer));
            w.WriteStartArray("upses");
            foreach (var ups in state.Upses)
            {
                w.WriteRawValue(MqttPayloads.Ups(ups));
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>The exit code in a status document; <see cref="NoConnection"/> when it has none.</summary>
    public static int ExitCode(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("exit_code", out var code) && code.TryGetInt32(out var value) ? value : NoConnection;
    }

    /// <summary>A status document as lines for people, in English like the logs.</summary>
    public static string Text(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var text = new StringBuilder();
        if (root.TryGetProperty("upses", out var upses) && upses.ValueKind == JsonValueKind.Array)
        {
            foreach (var ups in upses.EnumerateArray())
            {
                text.Append(Text(ups, "name")).Append(" (").Append(Text(ups, "ups")).Append("): ");
                if (!Bool(ups, "connected"))
                {
                    text.AppendLine("no connection");
                    continue;
                }

                var parts = new List<string>
                {
                    Bool(ups, "low_battery") ? "low battery" : Bool(ups, "on_battery") ? "on battery" : "on mains",
                };
                if (Number(ups, "charge") is { } charge)
                {
                    parts.Add(string.Create(CultureInfo.InvariantCulture, $"{charge:0.#} %"));
                }

                if (Number(ups, "runtime") is { } runtime)
                {
                    parts.Add($"{Duration(runtime)} left");
                }

                if (Number(ups, "load") is { } load)
                {
                    parts.Add(string.Create(CultureInfo.InvariantCulture, $"load {load:0.#} %"));
                }

                if (Text(ups, "status") is { Length: > 0 } status)
                {
                    parts.Add(status);
                }

                text.AppendLine(string.Join(", ", parts));
            }
        }

        if (root.TryGetProperty("computer", out var computer))
        {
            var action = Text(computer, "action") switch { "shutdown" => "shut down", var other => other };
            var because = Text(computer, "ups") is { Length: > 0 } ups ? $" because of {ups}" : string.Empty;
            text.Append("This computer: ").AppendLine(Text(computer, "state") switch
            {
                "countdown" => $"will {action} in {Duration(Number(computer, "seconds_left") ?? 0)}{because}",
                "shutting_down" => $"is going to {action} now{because}",
                "simulated" => $"test mode: would {action} now{because}",
                _ => "nothing to do",
            });
        }

        return text.ToString();
    }

    private static string Duration(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours} h {time.Minutes} min")
            : time.TotalMinutes >= 1
                ? string.Create(CultureInfo.InvariantCulture, $"{time.Minutes} min {time.Seconds} s")
                : string.Create(CultureInfo.InvariantCulture, $"{time.Seconds} s");
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
}
