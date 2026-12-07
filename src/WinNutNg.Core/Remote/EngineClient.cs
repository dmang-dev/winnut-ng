using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Control;
using WinNutNg.Core.Engine;
using WinNutNg.Core.History;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.Remote;

/// <summary>
/// The app's view of the engine running in the WinNUT-ng service. Keeps reconnecting while the service is away; then
/// every UPS shows as faulted with <see cref="ServiceUnreachableMessage"/>.
/// </summary>
public sealed partial class EngineClient : IUpsEngine
{
    public const string ServiceUnreachableMessage = "The WinNUT-ng service isn't running.";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Commands wait for the UPS to report back, and listing a UPS's variables asks the server many questions.</summary>
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(90);

    /// <summary>The service downloads the release before it answers.</summary>
    private static readonly TimeSpan InstallRequestTimeout = TimeSpan.FromMinutes(20);

    private readonly string _pipeName;
    private readonly bool _requireService;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<Envelope>> _requests = new();
    private readonly Lock _sync = new();
    private readonly TaskCompletionSource _firstContact = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private List<UpsInfo> _upses = [];
    private PowerSettings _power = new();
    private PendingShutdown? _pending;
    private LineChannel? _channel;
    private Task? _loop;
    private int _nextId;

    /// <param name="pipeName">Defaults to <see cref="ServiceProtocol.PipeName"/>.</param>
    /// <param name="requireService">
    /// Only talk to a pipe served from session 0, where services run and users can't start processes. Off for tests
    /// and a console run of the service.
    /// </param>
    public EngineClient(string? pipeName = null, bool requireService = true, ILogger? logger = null)
    {
        _pipeName = pipeName ?? ServiceProtocol.PipeName;
        _requireService = requireService;
        _log = logger ?? NullLogger.Instance;
    }

    public bool IsConnected { get; private set; }

    /// <summary>Whether the service lets this app change settings (it runs elevated).</summary>
    public bool IsAdministrator { get; private set; }

    public string? ServiceVersion { get; private set; }

    public IReadOnlyList<UpsInfo> Upses
    {
        get
        {
            lock (_sync)
            {
                return [.. _upses];
            }
        }
    }

    public PowerSettings Power
    {
        get
        {
            lock (_sync)
            {
                return _power;
            }
        }
    }

    public PendingShutdown? Pending
    {
        get
        {
            lock (_sync)
            {
                return _pending;
            }
        }
    }

    public event EventHandler? ConnectionChanged;

    public event EventHandler<UpsInfo>? UpsChanged;

    public event EventHandler? Reconfigured;

    public event EventHandler<PendingShutdown>? CountdownStarted;

    public event EventHandler<PendingShutdown>? CountdownChanged;

    public event EventHandler<ShutdownCancellation>? CountdownCancelled;

    public event EventHandler<PowerActionNotice>? PowerActionReported;

    public event EventHandler<UpsEvent>? EventRaised;

    public event EventHandler<ActionNotice>? ActionReported;

