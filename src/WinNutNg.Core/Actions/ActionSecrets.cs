using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Actions;

/// <summary>
/// Moves action secrets (webhook URLs and headers, email passwords) between the app and the service. The service never
/// hands one out: it sends <see cref="ServiceProtocol.StoredPasswordMarker"/> instead. The app sends newly typed ones
/// in plain text, beside the settings, for the service to encrypt for the machine.
/// </summary>
public static class ActionSecrets
{
    /// <summary>Service side: replaces every stored secret with the marker, before settings go to an app.</summary>
    public static void Mask(EventAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        foreach (var secret in action.Secrets())
        {
            secret.Set(string.IsNullOrEmpty(secret.Get()) ? null : ServiceProtocol.StoredPasswordMarker);
        }
    }

    /// <summary>
    /// App side: takes the secrets typed in (encrypted for this user) out of the actions, in plain text and keyed by
    /// <see cref="ActionSecret.Key"/>. A secret still marked as stored is left for the service to keep.
    /// </summary>
    public static Dictionary<string, string> TakeForService(IEnumerable<EventAction> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        var plain = new Dictionary<string, string>();
        foreach (var action in actions)
        {
            foreach (var secret in action.Secrets())
            {
                if (secret.Get() is null or ServiceProtocol.StoredPasswordMarker)
                {
                    continue;
                }

                if (SecretProtector.Unprotect(secret.Get()) is { } value)
                {
                    plain[secret.Key(action.Id)] = value;
                }

                secret.Set(null);
            }
        }

        return plain;
    }

    /// <summary>
    /// Service side: gives <paramref name="incoming"/> its secrets: a supplied one encrypted for the machine (empty
    /// clears it), a marked one kept from <paramref name="current"/>, anything else (encrypted for some user, which the
    /// service can't read) cleared.
    /// </summary>
    public static void Merge(EventAction incoming, EventAction? current, IReadOnlyDictionary<string, string> secrets)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(secrets);
        var before = current?.Secrets();
        foreach (var secret in incoming.Secrets())
        {
            if (secrets.TryGetValue(secret.Key(incoming.Id), out var plain))
            {
                secret.Set(string.IsNullOrEmpty(plain) ? null : SecretProtector.ProtectForMachine(plain));
            }
            else if (secret.Get() == ServiceProtocol.StoredPasswordMarker)
            {
                secret.Set(before?.FirstOrDefault(s => s.Name == secret.Name)?.Get());
            }
            else
            {
                secret.Set(null);
            }
        }
    }

    /// <summary>A deep copy, so secrets can be taken out without touching the original.</summary>
    public static EventAction Clone(EventAction action) =>
        System.Text.Json.JsonSerializer.Deserialize<EventAction>(
            System.Text.Json.JsonSerializer.Serialize(action, SettingsStore.JsonOptions), SettingsStore.JsonOptions)!;
}
