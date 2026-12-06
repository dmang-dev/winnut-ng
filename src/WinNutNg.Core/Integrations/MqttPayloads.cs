using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace WinNutNg.Core.Integrations;

/// <summary>
/// The topics and JSON that <see cref="MqttPublisher"/> sends, and the Home Assistant discovery configs that describe
/// them. Layout, with the default prefix:
/// <list type="bullet">
/// <item><c>winnut-ng/&lt;computer&gt;/status</c>: <c>online</c> or <c>offline</c> (the last will).</item>
/// <item><c>winnut-ng/&lt;computer&gt;/computer</c>: this computer's shutdown state.</item>
/// <item><c>winnut-ng/&lt;computer&gt;/ups/&lt;ups&gt;</c>: one UPS's values.</item>
/// </list>
/// All retained, so a new subscriber gets the latest at once.
/// </summary>
public sealed class MqttTopics(string prefix, string computer, string discoveryPrefix)
{
    public string Computer { get; } = computer;

    public string Status => $"{prefix}/{Computer}/status";

    public string ComputerState => $"{prefix}/{Computer}/computer";

    public string Ups(string slug) => $"{prefix}/{Computer}/ups/{slug}";

    /// <summary>Home Assistant's device id for this computer.</summary>
    public string ComputerDevice => $"winnutng_{Computer}";

    /// <summary>Home Assistant's device id for a UPS: by profile id, so renaming the UPS keeps its entities.</summary>
    public string UpsDevice(Guid id) => $"winnutng_{Computer}_{id:N}";

    public string Discovery(string component, string device, string key) => $"{discoveryPrefix}/{component}/{device}/{key}/config";
}

/// <summary>One Home Assistant entity of a UPS.</summary>
/// <param name="Has">Whether the UPS reports it: entities are announced only for values the UPS has shown.</param>
internal sealed record UpsEntity(
    string Key,
    string Component,
    string Name,
    string Template,
    string? Unit = null,
    string? DeviceClass = null,
    bool Measurement = false,
    bool AlwaysAvailable = false,
    Func<UpsReport, bool>? Has = null,
    string? StateClass = null);

public static class MqttPayloads
{
    // Not HTML: apostrophes and accented letters go as they are ("This computer's time left", "Büro").
    private static readonly JsonWriterOptions Compact = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static readonly UpsEntity[] UpsEntities =
    [
        new("status", "sensor", "Status", "{{ value_json.status }}"),
        new("connected", "binary_sensor", "Connected", "{{ 'ON' if value_json.connected else 'OFF' }}", DeviceClass: "connectivity",
            AlwaysAvailable: true),
        new("on_battery", "binary_sensor", "On battery", "{{ 'ON' if value_json.on_battery else 'OFF' }}"),
        new("low_battery", "binary_sensor", "Low battery", "{{ 'ON' if value_json.low_battery else 'OFF' }}", DeviceClass: "battery"),
        new("charge", "sensor", "Battery charge", "{{ value_json.charge }}", "%", "battery", true, Has: u => u.Snapshot?.BatteryCharge is not null),
        new("runtime", "sensor", "Battery runtime", "{{ value_json.runtime }}", "s", "duration", true,
            Has: u => u.Snapshot?.BatteryRuntime is not null),
        new("load", "sensor", "Load", "{{ value_json.load }}", "%", null, true, Has: u => u.Snapshot?.Load is not null),
        new("power", "sensor", "Power", "{{ value_json.power }}", "W", "power", true, Has: u => u.Snapshot?.OutputPower is not null),
        new("input_voltage", "sensor", "Input voltage", "{{ value_json.input_voltage }}", "V", "voltage", true,
            Has: u => u.Snapshot?.InputVoltage is not null),
        new("output_voltage", "sensor", "Output voltage", "{{ value_json.output_voltage }}", "V", "voltage", true,
            Has: u => u.Snapshot?.OutputVoltage is not null),
        new("input_frequency", "sensor", "Input frequency", "{{ value_json.input_frequency }}", "Hz", "frequency", true,
            Has: u => u.Snapshot?.InputFrequency is not null),
        new("battery_voltage", "sensor", "Battery voltage", "{{ value_json.battery_voltage }}", "V", "voltage", true,
            Has: u => u.Snapshot?.BatteryVoltage is not null),
        new("energy", "sensor", "Energy", "{{ value_json.energy }}", "kWh", "energy", Has: u => u.EnergyWattHours is not null,
            StateClass: "total_increasing"),
        new("computer_time_left", "sensor", "This computer's time left", "{{ value_json.computer_time_left }}", "s", "duration",
            Has: u => u.Profile.PowersThisComputer),
        new("server_time_left", "sensor", "NUT server's time left", "{{ value_json.server_time_left }}", "s", "duration",
            Has: u => u.Profile.ServerShutdownMinutes > 0),
    ];

