using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace WinNutNg.Core.Integrations;

/// <summary>What <see cref="MqttConnection.ConnectAsync"/> needs.</summary>
public sealed record MqttConnectOptions
{
    public required string Host { get; init; }

    public required int Port { get; init; }

    public required string ClientId { get; init; }

    public bool UseTls { get; init; }

    public bool AllowUntrustedCertificate { get; init; }

    public string? Username { get; init; }

    public string? Password { get; init; }

    /// <summary>The broker publishes this (retained) when the connection drops without a DISCONNECT.</summary>
    public MqttMessage? Will { get; init; }

    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
}

public sealed record MqttMessage(string Topic, byte[] Payload, bool Retain)
{
    public static MqttMessage Text(string topic, string payload, bool retain = true) =>
        new(topic, Encoding.UTF8.GetBytes(payload), retain);
}

/// <summary>The broker refused the connection (CONNACK with a return code), or broke the protocol.</summary>
public sealed class MqttException : Exception
{
    public MqttException(string message, int returnCode = -1) : base(message) => ReturnCode = returnCode;

    public MqttException()
    {
    }

    public MqttException(string message) : base(message)
    {
    }

    public MqttException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>CONNACK's return code: 1 protocol version, 2 client id, 3 unavailable, 4 bad login, 5 not authorized.</summary>
    public int ReturnCode { get; } = -1;
}

/// <summary>
/// A publish-only MQTT 3.1.1 client: enough to report state, with a login, TLS, a last will and keep-alive. Messages
/// go at QoS 0; over TCP that loses nothing while the connection holds, and every state is published again (retained)
/// after a reconnect. <see cref="Closed"/> completes when the connection ends, for the owner to reconnect.
/// </summary>
public sealed class MqttConnection : IAsyncDisposable
{
    private const byte Connect = 0x10;
    private const byte ConnAck = 0x20;
    private const byte Publish = 0x30;
    private const byte PingReq = 0xC0;
    private const byte PingResp = 0xD0;
    private const byte Disconnect = 0xE0;

    private readonly TcpClient _tcp;
    private readonly Stream _stream;
    private readonly TimeSpan _keepAlive;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastSent = Environment.TickCount64;
    private long _lastReceived = Environment.TickCount64;
    private int _disposed;

    private MqttConnection(TcpClient tcp, Stream stream, TimeSpan keepAlive)
    {
        _tcp = tcp;
        _stream = stream;
        _keepAlive = keepAlive;
    }

    /// <summary>Completes when the connection has ended, whichever side ended it.</summary>
    public Task Closed => _closed.Task;

    public bool IsEncrypted => _stream is SslStream;

