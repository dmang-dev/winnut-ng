using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace WinNutNg.Core.Updates;

/// <summary>
/// The signature of a release. Each release from 3.11.0 on carries <see cref="SumsFile"/>, the SHA-256 of its files in
/// <c>sha256sum</c>'s format, and <see cref="SignatureFile"/>, an SSH signature of it
/// (<c>ssh-keygen -Y sign -n winnut-ng-release</c>) by a key in <c>release-signers</c>, which this build carries. The
/// key never goes to GitHub, so someone who takes over the GitHub account can publish a release but can't sign it. The
/// file names hold the version, so an older release's signature doesn't pass for a newer one.
/// </summary>
public static class ReleaseSignature
{
    public const string SumsFile = "SHA256SUMS";
    public const string SignatureFile = "SHA256SUMS.sig";

    /// <summary>What the signature is for (ssh-keygen's <c>-n</c>), so that a signature the key makes for something else doesn't count.</summary>
    public const string Namespace = "winnut-ng-release";

    /// <summary>Much more than either file needs: they are a few hundred bytes.</summary>
    private const int MaxFileSize = 64 * 1024;

    private const string KeyType = "ssh-ed25519";
    private const string ArmorBegin = "-----BEGIN SSH SIGNATURE-----";
    private const string ArmorEnd = "-----END SSH SIGNATURE-----";
    private static readonly byte[] Magic = "SSHSIG"u8.ToArray();
    private static readonly SearchValues<char> Hex = SearchValues.Create("0123456789abcdefABCDEF");

    /// <summary>The Ed25519 public keys that sign releases, from the <c>release-signers</c> file this build carries.</summary>
    public static IReadOnlyList<SignerKey> TrustedKeys { get; } = LoadTrustedKeys();

    /// <summary>
    /// The SHA-256 that the release's signed <see cref="SumsFile"/> gives for <paramref name="asset"/>, and the key that
    /// signed it: downloads both
    /// files and checks the signature with <paramref name="keys"/> (<see cref="TrustedKeys"/> if null). Throws
    /// <see cref="UpdateException"/>: <see cref="UpdateFailure.NotSigned"/> if the release lacks them or the file isn't
    /// listed, <see cref="UpdateFailure.BadSignature"/> if the signature doesn't check out.
    /// </summary>
    public static async Task<SignedHash> SignedSha256Async(HttpClient http, UpdateInfo update, UpdateAsset asset,
        IReadOnlyList<SignerKey>? keys = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(asset);
        var sumsAsset = Find(update, SumsFile);
        var signatureAsset = Find(update, SignatureFile);
        if (sumsAsset is null || signatureAsset is null)
        {
            throw new UpdateException(UpdateFailure.NotSigned, $"Release {update.Version} isn't signed: it has no {SumsFile} and {SignatureFile}.");
        }

        var sums = await DownloadSmallAsync(http, sumsAsset, cancellationToken).ConfigureAwait(false);
        var signature = await DownloadSmallAsync(http, signatureAsset, cancellationToken).ConfigureAwait(false);
        var signer = Verify(sums, Encoding.ASCII.GetString(signature), keys ?? TrustedKeys);
        var hashes = ParseSums(Encoding.UTF8.GetString(sums));
        if (!hashes.TryGetValue(asset.Name, out var sha256))
        {
            throw new UpdateException(UpdateFailure.NotSigned, $"{asset.Name} isn't in release {update.Version}'s signed {SumsFile}.");
        }

        return new SignedHash(sha256, signer);
    }

    /// <summary>
    /// Checks that <paramref name="signature"/> (ssh-keygen's armored form) is a valid signature of
    /// <paramref name="message"/> in <see cref="Namespace"/> by one of <paramref name="keys"/>, and returns that key.
    /// Throws <see cref="UpdateException"/> with <see cref="UpdateFailure.BadSignature"/> otherwise.
    /// </summary>
    public static SignerKey Verify(ReadOnlySpan<byte> message, string signature, IReadOnlyList<SignerKey> keys)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(keys);
        byte[] blob;
        try
        {
            blob = Dearmor(signature);
        }
        catch (FormatException)
        {
            throw Bad("it isn't an SSH signature");
        }