    /// <summary>The service is about to install this version and asks the app to close; it starts the app again afterwards.</summary>
    public event EventHandler<string>? UpdateInstalling;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stopping.Token));

    /// <summary>Waits until the first connection attempt has either succeeded or failed.</summary>
    public Task WaitForFirstContactAsync(TimeSpan timeout) =>
        _firstContact.Task.WaitAsync(timeout).ContinueWith(_ => { }, TaskScheduler.Default);

    public Task StartMonitorAsync(Guid profileId) => RequestAsync(ServiceProtocol.Ops.Start, new ProfileRequest(profileId));

    public Task StopMonitorAsync(Guid profileId) => RequestAsync(ServiceProtocol.Ops.Stop, new ProfileRequest(profileId));

    public Task ReconnectAsync(Guid profileId) => RequestAsync(ServiceProtocol.Ops.Reconnect, new ProfileRequest(profileId));

    public async Task<bool> ExtendAsync() => (await RequestAsync(ServiceProtocol.Ops.Extend).ConfigureAwait(false)).Read<bool>();

    public async Task<bool> CancelCountdownAsync() => (await RequestAsync(ServiceProtocol.Ops.Cancel).ConfigureAwait(false)).Read<bool>();

    public Task ExecuteNowAsync() => RequestAsync(ServiceProtocol.Ops.ExecuteNow);

    public async Task<IReadOnlyDictionary<string, string>> GetDescriptionsAsync(Guid profileId, IReadOnlyCollection<string> variables,
        CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync(ServiceProtocol.Ops.Descriptions, new DescriptionsRequest(profileId, [.. variables]), cancellationToken)
            .ConfigureAwait(false);
        return reply.Read<Dictionary<string, string>>() ?? [];
    }

    public async Task<IReadOnlyList<UpsCommandInfo>> ListCommandsAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        (await RequestAsync(ServiceProtocol.Ops.Commands, new ProfileRequest(profileId), ControlTimeout, cancellationToken).ConfigureAwait(false))
        .Read<List<UpsCommandInfo>>() ?? [];

    public async Task<IReadOnlyList<WritableVariable>> ListWritableAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        (await RequestAsync(ServiceProtocol.Ops.Writable, new ProfileRequest(profileId), ControlTimeout, cancellationToken).ConfigureAwait(false))
        .Read<List<WritableVariable>>() ?? [];

    public Task<ControlResult> RunCommandAsync(Guid profileId, string command, string? value, ControlLogin? login,
        CancellationToken cancellationToken = default) =>
        ControlAsync(ServiceProtocol.Ops.RunCommand, new ControlRequest(profileId, command, null, value, login), cancellationToken);

    public Task<ControlResult> SetVariableAsync(Guid profileId, string variable, string value, ControlLogin? login,
        CancellationToken cancellationToken = default) =>
        ControlAsync(ServiceProtocol.Ops.SetVariable, new ControlRequest(profileId, null, variable, value, login), cancellationToken);

    private async Task<ControlResult> ControlAsync(string op, ControlRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return (await RequestAsync(op, request, ControlTimeout, cancellationToken).ConfigureAwait(false)).Read<ControlResult>()
                ?? ControlResult.Failed(ControlProblem.Other, "The service sent no result.");
        }
        catch (ServiceRequestException ex) when (ex.Code == ServiceProtocol.Errors.Denied)
        {
            return ControlResult.Failed(ControlProblem.AdministratorNeeded, ex.Message);
        }
        catch (ServiceRequestException ex)
        {
            return ControlResult.Failed(ControlProblem.Other, ex.Message);
        }
    }

    public async Task<IReadOnlyList<OutageRecord>> GetHistoryAsync(DateTimeOffset? since = null, DateTimeOffset? until = null,
        CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync(ServiceProtocol.Ops.History, new HistoryRequest(since, until), cancellationToken).ConfigureAwait(false);
        return reply.Read<List<OutageRecord>>() ?? [];
    }

    public async Task<IReadOnlyList<EventRecord>> GetEventsAsync(DateTimeOffset? since = null, DateTimeOffset? until = null,
        CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync(ServiceProtocol.Ops.Events, new HistoryRequest(since, until), cancellationToken).ConfigureAwait(false);
        return reply.Read<List<EventRecord>>() ?? [];
    }

    public async Task<SampleSeries> GetSamplesAsync(Guid profileId, DateTimeOffset since, DateTimeOffset until, int maxPoints,
        CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync(ServiceProtocol.Ops.Samples, new SamplesRequest(profileId, since, until, maxPoints), cancellationToken)
            .ConfigureAwait(false);
        return reply.Read<SampleSeries>() ?? SampleSeries.Empty;
    }

    public async Task<IReadOnlyList<EnergyDay>> GetEnergyAsync(DateOnly since, CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync(ServiceProtocol.Ops.Energy, new EnergyRequest(since), cancellationToken).ConfigureAwait(false);
        return reply.Read<List<EnergyDay>>() ?? [];
    }

    /// <summary>Not over the pipe: the service's own MQTT and Prometheus read it there.</summary>
    public double? EnergyTotal(Guid profileId) => null;

    /// <summary>The service's settings, with stored passwords shown as <see cref="ServiceProtocol.StoredPasswordMarker"/>. Administrators only.</summary>
    public async Task<ServiceSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        (await RequestAsync(ServiceProtocol.Ops.GetSettings, cancellationToken: cancellationToken).ConfigureAwait(false)).Read<ServiceSettings>()
        ?? new ServiceSettings();

    /// <summary>
    /// Saves settings in the service. A profile whose <see cref="UpsProfile.ProtectedPassword"/> is
    /// <see cref="ServiceProtocol.StoredPasswordMarker"/> keeps its password; one listed in <paramref name="passwords"/>
    /// gets that one; any other has none. Action secrets work the same way, keyed by
    /// <see cref="WinNutNg.Core.Actions.ActionSecret.Key"/> in <paramref name="secrets"/>. Administrators only.
    /// </summary>
    public Task SetSettingsAsync(ServiceSettings settings, IReadOnlyDictionary<Guid, string> passwords,
        IReadOnlyDictionary<string, string>? secrets = null, CancellationToken cancellationToken = default) =>
        RequestAsync(ServiceProtocol.Ops.SetSettings, new SetSettingsRequest(settings, new Dictionary<Guid, string>(passwords),
            secrets is null ? null : new Dictionary<string, string>(secrets)), cancellationToken);

    /// <summary>
    /// Runs <paramref name="action"/>, as edited and perhaps not saved, with the Test event. Secrets typed in go along in
    /// plain text; ones still marked as stored are the service's. Administrators only.
    /// </summary>
    public async Task<ActionNotice> TestActionAsync(EventAction action, CancellationToken cancellationToken = default)
    {
        var copy = ActionSecrets.Clone(action);
        var secrets = ActionSecrets.TakeForService([copy]);
        var reply = await RequestAsync(ServiceProtocol.Ops.TestAction, new TestActionRequest(copy, secrets),
            MonitoringEngine.TestTimeLimit + TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        return reply.Read<ActionNotice>() ?? throw new ServiceRequestException(ServiceProtocol.Errors.Failed, "The service sent no result.");
    }

    /// <summary>
    /// The secrets of <paramref name="working"/>, as edited in the settings window, encrypted with
    /// <paramref name="passphrase"/> for a settings export: those still marked as stored come from the service, those
    /// typed in go along in plain text. Null when there are none. Administrators only.
    /// </summary>
    public async Task<EncryptedSecrets?> ExportSecretsAsync(AppSettings working, string passphrase, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(working);
        var request = new ExportSecretsRequest(passphrase, SettingsTransfer.StoredSecretKeys(working), SettingsTransfer.CollectSecrets(working));
        var reply = await RequestAsync(ServiceProtocol.Ops.ExportSecrets, request, cancellationToken).ConfigureAwait(false);
        return reply.Read<EncryptedSecrets>();
    }

    /// <summary>
    /// Asks the service to install <paramref name="version"/>, as it does its automatic updates: no permission prompt,
    /// no installer window. Returns once the service has downloaded and checked it; the service then tells the apps to
    /// close (<see cref="UpdateInstalling"/>) and starts them again afterwards. Throws
    /// <see cref="ServiceRequestException"/>: <see cref="ServiceProtocol.Errors.Denied"/> for a standard user,
    /// <see cref="ServiceProtocol.Errors.Unknown"/> from a service that can't, and otherwise with the reason.
    /// </summary>
    public Task InstallUpdateAsync(string version, CancellationToken cancellationToken = default) =>
        RequestAsync(ServiceProtocol.Ops.InstallUpdate, new InstallUpdateRequest(version), InstallRequestTimeout, cancellationToken);

    private Task<Envelope> RequestAsync(string op, object? data = null, CancellationToken cancellationToken = default) =>
        RequestAsync(op, data, RequestTimeout, cancellationToken);

    private async Task<Envelope> RequestAsync(string op, object? data, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var channel = _channel ?? throw new ServiceRequestException(ServiceProtocol.Errors.Failed, ServiceUnreachableMessage);
        var id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _requests[id] = reply;
        try
        {
            if (!channel.TrySend(Envelope.Serialize(id, op, data)))
            {
                throw new ServiceRequestException(ServiceProtocol.Errors.Failed, ServiceUnreachableMessage);
            }

            var envelope = await reply.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return envelope.Error is { } error
                ? throw new ServiceRequestException(error, envelope.Message ?? error)
                : envelope;
        }
        finally
        {
            _requests.TryRemove(id, out _);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ConnectAndServeAsync(ct).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException or JsonException
                or UnauthorizedAccessException or OperationCanceledException)
            {
                LogConnectFailed(_log, ex.Message);
            }
            finally
            {
                OnDisconnected();
                _firstContact.TrySetResult();
            }

            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 5));
        }
    }

    private async Task ConnectAndServeAsync(CancellationToken ct)
    {
        // Ask for read and write only: the service doesn't grant users the right to create pipe instances, which plain
        // PipeDirection.InOut would ask for.
        var pipe = new NamedPipeClientStream(".", _pipeName,
            PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        try
        {
            await pipe.ConnectAsync(2_000, ct).ConfigureAwait(false);
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (_requireService && !IsServedFromSessionZero(pipe))
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            LogNotAService(_log, _pipeName);
            throw new UnauthorizedAccessException($"The pipe {_pipeName} isn't served by a Windows service.");
        }

        await using var channel = new LineChannel(pipe);
        channel.TrySend(Envelope.Serialize(0, ServiceProtocol.Ops.Hello));

        using (var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            helloTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            var line = await channel.ReadLineAsync(helloTimeout.Token).ConfigureAwait(false)
                ?? throw new IOException("The service closed the connection.");
            var hello = Parse(line)?.Read<HelloDto>() ?? throw new InvalidDataException("The service didn't say hello.");
            if (hello.ProtocolVersion != ServiceProtocol.Version)
            {
                throw new InvalidDataException(
                    $"The service speaks protocol {hello.ProtocolVersion}, this app {ServiceProtocol.Version}. Install the same version of both.");
            }

            IsAdministrator = hello.IsAdministrator;
            ServiceVersion = hello.ServiceVersion;
            _channel = channel;
            IsConnected = true;
            ApplyState(hello.State);
            LogConnected(_log, hello.ServiceVersion);
            ConnectionChanged?.Invoke(this, EventArgs.Empty);
            Reconfigured?.Invoke(this, EventArgs.Empty);
            if (hello.State.Pending is { } pending)
            {
                CountdownStarted?.Invoke(this, pending);
            }
        }

        _firstContact.TrySetResult();
        while (await channel.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (Parse(line) is { } envelope)
            {
                Dispatch(envelope);
            }
        }
    }

    private void Dispatch(Envelope e)
    {
        if (e.Id is { } id)
        {
            if (_requests.TryGetValue(id, out var waiting))
            {
                waiting.TrySetResult(e);
            }

            return;
        }

        switch (e.Op)
        {
            case ServiceProtocol.Ops.Ups when e.Read<UpsInfoDto>() is { } dto:
                var info = dto.ToInfo();
                lock (_sync)
                {
                    var index = _upses.FindIndex(u => u.Profile.Id == info.Profile.Id);
                    if (index < 0)
                    {
                        return;
                    }

                    _upses[index] = info;
                }

                UpsChanged?.Invoke(this, info);
                break;
            case ServiceProtocol.Ops.Reconfigured when e.Read<EngineStateDto>() is { } state:
                ApplyState(state);
                Reconfigured?.Invoke(this, EventArgs.Empty);
                break;
            case ServiceProtocol.Ops.CountdownStarted when e.Read<PendingShutdown>() is { } p:
                SetPending(p);
                CountdownStarted?.Invoke(this, p);
                break;
            case ServiceProtocol.Ops.CountdownChanged when e.Read<PendingShutdown>() is { } p:
                SetPending(p);
                CountdownChanged?.Invoke(this, p);
                break;
            case ServiceProtocol.Ops.CountdownCancelled when e.Read<CancellationDto>() is { } c:
                SetPending(null);
                CountdownCancelled?.Invoke(this, new ShutdownCancellation(c.Pending, c.Reason));
                break;
            case ServiceProtocol.Ops.PowerAction when e.Read<PowerActionNotice>() is { } n:
                PowerActionReported?.Invoke(this, n);
                break;
            case ServiceProtocol.Ops.Event when e.Read<UpsEventDto>() is { } ev:
                EventRaised?.Invoke(this, ev.ToEvent());
                break;
            case ServiceProtocol.Ops.Action when e.Read<ActionNotice>() is { } an:
                ActionReported?.Invoke(this, an);
                break;
            case ServiceProtocol.Ops.Updating when e.Read<UpdatingDto>() is { } u:
                UpdateInstalling?.Invoke(this, u.Version);
                break;
        }
    }

    private void ApplyState(EngineStateDto state)
    {
        lock (_sync)
        {
            _upses = [.. state.Upses.Select(u => u.ToInfo())];
            _power = state.Power;
            _pending = state.Pending;
        }
    }

    private void SetPending(PendingShutdown? pending)
    {
        lock (_sync)
        {
            _pending = pending;
        }
    }

    private void OnDisconnected()
    {
        var wasConnected = IsConnected;
        _channel = null;
        IsConnected = false;
        IsAdministrator = false;
        foreach (var request in _requests.Values)
        {
            request.TrySetException(new ServiceRequestException(ServiceProtocol.Errors.Failed, ServiceUnreachableMessage));
        }

        // Closed on purpose (the app is exiting): nothing was lost, so no warning and no "service gone" events.
        if (!wasConnected || _stopping.IsCancellationRequested)
        {
            return;
        }

        LogDisconnected(_log);
        List<UpsInfo> upses;
        PendingShutdown? pending;
        lock (_sync)
        {
            _upses = [.. _upses.Select(u => u with { State = MonitorState.Faulted, LastError = ServiceUnreachableMessage })];
            upses = _upses;
            pending = _pending;
            _pending = null;
        }

        ConnectionChanged?.Invoke(this, EventArgs.Empty);
        foreach (var info in upses)
        {
            UpsChanged?.Invoke(this, info);
        }

        if (pending is not null)
        {
            CountdownCancelled?.Invoke(this, new ShutdownCancellation(pending, ShutdownCancelReason.ServiceStopped));
        }
    }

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

    // Asks the pipe, not the process: a standard user may not query a SYSTEM process (ProcessIdToSessionId fails).
    private static bool IsServedFromSessionZero(NamedPipeClientStream pipe) =>
        GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var session) && session == 0;

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _stopping.Dispose();
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerSessionId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverSessionId);

    [LoggerMessage(LogLevel.Information, "Connected to the WinNUT-ng service {Version}")]
    private static partial void LogConnected(ILogger logger, string version);

    [LoggerMessage(LogLevel.Warning, "Lost the connection to the WinNUT-ng service")]
    private static partial void LogDisconnected(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "The pipe {PipeName} is served from a user session, not by the WinNUT-ng service; not using it")]
    private static partial void LogNotAService(ILogger logger, string pipeName);

    [LoggerMessage(LogLevel.Debug, "Can't reach the WinNUT-ng service: {Reason}")]
    private static partial void LogConnectFailed(ILogger logger, string reason);
}