    /// <summary>A UPS's values. Unknown values are null, which Home Assistant shows as unknown.</summary>
    public static string Ups(UpsReport ups)
    {
        ArgumentNullException.ThrowIfNull(ups);
        var s = ups.IsConnected ? ups.Snapshot : null;
        return Json(w =>
        {
            w.WriteString("name", ups.Name);
            w.WriteString("ups", $"{ups.Profile.UpsName}@{ups.Profile.Host}:{ups.Profile.Port}");
            w.WriteBoolean("connected", ups.IsConnected);
            WriteText(w, "status", s?.Status.Raw is { Length: > 0 } raw ? raw : null);
            w.WriteBoolean("on_battery", ups.OnBattery);
            w.WriteBoolean("low_battery", ups.LowBattery);
            WriteNumber(w, "charge", s?.BatteryCharge);
            WriteNumber(w, "runtime", s?.BatteryRuntime is { } runtime ? Math.Round(runtime.TotalSeconds) : null);
            WriteNumber(w, "load", s?.Load);
            WriteNumber(w, "power", s?.OutputPower is { } watts ? Math.Round(watts, 1) : null);
            WriteNumber(w, "input_voltage", s?.InputVoltage);
            WriteNumber(w, "output_voltage", s?.OutputVoltage);
            WriteNumber(w, "input_frequency", s?.InputFrequency);
            WriteNumber(w, "battery_voltage", s?.BatteryVoltage);
            WriteNumber(w, "energy", ups.EnergyWattHours is { } wh ? Math.Round(wh / 1000, 3) : null);
            w.WriteBoolean("powers_this_computer", ups.Profile.PowersThisComputer);
            WriteNumber(w, "computer_time_left", ups.ComputerLeft is { } pc ? Math.Round(pc.TotalSeconds) : null);
            WriteNumber(w, "server_time_left", ups.ServerLeft is { } server ? Math.Round(server.TotalSeconds) : null);
            WriteText(w, "on_battery_since", ups.OnBattery && s!.OnBatterySince is { } since ? Iso(since) : null);
        });
    }

    /// <summary>This computer's shutdown state.</summary>
    public static string Computer(ComputerReport computer)
    {
        ArgumentNullException.ThrowIfNull(computer);
        var pending = computer.Pending;
        return Json(w =>
        {
            w.WriteString("state", IntegrationState.StateName(computer.State));
            w.WriteString("action", IntegrationState.ActionName(computer.Action));
            WriteText(w, "ups", pending is { IsScheduled: false } ? pending.UpsTitle : null);
            WriteText(w, "trigger", pending is null ? null : IntegrationState.TriggerName(pending.Trigger));
            WriteNumber(w, "seconds_left", computer.TimeLeft is { } left ? Math.Round(left.TotalSeconds) : null);
            WriteText(w, "deadline", computer.State == ComputerState.Countdown && pending is not null ? Iso(pending.Deadline) : null);
        });
    }

