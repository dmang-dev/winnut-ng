using System.Text;
using WinNutNg.Core.Updates;

namespace WinNutNg.Core.Tests;

public sealed class ReleaseSignatureTests
{
    // Made with ssh-keygen (OpenSSH for Windows) and a key made for this test only:
    //   ssh-keygen -t ed25519 -N "" -f testkey
    //   ssh-keygen -Y sign -f testkey -n winnut-ng-release SHA256SUMS
    //   ssh-keygen -Y sign -f testkey -n file other          (the same text, for another namespace)
    private const string SshKeygenSigners =
        "winnut-ng namespaces=\"winnut-ng-release\" ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIIooYFcBF9qucoD4AGDvB6xpI2sjgm+0AyDACz8COJu+ test only\n";

    private const string SshKeygenSums =
        "7f1d49243ee662770bbdff7da2cec54eb382cd9d76dfa7b049a620ec457db57b  WinNUT-ng-3.2.0-x64.msi\n" +
        "4a70fe9aa6436e02c2dea340fbd1e352e4ef2d8ce6ca52ad25d4b95471fc8bf2  WinNUT-ng-3.2.0-x64-portable.zip\n";

    private const string SshKeygenSignature = """
        -----BEGIN SSH SIGNATURE-----
        U1NIU0lHAAAAAQAAADMAAAALc3NoLWVkMjU1MTkAAAAgiihgVwEX2q5ygPgAYO8HrGkjay
        OCb7QDIMALPwI4m74AAAARd2lubnV0LW5nLXJlbGVhc2UAAAAAAAAABnNoYTUxMgAAAFMA
        AAALc3NoLWVkMjU1MTkAAABA/opqqvgayoGdQQ1EHuceW7MGaDS/9JgfbZueJHKUiODZr3
        gFHrqC3W6+PAaZeRBY7KnJQmMclCAtQJtaZYCeDA==
        -----END SSH SIGNATURE-----
        """;

    private const string SshKeygenOtherNamespace = """
        -----BEGIN SSH SIGNATURE-----
        U1NIU0lHAAAAAQAAADMAAAALc3NoLWVkMjU1MTkAAAAgiihgVwEX2q5ygPgAYO8HrGkjay
        OCb7QDIMALPwI4m74AAAAEZmlsZQAAAAAAAAAGc2hhNTEyAAAAUwAAAAtzc2gtZWQyNTUx
        OQAAAEAwSoheUYUsRm3F4+Od0XrUqCGYvGncSH69hyjNRMkG4kuysFKxn8bEkfVXKsvBaH
        j1oonHSBnWx1Z65tbp1ksB
        -----END SSH SIGNATURE-----
        """;

    private static readonly IReadOnlyList<SignerKey> SshKeygenKeys = ReleaseSignature.ParseSigners(SshKeygenSigners);

    [Fact]
    public void The_build_carries_the_release_key_and_the_spare()
    {
        Assert.Equal(
            ["SHA256:Ogg/axqTlABY/cSccpYMUPbPdlsq54e7lWNx046IjA8", "SHA256:62hy9u4293I2bbOwkLlBdUIaCH2bn9hI0JfE7U8uo5Q"],
            ReleaseSignature.TrustedKeys.Select(k => k.Fingerprint));
    }

    [Fact]
    public void Checks_a_signature_made_with_the_spare_key()
    {
        // ssh-keygen -Y sign -n winnut-ng-release with the spare, which installed copies must take once it replaces the release key.
        const string sums = "2d711642b726b04401627ca9fbac32f5c8530fb1903cc4db02258717921a4881  WinNUT-ng-3.2.0-x64.msi\n";
        const string signature = """
            -----BEGIN SSH SIGNATURE-----
            U1NIU0lHAAAAAQAAADMAAAALc3NoLWVkMjU1MTkAAAAgOPgLHHVJ16jh0gcWszi7lRRqUd
            HOZ7GYIgZV6+FfoSMAAAARd2lubnV0LW5nLXJlbGVhc2UAAAAAAAAABnNoYTUxMgAAAFMA
            AAALc3NoLWVkMjU1MTkAAABAn5hdu91OYuPIYnsBGEaEIdsjtanw6nWjFSeLqRyA7j7BMy
            pEe3K1Aq6pUfoMCB5s5IFmg0lJf/ennetCUzQACA==
            -----END SSH SIGNATURE-----
            """;

        var key = ReleaseSignature.Verify(Encoding.UTF8.GetBytes(sums), signature, ReleaseSignature.TrustedKeys);

        Assert.Equal("SHA256:62hy9u4293I2bbOwkLlBdUIaCH2bn9hI0JfE7U8uo5Q", key.Fingerprint);
    }

