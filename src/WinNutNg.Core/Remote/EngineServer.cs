using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinNutNg.Core.Engine;

namespace WinNutNg.Core.Remote;

public sealed class EngineServerOptions
{
    public string PipeName { get; init; } = ServiceProtocol.PipeName;

    public string ServiceVersion { get; init; } = "0.0.0";

    /// <summary>The settings to show an administrator, with passwords replaced by <see cref="ServiceProtocol.StoredPasswordMarker"/>.</summary>
    public required Func<ServiceSettings> GetSettings { get; init; }

    /// <summary>Saves and applies settings from an administrator, with any passwords and action secrets that were typed in.</summary>
    public required Func<ServiceSettings, IReadOnlyDictionary<Guid, string>, IReadOnlyDictionary<string, string>, Task> ApplySettingsAsync { get; init; }

    /// <summary>Runs an action with the Test event for an administrator, with any secrets that were typed in.</summary>
    public Func<WinNutNg.Core.Actions.EventAction, IReadOnlyDictionary<string, string>, Task<WinNutNg.Core.Actions.ActionNotice>>? TestActionAsync { get; init; }

    /// <summary>
    /// Encrypts secrets for a settings export: the stored ones with these keys, and the typed ones. Null when there are
    /// none. Administrators only.
    /// </summary>
    public Func<IReadOnlyCollection<string>, IReadOnlyDictionary<string, string>, string, WinNutNg.Core.Settings.EncryptedSecrets?>? ExportSecrets { get; init; }

    /// <summary>Whether the client may change settings. Defaults to an elevated member of Administrators (or SYSTEM).</summary>
    public Func<NamedPipeServerStream, bool>? IsAdministrator { get; init; }

    /// <summary>
    /// Downloads and checks the release an app asked for, then installs it in the background as the automatic update
    /// does: the apps are told to close and are started again afterwards. Throws if it can't go ahead. Null where the
    /// service doesn't install updates.
    /// </summary>
    public Func<InstallUpdateRequest, CancellationToken, Task>? InstallUpdateAsync { get; init; }

    /// <summary>
    /// Whether the client may ask for an update. Defaults to an account in Administrators, elevated or not: one click on
    /// Windows' permission prompt would let it install the same release, and the service installs only newer official
    /// releases with a matching checksum.
    /// </summary>
    public Func<NamedPipeServerStream, bool>? MayInstallUpdates { get; init; }

    /// <summary>Who may connect. Defaults to <see cref="EngineServer.DefaultSecurity"/>.</summary>
    public PipeSecurity? Security { get; init; }
}

