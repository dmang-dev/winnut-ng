using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinNutNg.Core.Settings;

/// <summary>A settings export file (upstream #121): the settings without any secret, and the secrets apart, if any.</summary>
public sealed class SettingsExport
{
    /// <summary><see cref="SettingsTransfer.FormatName"/>, to tell the file from any other JSON.</summary>
    public string? Format { get; set; }

    public int Version { get; set; }

    /// <summary>The WinNUT-ng version that wrote the file, for the message when it is too new.</summary>
    public string? ExportedBy { get; set; }

    public AppSettings? Settings { get; set; }

    /// <summary>The passwords and action secrets, encrypted with a passphrase; null when they were left out.</summary>
    public EncryptedSecrets? Secrets { get; set; }
}

/// <summary>Secrets as one JSON object, encrypted with AES-256-GCM under a key derived from a passphrase.</summary>
public sealed record EncryptedSecrets(string Kdf, int Iterations, string Salt, string Nonce, string Tag, string Data);

public enum SettingsTransferError
{
    /// <summary>The file isn't a WinNUT-ng settings export, or is damaged.</summary>
    NotSettingsFile,

    /// <summary>A newer WinNUT-ng wrote it, in a format this one doesn't know.</summary>
    NewerVersion,

    /// <summary>The passphrase is wrong, or the encrypted part was changed.</summary>
    WrongPassphrase,
}

public sealed class SettingsTransferException : Exception
{
    public SettingsTransferException(SettingsTransferError error, string message, Exception? inner = null)
        : base(message, inner) => Error = error;

    public SettingsTransferError Error { get; }

    /// <summary>For <see cref="SettingsTransferError.NewerVersion"/>: the version that wrote the file, if it said.</summary>
    public string? ExportedBy { get; init; }
}

/// <summary>
/// Exports and imports settings. Secrets (UPS passwords, webhook URLs and headers, email passwords) never go into the
/// file as DPAPI data, which only this Windows account or computer could read: they are left out, or encrypted with a
/// passphrase (AES-256-GCM, key from PBKDF2-SHA256). They are keyed <c>ups:{id}:password</c> and
/// <c>{actionId}:{name}</c>.
/// </summary>
public static class SettingsTransfer
{
    public const string FormatName = "winnut-ng-settings";

    public const int FormatVersion = 1;

    public const string FileExtension = ".winnut-ng.json";

    public const int MinPassphraseLength = 8;

    /// <summary>OWASP's figure for PBKDF2-HMAC-SHA256.</summary>
    public const int Iterations = 600_000;

    private const string Kdf = "PBKDF2-SHA256";

    // Accepted from a file: enough to be worth something, not so many that a hostile file hangs the app.
    private const int MinIterations = 10_000;
    private const int MaxIterations = 10_000_000;

    // Binds the ciphertext to this format, so it can't be passed off as something else.
    private static readonly byte[] AssociatedData = "winnut-ng-settings/1"u8.ToArray();

    public static string UpsPasswordKey(Guid profileId) => $"ups:{profileId}:password";

    /// <summary>The secrets in <paramref name="settings"/> that can be decrypted here, in plain text. Markers are skipped.</summary>
    public static Dictionary<string, string> CollectSecrets(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var ups in settings.Ups)
        {
            if (ups.Password is { Length: > 0 } password)
            {
                secrets[UpsPasswordKey(ups.Id)] = password;
            }
        }

        foreach (var action in settings.Actions)
        {
            foreach (var secret in action.Secrets())
            {
                if (SecretProtector.Unprotect(secret.Get()) is { Length: > 0 } value)
                {
                    secrets[secret.Key(action.Id)] = value;
                }
            }
        }

        if (settings.Integrations.Mqtt.Password is { Length: > 0 } mqtt)
        {
            secrets[Integrations.IntegrationSecrets.MqttPasswordKey] = mqtt;
        }

