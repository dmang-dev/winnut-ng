using WinNutNg.Core.Actions;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Tests;

/// <summary>Settings for many computers: <c>--import</c>, the installer's SETTINGSFILE, and the defaults for new users.</summary>
public sealed class SettingsDeploymentTests : IDisposable
{
    private const string Passphrase = "correct horse battery";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "winnutng-deploy-" + Guid.NewGuid().ToString("N"));

    public SettingsDeploymentTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string Export(bool withSecrets)
    {
        var ups = new UpsProfile { DisplayName = "Rack", Host = "nas.example.test", Username = "monuser", Password = "ups-secret" };
        var hook = new EventAction { Name = "Hook", Type = EventActionType.Webhook, Events = [UpsEventKind.OnBattery] };
        hook.Webhook.Url = "https://hooks.example.test/HOOK-TOKEN";
        var settings = new AppSettings { Ups = [ups], Actions = [hook], Power = new PowerSettings { CountdownSeconds = 90 } }.Normalize();
        var secrets = withSecrets ? SettingsTransfer.Encrypt(SettingsTransfer.CollectSecrets(settings), Passphrase, iterations: 10_000) : null;
        return SettingsTransfer.Write(settings, secrets, "3.3.0");
    }

    [Fact]
    public void An_import_with_the_passphrase_brings_the_secrets_encrypted_for_this_user()
    {
        var (settings, leftOut) = SettingsDeployment.Read(Export(withSecrets: true), Passphrase, forMachine: false);

        Assert.False(leftOut);
        Assert.Equal(90, settings.Power.CountdownSeconds);
        Assert.Equal("ups-secret", settings.Ups[0].Password);
        Assert.DoesNotContain("m:", settings.Ups[0].ProtectedPassword, StringComparison.Ordinal);
        Assert.Equal("https://hooks.example.test/HOOK-TOKEN", settings.Actions[0].Webhook.Url);
    }

    [Fact]
    public void An_import_for_the_machine_encrypts_the_secrets_for_the_machine()
    {
        var (settings, _) = SettingsDeployment.Read(Export(withSecrets: true), Passphrase, forMachine: true);

        Assert.StartsWith("m:", settings.Ups[0].ProtectedPassword, StringComparison.Ordinal);
        Assert.StartsWith("m:", settings.Actions[0].Webhook.ProtectedUrl, StringComparison.Ordinal);
        Assert.Equal("ups-secret", settings.Ups[0].Password);
    }

    [Fact]
    public void Without_a_passphrase_the_settings_come_without_their_secrets()
    {
        var (settings, leftOut) = SettingsDeployment.Read(Export(withSecrets: true), passphrase: null, forMachine: false);

        Assert.True(leftOut);
        Assert.Null(settings.Ups[0].ProtectedPassword);
        Assert.Equal("nas.example.test", settings.Ups[0].Host);

        Assert.False(SettingsDeployment.Read(Export(withSecrets: false), null, false).SecretsLeftOut);
    }

    [Fact]
    public void A_wrong_passphrase_is_refused()
    {
        var ex = Assert.Throws<SettingsTransferException>(() => SettingsDeployment.Read(Export(withSecrets: true), "wrong passphrase", false));
        Assert.Equal(SettingsTransferError.WrongPassphrase, ex.Error);
    }

    [Fact]
    public void A_new_user_starts_from_the_machine_settings_with_the_secrets_encrypted_again_for_them()
    {
        var (machine, _) = SettingsDeployment.Read(Export(withSecrets: true), Passphrase, forMachine: true);
        machine.Updates.LastChecked = DateTimeOffset.UnixEpoch;
        var path = Path.Combine(_folder, "settings.json");
        new SettingsStore(path).Save(machine);

        var defaults = SettingsDeployment.MachineDefaults(path);

        Assert.NotNull(defaults);
        Assert.Equal("ups-secret", defaults.Ups[0].Password);
        Assert.DoesNotContain("m:", defaults.Ups[0].ProtectedPassword, StringComparison.Ordinal);
        Assert.DoesNotContain("m:", defaults.Actions[0].Webhook.ProtectedUrl, StringComparison.Ordinal);
        Assert.Null(defaults.Updates.LastChecked);
    }

    [Fact]
    public void Missing_empty_or_damaged_machine_settings_give_no_defaults()
    {
        var path = Path.Combine(_folder, "settings.json");
        Assert.Null(SettingsDeployment.MachineDefaults(path));

        new SettingsStore(path).Save(new AppSettings());
        Assert.Null(SettingsDeployment.MachineDefaults(path));

        File.WriteAllText(path, "{ not json");
        Assert.Null(SettingsDeployment.MachineDefaults(path));
        Assert.Single(Directory.GetFiles(_folder));
    }
}