    public static async Task<MqttConnection> ConnectAsync(MqttConnectOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);
        var tcp = new TcpClient { NoDelay = true };
        Stream? stream = null;
        try
        {
            await tcp.ConnectAsync(options.Host, options.Port, timeout.Token).ConfigureAwait(false);
            stream = tcp.GetStream();
            if (options.UseTls)
            {
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false,
                    (_, _, _, errors) => errors == SslPolicyErrors.None || options.AllowUntrustedCertificate);
                stream = ssl;
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = options.Host }, timeout.Token)
                    .ConfigureAwait(false);
            }

            await stream.WriteAsync(ConnectPacket(options), timeout.Token).ConfigureAwait(false);
            var (type, body) = await ReadPacketAsync(stream, timeout.Token).ConfigureAwait(false)
                ?? throw new MqttException("The broker closed the connection without answering.");
            if ((type & 0xF0) != ConnAck || body.Length != 2)
            {
                throw new MqttException("The broker didn't answer as an MQTT broker does.");
            }

            if (body[1] != 0)
            {
                throw new MqttException(RefusalText(body[1]), body[1]);
            }

            var connection = new MqttConnection(tcp, stream, options.KeepAlive);
            connection.Run();
            return connection;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await DisposeQuietlyAsync(stream, tcp).ConfigureAwait(false);
            throw new TimeoutException($"The broker didn't answer within {options.Timeout.TotalSeconds:0} seconds.");
        }
        catch
        {
            await DisposeQuietlyAsync(stream, tcp).ConfigureAwait(false);
            throw;
        }
    }

    public async Task PublishAsync(MqttMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        await WriteAsync(PublishPacket(message), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Says goodbye (so the broker doesn't publish the will) and closes.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (!_closed.Task.IsCompleted)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await WriteAsync([Disconnect, 0], timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
            {
                // Already gone.
            }
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        await DisposeQuietlyAsync(_stream, _tcp).ConfigureAwait(false);
        _closed.TrySetResult();
        _stop.Dispose();
        _write.Dispose();
    }

    private void Run()
    {
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(KeepAliveLoopAsync);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                if (await ReadPacketAsync(_stream, _stop.Token).ConfigureAwait(false) is not { } packet)
                {
                    break;
                }

                // Only PINGRESP is expected, since a publisher subscribes to nothing; anything else is ignored but
                // still shows the broker is there.
                Interlocked.Exchange(ref _lastReceived, Environment.TickCount64);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException or MqttException)
        {
            // The connection ended.
        }

        Close();
    }

    private async Task KeepAliveLoopAsync()
    {
        if (_keepAlive <= TimeSpan.Zero)
        {
            return;
        }

        var step = TimeSpan.FromMilliseconds(Math.Max(200, _keepAlive.TotalMilliseconds / 4));
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(step, _stop.Token).ConfigureAwait(false);
                var now = Environment.TickCount64;

                // The broker drops a client silent for 1.5 keep-alives; drop the broker silent for that long too.
                if (now - Interlocked.Read(ref _lastReceived) > _keepAlive.TotalMilliseconds * 1.5
                    && now - Interlocked.Read(ref _lastSent) < _keepAlive.TotalMilliseconds)
                {
                    break;
                }

                if (now - Interlocked.Read(ref _lastSent) >= _keepAlive.TotalMilliseconds / 2)
                {
                    await WriteAsync([PingReq, 0], _stop.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
        {
            // The connection ended.
        }

        Close();
    }

    private void Close()
    {
        if (_closed.TrySetResult())
        {
            try
            {
                _tcp.Close();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task WriteAsync(byte[] packet, CancellationToken cancellationToken)
    {
        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastSent, Environment.TickCount64);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            Close();
            throw;
        }
        finally
        {
            _write.Release();
        }
    }

    private static async ValueTask DisposeQuietlyAsync(Stream? stream, TcpClient tcp)
    {
        try
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
        }

        tcp.Dispose();
    }

    internal static string RefusalText(int code) => code switch
    {
        1 => "The broker doesn't speak MQTT 3.1.1.",
        2 => "The broker refused the client id.",
        3 => "The broker is unavailable.",
        4 => "The broker refused the user name or password.",
        5 => "The broker refused the login: not authorized.",
        _ => $"The broker refused the connection (code {code}).",
    };

    #region Packets

    internal static byte[] ConnectPacket(MqttConnectOptions options)
    {
        var body = new List<byte>();
        AddString(body, "MQTT");
        body.Add(4); // 3.1.1
        byte flags = 0x02; // clean session
        if (options.Will is { } will)
        {
            flags |= 0x04;
            if (will.Retain)
            {
                flags |= 0x20;
            }
        }

        if (!string.IsNullOrEmpty(options.Username))
        {
            flags |= 0x80;
            if (options.Password is not null)
            {
                flags |= 0x40;
            }
        }

        body.Add(flags);
        var keepAlive = (ushort)Math.Clamp(options.KeepAlive.TotalSeconds, 0, ushort.MaxValue);
        body.Add((byte)(keepAlive >> 8));
        body.Add((byte)keepAlive);
        AddString(body, options.ClientId);
        if (options.Will is { } w)
        {
            AddString(body, CheckTopic(w.Topic));
            AddBytes(body, w.Payload);
        }

        if (!string.IsNullOrEmpty(options.Username))
        {
            AddString(body, options.Username);
            if (options.Password is not null)
            {
                AddBytes(body, Encoding.UTF8.GetBytes(options.Password));
            }
        }

        return Frame(Connect, body);
    }

    internal static byte[] PublishPacket(MqttMessage message)
    {
        var body = new List<byte>(message.Topic.Length + message.Payload.Length + 2);
        AddString(body, CheckTopic(message.Topic));
        body.AddRange(message.Payload);
        return Frame((byte)(Publish | (message.Retain ? 1 : 0)), body);
    }

    /// <summary>A topic to publish to: not empty, no wildcards or NUL, at most 65535 bytes.</summary>
    internal static string CheckTopic(string topic)
    {
        if (string.IsNullOrEmpty(topic) || topic.AsSpan().IndexOfAny("+#\0") >= 0 || Encoding.UTF8.GetByteCount(topic) > ushort.MaxValue)
        {
            throw new ArgumentException($"Not a topic to publish to: '{topic}'.", nameof(topic));
        }

        return topic;
    }

    private static void AddString(List<byte> body, string text) => AddBytes(body, Encoding.UTF8.GetBytes(text));

    private static void AddBytes(List<byte> body, byte[] bytes)
    {
        if (bytes.Length > ushort.MaxValue)
        {
            throw new ArgumentException("Too long for MQTT.", nameof(bytes));
        }

        body.Add((byte)(bytes.Length >> 8));
        body.Add((byte)bytes.Length);
        body.AddRange(bytes);
    }

    private static byte[] Frame(byte header, List<byte> body)
    {
        if (body.Count > 268_435_455)
        {
            throw new ArgumentException("Too long for MQTT.", nameof(body));
        }

        var packet = new List<byte>(body.Count + 5) { header };
        var length = body.Count;
        do
        {
            var digit = (byte)(length % 128);
            length /= 128;
            packet.Add(length > 0 ? (byte)(digit | 0x80) : digit);
        }
        while (length > 0);

        packet.AddRange(body);
        return [.. packet];
    }

    /// <summary>One packet: its first byte and its body; null at the end of the stream.</summary>
    internal static async Task<(byte Type, byte[] Body)?> ReadPacketAsync(Stream stream, CancellationToken cancellationToken)
    {
        var one = new byte[1];
        if (await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 0)
        {
            return null;
        }

        var type = one[0];
        var length = 0;
        for (var shift = 0; ; shift += 7)
        {
            if (shift > 21)
            {
                throw new MqttException("A packet with a broken length.");
            }

            await stream.ReadExactlyAsync(one, cancellationToken).ConfigureAwait(false);
            length |= (one[0] & 0x7F) << shift;
            if ((one[0] & 0x80) == 0)
            {
                break;
            }
        }

        // A publisher receives only short packets; anything big is a broker sending what wasn't asked for.
        if (length > 1 << 20)
        {
            throw new MqttException("A packet too big for what was asked.");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        return (type, body);
    }

    #endregion
}
