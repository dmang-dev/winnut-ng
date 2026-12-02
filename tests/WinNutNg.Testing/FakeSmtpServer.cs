using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace WinNutNg.Testing;

/// <summary>One message as the fake server received it, with the headers and body decoded enough to check.</summary>
public sealed partial record ReceivedMail(string From, IReadOnlyList<string> To, string Data, bool OverTls, string? User)
{
    public string Header(string name)
    {
        var match = Regex.Match(HeaderBlock, $@"^{Regex.Escape(name)}:[ \t]*(.*(?:\r\n[ \t].*)*)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        return match.Success ? DecodeWords(match.Groups[1].Value.Replace("\r\n", string.Empty, StringComparison.Ordinal)) : string.Empty;
    }

    public string Subject => Header("Subject");

    public string Body
    {
        get
        {
            var raw = Data[(HeaderBlock.Length + 4)..];
            var encoding = Header("Content-Transfer-Encoding").Trim().ToLowerInvariant();
            var text = encoding switch
            {
                "base64" => Encoding.UTF8.GetString(Convert.FromBase64String(raw.Replace("\r\n", string.Empty, StringComparison.Ordinal))),
                "quoted-printable" => QuotedPrintable(raw),
                _ => raw,
            };
            return text.TrimEnd('\r', '\n');
        }
    }

    private string HeaderBlock => Data[..Math.Max(0, Data.IndexOf("\r\n\r\n", StringComparison.Ordinal))];

    private static string DecodeWords(string value) => EncodedWord().Replace(value, m => m.Groups[2].Value.Equals("B", StringComparison.OrdinalIgnoreCase)
        ? Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[3].Value))
        : QuotedPrintable(m.Groups[3].Value.Replace('_', ' ')));

    private static string QuotedPrintable(string text)
    {
        var bytes = new List<byte>();
        var source = text.Replace("=\r\n", string.Empty, StringComparison.Ordinal);
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] == '=' && i + 2 < source.Length)
            {
                bytes.Add(Convert.ToByte(source.Substring(i + 1, 2), 16));
                i += 2;
            }
            else
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(source[i].ToString()));
            }
        }

        return Encoding.UTF8.GetString([.. bytes]);
    }

    [GeneratedRegex(@"=\?([^?]+)\?([BbQq])\?([^?]*)\?=\s*")]
    private static partial Regex EncodedWord();
}

