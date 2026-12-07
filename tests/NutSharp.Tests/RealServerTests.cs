using System.Diagnostics;
using System.Security.Authentication;
using NutSharp;

namespace NutSharp.Tests;

/// <summary>
/// Runs only when a real upsd is there: <c>NUTSHARP_TEST_SERVER</c> = host:port, as tests/nut/start-upsd.sh or
/// start-upsd.ps1 prints. The UPSes and logins are tests/nut's. CI runs them on Linux against NUT from Ubuntu's packages.
/// </summary>
public sealed class RealServerFactAttribute : FactAttribute
{
    public RealServerFactAttribute(string? needs = null)
    {
        // CI sets this, so that a server that didn't start fails these tests instead of skipping them.
        if (Environment.GetEnvironmentVariable("NUTSHARP_TEST_SERVER_REQUIRED") == "1")
        {
            return;
        }

        if (RealServer.Address is null)
        {
            Skip = "No real upsd: set NUTSHARP_TEST_SERVER (see tests/nut).";
        }
        else if (needs is not null && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(needs)))
        {
            Skip = $"This upsd can't do it here: set {needs} (see tests/nut).";
        }
    }
}

internal static class RealServer
{
    public const string CertificateVariable = "NUTSHARP_TEST_SERVER_CERT_SHA256";

    /// <summary>A script that stops, pauses and restarts the test server's processes: tests/nut/start-upsd.sh.</summary>
    public const string ControlVariable = "NUTSHARP_TEST_SERVER_CONTROL";

    public static (string Host, int Port)? Address =>
        Environment.GetEnvironmentVariable("NUTSHARP_TEST_SERVER") is { Length: > 0 } value
        && value.LastIndexOf(':') is var colon and > 0
        && int.TryParse(value.AsSpan(colon + 1), out var port)
            ? (value[..colon], port)
            : null;

    public static NutClientOptions Options(NutTlsMode tls = NutTlsMode.Disabled) => new()
    {
        Host = Address!.Value.Host,
        Port = Address!.Value.Port,
        Tls = tls,
        CommandTimeout = TimeSpan.FromSeconds(5),
    };

    public static async Task ControlAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Environment.GetEnvironmentVariable(ControlVariable)!);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"{string.Join(' ', arguments)} failed: {await error}");
    }

    /// <summary>Tries <paramref name="attempt"/> until it returns true, for what the driver or upsd does in its own time.</summary>
    public static async Task UntilAsync(Func<Task<bool>> attempt, TimeSpan limit, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!await attempt())
        {
            Assert.True(watch.Elapsed < limit, $"Not within {limit.TotalSeconds} s: {what}");
            await Task.Delay(250);
        }
    }
}

[Trait("Category", "RealServer")]
[Collection("Real server")]
public sealed class RealServerTests
{
    [RealServerFact]
    public async Task Reads_the_versions()
    {
        await using var client = await NutClient.ConnectAsync(RealServer.Options());

        Assert.StartsWith("Network UPS Tools upsd", await client.GetServerVersionAsync());
        Assert.Matches(@"^\d+\.\d+$", await client.GetProtocolVersionAsync());
    }

    [RealServerFact]
    public async Task Lists_the_upses_with_their_descriptions()
    {
        await using var client = await NutClient.ConnectAsync(RealServer.Options());

        var upses = await client.ListUpsAsync();

        Assert.Contains(new UpsDevice("office", "APC Back-UPS XS 1500M, a recorded outage"), upses);
        Assert.Contains(new UpsDevice("steady", "A UPS on mains"), upses);
        Assert.Equal("A UPS on mains", await client.GetUpsDescriptionAsync("steady"));
    }

    [RealServerFact]
    public async Task Lists_and_reads_variables_with_quoted_values()
    {
        await using var client = await NutClient.ConnectAsync(RealServer.Options());

        var variables = await client.ListVariablesAsync("steady");

        Assert.Equal("OL CHRG", variables["ups.status"]);
        Assert.Equal("Test Power", variables["device.mfr"]);
        Assert.Equal("dummy-ups", variables["driver.name"]);
        Assert.Equal("100", await client.GetVariableAsync("steady", "battery.charge"));
        Assert.False(string.IsNullOrWhiteSpace(await client.GetVariableDescriptionAsync("steady", "battery.charge")));
        Assert.Equal("Back-UPS XS 1500M", await client.GetVariableAsync("office", "ups.model"));
    }

