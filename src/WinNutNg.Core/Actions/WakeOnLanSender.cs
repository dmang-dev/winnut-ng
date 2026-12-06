using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace WinNutNg.Core.Actions;

/// <summary>One place to send the packets: a broadcast or host address, and the local address to send from (null: any).</summary>
public sealed record WakeTarget(IPAddress Address, IPAddress? From);

/// <summary>
/// Wakes computers with Wake-on-LAN: a UDP "magic packet" of six 0xFF bytes and the MAC address sixteen times, sent a few
/// times, since nothing confirms it arrived.
/// </summary>
public static class WakeOnLanSender
{
    /// <summary>How many times each packet is sent.</summary>
    public const int Repeats = 3;

    /// <summary>"AA:BB:CC:DD:EE:FF" from "aa-bb-cc-dd-ee-ff", "AABB.CCDD.EEFF" or "aabbccddeeff"; null if it isn't a MAC address.</summary>
    public static string? NormalizeMac(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var hex = new string([.. text.Trim().Where(c => c is not (':' or '-' or '.'))]);
        if (hex.Length != 12 || !hex.All(Uri.IsHexDigit))
        {
            return null;
        }

        return string.Join(':', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2).ToUpperInvariant()));
    }

    /// <summary>The magic packet for one MAC address in <see cref="NormalizeMac"/> form.</summary>
    public static byte[] MagicPacket(string mac)
    {
        var normalized = NormalizeMac(mac) ?? throw new ArgumentException($"\"{mac}\" isn't a MAC address.", nameof(mac));
        var bytes = normalized.Split(':').Select(b => byte.Parse(b, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
        var packet = new byte[6 + (16 * 6)];
        Array.Fill(packet, (byte)0xFF, 0, 6);
        for (var i = 0; i < 16; i++)
        {
            bytes.CopyTo(packet, 6 + (i * 6));
        }

        return packet;
    }

    /// <summary>
    /// The broadcast address of an IPv4 network: the address with every host bit set. Null for a /31 or /32, which has
    /// no broadcast address.
    /// </summary>
    public static IPAddress? BroadcastOf(IPAddress address, IPAddress mask)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(mask);
        if (address.AddressFamily != AddressFamily.InterNetwork || mask.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        var a = address.GetAddressBytes();
        var m = mask.GetAddressBytes();
        var hostBits = m.Sum(b => 8 - System.Numerics.BitOperations.PopCount(b));
        if (hostBits < 2)
        {
            return null;
        }

        return new IPAddress([.. a.Select((b, i) => (byte)(b | ~m[i]))]);
    }

    /// <summary>
    /// Where to send: the address typed in, or else the broadcast address of every IPv4 network on a working, non-loopback
    /// adapter, each sent from that adapter's own address so it leaves on the right network.
    /// </summary>
    public static async Task<(IReadOnlyList<WakeTarget> Targets, string? Problem)> ResolveTargetsAsync(WakeOnLanActionSettings settings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Address.Length > 0)
        {
            if (IPAddress.TryParse(settings.Address, out var ip))
            {
                return ([new WakeTarget(ip, null)], null);
            }

            try
            {
                var addresses = await Dns.GetHostAddressesAsync(settings.Address, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false);
                return addresses.Length > 0
                    ? ([new WakeTarget(addresses[0], null)], null)
                    : ([], $"{settings.Address} has no IPv4 address.");
            }
            catch (SocketException ex)
            {
                return ([], $"{settings.Address} couldn't be found: {ex.Message}");
            }
        }

        var targets = LocalNetworks()
            .Select(n => BroadcastOf(n.Address, n.Mask) is { } broadcast ? new WakeTarget(broadcast, n.Address) : null)
            .OfType<WakeTarget>()
            .DistinctBy(t => (t.Address.ToString(), t.From?.ToString()))
            .ToList();
        return targets.Count > 0 ? (targets, null) : ([], "this computer isn't on any IPv4 network.");
    }

    private static IEnumerable<(IPAddress Address, IPAddress Mask)> LocalNetworks() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.IPv4Mask is not null && !IPAddress.IsLoopback(u.Address))
            .Select(u => (u.Address, u.IPv4Mask));

    public static async Task<ActionResult> SendAsync(WakeOnLanActionSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var macs = settings.MacAddresses.Select(NormalizeMac).ToList();
        if (macs.Count == 0 || macs.Any(m => m is null))
        {
            return new ActionResult(ActionOutcome.Failed, "No valid MAC address is set.");
        }

        var (targets, problem) = await ResolveTargetsAsync(settings, cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return new ActionResult(ActionOutcome.Failed, problem);
        }

        var sent = new List<string>();
        var errors = new List<string>();
        foreach (var target in targets)
        {
            try
            {
                using var udp = target.From is { } from ? new UdpClient(new IPEndPoint(from, 0)) : new UdpClient(AddressFamily.InterNetwork);
                udp.EnableBroadcast = true;
                var endpoint = new IPEndPoint(target.Address, settings.Port);
                for (var i = 0; i < Repeats; i++)
                {
                    foreach (var mac in macs)
                    {
                        var packet = MagicPacket(mac!);
                        await udp.SendAsync(packet, endpoint, cancellationToken).ConfigureAwait(false);
                    }
                }

                sent.Add(target.Address.ToString());
            }
            catch (SocketException ex)
            {
                errors.Add($"{target.Address}: {ex.Message}");
            }
        }

        var computers = string.Join(", ", macs);
        return sent.Count > 0
            ? new ActionResult(ActionOutcome.Succeeded,
                $"Wake-up sent for {computers} to {string.Join(", ", sent)} (UDP port {settings.Port})."
                + (errors.Count > 0 ? $" Not sent to {string.Join("; ", errors)}." : string.Empty))
            : new ActionResult(ActionOutcome.Failed, string.Join("; ", errors));
    }
}