/// <summary>
/// A minimal SMTP server for tests: EHLO, STARTTLS, AUTH LOGIN and PLAIN, MAIL, RCPT, DATA, RSET, NOOP and QUIT, with
/// fault injection. Written independently of <c>SmtpClient</c> so the two check each other.
/// </summary>
public sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentBag<TcpClient> _clients = [];
    private Task? _acceptLoop;
    private int _transientFailures;
    private int _connections;
    private int _deferred;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>When set, sending needs this user name and password.</summary>
    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>When set, STARTTLS is offered with this certificate.</summary>
    public X509Certificate2? Certificate { get; set; }

    /// <summary>Recipients answered with 550.</summary>
    public HashSet<string> UnknownRecipients { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Answer this many messages with 451 at the end of DATA before accepting.</summary>
    public int TransientFailures
    {
        get => Volatile.Read(ref _transientFailures);
        set => Volatile.Write(ref _transientFailures, value);
    }

    /// <summary>Accept connections but never greet.</summary>
    public bool Silent { get; set; }

    public ConcurrentQueue<ReceivedMail> Messages { get; } = new();

    public int ConnectionCount => Volatile.Read(ref _connections);

    /// <summary>Messages answered with 451 so far.</summary>
    public int Deferred => Volatile.Read(ref _deferred);

    public void Start()
    {
        _listener.Start();
        _acceptLoop = AcceptLoopAsync(_shutdown.Token);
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
                continue;
            }

            Interlocked.Increment(ref _connections);
            _clients.Add(client);
            _ = ServeAsync(client, ct);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        Stream stream = client.GetStream();
        try
        {
            if (Silent)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            var (reader, writer) = Open(stream);
            await writer.WriteLineAsync("220 fake.test ESMTP ready");
            var tls = false;
            string? user = null;
            string? from = null;
            var to = new List<string>();
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                var verb = line.Split(' ', 2)[0].ToUpperInvariant();
                var argument = line.Length > verb.Length ? line[(verb.Length + 1)..] : string.Empty;
                switch (verb)
                {
                    case "EHLO" or "HELO":
                        var lines = new List<string> { "fake.test" };
                        if (Certificate is not null && !tls)
                        {
                            lines.Add("STARTTLS");
                        }

                        if (Username is not null)
                        {
                            lines.Add("AUTH LOGIN PLAIN");
                        }

                        lines.Add("8BITMIME");
                        for (var i = 0; i < lines.Count; i++)
                        {
                            await writer.WriteLineAsync($"250{(i < lines.Count - 1 ? '-' : ' ')}{lines[i]}");
                        }

                        break;
                    case "STARTTLS" when Certificate is not null && !tls:
                        await writer.WriteLineAsync("220 2.0.0 Ready to start TLS");
                        var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                        await ssl.AuthenticateAsServerAsync(Certificate);
                        stream = ssl;
                        (reader, writer) = Open(stream);
                        tls = true;
                        user = null;
                        break;
                    case "AUTH":
                        user = await AuthenticateAsync(argument, reader, writer, ct);
                        break;
                    case "MAIL":
                        if (Username is not null && user is null)
                        {
                            await writer.WriteLineAsync("530 5.7.0 Authentication required");
                            break;
                        }

                        from = Address(argument);
                        to.Clear();
                        await writer.WriteLineAsync("250 2.1.0 OK");
                        break;
                    case "RCPT":
                        var recipient = Address(argument);
                        if (UnknownRecipients.Contains(recipient))
                        {
                            await writer.WriteLineAsync("550 5.1.1 No such user here");
                            break;
                        }

                        to.Add(recipient);
                        await writer.WriteLineAsync("250 2.1.5 OK");
                        break;
                    case "DATA":
                        await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>");
                        var data = new StringBuilder();
                        while (await reader.ReadLineAsync(ct) is { } dataLine && dataLine != ".")
                        {
                            data.Append(dataLine.StartsWith("..", StringComparison.Ordinal) ? dataLine[1..] : dataLine).Append("\r\n");
                        }

                        if (Interlocked.Decrement(ref _transientFailures) >= 0)
                        {
                            Interlocked.Increment(ref _deferred);
                            await writer.WriteLineAsync("451 4.3.0 Try again later");
                            break;
                        }

                        Interlocked.Exchange(ref _transientFailures, 0);
                        Messages.Enqueue(new ReceivedMail(from ?? string.Empty, [.. to], data.ToString(), tls, user));
                        await writer.WriteLineAsync("250 2.0.0 Queued");
                        break;
                    case "RSET" or "NOOP":
                        await writer.WriteLineAsync("250 2.0.0 OK");
                        break;
                    case "QUIT":
                        await writer.WriteLineAsync("221 2.0.0 Bye");
                        return;
                    default:
                        await writer.WriteLineAsync("502 5.5.2 Command not recognized");
                        break;
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            await stream.DisposeAsync();
        }
    }

    private async Task<string?> AuthenticateAsync(string argument, StreamReader reader, StreamWriter writer, CancellationToken ct)
    {
        var parts = argument.Split(' ', 2);
        string? user;
        string? password;
        if (parts[0].Equals("PLAIN", StringComparison.OrdinalIgnoreCase))
        {
            var response = parts.Length > 1 ? parts[1] : await Prompt(string.Empty);
            var fields = Encoding.UTF8.GetString(Convert.FromBase64String(response)).Split('\0');
            (user, password) = (fields.ElementAtOrDefault(1), fields.ElementAtOrDefault(2));
        }
        else if (parts[0].Equals("LOGIN", StringComparison.OrdinalIgnoreCase))
        {
            user = Decode(parts.Length > 1 ? parts[1] : await Prompt("Username:"));
            password = Decode(await Prompt("Password:"));
        }
        else
        {
            await writer.WriteLineAsync("504 5.5.4 Unrecognized authentication type");
            return null;
        }

        if (user == Username && password == Password)
        {
            await writer.WriteLineAsync("235 2.7.0 Authentication successful");
            return user;
        }

        await writer.WriteLineAsync("535 5.7.8 Authentication credentials invalid");
        return null;

        async Task<string> Prompt(string text)
        {
            await writer.WriteLineAsync("334 " + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
            return await reader.ReadLineAsync(ct) ?? string.Empty;
        }

        static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
    }

    private static string Address(string argument)
    {
        var start = argument.IndexOf('<', StringComparison.Ordinal);
        var end = argument.IndexOf('>', StringComparison.Ordinal);
        return start >= 0 && end > start ? argument[(start + 1)..end] : argument;
    }

    private static (StreamReader, StreamWriter) Open(Stream stream) =>
        (new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true),
            new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true });

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        _listener.Stop();
        foreach (var client in _clients)
        {
            client.Dispose();
        }

        if (_acceptLoop is not null)
        {
            await _acceptLoop;
        }

        _shutdown.Dispose();
    }
}