    [RealServerFact]
    public async Task Names_what_upsd_refuses()
    {
        await using var client = await NutClient.ConnectAsync(RealServer.Options());

        Assert.Equal(NutErrorCode.UnknownUps,
            (await Assert.ThrowsAsync<NutException>(() => client.GetVariableAsync("nosuchups", "ups.status"))).Code);
        Assert.Equal(NutErrorCode.VarNotSupported,
            (await Assert.ThrowsAsync<NutException>(() => client.GetVariableAsync("steady", "no.such.variable"))).Code);
        Assert.Equal(NutErrorCode.UsernameRequired,
            (await Assert.ThrowsAsync<NutException>(() => client.SetVariableAsync("steady", "ups.delay.shutdown", "25"))).Code);
    }

    [RealServerFact]
    public async Task Lists_writable_variables_and_commands()
    {
        await using var client = await NutClient.ConnectAsync(RealServer.Options());

        Assert.Contains("ups.delay.shutdown", (await client.ListWritableVariablesAsync("steady")).Keys);
        Assert.NotEmpty(await client.ListCommandsAsync("steady"));
        Assert.Equal(NutErrorCode.CmdNotSupported,
            (await Assert.ThrowsAsync<NutException>(async () =>
            {
                await client.AuthenticateAsync("admin", "admin-pass");
                await client.RunCommandAsync("steady", "no.such.command");
            })).Code);
    }

    [RealServerFact]
    public async Task Logs_in_as_a_secondary_and_is_counted()
    {
        await using var client = await NutClient.ConnectAsync(RealServer.Options());

        await client.AuthenticateAsync("monitor", "monitor-pass");
        await client.LoginAsync("steady");

        Assert.True(await client.GetNumLoginsAsync("steady") >= 1);
        Assert.Equal(NutErrorCode.AlreadyLoggedIn, (await Assert.ThrowsAsync<NutException>(() => client.LoginAsync("steady"))).Code);
    }

    [RealServerFact]
    public async Task A_wrong_password_or_a_login_without_rights_is_refused()
    {
        await using (var wrong = await NutClient.ConnectAsync(RealServer.Options()))
        {
            var refused = await Assert.ThrowsAsync<NutException>(async () =>
            {
                await wrong.AuthenticateAsync("admin", "not-the-password");
                await wrong.SetVariableAsync("steady", "ups.delay.shutdown", "25");
            });
            Assert.Contains(refused.Code, new[] { NutErrorCode.AccessDenied, NutErrorCode.InvalidPassword });
        }

        await using var monitor = await NutClient.ConnectAsync(RealServer.Options());
        await monitor.AuthenticateAsync("monitor", "monitor-pass");
        Assert.Equal(NutErrorCode.AccessDenied,
            (await Assert.ThrowsAsync<NutException>(() => monitor.SetVariableAsync("steady", "ups.delay.shutdown", "25"))).Code);
    }

    [RealServerFact]
    public async Task Sets_a_variable_and_tracks_it()
    {
        await using var client = await NutClient.ConnectAsync(RealServer.Options());
        await client.AuthenticateAsync("admin", "admin-pass");
        var before = await client.GetVariableAsync("steady", "ups.delay.shutdown");

        try
        {
            Assert.True(await client.SetTrackingAsync(true));
            var id = await client.SetVariableAsync("steady", "ups.delay.shutdown", "45");

            Assert.False(string.IsNullOrEmpty(id));
            await RealServer.UntilAsync(async () => await client.GetTrackingStatusAsync(id!) == TrackingStatus.Success,
                TimeSpan.FromSeconds(10), "the driver reports the SET done");
            await RealServer.UntilAsync(async () => await client.GetVariableAsync("steady", "ups.delay.shutdown") == "45",
                TimeSpan.FromSeconds(10), "the new value is read back");
        }
        finally
        {
            await client.SetVariableAsync("steady", "ups.delay.shutdown", before);
        }
    }

    [RealServerFact]
    public async Task Sees_the_recorded_outage_start_and_end_with_mains_reported_as_calibrating()
    {
        await using var client = await NutClient.ConnectAsync(RealServer.Options());
        var sawBattery = false;

        // The file loops in under half a minute: on battery, then CAL without OB, which WinNUT-ng counts as mains.
        await RealServer.UntilAsync(async () =>
        {
            var status = UpsStatus.Parse(await client.GetVariableAsync("office", "ups.status"));
            sawBattery |= status.Has(UpsStatusCodes.OnBattery);
            return sawBattery && status.Has(UpsStatusCodes.Calibrating) && !status.Has(UpsStatusCodes.OnBattery);
        }, TimeSpan.FromSeconds(90), "OB, then CAL without OB");
    }

