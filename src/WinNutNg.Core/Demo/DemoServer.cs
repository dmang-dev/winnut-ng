using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WinNutNg.Core.Demo;

/// <summary>
/// A small upsd for demo mode, on the loopback address only, serving <see cref="DemoUps"/>. It answers the read commands
/// WinNUT-ng uses and accepts any login; it has no instant commands or writable variables.
/// </summary>
public sealed class DemoServer : IAsyncDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TimeProvider _time;
    private readonly List<TcpClient> _clients = [];
    private long _started;
    private Task? _acceptLoop;

    public DemoServer(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public TimeSpan Elapsed => _time.GetElapsedTime(_started);

    public DemoServer Start()
    {
        _started = _time.GetTimestamp();
        _listener.Start();
        _acceptLoop = AcceptLoopAsync(_shutdown.Token);
        return this;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            lock (_clients)
            {
                _clients.Add(client);
            }

            _ = Task.Run(() => ServeAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Utf8, false, 1024, leaveOpen: true);
            using var writer = new StreamWriter(stream, Utf8, 1024, leaveOpen: true) { NewLine = "\n" };
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    return;
                }

                var words = Split(line);
                foreach (var reply in Answer(words))
                {
                    await writer.WriteLineAsync(reply).ConfigureAwait(false);
                }

                await writer.FlushAsync(ct).ConfigureAwait(false);
                if (words is ["LOGOUT"])
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
        {
            // The client went away, or the demo is ending.
        }
        finally
        {
            lock (_clients)
            {
                _clients.Remove(client);
            }

            client.Dispose();
        }
    }

    internal List<string> Answer(IReadOnlyList<string> a)
    {
        string Word(int n) => a.Count > n ? a[n].ToUpperInvariant() : string.Empty;
        bool Known(int n) => a.Count > n && a[n] == DemoUps.Name;

        switch (Word(0))
        {
            case "VER":
                return ["Network UPS Tools upsd 2.8.2 (WinNUT-ng demo)"];
            case "NETVER":
                return ["1.3"];
            case "LOGOUT":
                return ["OK Goodbye"];
            case "USERNAME" or "PASSWORD" when a.Count == 2:
                return ["OK"];
            case "LOGIN" when a.Count == 2:
                return Known(1) ? ["OK"] : ["ERR UNKNOWN-UPS"];
            case "STARTTLS":
                return ["ERR FEATURE-NOT-CONFIGURED"];
            case "LIST" when Word(1) == "UPS":
                return ["BEGIN LIST UPS", $"UPS {DemoUps.Name} {Quote(DemoUps.Description)}", "END LIST UPS"];
            case "LIST" when a.Count == 3 && Word(1) is "VAR" or "RW" or "CMD" or "CLIENT":
            {
                if (!Known(2))
                {
                    return ["ERR UNKNOWN-UPS"];
                }

                var kind = Word(1);
                IEnumerable<string> body = kind == "VAR"
                    ? DemoUps.At(Elapsed).OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"VAR {DemoUps.Name} {v.Key} {Quote(v.Value)}")
                    : [];
                return [$"BEGIN LIST {kind} {DemoUps.Name}", .. body, $"END LIST {kind} {DemoUps.Name}"];
            }

            case "GET" when a.Count == 4 && Word(1) == "VAR":
                if (!Known(2))
                {
                    return ["ERR UNKNOWN-UPS"];
                }

                return DemoUps.At(Elapsed).TryGetValue(a[3], out var value)
                    ? [$"VAR {DemoUps.Name} {a[3]} {Quote(value)}"]
                    : ["ERR VAR-NOT-SUPPORTED"];
            case "GET" when a.Count == 4 && Word(1) == "DESC":
                return Known(2)
                    ? [$"DESC {DemoUps.Name} {a[3]} {Quote(DemoUps.Describe(a[3]) ?? "Description unavailable")}"]
                    : ["ERR UNKNOWN-UPS"];
            case "GET" when a.Count == 3 && Word(1) == "UPSDESC":
                return Known(2) ? [$"UPSDESC {DemoUps.Name} {Quote(DemoUps.Description)}"] : ["ERR UNKNOWN-UPS"];
            case "GET" when a.Count == 3 && Word(1) == "NUMLOGINS":
                return Known(2) ? [$"NUMLOGINS {DemoUps.Name} 1"] : ["ERR UNKNOWN-UPS"];
            case "SET" or "INSTCMD":
                return ["ERR ACCESS-DENIED"];
            case "GET" or "LIST":
                return ["ERR INVALID-ARGUMENT"];
            default:
                return ["ERR UNKNOWN-COMMAND"];
        }
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>Splits a command into words; double quotes group, and a backslash escapes the next character.</summary>
    internal static List<string> Split(string line)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        bool quoted = false, any = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\' && i + 1 < line.Length)
            {
                word.Append(line[++i]);
                any = true;
            }
            else if (c == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (c == ' ' && !quoted)
            {
                if (any)
                {
                    words.Add(word.ToString());
                    word.Clear();
                    any = false;
                }
            }
            else
            {
                word.Append(c);
                any = true;
            }
        }

        if (any)
        {
            words.Add(word.ToString());
        }

        return words;
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        lock (_clients)
        {
            foreach (var client in _clients)
            {
                client.Dispose();
            }

            _clients.Clear();
        }

        if (_acceptLoop is not null)
        {
            await _acceptLoop.ConfigureAwait(false);
        }

        _shutdown.Dispose();
    }
}
