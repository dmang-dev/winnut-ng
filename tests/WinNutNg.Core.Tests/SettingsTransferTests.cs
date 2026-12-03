using System.Text.Json.Nodes;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Tests;

/// <summary>Settings export files (upstream #121): no secret leaves unencrypted, and a bad file is refused.</summary>
public sealed class SettingsTransferTests
{
    // Far fewer than the real figure, to keep the tests quick; still within what a file may ask for.
    private const int FewIterations = 10_000;

    private const string Passphrase = "correct horse battery";

    private static AppSettings Sample()
    {
        var ups = new UpsProfile
        {
            DisplayName = "Rack",
            Host = "nut.example.test",
            Username = "monuser",
            Password = "ups-secret",
            Limits = new ShutdownLimits { BatteryChargeFloorPercent = 50 },
            Power = new PowerOverrides { NominalWatts = 900 },
        };
        var hook = new EventAction { Name = "Hook", Type = EventActionType.Webhook, Events = [UpsEventKind.OnBattery], Ups = [ups.Id] };
        hook.Webhook.Url = "https://hooks.example.test/hook/HOOK-TOKEN";
        hook.Webhook.Headers = "Authorization: Bearer HEADER-TOKEN";
        var mail = new EventAction { Name = "Mail", Type = EventActionType.Email, Events = [UpsEventKind.OnBattery] };
        mail.Email.Password = "smtp-secret";
        return new AppSettings
        {
            Ups = [ups],
            Power = new PowerSettings { Redundancy = PowerRedundancy.All, CountdownSeconds = 90 },
            Actions = [hook, mail],
        }.Normalize();
    }