    [RealServerFact(needs: RealServer.CertificateVariable)]
    public async Task Starttls_with_the_pinned_certificate()
    {
        var pin = Environment.GetEnvironmentVariable(RealServer.CertificateVariable)!;
        await using var client = await NutClient.ConnectAsync(RealServer.Options(NutTlsMode.Required) with { PinnedCertificateSha256 = pin });

        Assert.True(client.IsEncrypted);
        Assert.Equal(pin.Replace(":", "", StringComparison.Ordinal), client.ServerCertificateSha256, ignoreCase: true);
        Assert.Equal("OL CHRG", await client.GetVariableAsync("steady", "ups.status"));
    }

    [RealServerFact(needs: RealServer.CertificateVariable)]
    public async Task Starttls_refuses_a_certificate_that_isnt_pinned_or_trusted()
    {
        await Assert.ThrowsAnyAsync<AuthenticationException>(() =>
            NutClient.ConnectAsync(RealServer.Options(NutTlsMode.Required) with { PinnedCertificateSha256 = new string('A', 64) }));
        await Assert.ThrowsAnyAsync<AuthenticationException>(() => NutClient.ConnectAsync(RealServer.Options(NutTlsMode.Required)));
    }
}

/// <summary>Stops and restarts the test server's processes; in the same collection, so never beside the other tests.</summary>
[Trait("Category", "RealServer")]
[Collection("Real server")]
public sealed class RealServerFailureTests
{
    [RealServerFact(needs: RealServer.ControlVariable)]
    public async Task A_paused_driver_gives_data_stale_and_then_fresh_values_again()
    {
        await using var client = await NutClient.ConnectAsync(RealServer.Options());
        Assert.Equal("OL CHRG", await client.GetVariableAsync("stale", "ups.status"));

        await RealServer.ControlAsync("pause-driver", "stale");
        try
        {
            await RealServer.UntilAsync(async () => await CodeOfAsync(client) == NutErrorCode.DataStale,
                TimeSpan.FromSeconds(30), "DATA-STALE once upsd's MAXAGE has passed");
        }
        finally
        {
            await RealServer.ControlAsync("resume-driver", "stale");
        }

        await RealServer.UntilAsync(async () => await CodeOfAsync(client) is null, TimeSpan.FromSeconds(30), "fresh values again");
    }

    [RealServerFact(needs: RealServer.ControlVariable)]
    public async Task A_stopped_driver_is_named_and_comes_back()
    {
        await using var client = await NutClient.ConnectAsync(RealServer.Options());

        await RealServer.ControlAsync("stop-driver", "stale");
        try
        {
            await RealServer.UntilAsync(async () => await CodeOfAsync(client) is NutErrorCode.DriverNotConnected or NutErrorCode.DataStale,
                TimeSpan.FromSeconds(30), "DRIVER-NOT-CONNECTED or DATA-STALE");
        }
        finally
        {
            await RealServer.ControlAsync("start-driver", "stale");
        }

        await RealServer.UntilAsync(async () => await CodeOfAsync(client) is null, TimeSpan.FromSeconds(30), "the driver back");
    }

    [RealServerFact(needs: RealServer.ControlVariable)]
    public async Task A_restarted_upsd_breaks_the_connection_and_a_new_one_works()
    {
        var client = await NutClient.ConnectAsync(RealServer.Options());
        try
        {
            Assert.Equal("OL CHRG", await client.GetVariableAsync("steady", "ups.status"));

            await RealServer.ControlAsync("restart-upsd");

            await Assert.ThrowsAnyAsync<IOException>(async () =>
            {
                // The first write may still go out before the closed socket is noticed.
                for (var i = 0; i < 3; i++)
                {
                    await client.GetVariableAsync("steady", "ups.status");
                    await Task.Delay(200);
                }
            });
        }
        finally
        {
            await client.DisposeAsync();
        }

        await RealServer.UntilAsync(async () =>
        {
            try
            {
                await using var again = await NutClient.ConnectAsync(RealServer.Options());
                return await again.GetVariableAsync("steady", "ups.status") == "OL CHRG";
            }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or TimeoutException or NutException)
            {
                return false;
            }
        }, TimeSpan.FromSeconds(30), "a new connection after the restart");
    }

    private static async Task<NutErrorCode?> CodeOfAsync(NutClient client)
    {
        try
        {
            await client.GetVariableAsync("stale", "ups.status");
            return null;
        }
        catch (NutException e)
        {
            return e.Code;
        }
    }
}