        var reader = new SshReader(blob);
        if (!reader.ReadRaw(Magic.Length).SequenceEqual(Magic) || reader.ReadUInt32() != 1)
        {
            throw Bad("it isn't an SSH signature, version 1");
        }

        var publicKey = new SshReader(reader.ReadString());
        var signedNamespace = reader.ReadString();
        var reserved = reader.ReadString();
        var hashName = Encoding.ASCII.GetString(reader.ReadString());
        var inner = new SshReader(reader.ReadString());
        if (!reader.AtEnd)
        {
            throw Bad("it has data after the signature");
        }

        if (!signedNamespace.SequenceEqual(Encoding.ASCII.GetBytes(Namespace)))
        {
            throw Bad($"it isn't for {Namespace} but for \"{Encoding.ASCII.GetString(signedNamespace)}\"");
        }

        if (Encoding.ASCII.GetString(publicKey.ReadString()) != KeyType || Encoding.ASCII.GetString(inner.ReadString()) != KeyType)
        {
            throw Bad("it isn't an Ed25519 signature");
        }

        var keyBytes = publicKey.ReadString();
        var signatureBytes = inner.ReadString();
        if (!publicKey.AtEnd || !inner.AtEnd || keyBytes.Length != Ed25519.PublicKeySize || signatureBytes.Length != Ed25519.SignatureSize)
        {
            throw Bad("its key or signature has the wrong size");
        }

        var key = keys.FirstOrDefault(k => k.Key.Span.SequenceEqual(keyBytes))
            ?? throw Bad($"it was made with {SignerKey.FingerprintOf(keyBytes)}, which isn't one of WinNUT-ng's release keys");

        byte[] digest = hashName switch
        {
            "sha512" => SHA512.HashData(message),
            "sha256" => SHA256.HashData(message),
            _ => throw Bad($"it uses the hash \"{hashName}\""),
        };

        // What ssh-keygen signs (PROTOCOL.sshsig): the magic, the namespace, the reserved field, the hash's name and the hash.
        using var signed = new MemoryStream();
        signed.Write(Magic);
        WriteString(signed, signedNamespace);
        WriteString(signed, reserved);
        WriteString(signed, Encoding.ASCII.GetBytes(hashName));
        WriteString(signed, digest);
        var data = signed.ToArray();
        if (!Ed25519.Verify(signatureBytes, 0, key.Key.ToArray(), 0, data, 0, data.Length))
        {
            throw Bad($"it doesn't match {SumsFile}");
        }

        return key;

