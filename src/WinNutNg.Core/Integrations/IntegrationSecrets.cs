using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Integrations;

/// <summary>
/// Moves the MQTT password between the app and the service, as <see cref="Actions.ActionSecrets"/> does for action
/// secrets: the service only ever says whether one is stored; the app sends a newly typed one in plain text, beside
/// the settings, for the service to encrypt for the machine.
/// </summary>
public static class IntegrationSecrets
{
    /// <summary>The key in the secrets sent with the settings, and in a settings export.</summary>
    public const string MqttPasswordKey = "mqtt:password";

    /// <summary>Service side: replaces the stored password with the marker, before settings go to an app.</summary>
    public static void Mask(IntegrationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Mqtt.ProtectedPassword = ServiceProtocol.MaskSecret(settings.Mqtt.ProtectedPassword);
    }

    /// <summary>App side: takes a typed-in password out of the settings into <paramref name="secrets"/>.</summary>
    public static void TakeForService(IntegrationSettings settings, IDictionary<string, string> secrets)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);
        var stored = settings.Mqtt.ProtectedPassword;
        if (stored is null || ServiceProtocol.IsMarker(stored))
        {
            return;
        }

        if (SecretProtector.Unprotect(stored) is { } plain)
        {
            secrets[MqttPasswordKey] = plain;
        }

        settings.Mqtt.ProtectedPassword = null;
    }

    /// <summary>
    /// Service side: a supplied password encrypted for the machine (empty clears it), a marked one kept from
    /// <paramref name="current"/>, anything else (encrypted for some user) cleared.
    /// </summary>
    public static void Merge(IntegrationSettings incoming, IntegrationSettings? current, IReadOnlyDictionary<string, string> secrets)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(secrets);
        if (secrets.TryGetValue(MqttPasswordKey, out var plain))
        {
            incoming.Mqtt.ProtectedPassword = string.IsNullOrEmpty(plain) ? null : SecretProtector.ProtectForMachine(plain);
        }
        else if (ServiceProtocol.IsMarker(incoming.Mqtt.ProtectedPassword))
        {
            incoming.Mqtt.ProtectedPassword = current?.Mqtt.ProtectedPassword;
        }
        else
        {
            incoming.Mqtt.ProtectedPassword = null;
        }
    }
}