    [Fact]
    public void Checks_a_signature_made_with_the_release_key()
    {
        // tools/sign_release.py 3.10.0-rc.4 --no-upload, with the release key: what a signed release carries.
        const string sums =
            "0c35ecf4bf4b795be77239ecf60b0223899541fae6039ac2c56112e164513406  WinNUT-ng-3.10.0-rc.4-arm64-portable.zip\n" +
            "8ee1e66be29a0a905f3ab1aa4e37f459bb217bc41548c25c55e0890bbcc64980  WinNUT-ng-3.10.0-rc.4-arm64.msi\n" +
            "63c20773654a6232dc7f6b32d737b9241d0ead724bca0c750f4cf6b321ea3ab8  WinNUT-ng-3.10.0-rc.4-x64-portable.zip\n" +
            "1eb267f146648ce183a00a5651b116454c89330e3e2c17b3a5e87f1365f2c4a9  WinNUT-ng-3.10.0-rc.4-x64.msi\n";
        const string signature = """
            -----BEGIN SSH SIGNATURE-----
            U1NIU0lHAAAAAQAAADMAAAALc3NoLWVkMjU1MTkAAAAgC6oTzqv2eEGSig4eiWI+cjEj7N
            Y/kAyan54OSrEbE6kAAAARd2lubnV0LW5nLXJlbGVhc2UAAAAAAAAABnNoYTUxMgAAAFMA
            AAALc3NoLWVkMjU1MTkAAABAR+YkFzAeFpvDUJCe4WP4UDHL8HUZVaiqONanzjlEFHXS3k
            +DL5V/xLpRDOweFXsZAU19UrXZS12lQ8O933PJBQ==
            -----END SSH SIGNATURE-----
            """;

        var key = ReleaseSignature.Verify(Encoding.UTF8.GetBytes(sums), signature, ReleaseSignature.TrustedKeys);

        Assert.Equal("SHA256:Ogg/axqTlABY/cSccpYMUPbPdlsq54e7lWNx046IjA8", key.Fingerprint);
        Assert.Equal("1eb267f146648ce183a00a5651b116454c89330e3e2c17b3a5e87f1365f2c4a9", ReleaseSignature.ParseSums(sums)["WinNUT-ng-3.10.0-rc.4-x64.msi"]);
    }

    [Fact]
    public void Checks_a_signature_made_by_ssh_keygen()
    {
        var key = ReleaseSignature.Verify(Encoding.UTF8.GetBytes(SshKeygenSums), SshKeygenSignature, SshKeygenKeys);

        // The fingerprint ssh-keygen -Y verify printed.
        Assert.Equal("SHA256:zcoeg/J9mK7kf9jRvGp7naIImnr3zryClkGkaXFJ/ZM", key.Fingerprint);
    }

    [Fact]
    public void Checks_a_signature_with_Windows_line_endings()
    {
        ReleaseSignature.Verify(Encoding.UTF8.GetBytes(SshKeygenSums), SshKeygenSignature.ReplaceLineEndings("\r\n"), SshKeygenKeys);
    }

