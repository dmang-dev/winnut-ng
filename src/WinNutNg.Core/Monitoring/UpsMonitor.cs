using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinNutNg.Core.Settings;
using WinNutNg.Nut;

namespace WinNutNg.Core.Monitoring;

public enum MonitorState
{
    Stopped,
    Connecting,
    Connected,
    Reconnecting,

    /// <summary>Gave up: the connection failed and auto-reconnect is off.</summary>
    Faulted,
}

/// <summary>
/// Watches one UPS on a background task: connects, optionally authenticates and logs in, polls <c>LIST VAR</c>
/// on an interval and reconnects with exponential backoff. Events are raised on a thread-pool thread.
/// </summary>
public sealed partial class UpsMonitor : IAsyncDisposable
{
    private readonly ILogger _log;
    private readonly TimeProvider _time;
    private readonly Lock _sync = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile NutClient? _client;

    public UpsMonitor(UpsProfile profile, ILogger? logger = null, TimeProvider? timeProvider = null)
    {
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _log = logger ?? NullLogger.Instance;
        _time = timeProvider ?? TimeProvider.System;
    }

    public UpsProfile Profile { get; }

    public MonitorState State { get; private set; } = MonitorState.Stopped;

    public UpsSnapshot? Latest { get; private set; }

    /// <summary>A user-readable reason for the last failure or warning, cleared once a poll succeeds.</summary>
    public string? LastError { get; private set; }

    public string? ServerVersion { get; private set; }

    /// <summary>The server banner without the trailing URL, e.g. "Network UPS Tools upsd 2.8.2".</summary>
    public string? ServerVersionShort => ServerVersion?.Split(" - ")[0].Trim();

    public bool IsLoggedIn { get; private set; }

    public bool IsEncrypted => _client?.IsEncrypted ?? false;

    public string? ServerCertificateSha256 => _client?.ServerCertificateSha256;

    internal TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    internal TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(60);

    public event EventHandler<UpsSnapshot>? SnapshotReceived;

    public event EventHandler<MonitorState>? StateChanged;

