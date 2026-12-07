using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Integrations;

/// <summary>
/// Runs MQTT and the Prometheus endpoint for one engine, as the settings say: the app's in tray mode, the service's in
/// service mode. <see cref="ApplyAsync"/> restarts only what changed.
/// </summary>
public sealed partial class IntegrationHost : IAsyncDisposable
{
    private readonly IUpsEngine _engine;
    private readonly string _version;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private readonly TimeProvider _time;
    private readonly string _computerName;
    private readonly SemaphoreSlim _applying = new(1, 1);
    private MqttPublisher? _mqtt;
    private string? _mqttKey;
    private MetricsServer? _metrics;
    private string? _metricsKey;
    private PowerActionNotice? _lastNotice;
    private Remote.StatusPipe? _statusPipe;

    public IntegrationHost(IUpsEngine engine, string version, ILoggerFactory? loggers = null, TimeProvider? time = null,
        string? computerName = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _version = version;
        _loggers = loggers ?? NullLoggerFactory.Instance;
        _log = _loggers.CreateLogger("WinNutNg.Integrations");
        _time = time ?? TimeProvider.System;
        _computerName = computerName ?? Environment.MachineName;
        _engine.PowerActionReported += OnPowerAction;
    }

    /// <summary>Why the Prometheus endpoint isn't listening although it's turned on (its port is taken), or null.</summary>
    public string? MetricsProblem { get; private set; }

    public MqttPublisher? Mqtt => _mqtt;

    public int? MetricsPort => _metrics?.Port;

    public async Task ApplyAsync(IntegrationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _applying.WaitAsync().ConfigureAwait(false);
        try
        {
            var mqtt = settings.Mqtt;
            var mqttKey = mqtt.Enabled && mqtt.Host.Length > 0 ? JsonSerializer.Serialize(mqtt) : null;
            if (mqttKey != _mqttKey)
            {
                if (_mqtt is not null)
                {
                    await _mqtt.DisposeAsync().ConfigureAwait(false);
                    _mqtt = null;
                }

                if (mqttKey is not null)
                {
                    _mqtt = new MqttPublisher(_engine, Copy(mqtt), mqtt.Password, _version, _loggers.CreateLogger("WinNutNg.Mqtt"), _time,
                        _computerName);
                    _mqtt.Start();
                }

                _mqttKey = mqttKey;
            }

            var metrics = settings.Metrics;
            var metricsKey = metrics.Enabled ? $"{metrics.Port}|{metrics.AllowRemote}" : null;
            if (metricsKey != _metricsKey)
            {
                if (_metrics is not null)
                {
                    await _metrics.DisposeAsync().ConfigureAwait(false);
                    _metrics = null;
                }

                MetricsProblem = null;
                if (metricsKey is not null)
                {
                    var server = new MetricsServer(Render, _loggers.CreateLogger("WinNutNg.Metrics"), StatusJson);
                    try
                    {
                        server.Start(metrics.Port, metrics.AllowRemote);
                        _metrics = server;
                    }
                    catch (SocketException ex)
                    {
                        await server.DisposeAsync().ConfigureAwait(false);
                        MetricsProblem = ex.Message;
                        LogMetricsFailed(_log, metrics.Port, ex.Message);
                    }
                }

                _metricsKey = metricsKey;
            }
        }
        finally
        {
            _applying.Release();
        }
    }

    /// <summary>The metrics text, as the endpoint serves it.</summary>
    public string Render() => MetricsFormatter.Format(
        IntegrationState.From(_engine, Volatile.Read(ref _lastNotice), _time.GetUtcNow()),
        _version,
        _computerName);

    /// <summary>The status document, as <c>--status</c> and <c>/status.json</c> give it.</summary>
    public string StatusJson() => StatusReport.Json(
        IntegrationState.From(_engine, Volatile.Read(ref _lastNotice), _time.GetUtcNow()),
        _version,
        _computerName);

    /// <summary>
    /// Serves <see cref="StatusJson"/> on a pipe for <c>--status</c>: the service's to every local user, the app's to its
    /// own user. A name another process holds is logged and left.
    /// </summary>
    public void StartStatusPipe(string name, bool forEveryone)
    {
        if (_statusPipe is not null)
        {
            return;
        }

        var pipe = new Remote.StatusPipe(name, forEveryone, StatusJson, _log);
        try
        {
            pipe.Start();
            _statusPipe = pipe;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStatusPipeFailed(_log, name, ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _engine.PowerActionReported -= OnPowerAction;
        if (_statusPipe is not null)
        {
            await _statusPipe.DisposeAsync().ConfigureAwait(false);
            _statusPipe = null;
        }

        await _applying.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_mqtt is not null)
            {
                await _mqtt.DisposeAsync().ConfigureAwait(false);
                _mqtt = null;
            }

            if (_metrics is not null)
            {
                await _metrics.DisposeAsync().ConfigureAwait(false);
                _metrics = null;
            }
        }
        finally
        {
            _applying.Release();
        }

        _applying.Dispose();
    }

    private void OnPowerAction(object? sender, PowerActionNotice notice) => Volatile.Write(ref _lastNotice, notice);

    // The publisher keeps its own, so later edits to the settings object don't reach a running one.
    private static MqttSettings Copy(MqttSettings settings) =>
        JsonSerializer.Deserialize<MqttSettings>(JsonSerializer.Serialize(settings))!;

    [LoggerMessage(LogLevel.Warning, "Prometheus metrics: can't listen on port {Port}: {Reason}")]
    private static partial void LogMetricsFailed(ILogger logger, int port, string reason);

    [LoggerMessage(LogLevel.Warning, "Can't serve the status pipe {Name} for --status: {Reason}")]
    private static partial void LogStatusPipeFailed(ILogger logger, string name, string reason);
}
