using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace WinNutNg.Core.Integrations;

/// <summary>
/// A small HTTP server for Prometheus: <c>GET /metrics</c> (and <c>/ups_metrics</c>, nut_exporter's path) answers with
/// <see cref="MetricsFormatter"/>'s text. Plain sockets rather than HttpListener, so it needs no URL reservation and runs
/// the same for a user and for the service. Listens on 127.0.0.1 and ::1 only, unless opened to the network.
/// </summary>
public sealed partial class MetricsServer : IAsyncDisposable
{
    private const int MaxRequestBytes = 8 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<string> _render;
    private readonly Func<string>? _status;
    private readonly ILogger _log;
    private readonly List<TcpListener> _listeners = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _loops = [];

    /// <param name="status">The status document for <c>/status.json</c>; without it the path isn't served.</param>
    public MetricsServer(Func<string> render, ILogger? log = null, Func<string>? status = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        _render = render;
        _status = status;
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>The port listened on: the one asked for, or the one chosen when 0 was asked for.</summary>
    public int Port { get; private set; }

    /// <summary>Starts listening. Throws <see cref="SocketException"/> when the port is taken.</summary>
    public void Start(int port, bool allowRemote)
    {
        if (allowRemote)
        {
            var any = new TcpListener(IPAddress.IPv6Any, port);
            any.Server.DualMode = true;
            _listeners.Add(any);
        }
        else
        {
            _listeners.Add(new TcpListener(IPAddress.Loopback, port));
        }

        try
        {
            _listeners[0].Start();
            Port = ((IPEndPoint)_listeners[0].LocalEndpoint).Port;
            if (!allowRemote && Socket.OSSupportsIPv6)
            {
                // ::1 too, for clients that try "localhost" over IPv6 first. Optional: some machines turn IPv6 off.
                var v6 = new TcpListener(IPAddress.IPv6Loopback, Port);
                try
                {
                    v6.Start();
                    _listeners.Add(v6);
                }
                catch (SocketException)
                {
                    v6.Dispose();
                }
            }
        }
        catch
        {
            foreach (var listener in _listeners)
            {
                listener.Dispose();
            }

            _listeners.Clear();
            throw;
        }

        foreach (var listener in _listeners)
        {
            _loops.Add(Task.Run(() => AcceptLoopAsync(listener)));
        }

        LogListening(_log, allowRemote ? "every interface" : "this computer only", Port);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (var listener in _listeners)
        {
            listener.Stop();
            listener.Dispose();
        }

        await Task.WhenAll(_loops).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, timeout.Token).ConfigureAwait(false);
                var (status, type, body) = Answer(request);
                var head = request?.Method == "HEAD";
                var bytes = Encoding.UTF8.GetBytes(body);
                var header = $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), timeout.Token).ConfigureAwait(false);
                if (!head)
                {
                    await stream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The client left, or took too long.
            }
        }
    }

    private (string Status, string Type, string Body) Answer(Request? request)
    {
        if (request is null)
        {
            return ("400 Bad Request", "text/plain; charset=utf-8", "Bad request\n");
        }

        if (request.Method is not ("GET" or "HEAD"))
        {
            return ("405 Method Not Allowed", "text/plain; charset=utf-8", "Only GET\n");
        }

        var path = request.Path.Split('?', 2)[0];
        switch (path)
        {
            case "/metrics" or "/ups_metrics":
                try
                {
                    return ("200 OK", MetricsFormatter.ContentType, _render());
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
                {
                    LogRenderFailed(_log, ex);
                    return ("500 Internal Server Error", "text/plain; charset=utf-8", "Could not read the UPS state\n");
                }

            case "/status.json" when _status is not null:
                try
                {
                    return ("200 OK", "application/json; charset=utf-8", _status());
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
                {
                    LogRenderFailed(_log, ex);
                    return ("500 Internal Server Error", "text/plain; charset=utf-8", "Could not read the UPS state\n");
                }

            case "/":
                return ("200 OK", "text/html; charset=utf-8",
                    "<!DOCTYPE html><html><head><title>WinNUT-ng</title></head><body><h1>WinNUT-ng</h1><p><a href=\"/metrics\">Metrics</a> · <a href=\"/status.json\">Status (JSON)</a></p></body></html>\n");
            default:
                return ("404 Not Found", "text/plain; charset=utf-8", "Not found\n");
        }
    }

    /// <summary>The request line, after the headers have been read (and ignored); null when it isn't HTTP.</summary>
    private static async Task<Request?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            length += read;
            if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0 || buffer.AsSpan(0, length).IndexOf("\n\n"u8) >= 0)
            {
                break;
            }
        }

        var text = Encoding.ASCII.GetString(buffer, 0, length);
        var line = text.Split('\n', 2)[0].TrimEnd('\r');
        var parts = line.Split(' ');
        return parts.Length == 3 && parts[2].StartsWith("HTTP/", StringComparison.Ordinal) && parts[1].StartsWith('/')
            ? new Request(parts[0], parts[1])
            : null;
    }

    private sealed record Request(string Method, string Path);

    [LoggerMessage(LogLevel.Information, "Prometheus metrics: listening on {Where}, port {Port}")]
    private static partial void LogListening(ILogger logger, string where, int port);

    [LoggerMessage(LogLevel.Warning, "Prometheus metrics: could not read the UPS state")]
    private static partial void LogRenderFailed(ILogger logger, Exception ex);
}
