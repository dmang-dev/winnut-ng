using System.Security.Cryptography;
using System.Text;

namespace WinNutNg.Core.Settings;

/// <summary>
/// Encrypts secrets with Windows DPAPI. By default only the same Windows user can read them. The service keeps its
/// settings with machine scope instead (<see cref="ProtectForMachine"/>), which any account on this computer could
/// decrypt, so that file is readable by Administrators and SYSTEM only.
/// </summary>
public static class SecretProtector
{
    private const string MachinePrefix = "m:";

    private static readonly byte[] Entropy = "WinNUT-ng/secret/v1"u8.ToArray();

    public static string? ProtectForMachine(string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return null;
        }

        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.LocalMachine);
        return MachinePrefix + Convert.ToBase64String(bytes);
    }

    public static string? Protect(string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return null;
        }

        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>
    /// Whether a secret is stored but can't be decrypted here: encrypted by another Windows user or computer (#224), or
    /// marked so by the service. A <see cref="Remote.ServiceProtocol.StoredPasswordMarker"/> is readable, by the service.
    /// </summary>
    public static bool IsUnreadable(string? protectedValue) =>
        protectedValue == Remote.ServiceProtocol.UnreadableSecretMarker
        || (!string.IsNullOrEmpty(protectedValue) && protectedValue != Remote.ServiceProtocol.StoredPasswordMarker
            && Unprotect(protectedValue) is null);

    /// <summary>Returns null if the value is missing or cannot be decrypted (for example, copied from another user).</summary>
    public static string? Unprotect(string? protectedValue)
    {
        if (string.IsNullOrEmpty(protectedValue))
        {
            return null;
        }

        try
        {
            // Base64 never contains ':', so the prefix can't be mistaken for user-scope data.
            var machine = protectedValue.StartsWith(MachinePrefix, StringComparison.Ordinal);
            var bytes = ProtectedData.Unprotect(
                Convert.FromBase64String(machine ? protectedValue[MachinePrefix.Length..] : protectedValue),
                Entropy,
                machine ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Decrypts a value the original WinNUT-Client stored (UTF-16, no entropy); returns the input if it is not encrypted.</summary>
    internal static string UnprotectLegacy(string value)
    {
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser);
            return Encoding.Unicode.GetString(bytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return value;
        }
    }
}
