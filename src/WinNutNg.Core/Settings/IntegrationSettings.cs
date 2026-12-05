using System.Text.Json.Serialization;

namespace WinNutNg.Core.Settings;

/// <summary>
/// Reporting to other systems: MQTT (with Home Assistant discovery) and a Prometheus endpoint. In service mode these
/// are the service's, so they go on reporting with nobody logged on. Both off by default.
/// </summary>
public sealed class IntegrationSettings
{
    public MqttSettings Mqtt { get; set; } = new();

    public MetricsSettings Metrics { get; set; } = new();

    public IntegrationSettings Normalize()
    {
        Mqtt ??= new();
        Metrics ??= new();
        Mqtt.Normalize();
        Metrics.Normalize();
        return this;
    }
}

/// <summary>Publishing each UPS's state, and this computer's shutdown state, to an MQTT broker.</summary>
public sealed class MqttSettings
{
    public const int DefaultPort = 1883;

    public const int DefaultTlsPort = 8883;

    public const string DefaultTopicPrefix = "winnut-ng";

    public const string DefaultDiscoveryPrefix = "homeassistant";

    public bool Enabled { get; set; }

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = DefaultPort;

    public bool UseTls { get; set; }

    /// <summary>Accept a certificate Windows doesn't trust, such as a broker's self-signed one.</summary>
    public bool AllowUntrustedCertificate { get; set; }

    public string? Username { get; set; }

    /// <summary>Encrypted like the UPS passwords: DPAPI for the user, or for the machine in service mode.</summary>
    public string? ProtectedPassword { get; set; }

    [JsonIgnore]
    public string? Password
    {
        get => SecretProtector.Unprotect(ProtectedPassword);
        set => ProtectedPassword = SecretProtector.Protect(value);
    }

    [JsonIgnore]
    public bool PasswordUnreadable => SecretProtector.IsUnreadable(ProtectedPassword);

    /// <summary>Topics start with this, then this computer's name: <c>winnut-ng/desktop/ups/rack</c>.</summary>
    public string TopicPrefix { get; set; } = DefaultTopicPrefix;

    /// <summary>Announce the sensors so Home Assistant adds them by itself.</summary>
    public bool HomeAssistantDiscovery { get; set; } = true;

    public string DiscoveryPrefix { get; set; } = DefaultDiscoveryPrefix;

    /// <summary>The most often a UPS's values are published while nothing important changes.</summary>
    public int IntervalSeconds { get; set; } = 10;

    public void Normalize()
    {
        Host = (Host ?? string.Empty).Trim();
        Port = Port is > 0 and <= 65535 ? Port : UseTls ? DefaultTlsPort : DefaultPort;
        Username = string.IsNullOrWhiteSpace(Username) ? null : Username.Trim();
        TopicPrefix = CleanTopic(TopicPrefix, DefaultTopicPrefix);
        DiscoveryPrefix = CleanTopic(DiscoveryPrefix, DefaultDiscoveryPrefix);
        IntervalSeconds = Math.Clamp(IntervalSeconds, 1, 3_600);
    }

    // No wildcards, no empty levels, no slashes at either end.
    private static string CleanTopic(string? topic, string fallback)
    {
        var parts = (topic ?? string.Empty).Replace('+', '_').Replace('#', '_')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? fallback : string.Join('/', parts);
    }
}

/// <summary>A Prometheus <c>/metrics</c> endpoint with the UPSes' values and this computer's shutdown state.</summary>
public sealed class MetricsSettings
{
    /// <summary>The port of the widely used nut_exporter, so scrape jobs and dashboards made for it work as they are.</summary>
    public const int DefaultPort = 9199;

    public bool Enabled { get; set; }

    public int Port { get; set; } = DefaultPort;

    /// <summary>Listen on every network interface, not only on this computer (127.0.0.1 and ::1).</summary>
    public bool AllowRemote { get; set; }

    public void Normalize() => Port = Port is > 0 and <= 65535 ? Port : DefaultPort;
}
