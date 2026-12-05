using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace WinNutNg.Testing;

/// <summary>One CONNECT as the broker saw it.</summary>
public sealed record MqttConnectSeen(string ClientId, string? Username, string? Password, string? WillTopic, string? WillPayload,
    bool WillRetain, int KeepAliveSeconds);

/// <summary>One PUBLISH as the broker received it.</summary>
public sealed record MqttPublishSeen(string Topic, string Payload, bool Retain);

/// <summary>
/// An in-process MQTT 3.1.1 broker for tests, enough for a publisher: CONNECT with a login and a will, PUBLISH (QoS 0),
/// PINGREQ and DISCONNECT. Keeps the retained messages, and publishes the will when a client drops without a
/// DISCONNECT, as a real broker does.
/// </summary>
public sealed class FakeMqttBroker : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, TcpClient> _clients = new();
    private int _nextClient;
    private Task? _accept;

    public FakeMqttBroker(int port = 0) => _listener = new TcpListener(IPAddress.Loopback, port);

    /// <summary>Called with each message as it arrives (FakeUpsd prints them).</summary>
    public Action<MqttPublishSeen>? OnPublish { get; set; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>When set, a CONNECT must carry this login, or is refused with code 4.</summary>
    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>Serve TLS with this certificate.</summary>
    public X509Certificate2? Certificate { get; set; }

    /// <summary>Answer PINGREQ: off, to play a broker that has gone silent.</summary>
    public bool AnswerPings { get; set; } = true;

    public ConcurrentQueue<MqttConnectSeen> Connects { get; } = new();

    public ConcurrentQueue<MqttPublishSeen> Published { get; } = new();

    /// <summary>The retained message of each topic, as a new subscriber would get it.</summary>
    public ConcurrentDictionary<string, string> Retained { get; } = new(StringComparer.Ordinal);

    public int Disconnects => Volatile.Read(ref _disconnects);

    public int Pings => Volatile.Read(ref _pings);

    private int _disconnects;
    private int _pings;

    public FakeMqttBroker Start()
    {
        _listener.Start();
        _accept = Task.Run(AcceptLoopAsync);
        return this;
    }

    /// <summary>Closes every client connection without a word, as a broker restart would.</summary>
    public void DropAll()
    {
        foreach (var client in _clients.Values)
        {
            client.Client.Close();
        }
    }

    public string? RetainedOrNull(string topic) => Retained.TryGetValue(topic, out var payload) ? payload : null;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        DropAll();
        if (_accept is not null)
        {
            await _accept.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _listener.Dispose();
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            var id = Interlocked.Increment(ref _nextClient);
            _clients[id] = client;
            _ = Task.Run(async () =>
            {
                try
                {
                    await ServeAsync(client);
                }
                finally
                {
                    _clients.TryRemove(id, out _);
                    client.Dispose();
                }
            });
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        Stream stream = client.GetStream();
        MqttConnectSeen? session = null;
        var clean = false;
        try
        {
            if (Certificate is not null)
            {
                var ssl = new SslStream(stream);
                await ssl.AuthenticateAsServerAsync(Certificate);
                stream = ssl;
            }

            while (true)
            {
                var packet = await ReadPacketAsync(stream);
                if (packet is not { } p)
                {
                    break;
                }

                switch (p.Type & 0xF0)
                {
                    case 0x10:
                        session = ParseConnect(p.Body);
                        Connects.Enqueue(session);
                        var refused = Username is not null && (session.Username != Username || session.Password != Password);
                        await stream.WriteAsync(new byte[] { 0x20, 2, 0, (byte)(refused ? 4 : 0) });
                        if (refused)
                        {
                            return;
                        }

                        break;
                    case 0x30:
                        var length = (p.Body[0] << 8) | p.Body[1];
                        var topic = Encoding.UTF8.GetString(p.Body, 2, length);
                        var payload = Encoding.UTF8.GetString(p.Body, 2 + length, p.Body.Length - 2 - length);
                        Deliver(topic, payload, (p.Type & 1) == 1);
                        break;
                    case 0xC0:
                        Interlocked.Increment(ref _pings);
                        if (AnswerPings)
                        {
                            await stream.WriteAsync(new byte[] { 0xD0, 0 });
                        }

                        break;
                    case 0xE0:
                        clean = true;
                        Interlocked.Increment(ref _disconnects);
                        return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
        {
        }
        finally
        {
            if (!clean && session is { WillTopic: { } willTopic })
            {
                Deliver(willTopic, session.WillPayload ?? string.Empty, session.WillRetain);
            }
        }
    }

    private void Deliver(string topic, string payload, bool retain)
    {
        var seen = new MqttPublishSeen(topic, payload, retain);
        Published.Enqueue(seen);
        OnPublish?.Invoke(seen);
        if (retain)
        {
            if (payload.Length == 0)
            {
                Retained.TryRemove(topic, out _);
            }
            else
            {
                Retained[topic] = payload;
            }
        }
    }

    private static MqttConnectSeen ParseConnect(byte[] body)
    {
        var at = 0;
        string ReadString()
        {
            var length = (body[at] << 8) | body[at + 1];
            var text = Encoding.UTF8.GetString(body, at + 2, length);
            at += 2 + length;
            return text;
        }

        if (ReadString() != "MQTT" || body[at] != 4)
        {
            throw new IOException("Not MQTT 3.1.1");
        }

        var flags = body[at + 1];
        var keepAlive = (body[at + 2] << 8) | body[at + 3];
        at += 4;
        var clientId = ReadString();
        string? willTopic = null, willPayload = null, user = null, pass = null;
        if ((flags & 0x04) != 0)
        {
            willTopic = ReadString();
            willPayload = ReadString();
        }

        if ((flags & 0x80) != 0)
        {
            user = ReadString();
        }

        if ((flags & 0x40) != 0)
        {
            pass = ReadString();
        }

        return new MqttConnectSeen(clientId, user, pass, willTopic, willPayload, (flags & 0x20) != 0, keepAlive);
    }

    private static async Task<(byte Type, byte[] Body)?> ReadPacketAsync(Stream stream)
    {
        var one = new byte[1];
        if (await stream.ReadAsync(one) == 0)
        {
            return null;
        }

        var type = one[0];
        var length = 0;
        for (var shift = 0; ; shift += 7)
        {
            await stream.ReadExactlyAsync(one);
            length |= (one[0] & 0x7F) << shift;
            if ((one[0] & 0x80) == 0)
            {
                break;
            }
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body);
        return (type, body);
    }
}
