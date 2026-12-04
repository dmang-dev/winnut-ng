using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace WinNutNg.Testing;

/// <summary>
/// A small in-process imitation of upsd, written independently of the client's parser so the two check each other.
/// Supports the read commands, authentication, LOGIN, SET/INSTCMD, STARTTLS and fault injection.
/// </summary>
public sealed class FakeNutServer : IAsyncDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<int, TcpClient> _clients = new();
    private Task? _acceptLoop;
    private int _nextClientId;
    private int _disposed;

    public FakeNutServer(int port = 0, IPAddress? address = null)
    {
        _listener = new TcpListener(address ?? IPAddress.Loopback, port);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string Version { get; set; } = "Network UPS Tools upsd 2.8.2 - https://www.networkupstools.org/";

    public string ProtocolVersion { get; set; } = "1.3";

    public ConcurrentDictionary<string, FakeUps> Devices { get; } = new(StringComparer.Ordinal);

    /// <summary>When set, LOGIN, SET and INSTCMD require these credentials.</summary>
    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>When set, STARTTLS is offered with this certificate.</summary>
    public X509Certificate2? Certificate { get; set; }

    public TimeSpan ResponseDelay { get; set; }

    /// <summary>Read commands but never answer them.</summary>
    public bool Unresponsive { get; set; }

    public ConcurrentQueue<string> ReceivedCommands { get; } = new();

    public int ConnectionCount => Volatile.Read(ref _nextClientId);

    public ConcurrentDictionary<string, int> Logins { get; } = new(StringComparer.Ordinal);

    public Action<string>? Log { get; set; }

    /// <summary>Whether <c>SET TRACKING</c> works, as on NUT 2.8.0 and later.</summary>
    public bool SupportsTracking { get; set; } = true;

    /// <summary>What <c>GET TRACKING</c> answers for each tracked SET or INSTCMD: <c>SUCCESS</c> unless set otherwise.</summary>
    public Func<string, string> TrackingResult { get; set; } = _ => "SUCCESS";

    /// <summary>Commands and the SET action the configured user lacks, as if upsd.users didn't grant them.</summary>
    public ConcurrentDictionary<string, byte> Forbidden { get; } = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, string> _tracked = new(StringComparer.Ordinal);

    public FakeUps AddUps(string name, string description = "")
    {
        var ups = new FakeUps(name, description);
        Devices[name] = ups;
        return ups;
    }

    public FakeNutServer Start()
    {
        _listener.Start();
        _acceptLoop = AcceptLoopAsync(_shutdown.Token);
        return this;
    }

    /// <summary>Closes every open client connection, as if upsd restarted.</summary>
    public void DropAllConnections()
    {
        foreach (var (id, client) in _clients)
        {
            client.Dispose();
            _clients.TryRemove(id, out _);
        }
    }

    public static X509Certificate2 CreateSelfSignedCertificate(string subject = "localhost")
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(subject);
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        // SChannel needs a persisted key, so round-trip through PFX.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }

            var id = Interlocked.Increment(ref _nextClientId);
            _clients[id] = client;
            _ = Task.Run(() => ServeAsync(id, client, ct), ct);
        }
    }

    private async Task ServeAsync(int id, TcpClient client, CancellationToken ct)
    {
        var session = new Session { Remote = client.Client.RemoteEndPoint?.ToString() ?? "?" };
        Stream stream = client.GetStream();
        var reader = new StreamReader(stream, Utf8, false, 4096, leaveOpen: true);
        var writer = new StreamWriter(stream, Utf8, 1024, leaveOpen: true) { NewLine = "\n" };
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null)
                {
                    return;
                }

                ReceivedCommands.Enqueue(line);
                Log?.Invoke($"[{id}] <- {(line.StartsWith("PASSWORD", StringComparison.Ordinal) ? "PASSWORD ****" : line)}");
                if (Unresponsive)
                {
                    continue;
                }

                if (ResponseDelay > TimeSpan.Zero)
                {
                    await Task.Delay(ResponseDelay, ct);
                }

                var args = Tokenize(line);
                if (args.Count == 1 && args[0] == "STARTTLS")
                {
                    if (Certificate is null)
                    {
                        await SendAsync(writer, ["ERR FEATURE-NOT-CONFIGURED"]);
                        continue;
                    }

                    if (session.Tls)
                    {
                        await SendAsync(writer, ["ERR ALREADY-SSL-MODE"]);
                        continue;
                    }

                    await SendAsync(writer, ["OK STARTTLS"]);
                    var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                    await ssl.AuthenticateAsServerAsync(Certificate, false, false);
                    stream = ssl;
                    reader = new StreamReader(stream, Utf8, false, 4096, leaveOpen: true);
                    writer = new StreamWriter(stream, Utf8, 1024, leaveOpen: true) { NewLine = "\n" };
                    session.Tls = true;
                    continue;
                }

                var reply = Handle(args, session);
                await SendAsync(writer, reply);
                foreach (var r in reply)
                {
                    Log?.Invoke($"[{id}] -> {r}");
                }

                if (args.Count == 1 && args[0] == "LOGOUT")
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException
                                       or System.Security.Authentication.AuthenticationException)
        {
            // Client went away.
        }
        finally
        {
            if (session.LoggedInUps is { } ups)
            {
                Logins.AddOrUpdate(ups, 0, (_, n) => Math.Max(0, n - 1));
            }

            _clients.TryRemove(id, out _);
            client.Dispose();
        }
    }

    private static async Task SendAsync(StreamWriter writer, IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            await writer.WriteLineAsync(line);
        }

        await writer.FlushAsync();
    }

    private List<string> Handle(List<string> a, Session s)
    {
        string Cmd(int n) => a.Count > n ? a[n].ToUpperInvariant() : string.Empty;

        switch (Cmd(0))
        {
            case "VER":
                return [Version];
            case "NETVER":
                return [ProtocolVersion];
            case "HELP":
                return ["Commands: HELP VER GET LIST SET INSTCMD LOGIN LOGOUT USERNAME PASSWORD STARTTLS"];
            case "LOGOUT":
                return ["OK Goodbye"];
            case "USERNAME" when a.Count == 2:
                if (s.User is not null)
                {
                    return ["ERR ALREADY-SET-USERNAME"];
                }

                s.User = a[1];
                return ["OK"];
            case "PASSWORD" when a.Count == 2:
                if (s.Pass is not null)
                {
                    return ["ERR ALREADY-SET-PASSWORD"];
                }

                s.Pass = a[1];
                return ["OK"];
            case "LOGIN" when a.Count == 2:
            {
                if (!Devices.ContainsKey(a[1]))
                {
                    return ["ERR UNKNOWN-UPS"];
                }

                if (Authorize(s) is { } denied)
                {
                    return [denied];
                }

                if (s.LoggedInUps is not null)
                {
                    return ["ERR ALREADY-LOGGED-IN"];
                }

                s.LoggedInUps = a[1];
                Logins.AddOrUpdate(a[1], 1, (_, n) => n + 1);
                return ["OK"];
            }

            case "LIST" when Cmd(1) == "UPS":
                return [
                    "BEGIN LIST UPS",
                    .. Devices.Values.OrderBy(u => u.Name, StringComparer.Ordinal).Select(u => $"UPS {u.Name} {Q(u.Description)}"),
                    "END LIST UPS",
                ];
            case "LIST" when a.Count == 3 && Cmd(1) is "VAR" or "RW" or "CMD" or "CLIENT":
            {
                if (Lookup(a[2], out var ups) is { } err)
                {
                    return [err];
                }

                var kind = Cmd(1);
                IEnumerable<string> body = kind switch
                {
                    "VAR" => ups.Variables.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"VAR {ups.Name} {kv.Key} {Q(kv.Value)}"),
                    "RW" => ups.Writable.Keys.Order(StringComparer.Ordinal)
                        .Select(k => $"RW {ups.Name} {k} {Q(ups.Variables.GetValueOrDefault(k, string.Empty))}"),
                    "CMD" => ups.Commands.Keys.Order(StringComparer.Ordinal).Select(k => $"CMD {ups.Name} {k}"),
                    _ => Logins.GetValueOrDefault(ups.Name) > 0 ? [$"CLIENT {ups.Name} 127.0.0.1"] : [],
                };
                return [$"BEGIN LIST {kind} {ups.Name}", .. body, $"END LIST {kind} {ups.Name}"];
            }

            case "GET" when a.Count == 4 && Cmd(1) == "VAR":
            {
                if (Lookup(a[2], out var ups) is { } err)
                {
                    return [err];
                }

                return ups.Variables.TryGetValue(a[3], out var v) ? [$"VAR {ups.Name} {a[3]} {Q(v)}"] : ["ERR VAR-NOT-SUPPORTED"];
            }

            case "GET" when a.Count == 4 && Cmd(1) == "DESC":
                return Devices.TryGetValue(a[2], out var du)
                    ? [$"DESC {du.Name} {a[3]} {Q(du.Descriptions.GetValueOrDefault(a[3], "Description unavailable"))}"]
                    : ["ERR UNKNOWN-UPS"];
            case "GET" when a.Count == 4 && Cmd(1) == "CMDDESC":
                return Devices.TryGetValue(a[2], out var cu)
                    ? [$"CMDDESC {cu.Name} {a[3]} {Q(cu.Commands.GetValueOrDefault(a[3], "Description unavailable"))}"]
                    : ["ERR UNKNOWN-UPS"];
            case "GET" when a.Count == 3 && Cmd(1) == "UPSDESC":
                return Devices.TryGetValue(a[2], out var uu) ? [$"UPSDESC {uu.Name} {Q(uu.Description)}"] : ["ERR UNKNOWN-UPS"];
            case "GET" when a.Count == 3 && Cmd(1) == "NUMLOGINS":
                return Devices.ContainsKey(a[2])
                    ? [$"NUMLOGINS {a[2]} {Logins.GetValueOrDefault(a[2]).ToString(CultureInfo.InvariantCulture)}"]
                    : ["ERR UNKNOWN-UPS"];

            case "GET" when a.Count == 4 && Cmd(1) == "TYPE":
            {
                if (Lookup(a[2], out var ups) is { } err)
                {
                    return [err];
                }

                if (!ups.Variables.ContainsKey(a[3]))
                {
                    return ["ERR VAR-NOT-SUPPORTED"];
                }

                var type = ups.Types.GetValueOrDefault(a[3]) ?? (ups.Writable.ContainsKey(a[3]) ? "RW NUMBER" : "NUMBER");
                return [$"TYPE {ups.Name} {a[3]} {type}"];
            }

            case "LIST" when a.Count == 4 && Cmd(1) is "ENUM" or "RANGE":
            {
                if (Lookup(a[2], out var ups) is { } err)
                {
                    return [err];
                }

                var kind = Cmd(1);
                IEnumerable<string> body = kind == "ENUM"
                    ? ups.Enums.GetValueOrDefault(a[3], []).Select(v => $"ENUM {ups.Name} {a[3]} {Q(v)}")
                    : ups.Ranges.GetValueOrDefault(a[3], []).Select(r => $"RANGE {ups.Name} {a[3]} {Q(r.Min)} {Q(r.Max)}");
                return [$"BEGIN LIST {kind} {ups.Name} {a[3]}", .. body, $"END LIST {kind} {ups.Name} {a[3]}"];
            }

            case "SET" when a.Count == 3 && Cmd(1) == "TRACKING":
                if (!SupportsTracking)
                {
                    return ["ERR INVALID-ARGUMENT"];
                }

                if (Authorize(s) is { } trackingDenied && trackingDenied != "ERR ACCESS-DENIED")
                {
                    return [trackingDenied];
                }

                s.Tracking = Cmd(2) == "ON";
                return Cmd(2) is "ON" or "OFF" ? ["OK"] : ["ERR INVALID-ARGUMENT"];

            case "GET" when a.Count == 3 && Cmd(1) == "TRACKING":
                return _tracked.TryGetValue(a[2], out var tracked) ? [tracked] : ["ERR UNKNOWN"];

            case "SET" when a.Count == 5 && Cmd(1) == "VAR":
            {
                if (!Devices.TryGetValue(a[2], out var ups))
                {
                    return ["ERR UNKNOWN-UPS"];
                }

                if (Authorize(s) is { } denied)
                {
                    return [denied];
                }

                if (Forbidden.ContainsKey("SET"))
                {
                    return ["ERR ACCESS-DENIED"];
                }

                if (!ups.Writable.ContainsKey(a[3]))
                {
                    return ["ERR READONLY"];
                }

                if (ups.Enums.TryGetValue(a[3], out var allowed) && !allowed.Contains(a[4]))
                {
                    return ["ERR INVALID-VALUE"];
                }

                ups.Variables[a[3]] = a[4];
                return [Track(s, $"SET {a[3]}")];
            }

            case "INSTCMD" when a.Count is 3 or 4:
            {
                if (!Devices.TryGetValue(a[1], out var ups))
                {
                    return ["ERR UNKNOWN-UPS"];
                }

                if (Authorize(s) is { } denied)
                {
                    return [denied];
                }

                if (Forbidden.ContainsKey(a[2]))
                {
                    return ["ERR ACCESS-DENIED"];
                }

                if (!ups.Commands.ContainsKey(a[2]))
                {
                    return ["ERR CMD-NOT-SUPPORTED"];
                }

                ups.ExecutedCommands.Enqueue(a.Count == 4 ? $"{a[2]} {a[3]}" : a[2]);
                return [Track(s, a[2])];
            }

            default:
                return a.Count == 0 ? ["ERR UNKNOWN-COMMAND"] : Cmd(0) is "GET" or "LIST" or "SET" ? ["ERR INVALID-ARGUMENT"] : ["ERR UNKNOWN-COMMAND"];
        }
    }

    private string? Lookup(string name, out FakeUps ups)
    {
        if (!Devices.TryGetValue(name, out ups!))
        {
            return "ERR UNKNOWN-UPS";
        }

        if (!ups.DriverConnected)
        {
            return "ERR DRIVER-NOT-CONNECTED";
        }

        return ups.DataStale ? "ERR DATA-STALE" : null;
    }

    private string Track(Session s, string what)
    {
        if (!s.Tracking)
        {
            return "OK";
        }

        var id = Guid.NewGuid().ToString();
        _tracked[id] = TrackingResult(what);
        return $"OK TRACKING {id}";
    }

    private string? Authorize(Session s)
    {
        if (Username is null)
        {
            return null;
        }

        if (s.User is null)
        {
            return "ERR USERNAME-REQUIRED";
        }

        if (s.Pass is null)
        {
            return "ERR PASSWORD-REQUIRED";
        }

        return s.User == Username && s.Pass == Password ? null : "ERR ACCESS-DENIED";
    }

    private static string Q(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static List<string> Tokenize(string line)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false, any = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            switch (c)
            {
                case '\\' when i + 1 < line.Length:
                    sb.Append(line[++i]);
                    any = true;
                    break;
                case '"':
                    quoted = !quoted;
                    any = true;
                    break;
                case ' ' when !quoted:
                    if (any)
                    {
                        result.Add(sb.ToString());
                        sb.Clear();
                        any = false;
                    }

                    break;
                default:
                    sb.Append(c);
                    any = true;
                    break;
            }
        }

        if (any)
        {
            result.Add(sb.ToString());
        }

        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _shutdown.CancelAsync();
        _listener.Stop();
        DropAllConnections();
        if (_acceptLoop is not null)
        {
            await _acceptLoop.ConfigureAwait(false);
        }

        _shutdown.Dispose();
        Certificate?.Dispose();
    }

    private sealed class Session
    {
        public required string Remote { get; init; }

        public string? User { get; set; }

        public string? Pass { get; set; }

        public string? LoggedInUps { get; set; }

        public bool Tls { get; set; }

        public bool Tracking { get; set; }
    }
}
