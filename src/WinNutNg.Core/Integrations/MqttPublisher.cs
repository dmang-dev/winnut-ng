using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Integrations;

/// <summary>
/// Publishes the engine's UPSes and this computer's shutdown state to an MQTT broker (see <see cref="MqttPayloads"/>),
/// with Home Assistant discovery. Reconnects by itself. A UPS's values go out at most every
/// <see cref="MqttSettings.IntervalSeconds"/>, but a change of power, connection or shutdown state goes out at once.
/// </summary>
public sealed partial class MqttPublisher : IAsyncDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(1);

    private readonly IUpsEngine _engine;
    private readonly MqttSettings _settings;
    private readonly string? _password;
    private readonly ILogger _log;
    private readonly TimeProvider _time;
    private readonly string _computerName;
    private readonly string _version;
    private readonly MqttTopics _topics;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly Dictionary<Guid, Published> _published = [];
    private Task? _loop;
    private PowerActionNotice? _lastNotice;
    private string? _lastComputer;
    private string? _lastComputerState;
    private DateTimeOffset _lastComputerAt;
    private string? _lastError;

    /// <param name="password">In plain text: the caller decrypts it (for the user, or for the machine in service mode).</param>
    public MqttPublisher(IUpsEngine engine, MqttSettings settings, string? password, string version, ILogger? log = null,
        TimeProvider? time = null, string? computerName = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(settings);
        _engine = engine;
        _settings = settings;
        _password = password;
        _version = version;
        _log = log ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
        _computerName = computerName ?? Environment.MachineName;
        _topics = new MqttTopics(settings.TopicPrefix, IntegrationState.Slug(_computerName, "computer"), settings.DiscoveryPrefix);
    }

    public MqttTopics Topics => _topics;

    /// <summary>Whether a broker connection is up.</summary>
    public bool IsConnected { get; private set; }

    public void Start()
    {
        _engine.UpsChanged += OnChanged;
        _engine.Reconfigured += OnChanged;
        _engine.CountdownStarted += OnChanged;
        _engine.CountdownChanged += OnChanged;
        _engine.CountdownCancelled += OnChanged;
        _engine.PowerActionReported += OnPowerAction;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Tries a login with these settings: null when the broker accepted it, else why not.</summary>
    public static async Task<string?> TestAsync(MqttSettings settings, string? password, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        try
        {
            var connection = await MqttConnection.ConnectAsync(Options(settings, password, $"winnut-ng-test-{Guid.NewGuid():N}"[..23], will: null),
                cancellationToken).ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return ex.Message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _engine.UpsChanged -= OnChanged;
        _engine.Reconfigured -= OnChanged;
        _engine.CountdownStarted -= OnChanged;
        _engine.CountdownChanged -= OnChanged;
        _engine.CountdownCancelled -= OnChanged;
        _engine.PowerActionReported -= OnPowerAction;
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _stop.Dispose();
        _wake.Dispose();
    }

    private void OnChanged(object? sender, object? e) => Signal();

    private void OnPowerAction(object? sender, PowerActionNotice notice)
    {
        Volatile.Write(ref _lastNotice, notice);
        Signal();
    }

    private void Signal()
    {
        try
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task RunAsync()
    {
        var backoff = TimeSpan.FromSeconds(2);
        while (!_stop.IsCancellationRequested)
        {
            MqttConnection? connection = null;
            try
            {
                // Windows computer names have at most 15 characters, so this stays short enough for any broker.
                connection = await MqttConnection.ConnectAsync(
                    Options(_settings, _password, $"winnut-ng-{_topics.Computer}", MqttMessage.Text(_topics.Status, "offline")),
                    _stop.Token).ConfigureAwait(false);
                IsConnected = true;
                backoff = TimeSpan.FromSeconds(2);
                LogConnected(_log, _settings.Host, _settings.Port, connection.IsEncrypted);
                _lastError = null;
                await PublishLoopAsync(connection).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                // Logged once until it changes, so a broker that's down doesn't fill the log.
                if (ex.Message != _lastError)
                {
                    _lastError = ex.Message;
                    LogFailed(_log, _settings.Host, _settings.Port, ex.Message);
                }
            }
            finally
            {
                IsConnected = false;
                if (connection is not null)
                {
                    await GoodbyeAsync(connection).ConfigureAwait(false);
                }
            }

            try
            {
                await Task.Delay(backoff, _time, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            backoff = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, backoff.Ticks * 2));
        }
    }

    private async Task PublishLoopAsync(MqttConnection connection)
    {
        // Everything again on each connection: the broker may have lost its retained messages.
        _published.Clear();
        _lastComputer = null;
        _lastComputerState = null;
        await connection.PublishAsync(MqttMessage.Text(_topics.Status, "online"), _stop.Token).ConfigureAwait(false);
        if (_settings.HomeAssistantDiscovery)
        {
            foreach (var (_, topic, payload) in MqttPayloads.ComputerDiscovery(_topics, _computerName, _version))
            {
                await connection.PublishAsync(MqttMessage.Text(topic, payload), _stop.Token).ConfigureAwait(false);
            }
        }

        while (!_stop.IsCancellationRequested && !connection.Closed.IsCompleted)
        {
            await PublishChangesAsync(connection).ConfigureAwait(false);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var signalled = _wake.WaitAsync(Tick, wait.Token);
            await Task.WhenAny(signalled, connection.Closed).ConfigureAwait(false);
            await wait.CancelAsync().ConfigureAwait(false);
            await ((Task)signalled).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _stop.Token.ThrowIfCancellationRequested();
    }

    internal async Task PublishChangesAsync(MqttConnection connection)
    {
        var now = _time.GetUtcNow();
        var state = IntegrationState.From(_engine, Volatile.Read(ref _lastNotice), now);
        var interval = TimeSpan.FromSeconds(_settings.IntervalSeconds);
        var seen = new HashSet<Guid>();
        foreach (var ups in state.Upses)
        {
            seen.Add(ups.Profile.Id);
            _published.TryGetValue(ups.Profile.Id, out var before);
            if (before is not null && before.Slug != ups.Slug)
            {
                // Renamed: clear the old topic. The discovery configs stay, keyed by the profile id.
                await ClearAsync(connection, _topics.Ups(before.Slug)).ConfigureAwait(false);
                before = before with { Slug = ups.Slug, Payload = null };
            }

            var current = before ?? new Published(ups.Slug, null, null, DateTimeOffset.MinValue, []);
            if (_settings.HomeAssistantDiscovery)
            {
                foreach (var (key, topic, payload) in MqttPayloads.UpsDiscovery(ups, _topics, _version))
                {
                    // Announced again when the device's details change (its model shows once connected).
                    if (!current.Announced.TryGetValue(key, out var announced) || announced != payload)
                    {
                        await connection.PublishAsync(MqttMessage.Text(topic, payload), _stop.Token).ConfigureAwait(false);
                        current.Announced[key] = payload;
                    }
                }
            }

            var payloadNow = MqttPayloads.Ups(ups);
            var important = $"{ups.IsConnected}|{ups.OnBattery}|{ups.LowBattery}|{ups.Snapshot?.Status.Raw}";
            if (payloadNow != current.Payload && (important != current.Important || now - current.At >= interval))
            {
                await connection.PublishAsync(MqttMessage.Text(_topics.Ups(ups.Slug), payloadNow), _stop.Token).ConfigureAwait(false);
                current = current with { Payload = payloadNow, Important = important, At = now };
            }

            _published[ups.Profile.Id] = current;
        }

        // Removed UPSes: clear their values and their entities.
        foreach (var gone in _published.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            var old = _published[gone];
            await ClearAsync(connection, _topics.Ups(old.Slug)).ConfigureAwait(false);
            foreach (var entity in MqttPayloads.UpsEntities.Where(e => old.Announced.ContainsKey(e.Key)))
            {
                await ClearAsync(connection, _topics.Discovery(entity.Component, _topics.UpsDevice(gone), entity.Key)).ConfigureAwait(false);
            }

            _published.Remove(gone);
        }

        // The computer: at once when the state changes, and every interval during a countdown for the seconds left.
        var computer = MqttPayloads.Computer(state.Computer);
        var computerState = IntegrationState.StateName(state.Computer.State);
        if (computer != _lastComputer && (computerState != _lastComputerState || now - _lastComputerAt >= interval))
        {
            await connection.PublishAsync(MqttMessage.Text(_topics.ComputerState, computer), _stop.Token).ConfigureAwait(false);
            _lastComputer = computer;
            _lastComputerState = computerState;
            _lastComputerAt = now;
        }
    }

    private async Task ClearAsync(MqttConnection connection, string topic) =>
        await connection.PublishAsync(new MqttMessage(topic, [], Retain: true), _stop.Token).ConfigureAwait(false);

    // "offline" on purpose before closing: a clean DISCONNECT means the broker won't publish the will.
    private async Task GoodbyeAsync(MqttConnection connection)
    {
        if (!connection.Closed.IsCompleted)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await connection.PublishAsync(MqttMessage.Text(_topics.Status, "offline"), timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsConnectionError(ex) || ex is OperationCanceledException)
            {
            }
        }

        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private static MqttConnectOptions Options(MqttSettings settings, string? password, string clientId, MqttMessage? will) => new()
    {
        Host = settings.Host,
        Port = settings.Port,
        UseTls = settings.UseTls,
        AllowUntrustedCertificate = settings.AllowUntrustedCertificate,
        Username = settings.Username,
        Password = string.IsNullOrEmpty(settings.Username) ? null : password,
        ClientId = clientId,
        Will = will,
    };

    private static bool IsConnectionError(Exception ex) =>
        ex is IOException or System.Net.Sockets.SocketException or MqttException or TimeoutException
            or System.Security.Authentication.AuthenticationException or ObjectDisposedException
            or ArgumentException;

    private sealed record Published(string Slug, string? Payload, string? Important, DateTimeOffset At, Dictionary<string, string> Announced);

    [LoggerMessage(LogLevel.Information, "MQTT: connected to {Host}:{Port} (encrypted: {Encrypted})")]
    private static partial void LogConnected(ILogger logger, string host, int port, bool encrypted);

    [LoggerMessage(LogLevel.Warning, "MQTT: can't publish to {Host}:{Port}: {Reason}")]
    private static partial void LogFailed(ILogger logger, string host, int port, string reason);
}
