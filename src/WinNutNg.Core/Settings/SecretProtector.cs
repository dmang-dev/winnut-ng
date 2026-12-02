using System.Security.Cryptography;
using System.Text;

namespace WinNutNg.Core.Settings;

/// <summary>Encrypts secrets with Windows DPAPI, readable only by the same Windows user.</summary>
public static class SecretProtector
{
    private static readonly byte[] Entropy = "WinNUT-ng/secret/v1"u8.ToArray();

    public static string? Protect(string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return null;
        }

        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>Returns null if the value is missing or cannot be decrypted (for example, copied from another user).</summary>
    public static string? Unprotect(string? protectedValue)
    {
        if (string.IsNullOrEmpty(protectedValue))
        {
            return null;
        }

        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedValue), Entropy, DataProtectionScope.CurrentUser);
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
