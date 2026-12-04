using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using WinNutNg.Nut;

namespace WinNutNg.Core.Discovery;

/// <summary>What a NUT server found on the network said when asked for its UPSes.</summary>
public enum FoundServerProblem
{
    None,

    /// <summary>ACCESS-DENIED: the server doesn't let this computer in (on a Synology NAS, its allow list).</summary>
    Refused,

    /// <summary>The list never ended: the server lists its UPSes only to a user who has logged in (UniFi).</summary>
    NeedsLogin,

    /// <summary>Something else went wrong after connecting; <see cref="FoundServer.Error"/> says what.</summary>
    Failed,
}

/// <summary>A NUT server that answered on the network.</summary>
/// <param name="Address">Its IP address, which is what a profile uses.</param>
/// <param name="HostName">Its name in DNS, if it has one, to show beside the address.</param>
public sealed record FoundServer(
    string Address,
    int Port,
    string? HostName,
    string? Version,
    IReadOnlyList<UpsDevice> Upses,
    FoundServerProblem Problem = FoundServerProblem.None,
    string? Error = null);

/// <summary>
/// Finds NUT servers on the local networks: tries the NUT port on every address of each IPv4 subnet this computer is
/// on (and on this computer itself), then asks each server that answers for its UPSes.
/// </summary>
public static class NutDiscovery
{
    /// <summary>A larger subnet is searched only around this computer's own address, in its /24.</summary>
    public const int LargestPrefix = 20;

    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(700);

    // A whole /20 in about 11 seconds when nothing answers.
    private const int Parallel = 256;

    /// <summary>
    /// The addresses to try: this computer, the gateways and DNS servers (often a router, NAS or Raspberry Pi that runs
    /// NUT too), then every host of each subnet this computer is on.
    /// </summary>
    public static IReadOnlyList<IPAddress> Candidates()
    {
        var result = new List<IPAddress> { IPAddress.Loopback };
        var seen = new HashSet<IPAddress> { IPAddress.Loopback };
        var subnets = new List<UnicastIPAddressInformation>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            IPInterfaceProperties properties;
            try
            {
                properties = nic.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            var nearby = properties.GatewayAddresses.Select(g => g.Address).Concat(properties.DnsAddresses);
            foreach (var address in nearby)
            {
                if (address.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocal(address) && !IPAddress.IsLoopback(address)
                    && !address.Equals(IPAddress.Any) && seen.Add(address))
                {
                    result.Add(address);
                }
            }

            subnets.AddRange(properties.UnicastAddresses.Where(u =>
                u.Address.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocal(u.Address)));
        }

        foreach (var unicast in subnets)
        {
            foreach (var host in HostsIn(unicast.Address, unicast.PrefixLength))
            {
                if (seen.Add(host))
                {
                    result.Add(host);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The host addresses of the subnet <paramref name="address"/>/<paramref name="prefixLength"/>, without the network
    /// and broadcast addresses and without <paramref name="address"/> itself (this computer is tried as 127.0.0.1).
    /// Wider than /<see cref="LargestPrefix"/>, only the /24 around the address.
    /// </summary>
    public static IEnumerable<IPAddress> HostsIn(IPAddress address, int prefixLength)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily.InterNetwork || prefixLength is < 1 or > 30)
        {
            yield break;
        }

        if (prefixLength < LargestPrefix)
        {
            prefixLength = 24;
        }

        var self = ToUInt(address);
        var mask = uint.MaxValue << (32 - prefixLength);
        var network = self & mask;
        var broadcast = network | ~mask;
        for (var host = network + 1; host < broadcast; host++)
        {
            if (host != self)
            {
                yield return FromUInt(host);
            }
        }
    }

    /// <summary>
    /// Tries every candidate (by default <see cref="Candidates"/>) and returns the NUT servers that answered, in address
    /// order. <paramref name="progress"/> gets the share done, from 0 to 1, and <paramref name="found"/> each server as
    /// soon as it answers: a whole subnet can take a while.
    /// </summary>
    public static async Task<IReadOnlyList<FoundServer>> FindAsync(
        IEnumerable<IPAddress>? candidates = null,
        int port = NutClientOptions.DefaultPort,
        IProgress<double>? progress = null,
        TimeSpan? probeTimeout = null,
        IProgress<FoundServer>? found = null,
        CancellationToken cancellationToken = default)
    {
        var addresses = (candidates ?? Candidates()).ToList();
        var servers = new List<FoundServer>();
        var done = 0;
        using var gate = new SemaphoreSlim(Parallel);
        var probes = addresses.Select(async address =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await ProbeAsync(address, port, probeTimeout ?? ProbeTimeout, cancellationToken).ConfigureAwait(false) is { } server)
                {
                    lock (servers)
                    {
                        servers.Add(server);
                    }

                    found?.Report(server);
                }
            }
            finally
            {
                gate.Release();
                progress?.Report((double)Interlocked.Increment(ref done) / addresses.Count);
            }
        });
        await Task.WhenAll(probes).ConfigureAwait(false);
        return [.. servers.OrderBy(s => ToUInt(IPAddress.Parse(s.Address)))];
    }

    /// <summary>Asks one address whether it runs a NUT server, and if so for its version and UPSes. Null when nothing answers.</summary>
    public static async Task<FoundServer?> ProbeAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        NutClient client;
        try
        {
            client = await NutClient.ConnectAsync(new NutClientOptions
            {
                Host = address.ToString(),
                Port = port,
                ConnectTimeout = timeout,
                CommandTimeout = TimeSpan.FromSeconds(3),
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or IOException)
        {
            return null;
        }

        await using (client.ConfigureAwait(false))
        {
            var hostName = ResolveAsync(address);
            string? version = null;
            try
            {
                version = (await client.GetServerVersionAsync(cancellationToken).ConfigureAwait(false)).Split(" - ")[0].Trim();
            }
            catch (NutException)
            {
                // Synology answers VER with ACCESS-DENIED at times; LIST UPS says more.
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                // Something listens on the port, but it isn't upsd.
                return null;
            }

            try
            {
                var upses = await client.ListUpsAsync(cancellationToken).ConfigureAwait(false);
                return new FoundServer(address.ToString(), port, await hostName.ConfigureAwait(false), version, upses);
            }
            catch (NutException ex) when (ex.Code == NutErrorCode.AccessDenied)
            {
                return new FoundServer(address.ToString(), port, await hostName.ConfigureAwait(false), version, [], FoundServerProblem.Refused);
            }
            catch (TimeoutException)
            {
                return new FoundServer(address.ToString(), port, await hostName.ConfigureAwait(false), version, [], FoundServerProblem.NeedsLogin);
            }
            catch (NutException ex)
            {
                // An ERR reply: it speaks NUT, but won't list its UPSes.
                return new FoundServer(address.ToString(), port, await hostName.ConfigureAwait(false), version, [], FoundServerProblem.Failed, ex.Message);
            }
            catch (IOException ex)
            {
                return version is null
                    ? null
                    : new FoundServer(address.ToString(), port, await hostName.ConfigureAwait(false), version, [], FoundServerProblem.Failed, ex.Message);
            }
        }
    }

    private static async Task<string?> ResolveAsync(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return null;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var entry = await Dns.GetHostEntryAsync(address.ToString(), cts.Token).ConfigureAwait(false);
            return string.IsNullOrEmpty(entry.HostName) || entry.HostName == address.ToString() ? null : entry.HostName;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsLinkLocal(IPAddress address) => address.GetAddressBytes() is [169, 254, ..];

    private static uint ToUInt(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static IPAddress FromUInt(uint value) =>
        new([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
}