/// <summary>
/// Serves an <see cref="IUpsEngine"/> to the apps in each user session over a named pipe. Anyone logged on locally can
/// watch and postpone or cancel a countdown, as at the console; only an administrator can read or change settings.
/// </summary>
public sealed partial class EngineServer : IAsyncDisposable
{
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);

    private readonly IUpsEngine _engine;
    private readonly EngineServerOptions _options;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _clientsLock = new();
    private readonly List<Client> _clients = [];
    private Task? _accepting;

    public EngineServer(IUpsEngine engine, EngineServerOptions options, ILogger? logger = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _log = logger ?? NullLogger.Instance;

        _engine.UpsChanged += (_, info) => Broadcast(ServiceProtocol.Ops.Ups, UpsInfoDto.Of(info));
        _engine.Reconfigured += (_, _) => Broadcast(ServiceProtocol.Ops.Reconfigured, EngineStateDto.Of(_engine));
        _engine.CountdownStarted += (_, p) => Broadcast(ServiceProtocol.Ops.CountdownStarted, p);
        _engine.CountdownChanged += (_, p) => Broadcast(ServiceProtocol.Ops.CountdownChanged, p);
        _engine.CountdownCancelled += (_, c) => Broadcast(ServiceProtocol.Ops.CountdownCancelled, new CancellationDto(c.Pending, c.Reason));
        _engine.PowerActionReported += (_, n) => Broadcast(ServiceProtocol.Ops.PowerAction, n);
        _engine.EventRaised += (_, ev) => Broadcast(ServiceProtocol.Ops.Event, UpsEventDto.Of(ev));
        _engine.ActionReported += (_, n) => Broadcast(ServiceProtocol.Ops.Action, n);
    }

    public int ClientCount
    {
        get
        {
            lock (_clientsLock)
            {
                return _clients.Count;
            }
        }
    }

    /// <summary>
    /// Local users may connect and send; Administrators, SYSTEM and the account serving the pipe have full control.
    /// Nobody else may create an instance of the pipe, so another process can't pose as the service, and the network is
    /// shut out entirely.
    /// </summary>
    public static PipeSecurity DefaultSecurity()
    {
        var security = new PipeSecurity();
        using (var self = WindowsIdentity.GetCurrent())
        {
            // Needed to create the second and later instances. The service runs as SYSTEM, so this matters for a test
            // or console run.
            security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes
            | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return security;
    }

    public void Start()
    {
        // Create the first instance now, so a failure (someone else holds the name) surfaces to the caller.
        var first = CreatePipe(first: true);
        _accepting = Task.Run(async () =>
        {
            try
            {
                await AcceptLoopAsync(first, _stopping.Token).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Logged: without this, apps would silently stop being able to connect.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogAcceptLoopFailed(_log, ex);
            }
        });
        LogListening(_log, _options.PipeName);
    }

    private NamedPipeServerStream CreatePipe(bool first) =>
        NamedPipeServerStreamAcl.Create(
            _options.PipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            inBufferSize: 0,
            outBufferSize: 0,
            _options.Security ?? DefaultSecurity());

    private async Task AcceptLoopAsync(NamedPipeServerStream next, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await next.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await next.DisposeAsync().ConfigureAwait(false);
                return;
            }
            catch (IOException ex)
            {
                // A client that connected and vanished at once; try again with a fresh instance.
                LogAcceptFailed(_log, ex);
                await next.DisposeAsync().ConfigureAwait(false);
                next = await CreatePipeWithRetryAsync(ct).ConfigureAwait(false);
                continue;
            }

            var connected = next;
            _ = Task.Run(() => ServeAsync(connected, ct), CancellationToken.None);
            LogAccepted(_log);
            try
            {
                next = await CreatePipeWithRetryAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<NamedPipeServerStream> CreatePipeWithRetryAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                return CreatePipe(first: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogAcceptFailed(_log, ex);
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        Client? client = null;
        await using var channel = new LineChannel(pipe);
        try
        {
            // The client speaks first. Windows lets the server check who the client is only after reading from it.
            using (var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                helloTimeout.CancelAfter(HelloTimeout);
                var first = await channel.ReadLineAsync(helloTimeout.Token).ConfigureAwait(false);
                if (first is null || Parse(first) is not { Op: ServiceProtocol.Ops.Hello } hello)
                {
                    return;
                }

                client = new Client(channel, IsAdministrator(pipe), MayInstallUpdates(pipe));
                lock (_clientsLock)
                {
                    _clients.Add(client);
                }

                // Events from now on are held back until the client has this state.
                client.Open(Envelope.Serialize(hello.Id, ServiceProtocol.Ops.Hello,
                    new HelloDto(ServiceProtocol.Version, _options.ServiceVersion, client.IsAdministrator, EngineStateDto.Of(_engine))));
            }

            LogClientConnected(_log, client.IsAdministrator);
            while (await channel.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (Parse(line) is { Id: { } id, Op: { } op } request)
                {
                    _ = Task.Run(() => HandleAsync(client, id, op, request), CancellationToken.None);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or ObjectDisposedException)
        {
            // The client left, sent garbage or the service is stopping.
        }
#pragma warning disable CA1031 // One bad connection must never take the service down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogServeFailed(_log, ex);
        }
        finally
        {
            if (client is not null)
            {
                lock (_clientsLock)
                {
                    _clients.Remove(client);
                }

                LogClientDisconnected(_log);
            }
        }
    }

    private async Task HandleAsync(Client client, int id, string op, Envelope request)
    {
        string reply;
        try
        {
            var result = await DispatchAsync(client, op, request).ConfigureAwait(false);
            reply = Envelope.Serialize(id, op, result);
        }
        catch (UnauthorizedAccessException ex)
        {
            reply = Envelope.Serialize(id, op, error: ServiceProtocol.Errors.Denied, message: ex.Message);
        }
        catch (NotSupportedException ex)
        {
            reply = Envelope.Serialize(id, op, error: ServiceProtocol.Errors.Unknown, message: ex.Message);
        }
#pragma warning disable CA1031 // Any failure goes back to the client that asked; the service keeps running.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogRequestFailed(_log, ex, op);
            reply = Envelope.Serialize(id, op, error: ServiceProtocol.Errors.Failed, message: ex.Message);
        }

        client.Send(reply);
    }

    private async Task<object?> DispatchAsync(Client client, string op, Envelope request)
    {
        switch (op)
        {
            case ServiceProtocol.Ops.Start:
                await _engine.StartMonitorAsync(Require<ProfileRequest>(request).Id).ConfigureAwait(false);
                return null;
            case ServiceProtocol.Ops.Stop:
                await _engine.StopMonitorAsync(Require<ProfileRequest>(request).Id).ConfigureAwait(false);
                return null;
            case ServiceProtocol.Ops.Reconnect:
                await _engine.ReconnectAsync(Require<ProfileRequest>(request).Id).ConfigureAwait(false);
                return null;
            case ServiceProtocol.Ops.Extend:
                return await _engine.ExtendAsync().ConfigureAwait(false);
            case ServiceProtocol.Ops.Cancel:
                LogCancelledByClient(_log);
                return await _engine.CancelCountdownAsync().ConfigureAwait(false);
            case ServiceProtocol.Ops.ExecuteNow:
                await _engine.ExecuteNowAsync().ConfigureAwait(false);
                return null;
            case ServiceProtocol.Ops.Descriptions:
                var d = Require<DescriptionsRequest>(request);
                return await _engine.GetDescriptionsAsync(d.Id, d.Names).ConfigureAwait(false);
            case ServiceProtocol.Ops.History:
                // Open to every local user, like the UPS data itself.
                var h = request.Read<HistoryRequest>();
                return await _engine.GetHistoryAsync(h?.Since, h?.Until).ConfigureAwait(false);
            case ServiceProtocol.Ops.Events:
                // Open to every local user, like the outage history.
                var ev = request.Read<HistoryRequest>();
                return await _engine.GetEventsAsync(ev?.Since, ev?.Until).ConfigureAwait(false);
            case ServiceProtocol.Ops.Samples:
                var sr = Require<SamplesRequest>(request);
                return await _engine.GetSamplesAsync(sr.Id, sr.Since, sr.Until, sr.MaxPoints).ConfigureAwait(false);
            case ServiceProtocol.Ops.Energy:
                // Open to every local user, like the chart samples.
                return await _engine.GetEnergyAsync(Require<EnergyRequest>(request).Since).ConfigureAwait(false);
            case ServiceProtocol.Ops.Commands:
                // Open to every local user, like the UPS data: listing needs no login.
                return await _engine.ListCommandsAsync(Require<ProfileRequest>(request).Id).ConfigureAwait(false);
            case ServiceProtocol.Ops.Writable:
                return await _engine.ListWritableAsync(Require<ProfileRequest>(request).Id).ConfigureAwait(false);
            case ServiceProtocol.Ops.RunCommand or ServiceProtocol.Ops.SetVariable:
                var c = Require<ControlRequest>(request);

                // Anyone may send a login they typed, as they could from their own NUT client; the service's own stored
                // login is the administrator's.
                if (c.Login is null && !client.IsAdministrator)
                {
                    throw new UnauthorizedAccessException("Using the service's NUT login needs administrator rights.");
                }

                return op == ServiceProtocol.Ops.RunCommand
                    ? await _engine.RunCommandAsync(c.Id, c.Command ?? throw new InvalidDataException("No command."), c.Value, c.Login).ConfigureAwait(false)
                    : await _engine.SetVariableAsync(c.Id, c.Variable ?? throw new InvalidDataException("No variable."), c.Value ?? string.Empty, c.Login)
                        .ConfigureAwait(false);
            case ServiceProtocol.Ops.GetSettings:
                RequireAdministrator(client);
                return _options.GetSettings();
            case ServiceProtocol.Ops.SetSettings:
                RequireAdministrator(client);
                var s = Require<SetSettingsRequest>(request);
                await _options.ApplySettingsAsync(s.Settings, s.Passwords ?? [], s.Secrets ?? []).ConfigureAwait(false);
                return null;
            case ServiceProtocol.Ops.TestAction when _options.TestActionAsync is { } test:
                // Programs run as SYSTEM: only an administrator may start one.
                RequireAdministrator(client);
                var t = Require<TestActionRequest>(request);
                return await test(t.Action, t.Secrets ?? []).ConfigureAwait(false);
            case ServiceProtocol.Ops.InstallUpdate when _options.InstallUpdateAsync is { } install:
                if (!client.MayInstallUpdates)
                {
                    throw new UnauthorizedAccessException("Installing an update through the service needs an administrator's account.");
                }

                var u = Require<InstallUpdateRequest>(request);
                LogUpdateRequested(_log, u.Version);
                await install(u, _stopping.Token).ConfigureAwait(false);
                return null;
            case ServiceProtocol.Ops.ExportSecrets when _options.ExportSecrets is { } export:
                // Hands out the passwords, if only under a passphrase the caller chose.
                RequireAdministrator(client);
                var e = Require<ExportSecretsRequest>(request);
                return await Task.Run(() => export(e.Stored ?? [], e.Typed ?? [], e.Passphrase)).ConfigureAwait(false);
            default:
                throw new NotSupportedException($"Unknown request '{op}'.");
        }
    }

    private static T Require<T>(Envelope request) where T : class =>
        request.Read<T>() ?? throw new InvalidDataException("The request has no data.");

    private static void RequireAdministrator(Client client)
    {
        if (!client.IsAdministrator)
        {
            throw new UnauthorizedAccessException("Changing the service's settings needs administrator rights.");
        }
    }

    private bool IsAdministrator(NamedPipeServerStream pipe)
    {
        if (_options.IsAdministrator is { } check)
        {
            return check(pipe);
        }

        var result = false;
        try
        {
            pipe.RunAsClient(() =>
            {
                // Without elevation the token carries Administrators only as a deny-only group, so this is false.
                using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                result = identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            });
        }
#pragma warning disable CA1031 // Whatever went wrong, the answer is "not an administrator".
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogIdentityFailed(_log, ex);
            result = false;
        }

        return result;
    }

    private bool MayInstallUpdates(NamedPipeServerStream pipe)
    {
        if (_options.MayInstallUpdates is { } check)
        {
            return check(pipe);
        }

        var result = false;
        try
        {
            pipe.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                result = identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
                    || IsUnelevatedAdministrator(identity);
            });
        }
