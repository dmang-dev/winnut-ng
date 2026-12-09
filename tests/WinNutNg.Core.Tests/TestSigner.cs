using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc8032;
using WinNutNg.Core.Updates;

namespace WinNutNg.Core.Tests;

/// <summary>Signs as <c>ssh-keygen -Y sign</c> does, with an Ed25519 key made for the test.</summary>
internal sealed class TestSigner
{
    private readonly byte[] _secret = new byte[Ed25519.SecretKeySize];
    private readonly byte[] _public = new byte[Ed25519.PublicKeySize];

    public TestSigner()
    {
        RandomNumberGenerator.Fill(_secret);
        Ed25519.GeneratePublicKey(_secret, 0, _public, 0);
    }

    public IReadOnlyList<SignerKey> Keys => [new SignerKey(_public)];

    public string Sign(byte[] message, string ns = ReleaseSignature.Namespace, string hash = "sha512")
    {
        var digest = hash == "sha256" ? SHA256.HashData(message) : SHA512.HashData(message);
        var signed = Concat("SSHSIG"u8.ToArray(), Str(ns), Str([]), Str(hash), Str(digest));
        var signature = new byte[Ed25519.SignatureSize];
        Ed25519.Sign(_secret, 0, signed, 0, signed.Length, signature, 0);
        var blob = Concat("SSHSIG"u8.ToArray(), [0, 0, 0, 1], Str(Concat(Str("ssh-ed25519"), Str(_public))), Str(ns), Str([]), Str(hash),
            Str(Concat(Str("ssh-ed25519"), Str(signature))));
        var base64 = Convert.ToBase64String(blob);
        var lines = Enumerable.Range(0, (base64.Length + 69) / 70).Select(i => base64.Substring(i * 70, Math.Min(70, base64.Length - (i * 70))));
        return "-----BEGIN SSH SIGNATURE-----\n" + string.Join('\n', lines) + "\n-----END SSH SIGNATURE-----\n";
    }

    private static byte[] Str(string value) => Str(Encoding.ASCII.GetBytes(value));

    private static byte[] Str(byte[] value) =>
        Concat([(byte)(value.Length >> 24), (byte)(value.Length >> 16), (byte)(value.Length >> 8), (byte)value.Length], value);

    private static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];
}