    [Fact]
    public void Refuses_a_changed_list()
    {
        var changed = SshKeygenSums.Replace("7f1d4924", "7f1d4925", StringComparison.Ordinal);

        var ex = Assert.Throws<UpdateException>(() => ReleaseSignature.Verify(Encoding.UTF8.GetBytes(changed), SshKeygenSignature, SshKeygenKeys));

        Assert.Equal(UpdateFailure.BadSignature, ex.Failure);
        Assert.Contains("doesn't match", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_a_key_that_is_not_a_release_key()
    {
        var ex = Assert.Throws<UpdateException>(() =>
            ReleaseSignature.Verify(Encoding.UTF8.GetBytes(SshKeygenSums), SshKeygenSignature, new TestSigner().Keys));

        Assert.Equal(UpdateFailure.BadSignature, ex.Failure);
        Assert.Contains("SHA256:zcoeg/J9mK7kf9jRvGp7naIImnr3zryClkGkaXFJ/ZM", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_a_signature_the_key_made_for_something_else()
    {
        var ex = Assert.Throws<UpdateException>(() =>
            ReleaseSignature.Verify(Encoding.UTF8.GetBytes(SshKeygenSums), SshKeygenOtherNamespace, SshKeygenKeys));

        Assert.Equal(UpdateFailure.BadSignature, ex.Failure);
        Assert.Contains("\"file\"", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a signature")]
    [InlineData("-----BEGIN SSH SIGNATURE-----\n!!!\n-----END SSH SIGNATURE-----")]
    [InlineData("-----BEGIN SSH SIGNATURE-----\nU1NIU0lHAAAAAQAAADMAAAAL\n-----END SSH SIGNATURE-----")]
    [InlineData("-----BEGIN SSH SIGNATURE-----\nU1NIU0lHAAAAAg==\n-----END SSH SIGNATURE-----")]
    public void Refuses_what_is_not_a_signature(string signature)
    {
        var ex = Assert.Throws<UpdateException>(() => ReleaseSignature.Verify(Encoding.UTF8.GetBytes(SshKeygenSums), signature, SshKeygenKeys));

        Assert.Equal(UpdateFailure.BadSignature, ex.Failure);
    }

    [Theory]
    [InlineData("sha512")]
    [InlineData("sha256")]
    public void Checks_either_hash_ssh_keygen_can_use(string hash)
    {
        var signer = new TestSigner();
        var message = Encoding.UTF8.GetBytes(SshKeygenSums);

        ReleaseSignature.Verify(message, signer.Sign(message, hash: hash), signer.Keys);
    }

    [Fact]
    public void Reads_the_list_of_files_and_their_hashes()
    {
        var hashes = ReleaseSignature.ParseSums(SshKeygenSums + new string('A', 64) + " *WinNUT-ng-3.2.0-arm64.msi\r\n");

        Assert.Equal(3, hashes.Count);
        Assert.Equal("7f1d49243ee662770bbdff7da2cec54eb382cd9d76dfa7b049a620ec457db57b", hashes["WinNUT-ng-3.2.0-x64.msi"]);
        Assert.Equal(new string('a', 64), hashes["WinNUT-ng-3.2.0-arm64.msi"]);
    }

    [Theory]
    [InlineData("7f1d  WinNUT-ng-3.2.0-x64.msi")]
    [InlineData("zz1d49243ee662770bbdff7da2cec54eb382cd9d76dfa7b049a620ec457db57b  WinNUT-ng-3.2.0-x64.msi")]
    [InlineData("7f1d49243ee662770bbdff7da2cec54eb382cd9d76dfa7b049a620ec457db57b WinNUT-ng-3.2.0-x64.msi")]
    [InlineData("7f1d49243ee662770bbdff7da2cec54eb382cd9d76dfa7b049a620ec457db57b  a\n4a70fe9aa6436e02c2dea340fbd1e352e4ef2d8ce6ca52ad25d4b95471fc8bf2  A")]
    public void Refuses_a_list_that_is_not_one_or_names_a_file_twice(string sums)
    {
        Assert.Equal(UpdateFailure.BadSignature, Assert.Throws<UpdateException>(() => ReleaseSignature.ParseSums(sums)).Failure);
    }

    [Fact]
    public void Reads_the_keys_of_an_allowed_signers_file()
    {
        var keys = ReleaseSignature.ParseSigners("# comment\n\n" + SshKeygenSigners + "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAuqE86r9nhBkooOHoliPnIxI+zWP5AMmp+eDkqxGxOp\n");

        Assert.Equal(["SHA256:zcoeg/J9mK7kf9jRvGp7naIImnr3zryClkGkaXFJ/ZM", "SHA256:Ogg/axqTlABY/cSccpYMUPbPdlsq54e7lWNx046IjA8"], keys.Select(k => k.Fingerprint));
        Assert.Throws<FormatException>(() => ReleaseSignature.ParseSigners("winnut-ng ssh-rsa AAAAB3NzaC1yc2E="));
    }
}