        return secrets;
    }

    /// <summary>The keys of the secrets that are only marked as stored (service mode): the service holds them.</summary>
    public static List<string> StoredSecretKeys(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var keys = new List<string>();
        foreach (var ups in settings.Ups)
        {
            if (ups.ProtectedPassword is Remote.ServiceProtocol.StoredPasswordMarker)
            {
                keys.Add(UpsPasswordKey(ups.Id));
            }
        }

        foreach (var action in settings.Actions)
        {
            foreach (var secret in action.Secrets())
            {
                if (secret.Get() is Remote.ServiceProtocol.StoredPasswordMarker)
                {
                    keys.Add(secret.Key(action.Id));
                }
            }
        }

        if (settings.Integrations.Mqtt.ProtectedPassword is Remote.ServiceProtocol.StoredPasswordMarker)
        {
            keys.Add(Integrations.IntegrationSecrets.MqttPasswordKey);
        }

        return keys;
    }

    /// <summary>
    /// Gives the settings these secrets, encrypted with DPAPI as if typed in: for the current user, or with
    /// <paramref name="forMachine"/> for this computer (the service's settings, and the defaults for new users).
    /// </summary>
    public static void ApplySecrets(AppSettings settings, IReadOnlyDictionary<string, string> secrets, bool forMachine = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);
        Func<string?, string?> protect = forMachine ? SecretProtector.ProtectForMachine : SecretProtector.Protect;
        foreach (var ups in settings.Ups)
        {
            if (secrets.TryGetValue(UpsPasswordKey(ups.Id), out var password))
            {
                ups.ProtectedPassword = protect(password);
            }
        }

        foreach (var action in settings.Actions)
        {
            foreach (var secret in action.Secrets())
            {
                if (secrets.TryGetValue(secret.Key(action.Id), out var value))
                {
                    secret.Set(protect(value));
                }
            }
        }

        if (secrets.TryGetValue(Integrations.IntegrationSecrets.MqttPasswordKey, out var mqtt))
        {
            settings.Integrations.Mqtt.ProtectedPassword = protect(mqtt);
        }
    }

    /// <summary>Removes every secret, encrypted or marked, from the settings.</summary>
    public static void StripSecrets(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        foreach (var ups in settings.Ups)
        {
            ups.ProtectedPassword = null;
        }

        foreach (var action in settings.Actions)
        {
            foreach (var secret in action.Secrets())
            {
                secret.Set(null);
            }
        }

        settings.Integrations.Mqtt.ProtectedPassword = null;
    }

    /// <summary>The export file's text: a copy of <paramref name="settings"/> without secrets, and <paramref name="secrets"/>.</summary>
    public static string Write(AppSettings settings, EncryptedSecrets? secrets, string exportedBy)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var copy = SettingsStore.Clone(settings);
        StripSecrets(copy);
        return JsonSerializer.Serialize(
            new SettingsExport
            {
                Format = FormatName,
                Version = FormatVersion,
                ExportedBy = exportedBy,
                Settings = copy,
                Secrets = secrets,
            }, SettingsStore.JsonOptions);
    }

    /// <summary>Reads an export file. The settings come back normalized and without secrets; decrypt those apart.</summary>
    /// <exception cref="SettingsTransferException">Not an export file, or one from a newer version.</exception>
    public static SettingsExport Read(string json)
    {
        SettingsExport? file;
        try
        {
            file = JsonSerializer.Deserialize<SettingsExport>(json, SettingsStore.JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new SettingsTransferException(SettingsTransferError.NotSettingsFile, "This isn't a WinNUT-ng settings file.", ex);
        }

        if (file is null || file.Format != FormatName)
        {
            throw new SettingsTransferException(SettingsTransferError.NotSettingsFile, "This isn't a WinNUT-ng settings file.");
        }

        if (file.Version > FormatVersion)
        {
            throw new SettingsTransferException(SettingsTransferError.NewerVersion,
                $"This file was exported by a newer WinNUT-ng ({file.ExportedBy}). Update WinNUT-ng to import it.")
            {
                ExportedBy = file.ExportedBy,
            };
        }

        if (file.Settings is null)
        {
            throw new SettingsTransferException(SettingsTransferError.NotSettingsFile, "This isn't a WinNUT-ng settings file.");
        }

        // A hand-edited file may have gaps: fill them before anything walks the lists.
        var settings = file.Settings;
        settings.Ups?.RemoveAll(u => u is null);
        settings.Actions?.RemoveAll(a => a is null);
        settings.SchemaVersion = AppSettings.CurrentSchemaVersion;
        settings.Normalize();

        // Nor can it slip in DPAPI data or markers: secrets only come in through the encrypted part.
        StripSecrets(settings);
        return file;
    }

    public static EncryptedSecrets Encrypt(IReadOnlyDictionary<string, string> secrets, string passphrase, int iterations = Iterations)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(passphrase);
        if (passphrase.Length < MinPassphraseLength)
        {
            throw new ArgumentException($"The passphrase must have at least {MinPassphraseLength} characters.", nameof(passphrase));
        }

        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var key = DeriveKey(passphrase, salt, iterations);
        var plain = JsonSerializer.SerializeToUtf8Bytes(secrets);
        var cipher = new byte[plain.Length];
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        try
        {
            using var aes = new AesGcm(key, tag.Length);
            aes.Encrypt(nonce, plain, cipher, tag, AssociatedData);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }

        return new EncryptedSecrets(Kdf, iterations, Convert.ToBase64String(salt), Convert.ToBase64String(nonce),
            Convert.ToBase64String(tag), Convert.ToBase64String(cipher));
    }

    /// <exception cref="SettingsTransferException">A wrong passphrase, or a damaged or changed file.</exception>
    public static Dictionary<string, string> Decrypt(EncryptedSecrets secrets, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(passphrase);
        if (secrets.Kdf != Kdf || secrets.Iterations is < MinIterations or > MaxIterations)
        {
            throw new SettingsTransferException(SettingsTransferError.NotSettingsFile, "The file's passwords are protected in a way this version doesn't know.");
        }

        byte[] salt, nonce, tag, cipher;
        try
        {
            salt = Convert.FromBase64String(secrets.Salt);
            nonce = Convert.FromBase64String(secrets.Nonce);
            tag = Convert.FromBase64String(secrets.Tag);
            cipher = Convert.FromBase64String(secrets.Data);
        }
        catch (FormatException ex)
        {
            throw new SettingsTransferException(SettingsTransferError.NotSettingsFile, "The file's passwords are damaged.", ex);
        }

        if (nonce.Length != AesGcm.NonceByteSizes.MaxSize || tag.Length != AesGcm.TagByteSizes.MaxSize)
        {
            throw new SettingsTransferException(SettingsTransferError.NotSettingsFile, "The file's passwords are damaged.");
        }

        var key = DeriveKey(passphrase, salt, secrets.Iterations);
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, tag.Length);
            aes.Decrypt(nonce, cipher, tag, plain, AssociatedData);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? [];
        }
        catch (CryptographicException ex)
        {
            throw new SettingsTransferException(SettingsTransferError.WrongPassphrase, "The passphrase is wrong.", ex);
        }
        catch (JsonException ex)
        {
            throw new SettingsTransferException(SettingsTransferError.NotSettingsFile, "The file's passwords are damaged.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, iterations, HashAlgorithmName.SHA256, 32);
}