    private static void AssertNoSecretIn(string json)
    {
        foreach (var secret in new[] { "ups-secret", "HOOK-TOKEN", "HEADER-TOKEN", "smtp-secret" })
        {
            Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("protected", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Exported_without_secrets_everything_else_comes_back()
    {
        var settings = Sample();

        var json = SettingsTransfer.Write(settings, secrets: null, "3.0.0-test");
        var file = SettingsTransfer.Read(json);

        AssertNoSecretIn(json);
        Assert.Null(file.Secrets);
        Assert.Equal("3.0.0-test", file.ExportedBy);
        var ups = Assert.Single(file.Settings!.Ups);
        Assert.Equal(settings.Ups[0].Id, ups.Id);
        Assert.Equal("Rack", ups.DisplayName);
        Assert.Equal("monuser", ups.Username);
        Assert.Null(ups.ProtectedPassword);
        Assert.Equal(50, ups.Limits!.BatteryChargeFloorPercent);
        Assert.Equal(900, ups.Power!.NominalWatts);
        Assert.Equal(PowerRedundancy.All, file.Settings.Power.Redundancy);
        Assert.Equal(90, file.Settings.Power.CountdownSeconds);
        Assert.Equal(new[] { ups.Id }, file.Settings.Actions[0].Ups);
        Assert.Null(file.Settings.Actions[0].Webhook.ProtectedUrl);
        Assert.Null(file.Settings.Actions[1].Email.ProtectedPassword);

        // Exporting doesn't touch the settings themselves.
        Assert.Equal("ups-secret", settings.Ups[0].Password);
    }

    [Fact]
    public void Secrets_exported_with_a_passphrase_come_back_with_it()
    {
        var settings = Sample();
        var secrets = SettingsTransfer.CollectSecrets(settings);
        Assert.Equal(4, secrets.Count);

        var json = SettingsTransfer.Write(settings, SettingsTransfer.Encrypt(secrets, Passphrase, FewIterations), "3.0.0-test");
        AssertNoSecretIn(json);

        var file = SettingsTransfer.Read(json);
        var imported = file.Settings!;
        SettingsTransfer.ApplySecrets(imported, SettingsTransfer.Decrypt(file.Secrets!, Passphrase));

        Assert.Equal("ups-secret", imported.Ups[0].Password);
        Assert.Equal("https://hooks.example.test/hook/HOOK-TOKEN", imported.Actions[0].Webhook.Url);
        Assert.Equal("Authorization: Bearer HEADER-TOKEN", imported.Actions[0].Webhook.Headers);
        Assert.Equal("smtp-secret", imported.Actions[1].Email.Password);

        // Encrypted again for whoever imports, like anything typed in.
        Assert.NotEqual(settings.Ups[0].ProtectedPassword, imported.Ups[0].ProtectedPassword);
    }

    [Fact]
    public void Each_export_is_encrypted_afresh()
    {
        var secrets = SettingsTransfer.CollectSecrets(Sample());
        var a = SettingsTransfer.Encrypt(secrets, Passphrase, FewIterations);
        var b = SettingsTransfer.Encrypt(secrets, Passphrase, FewIterations);

        Assert.NotEqual(a.Salt, b.Salt);
        Assert.NotEqual(a.Nonce, b.Nonce);
        Assert.NotEqual(a.Data, b.Data);
        Assert.Equal(600_000, SettingsTransfer.Encrypt(new Dictionary<string, string> { ["k"] = "v" }, Passphrase).Iterations);
    }

    [Fact]
    public void A_wrong_passphrase_or_a_changed_file_is_refused()
    {
        var encrypted = SettingsTransfer.Encrypt(SettingsTransfer.CollectSecrets(Sample()), Passphrase, FewIterations);

        var wrong = Assert.Throws<SettingsTransferException>(() => SettingsTransfer.Decrypt(encrypted, "correct horse batteries"));
        Assert.Equal(SettingsTransferError.WrongPassphrase, wrong.Error);

        var data = Convert.FromBase64String(encrypted.Data);
        data[0] ^= 1;
        var tampered = Assert.Throws<SettingsTransferException>(() =>
            SettingsTransfer.Decrypt(encrypted with { Data = Convert.ToBase64String(data) }, Passphrase));
        Assert.Equal(SettingsTransferError.WrongPassphrase, tampered.Error);

        // Too few rounds to be worth anything, or so many a file could hang the app: not a file we wrote.
        foreach (var iterations in new[] { 1, 100_000_000 })
        {
            var odd = Assert.Throws<SettingsTransferException>(() => SettingsTransfer.Decrypt(encrypted with { Iterations = iterations }, Passphrase));
            Assert.Equal(SettingsTransferError.NotSettingsFile, odd.Error);
        }

        var damaged = Assert.Throws<SettingsTransferException>(() => SettingsTransfer.Decrypt(encrypted with { Nonce = "not base64!" }, Passphrase));
        Assert.Equal(SettingsTransferError.NotSettingsFile, damaged.Error);
    }

    [Fact]
    public void A_short_passphrase_is_refused()
    {
        Assert.Throws<ArgumentException>(() =>
            SettingsTransfer.Encrypt(new Dictionary<string, string> { ["k"] = "v" }, new string('x', SettingsTransfer.MinPassphraseLength - 1)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{ "format": "something-else", "version": 1, "settings": {} }""")]
    [InlineData("""{ "format": "winnut-ng-settings", "version": 1 }""")]
    [InlineData("""{ "schemaVersion": 1, "ups": [] }""")]
    public void Other_files_are_refused(string json)
    {
        var ex = Assert.Throws<SettingsTransferException>(() => SettingsTransfer.Read(json));
        Assert.Equal(SettingsTransferError.NotSettingsFile, ex.Error);
    }

    [Fact]
    public void A_file_from_a_newer_version_is_refused_and_says_which()
    {
        var node = JsonNode.Parse(SettingsTransfer.Write(Sample(), null, "4.1.0"))!;
        node["version"] = SettingsTransfer.FormatVersion + 1;

        var ex = Assert.Throws<SettingsTransferException>(() => SettingsTransfer.Read(node.ToJsonString()));

        Assert.Equal(SettingsTransferError.NewerVersion, ex.Error);
        Assert.Equal("4.1.0", ex.ExportedBy);
    }

    [Fact]
    public void Secrets_written_into_the_settings_by_hand_are_dropped()
    {
        // Only the encrypted part may bring secrets in: not DPAPI data, nor the service's markers.
        var settings = Sample();
        var node = JsonNode.Parse(SettingsTransfer.Write(settings, null, "3.0.0-test"))!;
        node["settings"]!["ups"]![0]!["protectedPassword"] = settings.Ups[0].ProtectedPassword;
        node["settings"]!["actions"]![0]!["webhook"]!["protectedUrl"] = ServiceProtocol.StoredPasswordMarker;
        node["settings"]!["actions"]![1]!["email"] = null;
        node["settings"]!["ups"]!.AsArray().Add((JsonNode?)null);

        var file = SettingsTransfer.Read(node.ToJsonString());

        var ups = Assert.Single(file.Settings!.Ups);
        Assert.Null(ups.ProtectedPassword);
        Assert.Null(file.Settings.Actions[0].Webhook.ProtectedUrl);
        Assert.NotNull(file.Settings.Actions[1].Email);
    }

    [Fact]
    public void Only_secrets_that_can_be_read_here_are_collected()
    {
        var settings = Sample();
        settings.Ups[0].ProtectedPassword = SettingsTests.ForeignSecret();
        settings.Actions[0].Webhook.ProtectedUrl = ServiceProtocol.StoredPasswordMarker;
        settings.Actions[0].Webhook.ProtectedHeaders = ServiceProtocol.UnreadableSecretMarker;

        var secrets = SettingsTransfer.CollectSecrets(settings);

        Assert.Equal(new[] { $"{settings.Actions[1].Id}:email.password" }, secrets.Keys);
        Assert.Equal(new[] { $"{settings.Actions[0].Id}:webhook.url" }, SettingsTransfer.StoredSecretKeys(settings));
    }
}
