using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Integrations;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;
using WinNutNg.Testing;

namespace WinNutNg.Core.Tests;

/// <summary>3.10: SSH commands, Hyper-V guests, the new webhook presets and the status for scripts.</summary>
public sealed class RemoteAndGuestsTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private readonly FakeNutServer _nut = new();
    private readonly List<IAsyncDisposable> _cleanup = [];
    private FakeUps _ups = null!;

    public Task InitializeAsync()
    {
        _ups = _nut.AddUps("ups").WithTypicalVariables();
        _nut.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var item in Enumerable.Reverse(_cleanup))
        {
            await item.DisposeAsync();
        }

        await _nut.DisposeAsync();
    }

    private UpsProfile Profile() => new()
    {
        DisplayName = "Office",
        Host = "127.0.0.1",
        Port = _nut.Port,
        UpsName = "ups",
        PollIntervalSeconds = 0.05,
    };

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

    private async Task<MonitoringEngine> StartEngineAsync(PowerSettings? power = null, MonitoringEngineOptions? options = null)
    {
        var engine = new MonitoringEngine([Profile()], power ?? new PowerSettings { BatteryChargeFloorPercent = 0, RuntimeFloorSeconds = 0 },
            options: options ?? new MonitoringEngineOptions { ExecutePowerAction = (_, _) => { } });
        _cleanup.Add(engine);
        engine.Start();
        await Until(() => engine.Upses is [{ State: MonitorState.Connected, Snapshot: not null }], "connected");
        return engine;
    }

    private static ActionContext Context(UpsEventKind kind, string ups = "Office") =>
        new(new UpsEvent(kind, Guid.NewGuid(), ups, DateTimeOffset.UtcNow), "ups@127.0.0.1:3493", IsTest: false, Message: "Something happened.");

    // Webhook presets and {priority}

    [Theory]
    [InlineData(UpsEventKind.LowBattery, "1")]
    [InlineData(UpsEventKind.ShutdownStarting, "1")]
    [InlineData(UpsEventKind.ForcedShutdown, "1")]
    [InlineData(UpsEventKind.OnBattery, "0")]
    [InlineData(UpsEventKind.OnLine, "0")]
    [InlineData(UpsEventKind.Test, "0")]
    public void Priority_is_raised_for_the_urgent_events(UpsEventKind kind, string expected)
    {
        Assert.Equal(expected, Context(kind).Values()["priority"]);
        Assert.Equal(expected, Context(kind).Environment()["WINNUTNG_PRIORITY"]);
    }

    [Fact]
    public void Telegram_Pushover_and_Teams_presets_give_valid_json()
    {
        foreach (var id in new[] { "telegram", "pushover", "teams" })
        {
            var preset = Assert.Single(WebhookPresets.All, p => p.Id == id);
            var body = ActionTemplate.Expand(preset.Body, Context(UpsEventKind.LowBattery, "Rack \"A\""), ActionTemplate.JsonEscape);
            using var json = JsonDocument.Parse(body);
            Assert.Equal("POST", preset.Method);
        }

        var pushover = Assert.Single(WebhookPresets.All, p => p.Id == "pushover");
        using var urgent = JsonDocument.Parse(ActionTemplate.Expand(pushover.Body, Context(UpsEventKind.LowBattery), ActionTemplate.JsonEscape));
        Assert.Equal(1, urgent.RootElement.GetProperty("priority").GetInt32());
        using var calm = JsonDocument.Parse(ActionTemplate.Expand(pushover.Body, Context(UpsEventKind.OnLine), ActionTemplate.JsonEscape));
        Assert.Equal(0, calm.RootElement.GetProperty("priority").GetInt32());

        var teams = Assert.Single(WebhookPresets.All, p => p.Id == "teams");
        using var card = JsonDocument.Parse(ActionTemplate.Expand(teams.Body, Context(UpsEventKind.OnBattery), ActionTemplate.JsonEscape));
        Assert.Equal("application/vnd.microsoft.card.adaptive", card.RootElement.GetProperty("attachments")[0].GetProperty("contentType").GetString());
    }

    [Theory]
    [InlineData("{priority:4:3}", UpsEventKind.LowBattery, "4")]
    [InlineData("{priority:4:3}", UpsEventKind.OnBattery, "3")]
    [InlineData("{priority:high:default}", UpsEventKind.ShutdownStarting, "high")]
    [InlineData("{PRIORITY:8:5}", UpsEventKind.OnLine, "5")]
    [InlineData("{priority::-1}", UpsEventKind.LowBattery, "")]
    [InlineData("{test:yes:no}", UpsEventKind.OnLine, "no")]
    [InlineData("{ups:a:b}", UpsEventKind.OnLine, "{ups:a:b}")]
    [InlineData("{nothing:a:b}", UpsEventKind.OnLine, "{nothing:a:b}")]
    [InlineData("{priority:4 :3}", UpsEventKind.LowBattery, "{priority:4 :3}")]
    [InlineData("{\"priority\":5}", UpsEventKind.LowBattery, "{\"priority\":5}")]
    public void Priority_can_be_written_as_a_service_numbers_it(string template, UpsEventKind kind, string expected)
    {
        Assert.Equal(expected, ActionTemplate.Expand(template, Context(kind)));
    }

    [Theory]
    [InlineData(UpsEventKind.LowBattery, "4", 8)]
    [InlineData(UpsEventKind.BeforeShutdown, "4", 8)]
    [InlineData(UpsEventKind.OnBattery, "3", 5)]
    [InlineData(UpsEventKind.OnLine, "3", 5)]
    public void Ntfy_and_Gotify_presets_raise_the_priority_of_urgent_events(UpsEventKind kind, string ntfy, int gotify)
    {
        var ntfyPreset = Assert.Single(WebhookPresets.All, p => p.Id == "ntfy");
        var header = Assert.Single(WebhookSender.ParseHeaders(ntfyPreset.Headers)!, h => h.Name == "Priority");
        Assert.Equal(ntfy, ActionTemplate.Expand(header.Value, Context(kind)));
        Assert.StartsWith("https://ntfy.sh/<topic>", ntfyPreset.UrlPattern, StringComparison.Ordinal);

        var gotifyPreset = Assert.Single(WebhookPresets.All, p => p.Id == "gotify");
        using var json = JsonDocument.Parse(ActionTemplate.Expand(gotifyPreset.Body, Context(kind, "Rack \"A\""), ActionTemplate.JsonEscape));
        Assert.Equal(gotify, json.RootElement.GetProperty("priority").GetInt32());
    }

    // SSH

    [Theory]
    [InlineData("Rack UPS (main)", "Rack UPS main")]
    [InlineData("x; reboot", "x reboot")]
    [InlineData("a`b`$(c)|d>e&f\"g'h\\i", "abcdefghi")]
    [InlineData("line\nnext", "line next")]
    [InlineData("Büro 2, 41.5 % @ 10:30 +/-", "Büro 2, 41.5 % @ 10:30 +/-")]
    public void Ssh_placeholders_keep_only_harmless_characters(string value, string expected) =>
        Assert.Equal(expected, SshRunner.Harmless(value));

    [Fact]
    public void Presets_read_as_their_names_for_screen_readers()
    {
        Assert.Equal("Microsoft Teams", Assert.Single(WebhookPresets.All, p => p.Id == "teams").ToString());
        Assert.Equal("Synology DSM", Assert.Single(SshRunner.Presets, p => p.Id == "synology").ToString());
    }

    [Fact]
    public void Ssh_command_fills_in_placeholders_made_harmless()
    {
        var settings = new SshActionSettings { Command = "logger -t winnut {ups} {event} {charge}" };
        Assert.Equal("logger -t winnut x reboot OnBattery ", SshRunner.Command(settings, Context(UpsEventKind.OnBattery, "x; reboot")));
    }

    [Fact]
    public async Task Ssh_refuses_a_host_whose_key_isnt_trusted_and_needs_a_login()
    {
        var untrusted = new SshActionSettings { Host = "nas.local", UserName = "admin", Command = "sudo poweroff", Password = "pw" };
        var refused = await SshRunner.RunAsync(untrusted, Context(UpsEventKind.ShutdownStarting), CancellationToken.None);
        Assert.Equal(ActionOutcome.Refused, refused.Outcome);
        Assert.Contains("isn't trusted", refused.Detail, StringComparison.Ordinal);

        var noLogin = new SshActionSettings { Host = "nas.local", UserName = "admin", Command = "sudo poweroff", HostKey = "ssh-ed25519 SHA256:x" };
        var failed = await SshRunner.RunAsync(noLogin, Context(UpsEventKind.ShutdownStarting), CancellationToken.None);
        Assert.Equal(ActionOutcome.Failed, failed.Outcome);

        var badKey = new SshActionSettings { Host = "nas.local", UserName = "admin", Command = "x", HostKey = "ssh-ed25519 SHA256:x", PrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----\nnonsense\n-----END OPENSSH PRIVATE KEY-----" };
        var unreadable = await SshRunner.RunAsync(badKey, Context(UpsEventKind.ShutdownStarting), CancellationToken.None);
        Assert.Equal(ActionOutcome.Failed, unreadable.Outcome);
        Assert.Contains("private key", unreadable.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ssh_reports_a_host_that_doesnt_answer()
    {
        // A port that was just free: nothing listens there.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var (key, problem) = await SshRunner.FetchHostKeyAsync("127.0.0.1", port, CancellationToken.None);
        Assert.Null(key);
        Assert.Contains(port.ToString(System.Globalization.CultureInfo.InvariantCulture), problem, StringComparison.Ordinal);

        var settings = new SshActionSettings { Host = "127.0.0.1", Port = port, UserName = "a", Password = "b", Command = "c", HostKey = "ssh-ed25519 SHA256:x", TimeoutSeconds = 10 };
        var result = await SshRunner.RunAsync(settings, Context(UpsEventKind.ShutdownStarting), CancellationToken.None);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
    }

    [Fact]
    public void Ssh_settings_are_normalized_and_their_secrets_listed()
    {
        var action = new EventAction { Type = EventActionType.Ssh, Ssh = new() { Host = " nas ", Port = 0, TimeoutSeconds = 1, Command = " x " } };
        new AppSettings { Actions = [action] }.Normalize();
        Assert.Equal("nas", action.Ssh.Host);
        Assert.Equal(22, action.Ssh.Port);
        Assert.Equal(SshActionSettings.MinimumTimeoutSeconds, action.Ssh.TimeoutSeconds);
        Assert.Equal("x", action.Ssh.Command);
        Assert.False(EventAction.DefaultRunInTestMode(EventActionType.Ssh));
        Assert.Contains(action.Secrets(), s => s.Name == "ssh.key");
        Assert.Contains(action.Secrets(), s => s.Name == "ssh.password");
        Assert.Contains(action.Secrets(), s => s.Name == "ssh.passphrase");
        Assert.Contains(SshRunner.Presets, p => p.Command == "sudo poweroff");
    }

    // Status for scripts

    [Fact]
    public async Task Status_says_how_things_stand_with_an_exit_code()
    {
        var engine = await StartEngineAsync();
        string Json() => StatusReport.Json(IntegrationState.From(engine, null, DateTimeOffset.UtcNow), "9.9.9", "PC");

        var onMains = Json();
        Assert.Equal(StatusReport.OnMains, StatusReport.ExitCode(onMains));
        using (var document = JsonDocument.Parse(onMains))
        {
            Assert.Equal("idle", document.RootElement.GetProperty("computer").GetProperty("state").GetString());
            Assert.Equal("Office", document.RootElement.GetProperty("upses")[0].GetProperty("name").GetString());
        }

        Assert.Contains("Office (ups@127.0.0.1:", StatusReport.Text(onMains), StringComparison.Ordinal);
        Assert.Contains("on mains", StatusReport.Text(onMains), StringComparison.Ordinal);

        _ups.Set("ups.status", "OB DISCHRG");
        await Until(() => StatusReport.ExitCode(Json()) == StatusReport.OnBattery, "on battery");
        Assert.Contains("on battery", StatusReport.Text(Json()), StringComparison.Ordinal);

        _ups.Set("ups.status", "OB DISCHRG LB");
        await Until(() => StatusReport.ExitCode(Json()) == StatusReport.Critical, "low battery");

        _ups.Set("ups.status", "OL");
        await Until(() => StatusReport.ExitCode(Json()) == StatusReport.OnMains, "back on mains");
        await _nut.DisposeAsync();
        await Until(() => StatusReport.ExitCode(Json()) == StatusReport.NoConnection, "no connection");
        Assert.Contains("no connection", StatusReport.Text(Json()), StringComparison.Ordinal);
    }

    [Fact]
    public void Status_with_no_UPS_is_no_connection()
    {
        var state = new IntegrationState([], new ComputerReport(ComputerState.Idle, PowerAction.Shutdown, null, null), DateTimeOffset.UtcNow);
        Assert.Equal(StatusReport.NoConnection, StatusReport.ExitCode(state));
        Assert.Equal(StatusReport.Critical, StatusReport.ExitCode(state with
        {
            Computer = new ComputerReport(ComputerState.Countdown, PowerAction.Shutdown, null, TimeSpan.FromSeconds(30)),
        }));
    }

    [Fact]
    public async Task Status_pipe_hands_out_the_document_from_this_session_only()
    {
        var name = "winnutng-test-status-" + Guid.NewGuid().ToString("N");
        var served = 0;
        await using var pipe = new StatusPipe(name, forEveryone: false, () =>
        {
            Interlocked.Increment(ref served);
            return """{"exit_code":1,"upses":[]}""";
        });
        pipe.Start();

        var session = (uint)StatusPipe.CurrentSession;
        Assert.Equal("""{"exit_code":1,"upses":[]}""", await StatusPipe.ReadOneAsync(name, session, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal("""{"exit_code":1,"upses":[]}""", await StatusPipe.ReadOneAsync(name, session, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal(2, served);

        // Served from another session than the one expected: not believed.
        Assert.Null(await StatusPipe.ReadOneAsync(name, session + 1, TimeSpan.FromSeconds(5), CancellationToken.None));

        // Nobody there.
        Assert.Null(await StatusPipe.ReadOneAsync(name + "-none", session, TimeSpan.FromMilliseconds(300), CancellationToken.None));

        // A second server for the same name is refused, so it can't take the pipe over.
        await using var other = new StatusPipe(name, forEveryone: false, () => "{}");
        Assert.True(Record.Exception(other.Start) is IOException or UnauthorizedAccessException);
    }

    [Fact]
    public async Task Metrics_listener_serves_the_status_as_json()
    {
        await using var server = new MetricsServer(() => "x 1\n", status: () => """{"exit_code":0}""");
        server.Start(0, allowRemote: false);
        using var http = new HttpClient();
        using var response = await http.GetAsync(new Uri($"http://127.0.0.1:{server.Port}/status.json"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("""{"exit_code":0}""", await response.Content.ReadAsStringAsync());

        await using var plain = new MetricsServer(() => "x 1\n");
        plain.Start(0, allowRemote: false);
        using var missing = await http.GetAsync(new Uri($"http://127.0.0.1:{plain.Port}/status.json"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    // Hyper-V guests

    private sealed class FakeHyperV(params VirtualMachine[] running) : IHyperVHost
    {
        public ConcurrentQueue<(string Name, VirtualMachineAction Action)> Requests { get; } = new();

        public HashSet<string> Refuse { get; } = [];

        public HashSet<string> NeverStops { get; } = [];

        public HashSet<string> NoIntegrationServices { get; } = [];

        public IReadOnlyList<VirtualMachine> Running() => running;

        public VirtualMachineAction RequestStop(VirtualMachine vm, VirtualMachineAction action)
        {
            if (Refuse.Contains(vm.Name))
            {
                throw new InvalidOperationException("Hyper-V refused.");
            }

            var done = NoIntegrationServices.Contains(vm.Name) ? VirtualMachineAction.Save : action;
            Requests.Enqueue((vm.Name, done));
            return done;
        }

        public bool IsStopped(VirtualMachine vm) => Requests.Any(r => r.Name == vm.Name) && !NeverStops.Contains(vm.Name);
    }

    private static VirtualMachine Vm(string name) => new(Guid.NewGuid().ToString("D"), name);

    [Fact]
    public async Task Guests_named_are_stopped_and_waited_for()
    {
        var hyperV = new FakeHyperV(Vm("dc01"), Vm("web"), Vm("lab"));
        hyperV.NoIntegrationServices.Add("lab");
        var settings = new VirtualMachineSettings { Enabled = true, Action = VirtualMachineAction.ShutDown, Names = ["DC01", "lab"], TimeLimitSeconds = 30 };

        var report = await VirtualMachineStopper.StopAsync(hyperV, settings, NullLogger.Instance);

        Assert.Equal(["dc01", "lab"], report.Stopped.Order());
        Assert.Empty(report.Unfinished);
        Assert.Empty(report.Failed);
        Assert.Contains(("dc01", VirtualMachineAction.ShutDown), hyperV.Requests);
        Assert.Contains(("lab", VirtualMachineAction.Save), hyperV.Requests);
        Assert.DoesNotContain(hyperV.Requests, r => r.Name == "web");
    }

    [Fact]
    public async Task Guests_still_running_at_the_time_limit_are_left_and_refusals_reported()
    {
        var hyperV = new FakeHyperV(Vm("slow"), Vm("broken"), Vm("quick"));
        hyperV.NeverStops.Add("slow");
        hyperV.Refuse.Add("broken");
        var settings = new VirtualMachineSettings { Enabled = true, TimeLimitSeconds = 1 };

        var report = await VirtualMachineStopper.StopAsync(hyperV, settings, NullLogger.Instance);

        Assert.Equal(["quick"], report.Stopped);
        Assert.Equal(["slow"], report.Unfinished);
        Assert.Equal(["broken"], report.Failed);
    }

    [Fact]
    public async Task Engine_stops_guests_before_the_power_action_but_only_lists_them_in_test_mode()
    {
        var hyperV = new FakeHyperV(Vm("dc01"));
        var requestsAtAction = new ConcurrentQueue<int>();
        var power = new PowerSettings { CountdownSeconds = 1, VirtualMachines = new() { Enabled = true, TimeLimitSeconds = 30 } };
        await StartEngineAsync(power, new MonitoringEngineOptions
        {
            HyperV = hyperV,
            ExecutePowerAction = (_, _) => requestsAtAction.Enqueue(hyperV.Requests.Count),
            StopTimeoutBeforeAction = TimeSpan.FromMilliseconds(200),
        });
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await Until(() => !requestsAtAction.IsEmpty, "the power action");
        Assert.Equal(1, Assert.Single(requestsAtAction));

        _ups.Set("ups.status", "OL").Set("battery.charge", "100");
        var testHyperV = new FakeHyperV(Vm("dc01"));
        var outcomes = new ConcurrentQueue<PowerActionOutcome>();
        var testPower = new PowerSettings { CountdownSeconds = 1, TestMode = true, VirtualMachines = new() { Enabled = true } };
        var testEngine = await StartEngineAsync(testPower, new MonitoringEngineOptions { HyperV = testHyperV, ExecutePowerAction = (_, _) => { } });
        testEngine.PowerActionReported += (_, n) => outcomes.Enqueue(n.Outcome);
        _ups.Set("ups.status", "OB DISCHRG LB").Set("battery.charge", "8");
        await Until(() => outcomes.Contains(PowerActionOutcome.Simulated), "the simulated power action");
        Assert.Empty(testHyperV.Requests);
    }

    [Fact]
    public void Guest_settings_are_clamped_and_names_tidied()
    {
        var power = new PowerSettings { VirtualMachines = new() { TimeLimitSeconds = 5, Names = [" a ", "A", "", "b"], Action = (VirtualMachineAction)9 } };
        power.NormalizeGroupsAndSchedules([]);
        Assert.Equal(VirtualMachineSettings.MinimumTimeLimitSeconds, power.VirtualMachines.TimeLimitSeconds);
        Assert.Equal(["a", "b"], power.VirtualMachines.Names);
        Assert.Equal(VirtualMachineAction.Save, power.VirtualMachines.Action);
        Assert.Equal(["x"], VirtualMachineStopper.Chosen([Vm("x"), Vm("y")], new() { Names = ["X"] }).Select(v => v.Name));
    }
}