    public void Start()
    {
        lock (_sync)
        {
            if (_loop is { IsCompleted: false })
            {
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loop = Task.Run(() => RunAsync(token), CancellationToken.None);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_sync)
        {
            (cts, loop) = (_cts, _loop);
            (_cts, _loop) = (null, null);
        }

        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync().ConfigureAwait(false);
        if (loop is not null)
        {
            await loop.ConfigureAwait(false);
        }

        cts.Dispose();
        SetState(MonitorState.Stopped);
    }

    /// <summary>Fetches every variable now, outside the polling cycle (for the variables window).</summary>
    public async Task<IReadOnlyDictionary<string, string>> ListVariablesAsync(CancellationToken cancellationToken = default)
    {
        var client = _client ?? throw new InvalidOperationException("Not connected.");
        return await client.ListVariablesAsync(Profile.UpsName, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Looks up descriptions for variables; variables the server has no description for are skipped.</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetDescriptionsAsync(
        IEnumerable<string> variables, CancellationToken cancellationToken = default)
    {
        var client = _client ?? throw new InvalidOperationException("Not connected.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in variables)
        {
            try
            {
                result[name] = await client.GetVariableDescriptionAsync(Profile.UpsName, name, cancellationToken).ConfigureAwait(false);
            }
            catch (NutException)
            {
                // No description for this one.
            }
        }

        return result;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var retryDelay = InitialRetryDelay;
        var firstAttempt = true;

        while (!ct.IsCancellationRequested)
        {
            SetState(firstAttempt ? MonitorState.Connecting : MonitorState.Reconnecting);
            firstAttempt = false;
            NutClient? client = null;
            try
            {
                LogConnecting(Profile.Title, Profile.Host, Profile.Port);
                client = await NutClient.ConnectAsync(Profile.ToClientOptions(), ct).ConfigureAwait(false);
                ServerVersion = await TryAsync(client.GetServerVersionAsync, ct).ConfigureAwait(false);
                await AuthenticateAsync(client, ct).ConfigureAwait(false);
                _client = client;

                var connected = false;
                while (true)
                {
                    UpsSnapshot snapshot;
                    try
                    {
                        var variables = await client.ListVariablesAsync(Profile.UpsName, ct).ConfigureAwait(false);
                        snapshot = UpsSnapshot.FromVariables(Profile.UpsName, variables, _time.GetUtcNow());
                        LastError = null;
                    }
                    catch (NutException ex) when (ex.Code is NutErrorCode.DataStale or NutErrorCode.DriverNotConnected)
                    {
                        LogStale(Profile.Title, ex.Code);
                        LastError = ex.Code == NutErrorCode.DataStale
                            ? "The UPS driver reports stale data."
                            : "The NUT server has lost contact with the UPS driver.";
                        snapshot = (Latest ?? UpsSnapshot.FromVariables(Profile.UpsName, new Dictionary<string, string>(), _time.GetUtcNow()))
                            with { IsStale = true, Timestamp = _time.GetUtcNow() };
                    }

                    if (!connected)
                    {
                        connected = true;
                        retryDelay = InitialRetryDelay;
                        LogConnected(Profile.Title, ServerVersion ?? "?", client.IsEncrypted);
                        SetState(MonitorState.Connected);
                    }

                    Latest = snapshot;
                    SnapshotReceived?.Invoke(this, snapshot);
                    await Task.Delay(TimeSpan.FromSeconds(Profile.PollIntervalSeconds), _time, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // Any failure means "reconnect"; it is logged and shown to the user.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LastError = ErrorText.Describe(ex, Profile);
                LogFailure(ex, Profile.Title, LastError);

                if (!Profile.AutoReconnect)
                {
                    SetState(MonitorState.Faulted);
                    break;
                }

                SetState(MonitorState.Reconnecting);
                try
                {
                    await Task.Delay(retryDelay, _time, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
            }
            finally
            {
                _client = null;
                IsLoggedIn = false;
                if (client is not null)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private async Task AuthenticateAsync(NutClient client, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(Profile.Username))
        {
            return;
        }

        try
        {
            await client.AuthenticateAsync(Profile.Username, Profile.Password, ct).ConfigureAwait(false);
            if (Profile.RegisterAsClient)
            {
                await client.LoginAsync(Profile.UpsName, ct).ConfigureAwait(false);
                IsLoggedIn = true;
            }
        }
        catch (NutException ex) when (ex.Code != NutErrorCode.UnknownUps && ex.Code != NutErrorCode.ProtocolViolation)
        {
            // Monitoring still works without a login, so keep going but tell the user.
            LastError = ErrorText.Describe(ex, Profile);
            LogLoginFailed(Profile.Title, ex.Code);
        }
    }

    private static async Task<string?> TryAsync(Func<CancellationToken, Task<string>> query, CancellationToken ct)
    {
        try
        {
            return await query(ct).ConfigureAwait(false);
        }
        catch (NutException)
        {
            return null;
        }
    }

    private void SetState(MonitorState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        StateChanged?.Invoke(this, state);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    [LoggerMessage(LogLevel.Information, "{Ups}: connecting to {Host}:{Port}")]
    private partial void LogConnecting(string ups, string host, int port);

    [LoggerMessage(LogLevel.Information, "{Ups}: connected to {Server} (TLS: {Encrypted})")]
    private partial void LogConnected(string ups, string server, bool encrypted);

    [LoggerMessage(LogLevel.Warning, "{Ups}: {Reason}")]
    private partial void LogFailure(Exception ex, string ups, string reason);

    [LoggerMessage(LogLevel.Warning, "{Ups}: login failed ({Code}); continuing without registering as a client")]
    private partial void LogLoginFailed(string ups, NutErrorCode code);

    [LoggerMessage(LogLevel.Warning, "{Ups}: server reports {Code}")]
    private partial void LogStale(string ups, NutErrorCode code);
}
