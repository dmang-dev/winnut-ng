using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace NutSharp;

/// <summary>
/// One connection to a NUT server (upsd). Thread-safe: commands from several callers are sent one at a time.
/// After a timeout or I/O error the connection is marked broken and every later call throws; dispose it and
/// connect again. Disposing while a command is running makes that command throw an <see cref="IOException"/>.
/// </summary>
public sealed class NutClient : IAsyncDisposable, IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly TcpClient _tcp;

    // Never disposed: a command that is still running when the client is disposed must be able to release it.
    // A SemaphoreSlim whose wait handle is never used holds nothing that needs disposing.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Cancelled by Dispose, so that a command waiting for the gate or for a reply stops at once. Not disposed itself:
    // a caller racing with Dispose may still be linking to its token, and without a timer it holds nothing.
    private readonly CancellationTokenSource _closing = new();
    private Stream _stream;
    private LineReader _reader;
    private StreamWriter _writer;
    private volatile bool _faulted;
    private volatile bool _disposed;
    private int _streamsDisposed;

    private NutClient(TcpClient tcp, NutClientOptions options)
    {
        _tcp = tcp;
        Options = options;
        (_stream, _reader, _writer) = CreateStreams(tcp.GetStream());
    }

    /// <summary>The options this client connected with.</summary>
    public NutClientOptions Options { get; }

    /// <summary>False once the client is disposed, a command has timed out or failed on the wire, or the server closed the connection.</summary>
    public bool IsConnected => !_disposed && !_faulted && _tcp.Connected;

    /// <summary>Whether STARTTLS succeeded on this connection.</summary>
    public bool IsEncrypted { get; private set; }

    /// <summary>SHA-256 thumbprint of the server certificate after STARTTLS, for display or pinning.</summary>
    public string? ServerCertificateSha256 { get; private set; }

    /// <summary>
    /// Connects to upsd and, when <see cref="NutClientOptions.Tls"/> asks for it, starts TLS and checks the certificate.
    /// </summary>
    /// <exception cref="TimeoutException">The server did not accept the connection within <see cref="NutClientOptions.ConnectTimeout"/>.</exception>
    /// <exception cref="System.Net.Sockets.SocketException">The connection was refused or the host could not be found.</exception>
    /// <exception cref="NutException">STARTTLS was required and the server refused it.</exception>
    /// <exception cref="System.Security.Authentication.AuthenticationException">The certificate was not accepted.</exception>
    public static async Task<NutClient> ConnectAsync(NutClientOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);

        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(options.ConnectTimeout);
                try
                {
                    await tcp.ConnectAsync(options.Host, options.Port, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"Timed out connecting to {options.Host}:{options.Port}.");
                }
            }

            var client = new NutClient(tcp, options);
            if (options.Tls == NutTlsMode.Required)
            {
                try
                {
                    await client.StartTlsAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }

            return client;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    #region Commands

    /// <summary><c>VER</c>: the server's banner, e.g. "Network UPS Tools upsd 2.8.2 - https://www.networkupstools.org/".</summary>
    public async Task<string> GetServerVersionAsync(CancellationToken cancellationToken = default) =>
        (await SendAsync("VER", isList: false, cancellationToken).ConfigureAwait(false)).Line;

    /// <summary><c>NETVER</c>: the network protocol version, e.g. "1.3".</summary>
    public async Task<string> GetProtocolVersionAsync(CancellationToken cancellationToken = default) =>
        (await SendAsync("NETVER", isList: false, cancellationToken).ConfigureAwait(false)).Line;

    /// <summary><c>LIST UPS</c>: the UPSes this server knows, with their descriptions.</summary>
    public async Task<IReadOnlyList<UpsDevice>> ListUpsAsync(CancellationToken cancellationToken = default)
    {
        var reply = await SendAsync("LIST UPS", isList: true, cancellationToken).ConfigureAwait(false);
        return reply.Items
            .Where(t => t.Count >= 2 && t[0] == "UPS")
            .Select(t => new UpsDevice(t[1], t.Count > 2 ? t[2] : string.Empty))
            .ToList();
    }

    /// <summary><c>LIST VAR</c>: every variable of the UPS and its value, such as <c>battery.charge</c> = <c>100</c>.</summary>
    public Task<IReadOnlyDictionary<string, string>> ListVariablesAsync(string ups, CancellationToken cancellationToken = default) =>
        ListNameValuesAsync("LIST VAR", "VAR", ups, cancellationToken);

    /// <summary><c>LIST RW</c>: the variables that can be set, and their values.</summary>
    public Task<IReadOnlyDictionary<string, string>> ListWritableVariablesAsync(string ups, CancellationToken cancellationToken = default) =>
        ListNameValuesAsync("LIST RW", "RW", ups, cancellationToken);

    /// <summary><c>LIST CMD</c>: the instant commands the UPS supports, such as <c>test.battery.start</c>.</summary>
    public async Task<IReadOnlyList<UpsCommand>> ListCommandsAsync(string ups, CancellationToken cancellationToken = default)
    {
        var reply = await SendAsync(NutTokenizer.BuildCommand("LIST CMD", ups), isList: true, cancellationToken).ConfigureAwait(false);
        return reply.Items.Where(t => t.Count >= 3 && t[0] == "CMD").Select(t => new UpsCommand(t[2])).ToList();
    }

    /// <summary><c>LIST CLIENT</c>: addresses of clients logged in to this UPS.</summary>
    public async Task<IReadOnlyList<string>> ListClientsAsync(string ups, CancellationToken cancellationToken = default)
    {
        var reply = await SendAsync(NutTokenizer.BuildCommand("LIST CLIENT", ups), isList: true, cancellationToken).ConfigureAwait(false);
        return reply.Items.Where(t => t.Count >= 3 && t[0] == "CLIENT").Select(t => t[2]).ToList();
    }

    /// <summary><c>GET VAR</c>: one variable's value.</summary>
    public async Task<string> GetVariableAsync(string ups, string variable, CancellationToken cancellationToken = default) =>
        (await ExpectAsync(NutTokenizer.BuildCommand("GET VAR", ups, variable), "VAR", 4, cancellationToken).ConfigureAwait(false))[3];

    /// <summary><c>GET DESC</c>: what a variable means, in English.</summary>
    public async Task<string> GetVariableDescriptionAsync(string ups, string variable, CancellationToken cancellationToken = default) =>
        (await ExpectAsync(NutTokenizer.BuildCommand("GET DESC", ups, variable), "DESC", 4, cancellationToken).ConfigureAwait(false))[3];

    /// <summary><c>GET CMDDESC</c>: what an instant command does, in English.</summary>
    public async Task<string> GetCommandDescriptionAsync(string ups, string command, CancellationToken cancellationToken = default) =>
        (await ExpectAsync(NutTokenizer.BuildCommand("GET CMDDESC", ups, command), "CMDDESC", 4, cancellationToken).ConfigureAwait(false))[3];

    /// <summary><c>GET UPSDESC</c>: the description set in <c>ups.conf</c>.</summary>
    public async Task<string> GetUpsDescriptionAsync(string ups, CancellationToken cancellationToken = default) =>
        (await ExpectAsync(NutTokenizer.BuildCommand("GET UPSDESC", ups), "UPSDESC", 3, cancellationToken).ConfigureAwait(false))[2];

    /// <summary><c>GET NUMLOGINS</c>: how many clients have sent <c>LOGIN</c> for this UPS.</summary>
    public async Task<int> GetNumLoginsAsync(string ups, CancellationToken cancellationToken = default)
    {
        var command = NutTokenizer.BuildCommand("GET NUMLOGINS", ups);
        var tokens = await ExpectAsync(command, "NUMLOGINS", 3, cancellationToken).ConfigureAwait(false);
        return int.TryParse(tokens[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)
            ? n
            : throw new NutException(NutErrorCode.ProtocolViolation, command, string.Join(' ', tokens));
    }

    /// <summary>Sends <c>USERNAME</c> and, if given, <c>PASSWORD</c>.</summary>
    public async Task AuthenticateAsync(string username, string? password, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(username);
        await ExpectAsync(NutTokenizer.BuildCommand("USERNAME", username), "OK", 1, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(password))
        {
            await ExpectAsync(NutTokenizer.BuildCommand("PASSWORD", password), "OK", 1, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <c>LOGIN</c>: registers this client as powered by the UPS, so the primary upsmon waits for it during a
    /// forced shutdown. Requires <see cref="AuthenticateAsync"/> first.
    /// </summary>
    public Task LoginAsync(string ups, CancellationToken cancellationToken = default) =>
        ExpectAsync(NutTokenizer.BuildCommand("LOGIN", ups), "OK", 1, cancellationToken);

    /// <summary><c>GET TYPE</c>: whether the variable can be set, and what kind of value it takes.</summary>
    public async Task<VariableType> GetVariableTypeAsync(string ups, string variable, CancellationToken cancellationToken = default) =>
        VariableType.Parse((await ExpectAsync(NutTokenizer.BuildCommand("GET TYPE", ups, variable), "TYPE", 3, cancellationToken)
            .ConfigureAwait(false)).Skip(3));

    /// <summary><c>LIST ENUM</c>: the values an <see cref="VariableKind.Choice"/> variable accepts.</summary>
    public async Task<IReadOnlyList<string>> ListEnumAsync(string ups, string variable, CancellationToken cancellationToken = default)
    {
        var reply = await SendAsync(NutTokenizer.BuildCommand("LIST ENUM", ups, variable), isList: true, cancellationToken).ConfigureAwait(false);
        return reply.Items.Where(t => t.Count >= 4 && t[0] == "ENUM").Select(t => t[3]).ToList();
    }

    /// <summary><c>LIST RANGE</c>: the ranges a <see cref="VariableKind.Range"/> variable accepts.</summary>
    public async Task<IReadOnlyList<ValueRange>> ListRangesAsync(string ups, string variable, CancellationToken cancellationToken = default)
    {
        var reply = await SendAsync(NutTokenizer.BuildCommand("LIST RANGE", ups, variable), isList: true, cancellationToken).ConfigureAwait(false);
        return reply.Items.Where(t => t.Count >= 5 && t[0] == "RANGE").Select(t => new ValueRange(t[3], t[4])).ToList();
    }

    /// <summary>
    /// <c>SET TRACKING ON</c> or <c>OFF</c> (NUT 2.8.0 and later, after <see cref="AuthenticateAsync"/>). With tracking
    /// on, <see cref="SetVariableAsync"/> and <see cref="RunCommandAsync"/> return an id for
    /// <see cref="GetTrackingStatusAsync"/>. False when the server can't track, or not for this client.
    /// </summary>
    public async Task<bool> SetTrackingAsync(bool on, CancellationToken cancellationToken = default)
    {
        try
        {
            await ExpectAsync(NutTokenizer.BuildCommand("SET TRACKING", on ? "ON" : "OFF"), "OK", 1, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (NutException ex) when (ex.Code is NutErrorCode.InvalidArgument or NutErrorCode.UnknownCommand or NutErrorCode.FeatureNotSupported
                                          or NutErrorCode.FeatureNotConfigured or NutErrorCode.UsernameRequired or NutErrorCode.PasswordRequired
                                          or NutErrorCode.AccessDenied)
        {
            return false;
        }
    }

    /// <summary><c>GET TRACKING &lt;id&gt;</c>: whether the driver has carried out a tracked SET or INSTCMD.</summary>
    public async Task<TrackingStatus> GetTrackingStatusAsync(string id, CancellationToken cancellationToken = default)
    {
        var command = NutTokenizer.BuildCommand("GET TRACKING", id);
        try
        {
            var line = (await SendAsync(command, isList: false, cancellationToken).ConfigureAwait(false)).Line;
            return line switch
            {
                "PENDING" => TrackingStatus.Pending,
                "SUCCESS" => TrackingStatus.Success,
                _ => throw new NutException(NutErrorCode.ProtocolViolation, command, line),
            };
        }
        catch (NutException ex) when (ex.Code != NutErrorCode.ProtocolViolation)
        {
            return ex.Response == "ERR FAILED" ? TrackingStatus.Failed : TrackingStatus.Unknown;
        }
    }

    /// <summary><c>SET VAR</c>. Returns the tracking id if tracking is on (<see cref="SetTrackingAsync"/>), otherwise null.</summary>
    public async Task<string?> SetVariableAsync(string ups, string variable, string value, CancellationToken cancellationToken = default) =>
        TrackingId(await ExpectAsync(NutTokenizer.BuildCommand("SET VAR", ups, variable, value), "OK", 1, cancellationToken).ConfigureAwait(false));

    /// <summary><c>INSTCMD</c>, with an optional parameter. Returns the tracking id if tracking is on, otherwise null.</summary>
    public async Task<string?> RunCommandAsync(string ups, string command, string? value = null, CancellationToken cancellationToken = default) =>
        TrackingId(await ExpectAsync(
            value is null ? NutTokenizer.BuildCommand("INSTCMD", ups, command) : NutTokenizer.BuildCommand("INSTCMD", ups, command, value),
            "OK",
            1,
            cancellationToken).ConfigureAwait(false));

    private static string? TrackingId(IReadOnlyList<string> tokens) =>
        tokens.Count >= 3 && tokens[1] == "TRACKING" ? tokens[2] : null;

    /// <summary><c>LOGOUT</c>: asks the server to close the connection. Dispose the client afterwards.</summary>
    public Task LogoutAsync(CancellationToken cancellationToken = default) =>
        ExpectAsync("LOGOUT", "OK", 1, cancellationToken);

    #endregion

    #region Transport

    private async Task StartTlsAsync(CancellationToken cancellationToken)
    {
        await EnterAsync("STARTTLS", cancellationToken).ConfigureAwait(false);
        try
        {
            var reply = await SendCoreAsync("STARTTLS", isList: false, cancellationToken).ConfigureAwait(false);
            if (!reply.Line.StartsWith("OK STARTTLS", StringComparison.Ordinal))
            {
                throw new NutException(NutErrorCode.ProtocolViolation, "STARTTLS", reply.Line);
            }

            var ssl = new SslStream(_stream, leaveInnerStreamOpen: false, ValidateServerCertificate);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Options.CommandTimeout);
            try
            {
                await ssl.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions { TargetHost = Options.TlsServerName ?? Options.Host },
                    timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                _faulted = true;
                await ssl.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            ServerCertificateSha256 = ssl.RemoteCertificate?.GetCertHashString(HashAlgorithmName.SHA256);
            (_stream, _reader, _writer) = CreateStreams(ssl);
            IsEncrypted = true;
        }
        finally
        {
            Exit();
        }
    }

    private bool ValidateServerCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
        IsCertificateAcceptable(
            errors,
            certificate?.GetCertHashString(HashAlgorithmName.SHA256),
            Options.PinnedCertificateSha256,
            Options.AllowUntrustedCertificate);

    /// <summary>
    /// The certificate policy. A pin, when set, is the only thing that counts: the certificate must match it, even if
    /// it would pass normal validation and even if untrusted certificates are allowed. Without a pin, the certificate
    /// must pass normal validation unless <paramref name="allowUntrusted"/> is set.
    /// </summary>
    internal static bool IsCertificateAcceptable(SslPolicyErrors errors, string? certificateSha256, string? pinnedSha256, bool allowUntrusted)
    {
        if (string.IsNullOrWhiteSpace(certificateSha256))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(pinnedSha256))
        {
            var pin = pinnedSha256.Replace(":", string.Empty, StringComparison.Ordinal)
                .Replace(" ", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal);
            return string.Equals(pin, certificateSha256, StringComparison.OrdinalIgnoreCase);
        }

        return errors == SslPolicyErrors.None || allowUntrusted;
    }

    private async Task<IReadOnlyDictionary<string, string>> ListNameValuesAsync(
        string verb, string keyword, string ups, CancellationToken cancellationToken)
    {
        var reply = await SendAsync(NutTokenizer.BuildCommand(verb, ups), isList: true, cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in reply.Items)
        {
            if (t.Count >= 4 && t[0] == keyword)
            {
                result[t[2]] = t[3];
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<string>> ExpectAsync(string command, string keyword, int minTokens, CancellationToken cancellationToken)
    {
        var reply = await SendAsync(command, isList: false, cancellationToken).ConfigureAwait(false);
        var tokens = NutTokenizer.Tokenize(reply.Line);
        if (tokens.Count < minTokens || tokens[0] != keyword)
        {
            throw new NutException(NutErrorCode.ProtocolViolation, command, reply.Line);
        }

        return tokens;
    }

    private async Task<Reply> SendAsync(string command, bool isList, CancellationToken cancellationToken)
    {
        await EnterAsync(command, cancellationToken).ConfigureAwait(false);
        try
        {
            return await SendCoreAsync(command, isList, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// Waits for this caller's turn to use the connection, for at most <see cref="NutClientOptions.CommandTimeout"/>.
    /// Running out of time here only means other commands are queued, so the connection is not marked broken.
    /// </summary>
    private async Task EnterAsync(string command, CancellationToken cancellationToken)
    {
        ThrowIfUnusable();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
        timeout.CancelAfter(Options.CommandTimeout);
        try
        {
            await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (_disposed)
            {
                throw Closed(null);
            }

            throw new TimeoutException(
                $"'{NutException.Redact(command)}' waited more than {Options.CommandTimeout.TotalSeconds:0.#} s for earlier commands to finish.");
        }

        // Dispose may have come while this caller waited, and a command ending because of it may have let the gate go
        // before this wait saw the cancellation.
        if (_disposed)
        {
            Exit();
            throw Closed(null);
        }
    }

    private void Exit()
    {
        // Dispose leaves the streams to whoever holds the gate, so they are never closed under a running command.
        if (_disposed)
        {
            DisposeStreams();
        }

        _gate.Release();
    }

    /// <summary>Writes one command and reads its reply. The caller must hold <see cref="_gate"/>.</summary>
    private async Task<Reply> SendCoreAsync(string command, bool isList, CancellationToken cancellationToken)
    {
        // This command was already under way: report a Dispose from another thread as a closed connection.
        if (_disposed)
        {
            throw Closed(null);
        }

        ThrowIfUnusable();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
        timeout.CancelAfter(Options.CommandTimeout);
        try
        {
            await _writer.WriteLineAsync(command.AsMemory(), timeout.Token).ConfigureAwait(false);
            await _writer.FlushAsync(timeout.Token).ConfigureAwait(false);

            var first = await ReadLineCoreAsync(timeout.Token).ConfigureAwait(false);
            if (first == "ERR" || first.StartsWith("ERR ", StringComparison.Ordinal))
            {
                var tokens = NutTokenizer.Tokenize(first);
                throw new NutException(NutException.ParseCode(tokens.Count > 1 ? tokens[1] : string.Empty), command, first);
            }

            if (!isList)
            {
                return new Reply(first, []);
            }

            if (!first.StartsWith("BEGIN ", StringComparison.Ordinal))
            {
                throw new NutException(NutErrorCode.ProtocolViolation, command, first);
            }

            var items = new List<IReadOnlyList<string>>();
            while (true)
            {
                var line = await ReadLineCoreAsync(timeout.Token).ConfigureAwait(false);
                if (line.StartsWith("END ", StringComparison.Ordinal))
                {
                    return new Reply(first, items);
                }

                if (items.Count >= Options.MaxListItems)
                {
                    throw new NutException(NutErrorCode.ProtocolViolation, command, $"more than {Options.MaxListItems} items in the list");
                }

                items.Add(NutTokenizer.Tokenize(line));
            }
        }
        catch (Exception ex) when (_disposed && ex is not NutException { Code: not NutErrorCode.ProtocolViolation })
        {
            // Dispose closed the socket under this command.
            _faulted = true;
            throw Closed(ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _faulted = true;
            throw new TimeoutException(
                $"upsd did not answer '{NutException.Redact(command)}' within {Options.CommandTimeout.TotalSeconds:0.#} s.");
        }
        catch (NutException ex) when (ex.Code != NutErrorCode.ProtocolViolation)
        {
            // A normal ERR reply; the connection is still in sync.
            throw;
        }
        catch
        {
            // I/O failure, protocol desync, or the caller cancelled mid-reply: the stream state is unknown.
            _faulted = true;
            throw;
        }

        async Task<string> ReadLineCoreAsync(CancellationToken ct) =>
            await _reader.ReadLineAsync(Options.MaxLineLength, ct).ConfigureAwait(false) switch
            {
                LineReader.Result.Line(var text) => text,
                LineReader.Result.TooLong => throw new NutException(
                    NutErrorCode.ProtocolViolation, command, $"a line longer than {Options.MaxLineLength} characters"),
                _ => throw new EndOfStreamException("upsd closed the connection."),
            };
    }

    private static IOException Closed(Exception? inner) => new("The connection to upsd was closed.", inner);

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted)
        {
            throw new IOException("The connection to upsd is broken. Connect again.");
        }
    }

    // The reader and writer hold only buffers (leaveOpen), so closing the stream is all the cleanup they need.
    private static (Stream, LineReader, StreamWriter) CreateStreams(Stream stream) =>
        (stream,
         new LineReader(new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true)),
         new StreamWriter(stream, Utf8, bufferSize: 1024, leaveOpen: true) { NewLine = "\n", AutoFlush = false });

    #endregion

    /// <summary>Says LOGOUT if the connection is healthy, then closes it.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (IsConnected)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await LogoutAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or NutException or OperationCanceledException or SocketException)
            {
                // Best effort only.
            }
        }

        Dispose();
    }

    /// <summary>
    /// Closes the connection. Safe to call while another thread runs a command: that command fails with an
    /// <see cref="IOException"/>, and the streams are closed once it has let go of them.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _closing.Cancel();

        // Closing the socket ends a read in progress; the TLS stream on top is closed by whoever holds the gate.
        _tcp.Dispose();
        if (_gate.Wait(0))
        {
            Exit();
        }
    }

    private void DisposeStreams()
    {
        if (Interlocked.Exchange(ref _streamsDisposed, 1) == 0)
        {
            _stream.Dispose();
        }
    }

    private sealed record Reply(string Line, IReadOnlyList<IReadOnlyList<string>> Items);
}
