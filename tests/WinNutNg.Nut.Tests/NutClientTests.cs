using System.Net.Security;
using System.Security.Authentication;
using WinNutNg.Nut;
using WinNutNg.Testing;

namespace WinNutNg.Nut.Tests;

public sealed class NutClientTests : IAsyncLifetime
{
    private readonly FakeNutServer _server = new();
    private FakeUps _ups = null!;

    public Task InitializeAsync()
    {
        _ups = _server.AddUps("ups", "Office UPS").WithTypicalVariables();
        _server.AddUps("rack", "Rack \"B\" UPS").WithTypicalVariables("Smart-UPS 3000");
        _server.Start();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private NutClientOptions Options(Func<NutClientOptions, NutClientOptions>? tweak = null)
    {
        var o = new NutClientOptions { Host = "127.0.0.1", Port = _server.Port, CommandTimeout = TimeSpan.FromSeconds(2) };
        return tweak is null ? o : tweak(o);
    }

    [Fact]
    public async Task Reads_server_and_protocol_versions()
    {
        await using var client = await NutClient.ConnectAsync(Options());

        Assert.StartsWith("Network UPS Tools upsd", await client.GetServerVersionAsync());
        Assert.Equal("1.3", await client.GetProtocolVersionAsync());
    }

    [Fact]
    public async Task Lists_ups_with_quoted_descriptions()
    {
        await using var client = await NutClient.ConnectAsync(Options());

        var list = await client.ListUpsAsync();

        Assert.Equal([new UpsDevice("rack", "Rack \"B\" UPS"), new UpsDevice("ups", "Office UPS")], list);
    }

    [Fact]
    public async Task Lists_all_variables_in_one_round_trip()
    {
        _ups.Set("ups.id", "Cabinet \"A\" \\ shelf 2 – Ünïcødé");
        await using var client = await NutClient.ConnectAsync(Options());

        var vars = await client.ListVariablesAsync("ups");

        Assert.Equal("100", vars["battery.charge"]);
        Assert.Equal("OL CHRG", vars["ups.status"]);
        Assert.Equal("Cabinet \"A\" \\ shelf 2 – Ünïcødé", vars["ups.id"]);
        Assert.Single(_server.ReceivedCommands, c => c.StartsWith("LIST VAR", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Gets_single_variable_and_description()
    {
        await using var client = await NutClient.ConnectAsync(Options());

        Assert.Equal("27.3", await client.GetVariableAsync("ups", "battery.voltage"));
        Assert.Equal("Battery voltage (V)", await client.GetVariableDescriptionAsync("ups", "battery.voltage"));
        Assert.Equal("Rack \"B\" UPS", await client.GetUpsDescriptionAsync("rack"));
    }

    [Fact]
    public async Task Server_errors_become_typed_exceptions_and_keep_connection_usable()
    {
        await using var client = await NutClient.ConnectAsync(Options());

        var missing = await Assert.ThrowsAsync<NutException>(() => client.GetVariableAsync("ups", "no.such.var"));
        var unknown = await Assert.ThrowsAsync<NutException>(() => client.ListVariablesAsync("nope"));

        Assert.Equal(NutErrorCode.VarNotSupported, missing.Code);
        Assert.Equal(NutErrorCode.UnknownUps, unknown.Code);
        Assert.True(client.IsConnected);
        Assert.Equal("100", await client.GetVariableAsync("ups", "battery.charge"));
    }

    [Fact]
    public async Task Data_stale_is_reported()
    {
        _ups.DataStale = true;
        await using var client = await NutClient.ConnectAsync(Options());

        var ex = await Assert.ThrowsAsync<NutException>(() => client.ListVariablesAsync("ups"));

        Assert.Equal(NutErrorCode.DataStale, ex.Code);
    }

    [Fact]
    public async Task Authenticates_and_logs_in_with_password_containing_spaces_and_quotes()
    {
        _server.Username = "monuser";
        _server.Password = "correct \"horse\" battery";
        await using var client = await NutClient.ConnectAsync(Options());

        await client.AuthenticateAsync("monuser", "correct \"horse\" battery");
        await client.LoginAsync("ups");

        Assert.Equal(1, await client.GetNumLoginsAsync("ups"));
        Assert.Equal(["127.0.0.1"], await client.ListClientsAsync("ups"));
    }

    [Fact]
    public async Task Wrong_password_is_access_denied_and_never_echoed()
    {
        _server.Username = "monuser";
        _server.Password = "right";
        await using var client = await NutClient.ConnectAsync(Options());

        await client.AuthenticateAsync("monuser", "s3cret-wrong");
        var ex = await Assert.ThrowsAsync<NutException>(() => client.LoginAsync("ups"));

        Assert.Equal(NutErrorCode.AccessDenied, ex.Code);
        Assert.DoesNotContain("s3cret", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Password_is_redacted_when_the_password_command_itself_fails()
    {
        await using var client = await NutClient.ConnectAsync(Options());
        await client.AuthenticateAsync("u", "first");

        var ex = await Assert.ThrowsAsync<NutException>(() => client.AuthenticateAsync("u2", "s3cret"));

        // USERNAME fails first here (already set); check the PASSWORD path directly too.
        Assert.Equal(NutErrorCode.AlreadySetUsername, ex.Code);
        var direct = new NutException(NutErrorCode.AlreadySetPassword, "PASSWORD s3cret", "ERR ALREADY-SET-PASSWORD");
        Assert.DoesNotContain("s3cret", direct.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Writes_variables_and_runs_commands_when_authorized()
    {
        _server.Username = "admin";
        _server.Password = "pw";
        await using var client = await NutClient.ConnectAsync(Options());
        await client.AuthenticateAsync("admin", "pw");

        await client.SetVariableAsync("ups", "battery.charge.low", "15");
        await client.RunCommandAsync("ups", "beeper.disable");

        Assert.Equal("15", _ups["battery.charge.low"]);
        Assert.Equal(["beeper.disable"], _ups.ExecutedCommands);
        Assert.Contains("beeper.disable", (await client.ListCommandsAsync("ups")).Select(c => c.Name));
        Assert.Equal("15", (await client.ListWritableVariablesAsync("ups"))["battery.charge.low"]);
    }

    [Fact]
    public async Task Reads_variable_types_with_their_choices_and_ranges()
    {
        _ups.Set("ups.delay.shutdown", "20");
        _ups.Set("input.sensitivity", "medium");
        _ups.Set("ups.id", "Office");
        _ups.Types["ups.delay.shutdown"] = "RW RANGE";
        _ups.Ranges["ups.delay.shutdown"] = [("0", "600"), ("900", "900")];
        _ups.Types["input.sensitivity"] = "RW ENUM";
        _ups.Enums["input.sensitivity"] = ["low", "medium", "high"];
        _ups.Types["ups.id"] = "RW STRING:8";
        await using var client = await NutClient.ConnectAsync(Options());

        Assert.Equal(new VariableType(true, VariableKind.Range), await client.GetVariableTypeAsync("ups", "ups.delay.shutdown"));
        Assert.Equal([new ValueRange("0", "600"), new ValueRange("900", "900")], await client.ListRangesAsync("ups", "ups.delay.shutdown"));
        Assert.Equal(new VariableType(true, VariableKind.Choice), await client.GetVariableTypeAsync("ups", "input.sensitivity"));
        Assert.Equal(["low", "medium", "high"], await client.ListEnumAsync("ups", "input.sensitivity"));
        Assert.Equal(new VariableType(true, VariableKind.Text, 8), await client.GetVariableTypeAsync("ups", "ups.id"));
        Assert.Equal(new VariableType(false, VariableKind.Number), await client.GetVariableTypeAsync("ups", "battery.charge"));
        Assert.Empty(await client.ListEnumAsync("ups", "battery.charge"));
    }

    [Theory]
    [InlineData("RW STRING:32", true, VariableKind.Text, 32)]
    [InlineData("STRING", false, VariableKind.Text, null)]
    [InlineData("", false, VariableKind.Number, null)]
    [InlineData("RW NUMBER", true, VariableKind.Number, null)]
    [InlineData("ENUM RW", true, VariableKind.Choice, null)]
    public void Parses_type_words(string words, bool writable, VariableKind kind, int? maxLength) =>
        Assert.Equal(new VariableType(writable, kind, maxLength), VariableType.Parse(words.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

    [Fact]
    public async Task Tracks_whether_the_driver_carried_out_a_command()
    {
        _server.Username = "admin";
        _server.Password = "pw";
        _server.TrackingResult = what => what == "beeper.enable" ? "ERR FAILED" : "SUCCESS";
        _ups.Commands["beeper.enable"] = "Enable the UPS beeper";
        await using var client = await NutClient.ConnectAsync(Options());
        await client.AuthenticateAsync("admin", "pw");

        Assert.True(await client.SetTrackingAsync(true));
        var done = await client.RunCommandAsync("ups", "beeper.disable");
        var failed = await client.RunCommandAsync("ups", "beeper.enable");
        var set = await client.SetVariableAsync("ups", "battery.charge.low", "20");

        Assert.NotNull(done);
        Assert.Equal(TrackingStatus.Success, await client.GetTrackingStatusAsync(done));
        Assert.Equal(TrackingStatus.Failed, await client.GetTrackingStatusAsync(failed!));
        Assert.Equal(TrackingStatus.Success, await client.GetTrackingStatusAsync(set!));
        Assert.Equal(TrackingStatus.Unknown, await client.GetTrackingStatusAsync("no-such-id"));
    }

    [Fact]
    public async Task A_server_without_tracking_just_says_OK()
    {
        _server.SupportsTracking = false;
        await using var client = await NutClient.ConnectAsync(Options());

        Assert.False(await client.SetTrackingAsync(true));
        Assert.Null(await client.RunCommandAsync("ups", "beeper.disable"));
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task Unresponsive_server_times_out_and_marks_connection_broken()
    {
        _server.Unresponsive = true;
        await using var client = await NutClient.ConnectAsync(Options(o => o with { CommandTimeout = TimeSpan.FromMilliseconds(300) }));

        await Assert.ThrowsAsync<TimeoutException>(() => client.ListVariablesAsync("ups"));

        Assert.False(client.IsConnected);
        await Assert.ThrowsAsync<IOException>(() => client.GetServerVersionAsync());
    }

    [Fact]
    public async Task Line_longer_than_the_limit_drops_the_connection()
    {
        _ups.Set("ups.huge", new string('x', 20_000));
        await using var client = await NutClient.ConnectAsync(Options(o => o with { MaxLineLength = 8_192 }));

        var ex = await Assert.ThrowsAsync<NutException>(() => client.ListVariablesAsync("ups"));

        Assert.Equal(NutErrorCode.ProtocolViolation, ex.Code);
        Assert.Contains("longer than 8192", ex.Message, StringComparison.Ordinal);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Long_lines_within_the_limit_are_read_whole()
    {
        var value = new string('y', 6_000);
        _ups.Set("ups.long", value);
        await using var client = await NutClient.ConnectAsync(Options());

        Assert.Equal(value, (await client.ListVariablesAsync("ups"))["ups.long"]);
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task List_longer_than_the_limit_drops_the_connection()
    {
        await using var client = await NutClient.ConnectAsync(Options(o => o with { MaxListItems = 5 }));

        var ex = await Assert.ThrowsAsync<NutException>(() => client.ListVariablesAsync("ups"));

        Assert.Equal(NutErrorCode.ProtocolViolation, ex.Code);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Waiting_too_long_for_earlier_commands_times_out_without_breaking_the_connection()
    {
        _server.ResponseDelay = TimeSpan.FromMilliseconds(700);
        await using var client = await NutClient.ConnectAsync(Options(o => o with { CommandTimeout = TimeSpan.FromSeconds(1) }));

        var first = client.GetServerVersionAsync();
        await Task.Delay(50);
        var second = client.GetProtocolVersionAsync();
        await Task.Delay(50);
        var third = client.GetServerVersionAsync(); // its turn would come after ~1.4 s

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => third);
        Assert.Contains("earlier commands", ex.Message, StringComparison.Ordinal);
        await first;
        Assert.Equal("1.3", await second);

        _server.ResponseDelay = TimeSpan.Zero;
        Assert.True(client.IsConnected);
        Assert.StartsWith("Network UPS Tools", await client.GetServerVersionAsync());
    }

    [Fact]
    public async Task Dispose_during_a_command_fails_it_and_any_waiting_ones_promptly()
    {
        _server.ResponseDelay = TimeSpan.FromSeconds(5);
        var client = await NutClient.ConnectAsync(Options(o => o with { CommandTimeout = TimeSpan.FromSeconds(10) }));
        var running = client.GetServerVersionAsync();
        await Task.Delay(50);
        var waiting = Enumerable.Range(0, 8).Select(_ => client.GetProtocolVersionAsync()).ToList();
        await Task.Delay(100);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        client.Dispose();
        client.Dispose();

        await Assert.ThrowsAnyAsync<IOException>(() => running);
        foreach (var w in waiting)
        {
            // Never ObjectDisposedException: these were already under way when the client was disposed.
            await Assert.ThrowsAnyAsync<IOException>(() => w);
        }

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed}");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetServerVersionAsync());
        await client.DisposeAsync();
    }

    [Fact]
    public async Task Dropped_connection_surfaces_as_io_error()
    {
        await using var client = await NutClient.ConnectAsync(Options());
        await client.GetServerVersionAsync();

        _server.DropAllConnections();

        await Assert.ThrowsAnyAsync<IOException>(() => client.ListVariablesAsync("ups"));
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Connect_to_closed_port_fails_fast()
    {
        var port = _server.Port;
        await _server.DisposeAsync();

        await Assert.ThrowsAnyAsync<Exception>(() =>
            NutClient.ConnectAsync(new NutClientOptions { Host = "127.0.0.1", Port = port, ConnectTimeout = TimeSpan.FromSeconds(2) }));
    }

    [Fact]
    public async Task Concurrent_callers_each_get_their_own_answer()
    {
        await using var client = await NutClient.ConnectAsync(Options());

        var tasks = Enumerable.Range(0, 40).Select(i => i % 2 == 0
            ? client.GetVariableAsync("ups", "battery.voltage")
            : client.GetVariableAsync("rack", "ups.model"));
        var results = await Task.WhenAll(tasks);

        for (var i = 0; i < results.Length; i++)
        {
            Assert.Equal(i % 2 == 0 ? "27.3" : "Smart-UPS 3000", results[i]);
        }
    }

    [Fact]
    public async Task StartTls_with_untrusted_certificate_allowed_encrypts_the_session()
    {
        _server.Certificate = FakeNutServer.CreateSelfSignedCertificate();
        await using var client = await NutClient.ConnectAsync(Options(o => o with
        {
            Tls = NutTlsMode.Required,
            TlsServerName = "localhost",
            AllowUntrustedCertificate = true,
        }));

        Assert.True(client.IsEncrypted);
        Assert.NotNull(client.ServerCertificateSha256);
        Assert.Equal("100", await client.GetVariableAsync("ups", "battery.charge"));
    }

    [Fact]
    public async Task StartTls_accepts_a_pinned_self_signed_certificate()
    {
        _server.Certificate = FakeNutServer.CreateSelfSignedCertificate();
        var pin = _server.Certificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var formatted = string.Join(':', Enumerable.Range(0, pin.Length / 2).Select(i => pin.Substring(i * 2, 2))).ToLowerInvariant();

        await using var client = await NutClient.ConnectAsync(Options(o => o with
        {
            Tls = NutTlsMode.Required,
            TlsServerName = "localhost",
            PinnedCertificateSha256 = formatted,
        }));

        Assert.True(client.IsEncrypted);
    }

    [Fact]
    public async Task StartTls_rejects_untrusted_certificate_by_default()
    {
        _server.Certificate = FakeNutServer.CreateSelfSignedCertificate();

        await Assert.ThrowsAsync<AuthenticationException>(() => NutClient.ConnectAsync(Options(o => o with
        {
            Tls = NutTlsMode.Required,
            TlsServerName = "localhost",
        })));
    }

    [Fact]
    public async Task StartTls_rejects_a_certificate_that_does_not_match_the_pin_even_when_untrusted_is_allowed()
    {
        _server.Certificate = FakeNutServer.CreateSelfSignedCertificate();
        using var other = FakeNutServer.CreateSelfSignedCertificate();
        var wrongPin = other.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);

        await Assert.ThrowsAsync<AuthenticationException>(() => NutClient.ConnectAsync(Options(o => o with
        {
            Tls = NutTlsMode.Required,
            TlsServerName = "localhost",
            PinnedCertificateSha256 = wrongPin,
            AllowUntrustedCertificate = true,
        })));
    }

    private const string Sha = "AB12CD34EF56AB12CD34EF56AB12CD34EF56AB12CD34EF56AB12CD34EF56AB12";
    private const string OtherSha = "0000000000000000000000000000000000000000000000000000000000000000";

    [Theory]
    // No pin: normal validation decides, unless untrusted certificates are allowed.
    [InlineData(SslPolicyErrors.None, Sha, null, false, true)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, Sha, null, false, false)]
    [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch, Sha, null, false, false)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, Sha, null, true, true)]
    // Pin set: only the pinned certificate is accepted, whatever the chain says.
    [InlineData(SslPolicyErrors.None, Sha, OtherSha, false, false)]
    [InlineData(SslPolicyErrors.None, Sha, OtherSha, true, false)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, Sha, OtherSha, true, false)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, Sha, Sha, false, true)]
    [InlineData(SslPolicyErrors.None, Sha, Sha, false, true)]
    [InlineData(SslPolicyErrors.None, Sha, "ab:12:cd:34:ef:56:ab:12:cd:34:ef:56:ab:12:cd:34:ef:56:ab:12:cd:34:ef:56:ab:12:cd:34:ef:56:ab:12", false, true)]
    [InlineData(SslPolicyErrors.None, Sha, "AB12CD34-EF56AB12 CD34EF56AB12CD34EF56AB12CD34EF56AB12CD34EF56AB12", false, true)]
    // No certificate at all is never acceptable.
    [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable, null, null, true, false)]
    [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable, null, Sha, true, false)]
    public void Certificate_policy(SslPolicyErrors errors, string? certificateSha256, string? pin, bool allowUntrusted, bool expected)
    {
        Assert.Equal(expected, NutClient.IsCertificateAcceptable(errors, certificateSha256, pin, allowUntrusted));
    }

    [Fact]
    public async Task StartTls_required_but_not_configured_on_server_fails()
    {
        var ex = await Assert.ThrowsAsync<NutException>(() =>
            NutClient.ConnectAsync(Options(o => o with { Tls = NutTlsMode.Required })));

        Assert.Equal(NutErrorCode.FeatureNotConfigured, ex.Code);
    }
}
