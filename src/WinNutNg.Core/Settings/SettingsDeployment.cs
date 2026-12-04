using System.Text.Json;

namespace WinNutNg.Core.Settings;

/// <summary>
/// Settings for many computers at once: an export file imported from the command line (<c>--import</c>) or by the
/// installer (<c>SETTINGSFILE</c>), and the machine's settings as the start for each new user in tray mode.
/// </summary>
public static class SettingsDeployment
{
    /// <summary>
    /// The machine's settings, in <c>%ProgramData%\WinNUT-ng</c>: what the service runs with, and in tray mode the
    /// defaults each user starts from.
    /// </summary>
    public static string MachineSettingsPath => Path.Combine(AppPaths.MachineDataDirectory, "settings.json");

    /// <summary>
    /// Reads an export file. Its secrets come along encrypted as if typed in (for this user, or with
    /// <paramref name="forMachine"/> for this computer) when <paramref name="passphrase"/> is given; without one they are
    /// left out, and <c>SecretsLeftOut</c> says so.
    /// </summary>
    /// <exception cref="SettingsTransferException">Not an export file, one from a newer version, or a wrong passphrase.</exception>
    public static (AppSettings Settings, bool SecretsLeftOut) Read(string json, string? passphrase, bool forMachine)
    {
        var file = SettingsTransfer.Read(json);
        var settings = file.Settings!;
        if (file.Secrets is not { } encrypted)
        {
            return (settings, false);
        }

        if (string.IsNullOrEmpty(passphrase))
        {
            return (settings, true);
        }

        SettingsTransfer.ApplySecrets(settings, SettingsTransfer.Decrypt(encrypted, passphrase), forMachine);
        return (settings, false);
    }

    /// <summary>
    /// The machine's settings as the start for a user running WinNUT-ng for the first time, with their secrets encrypted
    /// for this user. Null when there are none or they have no UPS, or this user may not read them: the service locks
    /// its settings away from users.
    /// </summary>
    public static AppSettings? MachineDefaults(string? path = null)
    {
        path ??= MachineSettingsPath;
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), SettingsStore.JsonOptions)?.Normalize();
            if (settings is not { Ups.Count: > 0 })
            {
                return null;
            }

            // Encrypted for the machine, which any account here can decrypt: encrypt them again for this user only.
            var secrets = SettingsTransfer.CollectSecrets(settings);
            SettingsTransfer.StripSecrets(settings);
            SettingsTransfer.ApplySecrets(settings, secrets);
            settings.Updates.LastChecked = null;
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
