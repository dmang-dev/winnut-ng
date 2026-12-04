using System.Net;
using System.Security.Cryptography;
using System.Text;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Updates;

namespace WinNutNg.Core.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winnut-ng-tests", Guid.NewGuid().ToString("N"));

    public SettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("de-DE", "de")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh-tw", "zh-Hant")]
    [InlineData("en-US", "en")]
    [InlineData("fr", "fr")]
    [InlineData("", "")]
    public void Language_names_from_before_31_load_as_neutral_names(string saved, string loaded)
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, $$$"""{"schemaVersion":1,"general":{"language":"{{{saved}}}"}}""");

        Assert.Equal(loaded, new SettingsStore(path).Load().General.Language);
    }

    [Fact]
    public void Round_trips_and_never_writes_the_password_in_plain_text()
    {
        var store = new SettingsStore(Path.Combine(_dir, "settings.json"));
        var settings = new AppSettings();
        var ups = new UpsProfile { Host = "nas.lan", UpsName = "eaton", Username = "monuser", Password = "hunter2 with spaces" };
        settings.Ups.Add(ups);
        settings.Power.Action = PowerAction.Hibernate;

        store.Save(settings);
        var json = File.ReadAllText(store.FilePath);
        var loaded = store.Load();

        Assert.DoesNotContain("hunter2", json, StringComparison.Ordinal);
        Assert.Contains("\"hibernate\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("hunter2 with spaces", loaded.Ups[0].Password);
        Assert.Equal(ups.Id, loaded.Ups[0].Id);
        Assert.Equal(PowerAction.Hibernate, loaded.Power.Action);
    }

    [Fact]
    public void Clone_is_independent_and_keeps_the_password()
    {
        var settings = new AppSettings();
        settings.Ups.Add(new UpsProfile { Password = "pw" });

        var copy = SettingsStore.Clone(settings);
        copy.Ups[0].Host = "changed";

        Assert.Equal("localhost", settings.Ups[0].Host);
        Assert.Equal("pw", copy.Ups[0].Password);
    }

    [Fact]
    public void Unreadable_file_is_set_aside_and_defaults_are_used()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, "{ not json");
        var store = new SettingsStore(path);

        var loaded = store.Load();

        Assert.Empty(loaded.Ups);
        Assert.NotNull(store.LoadError);
        Assert.Single(Directory.GetFiles(_dir, "settings.json.unreadable-*"));
    }

    [Fact]
    public void Normalize_clamps_nonsense()
    {
        var settings = new AppSettings();
        settings.Ups.Add(new UpsProfile { Port = 0, PollIntervalSeconds = 0.01 });
        settings.Power.BatteryChargeFloorPercent = 250;

        settings.Normalize();

        Assert.Equal(3493, settings.Ups[0].Port);
        Assert.Equal(0.5, settings.Ups[0].PollIntervalSeconds);
        Assert.Equal(100, settings.Power.BatteryChargeFloorPercent);
    }

    [Fact]
    public void A_beta_2_file_keeps_its_limits_as_the_defaults()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """
            {
              "schemaVersion": 1,
              "ups": [ { "host": "nas", "upsName": "ups", "powersThisComputer": true } ],
              "power": { "batteryChargeFloorPercent": 45, "runtimeFloorSeconds": 300, "serverLostSeconds": 90, "shutdownOnLowBatteryFlag": false }
            }
            """);

        var loaded = new SettingsStore(path).Load();
        var limits = loaded.Power.LimitsFor(loaded.Ups[0]);

        Assert.Null(loaded.Ups[0].Limits);
        Assert.Equal(45, limits.BatteryChargeFloorPercent);
        Assert.Equal(300, limits.RuntimeFloorSeconds);
        Assert.Equal(90, limits.ServerLostSeconds);
        Assert.False(limits.ShutdownOnLowBatteryFlag);
        Assert.True(limits.RespectForcedShutdown);
    }

    [Fact]
    public void Own_limits_round_trip_and_the_defaults_stay_flat()
    {
        var store = new SettingsStore(Path.Combine(_dir, "settings.json"));
        var settings = new AppSettings();
        settings.Power.BatteryChargeFloorPercent = 40;
        settings.Ups.Add(new UpsProfile { Limits = new ShutdownLimits { BatteryChargeFloorPercent = 70, TrustEstimatedValues = true } });
        settings.Ups.Add(new UpsProfile());

        store.Save(settings);
        var json = File.ReadAllText(store.FilePath);
        var loaded = store.Load();

        Assert.DoesNotContain("\"defaults\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(70, loaded.Power.LimitsFor(loaded.Ups[0]).BatteryChargeFloorPercent);
        Assert.True(loaded.Ups[0].Limits!.TrustEstimatedValues);
        Assert.Equal(40, loaded.Power.LimitsFor(loaded.Ups[1]).BatteryChargeFloorPercent);
    }

    [Fact]
    public void Own_limits_are_clamped_and_cloned()
    {
        var profile = new UpsProfile { Limits = new ShutdownLimits { BatteryChargeFloorPercent = 250, ServerLostSeconds = -5 } };
        var settings = new AppSettings { Ups = [profile] }.Normalize();
        var copy = profile.Clone();
        copy.Limits!.RuntimeFloorSeconds = 999;

        Assert.Equal(100, settings.Ups[0].Limits!.BatteryChargeFloorPercent);
        Assert.Equal(0, settings.Ups[0].Limits!.ServerLostSeconds);
        Assert.Equal(120, profile.Limits.RuntimeFloorSeconds);
    }

    /// <summary>A password as another Windows user or computer would have saved it: valid DPAPI data this one can't open.</summary>
    internal static string ForeignSecret(bool machine = false) =>
        (machine ? "m:" : string.Empty) + Convert.ToBase64String(ProtectedData.Protect("pw"u8.ToArray(), "someone else"u8.ToArray(),
            machine ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser));

    [Fact]
    public void A_password_from_another_user_or_computer_is_reported_as_unreadable()
    {
        Assert.True(new UpsProfile { ProtectedPassword = ForeignSecret() }.PasswordUnreadable);
        Assert.True(new UpsProfile { ProtectedPassword = ForeignSecret(machine: true) }.PasswordUnreadable);
        Assert.True(new UpsProfile { ProtectedPassword = "not base64!" }.PasswordUnreadable);
        Assert.True(new UpsProfile { ProtectedPassword = WinNutNg.Core.Remote.ServiceProtocol.UnreadableSecretMarker }.PasswordUnreadable);

        Assert.False(new UpsProfile().PasswordUnreadable);
        Assert.False(new UpsProfile { Password = "pw" }.PasswordUnreadable);
        Assert.False(new UpsProfile { ProtectedPassword = WinNutNg.Core.Remote.ServiceProtocol.StoredPasswordMarker }.PasswordUnreadable);

        // A copied settings file still loads; the password is just missing.
        var store = new SettingsStore(Path.Combine(_dir, "settings.json"));
        store.Save(new AppSettings { Ups = [new UpsProfile { Username = "monuser", ProtectedPassword = ForeignSecret() }] });
        var loaded = store.Load();
        Assert.Null(loaded.Ups[0].Password);
        Assert.True(loaded.Ups[0].PasswordUnreadable);
    }

    [Fact]
    public void Imports_winnut_client_2_settings_including_protected_credentials()
    {
        var folder = Path.Combine(_dir, "NUTDotNet", "WinNUT-Client.exe_Url_abc123", "2.3.9492.0");
        Directory.CreateDirectory(folder);
        var protectedPw = Convert.ToBase64String(
            ProtectedData.Protect(Encoding.Unicode.GetBytes("legacy pw"), null, DataProtectionScope.CurrentUser));
        File.WriteAllText(Path.Combine(folder, "user.config"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <userSettings>
                <WinNUT_Client.My.MySettings>
                  <setting name="NUT_ServerAddress" serializeAs="String"><value>192.168.1.10</value></setting>
                  <setting name="NUT_ServerPort" serializeAs="String"><value>3493</value></setting>
                  <setting name="NUT_UPSName" serializeAs="String"><value>apc</value></setting>
                  <setting name="NUT_PollIntervalMsec" serializeAs="String"><value>5000</value></setting>
                  <setting name="NUT_Username" serializeAs="Xml"><value><SerializedProtectedString><ProtectedValue>monuser</ProtectedValue></SerializedProtectedString></value></setting>
                  <setting name="NUT_Password" serializeAs="Xml"><value><SerializedProtectedString><ProtectedValue>{protectedPw}</ProtectedValue></SerializedProtectedString></value></setting>
                  <setting name="PW_BattChrgFloor" serializeAs="String"><value>45</value></setting>
                  <setting name="PW_StopType" serializeAs="String"><value>2</value></setting>
                  <setting name="PW_RespectFSD" serializeAs="String"><value>True</value></setting>
                  <setting name="CAL_VoltInMin" serializeAs="String"><value>100</value></setting>
                  <setting name="CAL_VoltInMax" serializeAs="String"><value>140</value></setting>
                </WinNUT_Client.My.MySettings>
              </userSettings>
            </configuration>
            """);

        var path = LegacySettingsImporter.FindLegacyConfig(_dir);
        var imported = LegacySettingsImporter.Import(path!);

        Assert.NotNull(imported);
        var ups = Assert.Single(imported.Ups);
        Assert.Equal("192.168.1.10", ups.Host);
        Assert.Equal("apc", ups.UpsName);
        Assert.Equal(5, ups.PollIntervalSeconds);
        Assert.Equal("monuser", ups.Username);
        Assert.Equal("legacy pw", ups.Password);
        Assert.Equal(45, imported.Power.BatteryChargeFloorPercent);
        Assert.Equal(PowerAction.Hibernate, imported.Power.Action);
        Assert.True(imported.Power.RespectForcedShutdown);
        Assert.False(imported.Display.AutoScaleGauges);
        Assert.Equal(100, imported.Display.InputVoltageMin);
    }

    [Fact]
    public void Imports_winnut_client_2_2_registry_settings()
    {
        var protectedPw = Convert.ToBase64String(
            ProtectedData.Protect(Encoding.Unicode.GetBytes("reg pw"), null, DataProtectionScope.CurrentUser));

        // As 2.2 left them: DWORDs for numbers, "True"/"False" strings for flags, DPAPI or plain credentials.
        var imported = LegacySettingsImporter.FromRegistryValues(new Dictionary<string, object?>
        {
            ["ServerAddress"] = "nas.local",
            ["Port"] = 3494,
            ["UPSName"] = "ups",
            ["Delay"] = 2000,
            ["NutLogin"] = "monuser",
            ["NutPassword"] = protectedPw,
            ["AutoReconnect"] = "True",
            ["ShutdownLimitBatteryCharge"] = 40,
            ["ShutdownLimitUPSRemainTime"] = 300,
            ["Follow_FSD"] = "True",
            ["TypeOfStop"] = 1,
            ["DelayToShutdown"] = 20,
            ["StartWithWindows"] = "False",
            ["FrequencySupply"] = 50,          // no counterpart: ignored
            ["LastDateVerification"] = "01/01/0001 00:00:00",
        });

        Assert.NotNull(imported);
        var ups = Assert.Single(imported.Ups);
        Assert.Equal("nas.local", ups.Host);
        Assert.Equal(3494, ups.Port);
        Assert.Equal(2, ups.PollIntervalSeconds);
        Assert.Equal("monuser", ups.Username);
        Assert.Equal("reg pw", ups.Password);
        Assert.True(ups.AutoReconnect);
        Assert.Equal(40, imported.Power.BatteryChargeFloorPercent);
        Assert.Equal(300, imported.Power.RuntimeFloorSeconds);
        Assert.True(imported.Power.RespectForcedShutdown);
        Assert.Equal(PowerAction.Sleep, imported.Power.Action);
        Assert.Equal(20, imported.Power.CountdownSeconds);
        Assert.False(imported.General.StartWithWindows);
        Assert.True(imported.Display.AutoScaleGauges);
    }

    [Fact]
    public void Unconfigured_registry_settings_are_not_imported()
    {
        Assert.Null(LegacySettingsImporter.FromRegistryValues(new Dictionary<string, object?> { ["ServerAddress"] = "nutserver host" }));
        Assert.Null(LegacySettingsImporter.FromRegistryValues(new Dictionary<string, object?>()));
    }

    [Fact]
    public void Unconfigured_legacy_install_is_not_imported()
    {
        var file = Path.Combine(_dir, "user.config");
        File.WriteAllText(file, """
            <configuration><userSettings><WinNUT_Client.My.MySettings>
              <setting name="NUT_ServerAddress" serializeAs="String"><value>nutserver host</value></setting>
            </WinNUT_Client.My.MySettings></userSettings></configuration>
            """);

        Assert.Null(LegacySettingsImporter.Import(file));
    }

    [Theory]
    [InlineData("3.0.0", "2.3.9492", 1)]
    [InlineData("v3.0.0", "3.0.0", 0)]
    [InlineData("3.0.0", "3.0.0-beta.2", 1)]
    [InlineData("3.0.0-beta.10", "3.0.0-beta.2", 1)]
    [InlineData("3.0.0-alpha.1", "3.0.0-beta", -1)]
    [InlineData("3.1", "3.0.9", 1)]
    [InlineData("2.3.9492", "3.0.0-alpha.1", -1)]
    public void Compares_versions_semver_style(string a, string b, int expected)
    {
        Assert.Equal(expected, UpdateChecker.CompareVersions(a, b));
    }

    [Theory]
    [InlineData("3.0.0-alpha.1", true)]
    [InlineData("3.0.0-alpha.1+be9360c", true)]
    [InlineData("3.0.0", false)]
    [InlineData("3.0.0+build-7", false)]
    public void Recognises_prereleases(string version, bool expected)
    {
        Assert.Equal(expected, UpdateChecker.IsPrerelease(version));
    }

    private const string ReleasesJson = """
        [
          { "tag_name": "v3.0.0-alpha.2", "name": "WinNUT-ng 3.0.0-alpha.2", "html_url": "https://example.test/a2", "prerelease": true, "draft": false },
          { "tag_name": "v3.0.0-alpha.3", "name": "draft", "html_url": "https://example.test/a3", "prerelease": true, "draft": true },
          { "tag_name": "v3.0.0-alpha.1", "name": "WinNUT-ng 3.0.0-alpha.1", "html_url": "https://example.test/a1", "prerelease": true, "draft": false }
        ]
        """;

    [Fact]
    public async Task Offers_the_next_prerelease_to_someone_already_on_a_prerelease()
    {
        using var http = new HttpClient(new StubHandler(ReleasesJson));
        var update = await new UpdateChecker(http, "owner/repo").CheckAsync("3.0.0-alpha.1+abc", includePrereleases: false);

        Assert.NotNull(update);
        Assert.Equal("3.0.0-alpha.2", update.Version);
        Assert.True(update.IsPrerelease);
    }

    [Fact]
    public async Task Does_not_offer_prereleases_to_a_stable_install_unless_asked()
    {
        using var http = new HttpClient(new StubHandler(ReleasesJson));
        var checker = new UpdateChecker(http, "owner/repo");

        Assert.Null(await checker.CheckAsync("2.3.9492", includePrereleases: false));
        Assert.Equal("3.0.0-alpha.2", (await checker.CheckAsync("2.3.9492", includePrereleases: true))?.Version);
    }

    [Fact]
    public async Task Asks_the_configured_repository()
    {
        var handler = new StubHandler("[]");
        using var http = new HttpClient(handler);
        await new UpdateChecker(http, "dmang-dev/winnut-ng").CheckAsync("3.0.0-alpha.1", includePrereleases: false);

        Assert.Equal("https://api.github.com/repos/dmang-dev/winnut-ng/releases?per_page=30", handler.LastRequest?.ToString());
    }

    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        public Uri? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