    /// <summary>The discovery configs for a UPS: topic and JSON of each entity it has.</summary>
    public static IEnumerable<(string Key, string Topic, string Payload)> UpsDiscovery(UpsReport ups, MqttTopics topics, string version)
    {
        ArgumentNullException.ThrowIfNull(ups);
        ArgumentNullException.ThrowIfNull(topics);
        var device = topics.UpsDevice(ups.Profile.Id);
        foreach (var entity in UpsEntities)
        {
            if (entity.Has is { } has && !has(ups))
            {
                continue;
            }

            yield return (entity.Key, topics.Discovery(entity.Component, device, entity.Key), Json(w =>
            {
                w.WriteString("name", entity.Name);
                w.WriteString("unique_id", $"{device}_{entity.Key}");
                w.WriteString("state_topic", topics.Ups(ups.Slug));
                w.WriteString("value_template", entity.Template);
                if (entity.Unit is { } unit)
                {
                    w.WriteString("unit_of_measurement", unit);
                }

                if (entity.DeviceClass is { } deviceClass)
                {
                    w.WriteString("device_class", deviceClass);
                }

                if ((entity.Measurement ? "measurement" : entity.StateClass) is { } stateClass)
                {
                    w.WriteString("state_class", stateClass);
                }

                // Unavailable while WinNUT-ng is gone, and (except "Connected") while the UPS can't be reached.
                w.WriteStartArray("availability");
                w.WriteStartObject();
                w.WriteString("topic", topics.Status);
                w.WriteEndObject();
                if (!entity.AlwaysAvailable)
                {
                    w.WriteStartObject();
                    w.WriteString("topic", topics.Ups(ups.Slug));
                    w.WriteString("value_template", "{{ 'online' if value_json.connected else 'offline' }}");
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteString("availability_mode", "all");
                WriteUpsDevice(w, ups, topics, device);
                WriteOrigin(w, version);
            }));
        }
    }

    /// <summary>The discovery configs for this computer's shutdown state.</summary>
    public static IEnumerable<(string Key, string Topic, string Payload)> ComputerDiscovery(MqttTopics topics, string computerName, string version)
    {
        ArgumentNullException.ThrowIfNull(topics);
        var device = topics.ComputerDevice;
        yield return ("shutdown_state", topics.Discovery("sensor", device, "shutdown_state"), Json(w =>
        {
            w.WriteString("name", "Shutdown state");
            w.WriteString("unique_id", $"{device}_shutdown_state");
            w.WriteString("state_topic", topics.ComputerState);
            w.WriteString("value_template", "{{ value_json.state }}");
            w.WriteString("device_class", "enum");
            w.WriteStartArray("options");
            foreach (var state in Enum.GetValues<ComputerState>())
            {
                w.WriteStringValue(IntegrationState.StateName(state));
            }

            w.WriteEndArray();
            w.WriteString("availability_topic", topics.Status);
            WriteComputerDevice(w, device, computerName, version);
            WriteOrigin(w, version);
        }));
        yield return ("shutdown_in", topics.Discovery("sensor", device, "shutdown_in"), Json(w =>
        {
            w.WriteString("name", "Shutdown in");
            w.WriteString("unique_id", $"{device}_shutdown_in");
            w.WriteString("state_topic", topics.ComputerState);
            w.WriteString("value_template", "{{ value_json.seconds_left }}");
            w.WriteString("unit_of_measurement", "s");
            w.WriteString("device_class", "duration");
            w.WriteString("availability_topic", topics.Status);
            WriteComputerDevice(w, device, computerName, version);
            WriteOrigin(w, version);
        }));
    }

    private static void WriteUpsDevice(Utf8JsonWriter w, UpsReport ups, MqttTopics topics, string device)
    {
        w.WriteStartObject("device");
        w.WriteStartArray("identifiers");
        w.WriteStringValue(device);
        w.WriteEndArray();
        w.WriteString("name", ups.Name);
        if (ups.Snapshot is { } s)
        {
            WriteIfAny(w, "manufacturer", s.Manufacturer);
            WriteIfAny(w, "model", s.Model);
            WriteIfAny(w, "serial_number", s.Serial);
            WriteIfAny(w, "sw_version", s.Firmware);
        }

        w.WriteString("via_device", topics.ComputerDevice);
        w.WriteEndObject();
    }

    private static void WriteComputerDevice(Utf8JsonWriter w, string device, string computerName, string version)
    {
        w.WriteStartObject("device");
        w.WriteStartArray("identifiers");
        w.WriteStringValue(device);
        w.WriteEndArray();
        w.WriteString("name", computerName);
        w.WriteString("model", "WinNUT-ng");
        w.WriteString("sw_version", version);
        w.WriteEndObject();
    }

    private static void WriteOrigin(Utf8JsonWriter w, string version)
    {
        w.WriteStartObject("origin");
        w.WriteString("name", "WinNUT-ng");
        w.WriteString("sw_version", version);
        w.WriteString("support_url", "https://github.com/dmang-dev/winnut-ng");
        w.WriteEndObject();
    }

    private static void WriteIfAny(Utf8JsonWriter w, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            w.WriteString(name, value.Trim());
        }
    }

    private static void WriteText(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null)
        {
            w.WriteNull(name);
        }
        else
        {
            w.WriteString(name, value);
        }
    }

    private static void WriteNumber(Utf8JsonWriter w, string name, double? value)
    {
        if (value is { } v && double.IsFinite(v))
        {
            w.WriteNumber(name, v);
        }
        else
        {
            w.WriteNull(name);
        }
    }

    private static string Iso(DateTimeOffset time) => time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, Compact))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
