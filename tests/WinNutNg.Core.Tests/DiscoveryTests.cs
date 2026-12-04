using System.Net;
using System.Net.Sockets;
using System.Text;
using WinNutNg.Core.Discovery;
using WinNutNg.Testing;

namespace WinNutNg.Core.Tests;

public sealed class DiscoveryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    [Fact]
    public void A_home_subnet_gives_its_hosts_without_this_computer_the_network_and_the_broadcast()
    {
        var hosts = NutDiscovery.HostsIn(IPAddress.Parse("192.168.1.23"), 24).ToList();

        Assert.Equal(253, hosts.Count);
        Assert.Equal(IPAddress.Parse("192.168.1.1"), hosts[0]);
        Assert.Equal(IPAddress.Parse("192.168.1.254"), hosts[^1]);
        Assert.DoesNotContain(IPAddress.Parse("192.168.1.23"), hosts);
    }

    [Fact]
    public void A_large_subnet_is_searched_only_around_this_computer()
    {
        Assert.Equal(1021, NutDiscovery.HostsIn(IPAddress.Parse("10.0.1.5"), 22).Count());

        // A Hyper-V or office /20: the server may be far from this computer's own /24.
        var office = NutDiscovery.HostsIn(IPAddress.Parse("172.18.26.14"), 20).ToList();
        Assert.Equal(4093, office.Count);
        Assert.Contains(IPAddress.Parse("172.18.16.1"), office);

        var wide = NutDiscovery.HostsIn(IPAddress.Parse("10.20.30.40"), 16).ToList();
        Assert.Equal(253, wide.Count);
        Assert.All(wide, a => Assert.StartsWith("10.20.30.", a.ToString(), StringComparison.Ordinal));

        Assert.Empty(NutDiscovery.HostsIn(IPAddress.Parse("10.0.0.1"), 32));
        Assert.Empty(NutDiscovery.HostsIn(IPAddress.IPv6Loopback, 64));
    }

    [Fact]
    public async Task A_NUT_server_is_found_with_its_version_and_UPSes()
    {
        await using var server = new FakeNutServer();
        server.AddUps("ups", "Rack UPS").WithTypicalVariables();
        server.AddUps("other");
        server.Start();

        var found = Assert.Single(await NutDiscovery.FindAsync([IPAddress.Loopback], server.Port, probeTimeout: Timeout));

        Assert.Equal(("127.0.0.1", server.Port, FoundServerProblem.None), (found.Address, found.Port, found.Problem));
        Assert.Equal("Network UPS Tools upsd 2.8.2", found.Version);
        Assert.Equal(["other", "ups"], found.Upses.Select(u => u.Name).Order());
        Assert.Equal("Rack UPS", found.Upses.Single(u => u.Name == "ups").Description);
    }

    [Fact]
    public async Task Nothing_is_found_where_nothing_listens_or_something_else_does()
    {
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        Assert.Empty(await NutDiscovery.FindAsync([IPAddress.Loopback], closedPort, probeTimeout: Timeout));

        // A server that accepts but never answers, like many services on other ports.
        await using var silent = new ScriptedServer(_ => null);
        Assert.Null(await NutDiscovery.ProbeAsync(IPAddress.Loopback, silent.Port, Timeout));
    }

    [Fact]
    public async Task A_server_that_refuses_this_computer_is_found_and_says_so()
    {
        // Synology's allow list: every command gets ACCESS-DENIED.
        await using var synology = new ScriptedServer(_ => "ERR ACCESS-DENIED");

        var found = await NutDiscovery.ProbeAsync(IPAddress.Loopback, synology.Port, Timeout);

        Assert.NotNull(found);
        Assert.Equal(FoundServerProblem.Refused, found.Problem);
        Assert.Null(found.Version);
        Assert.Empty(found.Upses);
    }

    [Fact]
    public async Task A_server_that_lists_its_UPSes_only_after_a_login_is_found_and_says_so()
    {
        // UniFi: the anonymous list starts and never ends.
        await using var unifi = new ScriptedServer(line => line switch
        {
            "VER" => "Network UPS Tools upsd 2.8.1",
            "LIST UPS" => "BEGIN LIST UPS",
            _ => "ERR UNKNOWN-COMMAND",
        });

        var found = await NutDiscovery.ProbeAsync(IPAddress.Loopback, unifi.Port, Timeout);

        Assert.NotNull(found);
        Assert.Equal(FoundServerProblem.NeedsLogin, found.Problem);
        Assert.Equal("Network UPS Tools upsd 2.8.1", found.Version);
    }

    /// <summary>Answers each line with one reply line, or not at all.</summary>
    private sealed class ScriptedServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public ScriptedServer(Func<string, string?> reply)
        {
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                        _ = Task.Run(async () =>
                        {
                            using (client)
                            {
                                var stream = client.GetStream();
                                using var reader = new StreamReader(stream, Encoding.UTF8);
                                using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
                                try
                                {
                                    while (await reader.ReadLineAsync(_stop.Token) is { } line)
                                    {
                                        if (reply(line) is { } answer)
                                        {
                                            await writer.WriteLineAsync(answer);
                                        }
                                    }
                                }
                                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                                {
                                }
                            }
                        });
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }
    }
}