        static UpdateException Bad(string why) =>
            new(UpdateFailure.BadSignature, $"The release's {SignatureFile} isn't valid: {why}.");
    }

    /// <summary>
    /// The files and their SHA-256 (lower-case hex) in <c>sha256sum</c>'s format: <c>&lt;hex&gt;  &lt;name&gt;</c>, or
    /// <c>&lt;hex&gt; *&lt;name&gt;</c>. Throws <see cref="UpdateException"/> for a line that isn't, or a name listed twice.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseSums(string sums)
    {
        ArgumentNullException.ThrowIfNull(sums);
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in sums.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            if (line.Length < 67 || line[64] != ' ' || (line[65] != ' ' && line[65] != '*') || line.AsSpan(0, 64).ContainsAnyExcept(Hex)
                || !hashes.TryAdd(line[66..], line[..64].ToLowerInvariant()))
            {
                throw new UpdateException(UpdateFailure.BadSignature, $"{SumsFile} has a line that isn't a SHA-256 and a file name, or names a file twice: {line}");
            }
        }

        return hashes;

    }

    /// <summary>The Ed25519 keys in an allowed_signers file (<c>[principals] [options] ssh-ed25519 &lt;base64&gt; [comment]</c>).</summary>
    public static IReadOnlyList<SignerKey> ParseSigners(string allowedSigners)
    {
        ArgumentNullException.ThrowIfNull(allowedSigners);
        var keys = new List<SignerKey>();
        foreach (var raw in allowedSigners.Split('\n'))
        {
            var fields = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0 || fields[0].StartsWith('#'))
            {
                continue;
            }

            var type = Array.IndexOf(fields, KeyType);
            if (type < 0 || type + 1 >= fields.Length)
            {
                throw new FormatException($"Not an Ed25519 key: {raw.Trim()}");
            }

            var blob = new SshReader(Convert.FromBase64String(fields[type + 1]));
            var key = Encoding.ASCII.GetString(blob.ReadString()) == KeyType ? blob.ReadString() : [];
            if (key.Length != Ed25519.PublicKeySize || !blob.AtEnd)
            {
                throw new FormatException($"Not an Ed25519 key: {raw.Trim()}");
            }

            keys.Add(new SignerKey(key));
        }

        return keys;
    }

    private static List<SignerKey> LoadTrustedKeys()
    {
        using var stream = typeof(ReleaseSignature).Assembly.GetManifestResourceStream("WinNutNg.Core.Updates.release-signers")
            ?? throw new InvalidOperationException("The build lacks release-signers.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return [.. ParseSigners(reader.ReadToEnd())];
    }

    private static UpdateAsset? Find(UpdateInfo update, string name) =>
        update.Assets.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.Ordinal));

    private static async Task<byte[]> DownloadSmallAsync(HttpClient http, UpdateAsset asset, CancellationToken cancellationToken)
    {
        if (asset.Url.Scheme != Uri.UriSchemeHttps)
        {
            throw new UpdateException(UpdateFailure.Download, $"Not an HTTPS address: {asset.Url}");
        }

        try
        {
            using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var content = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (content.Length + read > MaxFileSize)
                {
                    throw new UpdateException(UpdateFailure.BadSignature, $"The release's {asset.Name} is larger than {MaxFileSize} bytes.");
                }

                content.Write(buffer, 0, read);
            }

            return content.ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new UpdateException(UpdateFailure.Download, ex.Message, ex);
        }
    }

    private static byte[] Dearmor(string armored)
    {
        var text = armored.Replace("\r", string.Empty, StringComparison.Ordinal).Trim();
        if (!text.StartsWith(ArmorBegin, StringComparison.Ordinal) || !text.EndsWith(ArmorEnd, StringComparison.Ordinal))
        {
            throw new FormatException("No SSH SIGNATURE armor.");
        }

        var body = text[ArmorBegin.Length..^ArmorEnd.Length];
        return Convert.FromBase64String(string.Concat(body.Split('\n', StringSplitOptions.TrimEntries)));
    }

    internal static void WriteString(Stream stream, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)value.Length);
        stream.Write(length);
        stream.Write(value);
    }

    /// <summary>Reads SSH's wire format: big-endian uint32s, and strings with a uint32 length in front.</summary>
    private sealed class SshReader(byte[] data)
    {
        private int _position;

        public bool AtEnd => _position == data.Length;

        public byte[] ReadRaw(int count)
        {
            if (count < 0 || count > data.Length - _position)
            {
                throw new UpdateException(UpdateFailure.BadSignature, $"The release's {SignatureFile} is cut short.");
            }

            var value = data.AsSpan(_position, count).ToArray();
            _position += count;
            return value;
        }

        public uint ReadUInt32() => BinaryPrimitives.ReadUInt32BigEndian(ReadRaw(4));

        public byte[] ReadString()
        {
            var length = ReadUInt32();
            return ReadRaw(length > int.MaxValue ? -1 : (int)length);
        }
    }
}

/// <summary>A file's SHA-256 (lower-case hex) from a release's signed list, and the key that signed the list.</summary>
public sealed record SignedHash(string Sha256, SignerKey Signer);

/// <summary>An Ed25519 public key that signs releases.</summary>
public sealed class SignerKey(byte[] key)
{
    private readonly byte[] _key = [.. key];

    public ReadOnlyMemory<byte> Key => _key;

    /// <summary>The key's fingerprint as ssh-keygen shows it, such as <c>SHA256:Ogg/axqT…</c>.</summary>
    public string Fingerprint => FingerprintOf(_key);

    public override string ToString() => Fingerprint;

    internal static string FingerprintOf(ReadOnlySpan<byte> key)
    {
        // ssh-keygen hashes the whole public key blob: the type and the key, each with its length.
        using var blob = new MemoryStream();
        ReleaseSignature.WriteString(blob, "ssh-ed25519"u8);
        ReleaseSignature.WriteString(blob, key);
        return "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob.ToArray())).TrimEnd('=');
    }
}
