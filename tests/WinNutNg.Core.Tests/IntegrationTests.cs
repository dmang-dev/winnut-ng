using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Integrations;
using WinNutNg.Core.Settings;
using WinNutNg.Testing;

namespace WinNutNg.Core.Tests;

/// <summary>MQTT (against an in-process broker) and the Prometheus endpoint, fed by a real engine and a fake upsd.</summary>
public sealed class IntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private readonly FakeNutServer _nut = new();
    private readonly FakeMqttBroker _broker = new();
    private readonly List<IAsyncDisposable> _cleanup = [];
    private FakeUps _ups = null!;

    public Task InitializeAsync()
    {
        _ups = _nut.AddUps("ups").WithTypicalVariables();
        _nut.Start();
        _broker.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var item in Enumerable.Reverse(_cleanup))
        {
            await item.DisposeAsync();
        }

        await _broker.DisposeAsync();
        await _nut.DisposeAsync();
    }

    private UpsProfile Profile(string name = "Rack") =>
        new() { DisplayName = name, Host = "127.0.0.1", Port = _nut.Port, UpsName = "ups", PollIntervalSeconds = 0.05 };

    private MqttSettings Mqtt() => new() { Enabled = true, Host = "127.0.0.1", Port = _broker.Port, IntervalSeconds = 1 };

    private async Task<MonitoringEngine> StartEngineAsync(params UpsProfile[] profiles)
    {
        var engine = new MonitoringEngine(profiles, new PowerSettings { CountdownSeconds = 30 },
            options: new MonitoringEngineOptions { ExecutePowerAction = (_, _) => { } });
        _cleanup.Add(engine);
        engine.Start();
        await Until(() => engine.Upses.All(u => u.State == Monitoring.MonitorState.Connected && u.Snapshot is not null), "connected");
        return engine;
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        using var cts = new CancellationTokenSource(Wait);
        while (!condition())
        {
            if (cts.IsCancellationRequested)
            {
                Assert.Fail($"Timed out waiting for: {what}");
            }

            await Task.Delay(20);
        }
    }

    private static JsonElement Json(string payload) => JsonDocument.Parse(payload).RootElement;

    [Fact]
    public async Task A_connection_carries_the_login_and_the_last_will()
    {
        _broker.Username = "nut";
        _broker.Password = "secret";
        var options = new MqttConnectOptions
        {
            Host = "127.0.0.1",
            Port = _broker.Port,
            ClientId = "winnut-ng-test",
            Username = "nut",
            Password = "secret",
            Will = MqttMessage.Text("winnut-ng/pc/status", "offline"),
        };
        var connection = await MqttConnection.ConnectAsync(options);
        await connection.PublishAsync(MqttMessage.Text("winnut-ng/pc/status", "online"));
        await Until(() => _broker.RetainedOrNull("winnut-ng/pc/status") == "online", "online");
        var seen = Assert.Single(_broker.Connects);
        Assert.Equal(("winnut-ng-test", "nut", "secret", "winnut-ng/pc/status", "offline", true, 30),
            (seen.ClientId, seen.Username, seen.Password, seen.WillTopic, seen.WillPayload, seen.WillRetain, seen.KeepAliveSeconds));

        // A drop without DISCONNECT: the broker publishes the will.
        _broker.DropAll();
        await connection.Closed.WaitAsync(Wait);
        await Until(() => _broker.RetainedOrNull("winnut-ng/pc/status") == "offline", "the will");
        await connection.DisposeAsync();

        // A wrong password is refused, and said so.
        var refused = await Assert.ThrowsAsync<MqttException>(() => MqttConnection.ConnectAsync(options with { Password = "wrong" }));
        Assert.Equal(4, refused.ReturnCode);
        Assert.Equal(MqttConnection.RefusalText(4), await MqttPublisher.TestAsync(
            new MqttSettings { Host = "127.0.0.1", Port = _broker.Port, Username = "nut" }, "wrong"));
        Assert.Null(await MqttPublisher.TestAsync(new MqttSettings { Host = "127.0.0.1", Port = _broker.Port, Username = "nut" }, "secret"));
    }

    [Fact]
    public async Task Keep_alive_pings_and_a_silent_broker_is_dropped()
    {
        var connection = await MqttConnection.ConnectAsync(new MqttConnectOptions
        {
            Host = "127.0.0.1", Port = _broker.Port, ClientId = "ping", KeepAlive = TimeSpan.FromSeconds(1),
        });
        await Until(() => _broker.Pings >= 2, "pings");
        Assert.False(connection.Closed.IsCompleted);
        _broker.AnswerPings = false;
        await connection.Closed.WaitAsync(Wait);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Tls_with_a_self_signed_certificate_needs_it_allowed()
    {
        _broker.Certificate = FakeNutServer.CreateSelfSignedCertificate();
        var options = new MqttConnectOptions { Host = "127.0.0.1", Port = _broker.Port, ClientId = "tls", UseTls = true };
        await Assert.ThrowsAsync<System.Security.Authentication.AuthenticationException>(() => MqttConnection.ConnectAsync(options));
        await using var connection = await MqttConnection.ConnectAsync(options with { AllowUntrustedCertificate = true });
        Assert.True(connection.IsEncrypted);
        await connection.PublishAsync(MqttMessage.Text("t/x", "1"));
        await Until(() => _broker.RetainedOrNull("t/x") == "1", "published over TLS");
    }

    [Fact]
    public async Task Publishes_the_ups_the_computer_and_home_assistant_discovery()
    {
        var engine = await StartEngineAsync(Profile());
        var host = new IntegrationHost(engine, "3.6.0-test", computerName: "DESKTOP-1");
        _cleanup.Add(host);
        await host.ApplyAsync(new IntegrationSettings { Mqtt = Mqtt() });

        const string ups = "winnut-ng/desktop-1/ups/rack";
        await Until(() => _broker.RetainedOrNull(ups) is not null, "the UPS's values");
        Assert.Equal("online", _broker.RetainedOrNull("winnut-ng/desktop-1/status"));
        Assert.Equal("winnut-ng-desktop-1", _broker.Connects.Last().ClientId);
        Assert.Equal("offline", _broker.Connects.Last().WillPayload);

        var values = Json(_broker.Retained[ups]);
        Assert.True(values.GetProperty("connected").GetBoolean());
        Assert.False(values.GetProperty("on_battery").GetBoolean());
        Assert.Equal(100, values.GetProperty("charge").GetDouble());
        Assert.Equal(2460, values.GetProperty("runtime").GetDouble());
        Assert.Equal("OL CHRG", values.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, values.GetProperty("server_time_left").ValueKind);

        var computer = Json(_broker.Retained["winnut-ng/desktop-1/computer"]);
        Assert.Equal("idle", computer.GetProperty("state").GetString());

        // Discovery: by profile id, with the device's details, and only for values the UPS has.
        var device = $"winnutng_desktop-1_{engine.Upses[0].Profile.Id:N}";
        var charge = Json(_broker.Retained[$"homeassistant/sensor/{device}/charge/config"]);
        Assert.Equal(ups, charge.GetProperty("state_topic").GetString());
        Assert.Equal("battery", charge.GetProperty("device_class").GetString());
        Assert.Equal("Back-UPS Pro 1500", charge.GetProperty("device").GetProperty("model").GetString());
        Assert.Equal("winnutng_desktop-1", charge.GetProperty("device").GetProperty("via_device").GetString());
        Assert.Equal(2, charge.GetProperty("availability").GetArrayLength());
        Assert.True(_broker.Retained.ContainsKey($"homeassistant/binary_sensor/{device}/on_battery/config"));
        Assert.True(_broker.Retained.ContainsKey("homeassistant/sensor/winnutng_desktop-1/shutdown_state/config"));
        Assert.False(_broker.Retained.ContainsKey($"homeassistant/sensor/{device}/server_time_left/config"));

        // A power failure goes out at once.
        _ups.Set("ups.status", "OB DISCHRG");
        await Until(() => Json(_broker.Retained[ups]).GetProperty("on_battery").GetBoolean(), "on battery");

        // Turned off: "offline", and a clean goodbye. The broker reads them on its own thread, so it may be a moment behind.
        await host.ApplyAsync(new IntegrationSettings());
        await Until(() => _broker.Disconnects >= 1, "a clean goodbye");
        Assert.Equal("offline", _broker.RetainedOrNull("winnut-ng/desktop-1/status"));
    }

    [Fact]
    public async Task Countdown_renames_and_removals_reach_the_broker()
    {
        var engine = await StartEngineAsync(Profile());
        var publisher = new MqttPublisher(engine, Mqtt(), null, "test", computerName: "pc");
        _cleanup.Add(publisher);
        publisher.Start();
        await Until(() => _broker.RetainedOrNull("winnut-ng/pc/ups/rack") is not null, "published");

        // The low-battery flag starts a countdown, which shows as this computer's state.
        _ups.Set("ups.status", "OB LB");
        await Until(() => _broker.RetainedOrNull("winnut-ng/pc/computer") is { } c && Json(c).GetProperty("state").GetString() == "countdown",
            "countdown");
        var computer = Json(_broker.Retained["winnut-ng/pc/computer"]);
        Assert.Equal("low_battery", computer.GetProperty("trigger").GetString());
        Assert.Equal("shutdown", computer.GetProperty("action").GetString());
        Assert.InRange(computer.GetProperty("seconds_left").GetDouble(), 1, 30);
        _ups.Set("ups.status", "OL CHRG");

        // Renamed: the old topic is cleared, the entities stay (same id).
        var renamed = Profile("Office rack");
        renamed.Id = engine.Upses[0].Profile.Id;
        await engine.ApplyAsync([renamed], engine.Power);
        await Until(() => _broker.RetainedOrNull("winnut-ng/pc/ups/office_rack") is not null, "the new topic");
        await Until(() => _broker.RetainedOrNull("winnut-ng/pc/ups/rack") is null, "the old topic cleared");

        // Removed: its values and entities go.
        var device = $"winnutng_pc_{renamed.Id:N}";
        Assert.True(_broker.Retained.ContainsKey($"homeassistant/sensor/{device}/charge/config"));
        await engine.ApplyAsync([], engine.Power);
        await Until(() => !_broker.Retained.ContainsKey($"homeassistant/sensor/{device}/charge/config"), "entities cleared");
        Assert.Null(_broker.RetainedOrNull("winnut-ng/pc/ups/office_rack"));
    }

    [Fact]
    public async Task Reconnects_after_the_broker_drops_it()
    {
        var engine = await StartEngineAsync(Profile());
        var publisher = new MqttPublisher(engine, Mqtt(), null, "test", computerName: "pc");
        _cleanup.Add(publisher);
        publisher.Start();
        await Until(() => publisher.IsConnected && _broker.Connects.Count == 1, "connected");
        _broker.Retained.Clear();
        _broker.DropAll();
        await Until(() => _broker.Connects.Count >= 2 && _broker.RetainedOrNull("winnut-ng/pc/ups/rack") is not null, "republished");
        Assert.Equal("online", _broker.RetainedOrNull("winnut-ng/pc/status"));
    }

    [Fact]
    public async Task Metrics_use_nut_exporter_names_and_add_the_computer()
    {
        var engine = await StartEngineAsync(Profile());
        var host = new IntegrationHost(engine, "3.6.0-test", computerName: "pc");
        _cleanup.Add(host);
        await host.ApplyAsync(new IntegrationSettings { Metrics = new MetricsSettings { Enabled = true, Port = 0 } });
        Assert.Null(host.MetricsProblem);
        var port = host.MetricsPort!.Value;

        using var http = new HttpClient();
        var response = await http.GetAsync($"http://127.0.0.1:{port}/metrics");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain; version=0.0.4; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        var text = await response.Content.ReadAsStringAsync();
        var labels = $"ups=\"ups\",server=\"127.0.0.1:{_nut.Port}\",name=\"Rack\"";
        Assert.Contains($"network_ups_tools_battery_charge{{{labels}}} 100\n", text, StringComparison.Ordinal);
        Assert.Contains($"network_ups_tools_input_voltage{{{labels}}} 231\n", text, StringComparison.Ordinal);
        Assert.Contains($"network_ups_tools_ups_status{{{labels},flag=\"OL\"}} 1\n", text, StringComparison.Ordinal);
        Assert.Contains($"network_ups_tools_ups_status{{{labels},flag=\"OB\"}} 0\n", text, StringComparison.Ordinal);
        Assert.Contains($"network_ups_tools_device_info{{{labels},mfr=\"American Power Conversion\",model=\"Back-UPS Pro 1500\"",
            text, StringComparison.Ordinal);
        Assert.Contains($"winnutng_ups_connected{{{labels}}} 1\n", text, StringComparison.Ordinal);
        Assert.Contains("winnutng_shutdown_state{state=\"idle\"} 1\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE network_ups_tools_battery_charge gauge\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("network_ups_tools_ups_serial", text, StringComparison.Ordinal);
        Assert.DoesNotContain("network_ups_tools_device_serial{", text, StringComparison.Ordinal);

        // nut_exporter's own path works too; anything else doesn't.
        Assert.Equal(System.Net.HttpStatusCode.OK, (await http.GetAsync($"http://127.0.0.1:{port}/ups_metrics")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{port}/nope")).StatusCode);

        // A port that's taken is reported, not thrown.
        var other = new IntegrationHost(engine, "test");
        _cleanup.Add(other);
        await other.ApplyAsync(new IntegrationSettings { Metrics = new MetricsSettings { Enabled = true, Port = port } });
        Assert.NotNull(other.MetricsProblem);
        Assert.Null(other.MetricsPort);
    }

    [Fact]
    public async Task Metrics_listen_on_this_computer_only_unless_opened()
    {
        await using var server = new MetricsServer(() => "x 1\n");
        server.Start(0, allowRemote: false);
        using var http = new HttpClient();
        Assert.Equal("x 1\n", await http.GetStringAsync($"http://127.0.0.1:{server.Port}/metrics"));

        // A request that isn't HTTP gets a 400 and the server keeps going.
        using (var raw = new TcpClient())
        {
            await raw.ConnectAsync("127.0.0.1", server.Port);
            await raw.GetStream().WriteAsync("hello\r\n\r\n"u8.ToArray());
            var answer = new byte[64];
            var read = await raw.GetStream().ReadAsync(answer);
            Assert.StartsWith("HTTP/1.1 400", System.Text.Encoding.ASCII.GetString(answer, 0, read), StringComparison.Ordinal);
        }

        Assert.Equal("x 1\n", await http.GetStringAsync($"http://127.0.0.1:{server.Port}/metrics"));
    }

    [Theory]
    [InlineData("Rack", "rack")]
    [InlineData("Office rack #2", "office_rack_2")]
    [InlineData("  UPS (main) ", "ups_main")]
    [InlineData("Büro", "b_ro")]
    [InlineData("###", "fallback")]
    [InlineData("DESKTOP-6Q41SNJ", "desktop-6q41snj")]
    public void Slugs_are_safe_for_topics_and_ids(string name, string slug) =>
        Assert.Equal(slug, IntegrationState.Slug(name, "fallback"));

    [Fact]
    public void An_export_carries_the_mqtt_password_only_encrypted()
    {
        var settings = new AppSettings();
        settings.Integrations.Mqtt.Password = "s3cret";
        Assert.Equal("s3cret", SettingsTransfer.CollectSecrets(settings)[IntegrationSecrets.MqttPasswordKey]);
        var json = SettingsTransfer.Write(settings, null, "test");
        Assert.DoesNotContain(settings.Integrations.Mqtt.ProtectedPassword!, json, StringComparison.Ordinal);

        var imported = SettingsTransfer.Read(json).Settings!;
        Assert.Null(imported.Integrations.Mqtt.ProtectedPassword);
        SettingsTransfer.ApplySecrets(imported, SettingsTransfer.Decrypt(
            SettingsTransfer.Encrypt(SettingsTransfer.CollectSecrets(settings), "pass phrase"), "pass phrase"));
        Assert.Equal("s3cret", imported.Integrations.Mqtt.Password);
    }

    [Fact]
    public void Settings_clean_topics_and_ports()
    {
        var settings = new IntegrationSettings
        {
            Mqtt = new MqttSettings { Host = " broker ", Port = 0, UseTls = true, TopicPrefix = "/home/+/ups/", DiscoveryPrefix = "", Username = " " },
            Metrics = new MetricsSettings { Port = 70000 },
        }.Normalize();
        Assert.Equal(("broker", 8883, "home/_/ups", "homeassistant", null), (settings.Mqtt.Host, settings.Mqtt.Port,
            settings.Mqtt.TopicPrefix, settings.Mqtt.DiscoveryPrefix, settings.Mqtt.Username));
        Assert.Equal(9199, settings.Metrics.Port);
        Assert.Throws<ArgumentException>(() => MqttConnection.CheckTopic("a/#"));
    }
}