#pragma warning disable CA1031 // Whatever went wrong, the answer is no.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogIdentityFailed(_log, ex);
            result = false;
        }

        return result;
    }

    /// <summary>
    /// An administrator's account running without elevation: with UAC on, its token is the "limited" half of a split
    /// token. A standard user's token is never split.
    /// </summary>
    private static bool IsUnelevatedAdministrator(WindowsIdentity identity) =>
        GetTokenInformation(identity.AccessToken, TokenElevationType, out var type, sizeof(int), out _) && type == TokenElevationTypeLimited;

    private const int TokenElevationType = 18;
    private const int TokenElevationTypeLimited = 3;

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, int informationClass,
        out int information, int length, out int returnLength);

    private static Envelope? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<Envelope>(line, ServiceProtocol.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Tells every app that the service is about to install <paramref name="version"/>: they close, so that the
    /// installer can replace their files, and the service starts them again afterwards.
    /// </summary>
    public void NotifyUpdating(string version) => Broadcast(ServiceProtocol.Ops.Updating, new UpdatingDto(version));

    private void Broadcast(string op, object data)
    {
        var line = Envelope.Serialize(null, op, data);
        List<Client> clients;
        lock (_clientsLock)
        {
            clients = [.. _clients];
        }

        foreach (var client in clients)
        {
            client.Send(line);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_accepting is not null)
        {
            await _accepting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _stopping.Dispose();
    }

    /// <summary>A connected app. Holds events back until it has been sent the state they apply to.</summary>
    private sealed class Client(LineChannel channel, bool isAdministrator, bool mayInstallUpdates)
    {
        private readonly Lock _gate = new();
        private List<string>? _backlog = [];

        public bool IsAdministrator { get; } = isAdministrator;

        public bool MayInstallUpdates { get; } = mayInstallUpdates;

        public void Open(string hello)
        {
            lock (_gate)
            {
                channel.TrySend(hello);
                foreach (var line in _backlog!)
                {
                    channel.TrySend(line);
                }

                _backlog = null;
            }
        }

        public void Send(string line)
        {
            lock (_gate)
            {
                if (_backlog is not null)
                {
                    _backlog.Add(line);
                }
                else
                {
                    // A full queue means the app stopped reading; it misses this update and catches up on the next.
                    channel.TrySend(line);
                }
            }
        }
    }

    [LoggerMessage(LogLevel.Information, "Listening on pipe {PipeName}")]
    private static partial void LogListening(ILogger logger, string pipeName);

    [LoggerMessage(LogLevel.Critical, "Stopped accepting apps on the pipe")]
    private static partial void LogAcceptLoopFailed(ILogger logger, Exception ex);

    [LoggerMessage(LogLevel.Trace, "Pipe connection accepted")]
    private static partial void LogAccepted(ILogger logger);

    [LoggerMessage(LogLevel.Debug, "App connected (administrator: {IsAdministrator})")]
    private static partial void LogClientConnected(ILogger logger, bool isAdministrator);

    [LoggerMessage(LogLevel.Debug, "App disconnected")]
    private static partial void LogClientDisconnected(ILogger logger);

    [LoggerMessage(LogLevel.Information, "An app asked to install {Version}")]
    private static partial void LogUpdateRequested(ILogger logger, string version);

    [LoggerMessage(LogLevel.Information, "A user cancelled the countdown from their session")]
    private static partial void LogCancelledByClient(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "Could not accept a pipe connection")]
    private static partial void LogAcceptFailed(ILogger logger, Exception ex);

    [LoggerMessage(LogLevel.Error, "Serving an app failed")]
    private static partial void LogServeFailed(ILogger logger, Exception ex);

    [LoggerMessage(LogLevel.Warning, "Could not tell who the app runs as; treating it as a standard user")]
    private static partial void LogIdentityFailed(ILogger logger, Exception ex);

    [LoggerMessage(LogLevel.Error, "Request {Op} failed")]
    private static partial void LogRequestFailed(ILogger logger, Exception ex, string op);
}
