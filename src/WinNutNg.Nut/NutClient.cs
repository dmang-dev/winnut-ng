using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace WinNutNg.Nut;

/// <summary>
/// One connection to a NUT server (upsd). Thread-safe: commands from several callers are sent one at a time.
/// After a timeout or I/O error the connection is marked broken and every later call throws; dispose it and
/// connect again.
/// </summary>
public sealed class NutClient : IAsyncDisposable, IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly TcpClient _tcp;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Stream _stream;
    private StreamReader _reader;
    private StreamWriter _writer;
    private volatile bool _faulted;
    private volatile bool _disposed;

    private NutClient(TcpClient tcp, NutClientOptions options)
    {
        _tcp = tcp;
        Options = options;
        (_stream, _reader, _writer) = CreateStreams(tcp.GetStream());
    }

    public NutClientOptions Options { get; }

    public bool IsConnected => !_disposed && !_faulted && _tcp.Connected;

    public bool IsEncrypted { get; private set; }

    /// <summary>SHA-256 thumbprint of the server certificate after STARTTLS, for display or pinning.</summary>
    public string? ServerCertificateSha256 { get; private set; }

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

    public async Task<IReadOnlyList<UpsDevice>> ListUpsAsync(CancellationToken cancellationToken = default)
    {
        var reply = await SendAsync("LIST UPS", isList: true, cancellationToken).ConfigureAwait(false);
        return reply.Items
            .Where(t => t.Count >= 2 && t[0] == "UPS")
            .Select(t => new UpsDevice(t[1], t.Count > 2 ? t[2] : string.Empty))
            .ToList();
    }

    public Task<IReadOnlyDictionary<string, string>> ListVariablesAsync(string ups, CancellationToken cancellationToken = default) =>
        ListNameValuesAsync("LIST VAR", "VAR", ups, cancellationToken);

    public Task<IReadOnlyDictionary<string, string>> ListWritableVariablesAsync(string ups, CancellationToken cancellationToken = default) =>
        ListNameValuesAsync("LIST RW", "RW", ups, cancellationToken);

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

    public async Task<string> GetVariableAsync(string ups, string variable, CancellationToken cancellationToken = default) =>
        (await ExpectAsync(NutTokenizer.BuildCommand("GET VAR", ups, variable), "VAR", 4, cancellationToken).ConfigureAwait(false))[3];

    public async Task<string> GetVariableDescriptionAsync(string ups, string variable, CancellationToken cancellationToken = default) =>
        (await ExpectAsync(NutTokenizer.BuildCommand("GET DESC", ups, variable), "DESC", 4, cancellationToken).ConfigureAwait(false))[3];

    public async Task<string> GetCommandDescriptionAsync(string ups, string command, CancellationToken cancellationToken = default) =>
        (await ExpectAsync(NutTokenizer.BuildCommand("GET CMDDESC", ups, command), "CMDDESC", 4, cancellationToken).ConfigureAwait(false))[3];

    public async Task<string> GetUpsDescriptionAsync(string ups, CancellationToken cancellationToken = default) =>
        (await ExpectAsync(NutTokenizer.BuildCommand("GET UPSDESC", ups), "UPSDESC", 3, cancellationToken).ConfigureAwait(false))[2];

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

    public Task SetVariableAsync(string ups, string variable, string value, CancellationToken cancellationToken = default) =>
        ExpectAsync(NutTokenizer.BuildCommand("SET VAR", ups, variable, value), "OK", 1, cancellationToken);

    public Task RunCommandAsync(string ups, string command, string? value = null, CancellationToken cancellationToken = default) =>
        ExpectAsync(
            value is null ? NutTokenizer.BuildCommand("INSTCMD", ups, command) : NutTokenizer.BuildCommand("INSTCMD", ups, command, value),
            "OK",
            1,
            cancellationToken);

    public Task LogoutAsync(CancellationToken cancellationToken = default) =>
        ExpectAsync("LOGOUT", "OK", 1, cancellationToken);

    #endregion

    #region Transport

    private async Task StartTlsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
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
            _gate.Release();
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
        ThrowIfUnusable();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SendCoreAsync(command, isList, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Writes one command and reads its reply. The caller must hold <see cref="_gate"/>.</summary>
    private async Task<Reply> SendCoreAsync(string command, bool isList, CancellationToken cancellationToken)
    {
        ThrowIfUnusable();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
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

                items.Add(NutTokenizer.Tokenize(line));
            }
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
    }

    private async Task<string> ReadLineCoreAsync(CancellationToken cancellationToken) =>
        await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new EndOfStreamException("upsd closed the connection.");

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted)
        {
            throw new IOException("The connection to upsd is broken. Connect again.");
        }
    }

    private static (Stream, StreamReader, StreamWriter) CreateStreams(Stream stream) =>
        (stream,
         new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true),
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _reader.Dispose();
        try
        {
            _writer.Dispose();
        }
        catch (IOException)
        {
            // Flushing a broken stream fails; nothing to recover.
        }

        _stream.Dispose();
        _tcp.Dispose();
        _gate.Dispose();
    }

    private sealed record Reply(string Line, IReadOnlyList<IReadOnlyList<string>> Items);
}
