using System.IO.Pipes;
using Microsoft.Extensions.Logging;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Integrations;
using WinNutNg.Core.Logging;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;

namespace WinNutNg.Service;

public sealed class ServiceHostOptions
{
    /// <summary>Holds settings.json and the logs. Defaults to <see cref="AppPaths.MachineDataDirectory"/>.</summary>
    public string? DataDirectory { get; init; }

    /// <summary>Lock the data folder down to Administrators and SYSTEM. Off for tests and a console run.</summary>
    public bool SecureDataDirectory { get; init; } = true;

    public string? PipeName { get; init; }

    public string Version { get; init; } = "0.0.0";

    public MonitoringEngineOptions? Engine { get; init; }

    public Func<NamedPipeServerStream, bool>? IsAdministrator { get; init; }

    /// <summary>For tests: who may ask for an update. See <see cref="EngineServerOptions.MayInstallUpdates"/>.</summary>
    public Func<NamedPipeServerStream, bool>? MayInstallUpdates { get; init; }

    /// <summary>Install new versions when <see cref="AutoUpdateSettings"/> says so. Only the installed service does.</summary>
    public bool AutoUpdate { get; init; }

    /// <summary>
    /// Copy events to the Windows event log when <see cref="LoggingSettings.WriteEventLog"/> says so. Only the installed
    /// service does, so tests and the console host leave the real log alone.
    /// </summary>
    public bool WriteEventLog { get; init; }

    /// <summary>Use these loggers instead of writing log files.</summary>
    public ILoggerFactory? Loggers { get; init; }
}

/// <summary>
/// Everything the service runs: machine-wide settings, the <see cref="MonitoringEngine"/> and the pipe the apps in each
/// session connect to. Separate from <see cref="WinNutService"/> so it can run in a console or a test.
/// </summary>
public sealed partial class ServiceHost : IAsyncDisposable
{
    /// <summary>The Windows service name, also used by the app to tell whether the service is installed.</summary>
    public const string ServiceName = "WinNUT-ng";

    private readonly ServiceHostOptions _options;
    private readonly SemaphoreSlim _applying = new(1, 1);
    private readonly bool _ownsLoggers;
    private SettingsStore _store = null!;
    private AppSettings _settings = new();
    private ILoggerFactory _loggers;
    private ILogger _log;
    private MonitoringEngine? _engine;
    private EngineServer? _server;
    private AutoUpdater? _autoUpdater;
    private IntegrationHost? _integrations;
    private WindowsEventLog? _eventLog;

    public ServiceHost(ServiceHostOptions? options = null)
    {
        _options = options ?? new ServiceHostOptions();
        _loggers = _options.Loggers ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
        _ownsLoggers = _options.Loggers is null;
        _log = _loggers.CreateLogger("WinNUT-ng.Service");
    }

    public string DataDirectory => _options.DataDirectory ?? AppPaths.MachineDataDirectory;

    public IUpsEngine Engine => _engine ?? throw new InvalidOperationException("The service hasn't started.");

    public AppSettings Settings => _settings;

    internal EngineServer Server => _server ?? throw new InvalidOperationException("The service hasn't started.");

    public void Start()
    {
        var note = _options.SecureDataDirectory ? MachineFolder.Secure(DataDirectory) : null;
        Directory.CreateDirectory(DataDirectory);

        _store = new SettingsStore(Path.Combine(DataDirectory, "settings.json"));
        _settings = _store.Load();

        if (_ownsLoggers && _settings.Logging.LogToFile)
        {
            _loggers = LoggerFactory.Create(builder => builder
                .SetMinimumLevel(LogLevel.Trace)
                .AddProvider(new FileLoggerProvider(Path.Combine(DataDirectory, "logs"), () => _settings.Logging.MinimumLevel,
                    _settings.Logging.RetainDays)));
            _log = _loggers.CreateLogger("WinNUT-ng.Service");
        }

        LogStarting(_log, _options.Version, _settings.Ups.Count);
        if (note is not null)
        {
            LogFolderSetAside(_log, note);
        }

        if (_store.LoadError is { } loadError)
        {
            LogSettingsUnreadable(_log, loadError);
        }

        var engineOptions = _options.Engine ?? new MonitoringEngineOptions();
        _engine = new MonitoringEngine(_settings.Ups, _settings.Power, _loggers,
            engineOptions with
            {
                HistoryDirectory = engineOptions.HistoryDirectory ?? DataDirectory,
                RequireTrustedPrograms = true,

                // As SYSTEM the service may control Hyper-V guests; null where Hyper-V isn't installed.
                HyperV = engineOptions.HyperV ?? Core.Platform.WmiHyperV.IfAvailable(),
            },
            _settings.Actions);
        _server = new EngineServer(_engine, new EngineServerOptions
        {
            PipeName = _options.PipeName ?? ServiceProtocol.PipeName,
            ServiceVersion = _options.Version,
            GetSettings = GetSettingsForClient,
            ApplySettingsAsync = ApplySettingsAsync,
            TestActionAsync = TestActionAsync,
            ExportSecrets = ExportSecrets,
            IsAdministrator = _options.IsAdministrator,
            MayInstallUpdates = _options.MayInstallUpdates,

            // Only the installed service updates itself; a console run or a test answers that it doesn't.
            InstallUpdateAsync = (request, ct) => _autoUpdater is { } updater
                ? updater.InstallNowAsync(request.Version, ct)
                : throw new NotSupportedException("This copy of the service doesn't install updates."),
        }, _loggers.CreateLogger<EngineServer>());

        if (_options.WriteEventLog)
        {
            _eventLog = WindowsEventLog.Attach(_engine, () => _settings.Logging.WriteEventLog, _log);
        }

        // Listen first: if another copy already serves the pipe, fail before monitoring twice.
        _server.Start();

        // The monitors wait for valid data before anything is decided, so starting before the network is up is safe:
        // they keep retrying, and a UPS nobody has heard from can't trigger a shutdown.
        _engine.Start();

        // MQTT and Prometheus, so they report with nobody logged on. Starting them only connects in the background.
        _integrations = new IntegrationHost(_engine, _options.Version, _loggers);
        _integrations.ApplyAsync(_settings.Integrations).GetAwaiter().GetResult();

        // For WinNUT-ng.exe --status, open to every local user like the UPS data.
        _integrations.StartStatusPipe(Core.Remote.StatusPipe.ServiceName, forEveryone: true);

        if (_options.AutoUpdate)
        {
            _autoUpdater = new AutoUpdater(() => _settings.AutoUpdate, _engine, _server, _options.Version, DataDirectory,
                _loggers.CreateLogger("WinNUT-ng.Update"));
            _autoUpdater.Start();
        }
    }

    public Task SuspendAsync() => _engine?.SuspendAsync() ?? Task.CompletedTask;

    public void Resume() => _engine?.Resume();

    /// <summary>
    /// Follows Windows' sleep and wake until disposed. Sleep waits (up to 5 seconds) for the monitors to stop and the
    /// countdown to pause, so nothing acts on data from before it.
    /// </summary>
    public IDisposable FollowSleep() => WinNutNg.Core.Platform.SleepNotifications.Follow(
        () => SuspendAsync().Wait(TimeSpan.FromSeconds(5)),
        Resume,
        _log);

    private ServiceSettings GetSettingsForClient()
    {
        var copy = SettingsStore.Clone(_settings);
        foreach (var profile in copy.Ups)
        {
            profile.ProtectedPassword = ServiceProtocol.MaskSecret(profile.ProtectedPassword);
        }

        // Webhook URLs and the like hold tokens: like passwords, only whether one is stored leaves the service.
        foreach (var action in copy.Actions)
        {
            ActionSecrets.Mask(action);
        }

        IntegrationSecrets.Mask(copy.Integrations);
        return new ServiceSettings
        {
            Ups = copy.Ups, Power = copy.Power, Logging = copy.Logging, Actions = copy.Actions, AutoUpdate = copy.AutoUpdate,
            Integrations = copy.Integrations,
        };
    }

    private async Task ApplySettingsAsync(ServiceSettings incoming, IReadOnlyDictionary<Guid, string> passwords,
        IReadOnlyDictionary<string, string> secrets)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        await _applying.WaitAsync().ConfigureAwait(false);
        try
        {
            var current = _settings;
            foreach (var profile in incoming.Ups ?? [])
            {
                if (passwords.TryGetValue(profile.Id, out var password))
                {
                    profile.ProtectedPassword = SecretProtector.ProtectForMachine(password);
                }
                else if (ServiceProtocol.IsMarker(profile.ProtectedPassword))
                {
                    // Stored, or stored but unreadable: keep it, so an unreadable one goes on being reported until replaced.
                    profile.ProtectedPassword = current.Ups.FirstOrDefault(p => p.Id == profile.Id)?.ProtectedPassword;
                }
                else
                {
                    // Anything else would be a value encrypted for some user, which the service can't read.
                    profile.ProtectedPassword = null;
                }
            }

            foreach (var action in incoming.Actions ?? [])
            {
                ActionSecrets.Merge(action, current.Actions.FirstOrDefault(a => a.Id == action.Id), secrets);
            }

            if (incoming.Integrations is { } integrations)
            {
                IntegrationSecrets.Merge(integrations, current.Integrations, secrets);
            }

            var updated = SettingsStore.Clone(current);
            updated.Ups = incoming.Ups ?? [];
            updated.Power = incoming.Power ?? new PowerSettings();
            updated.Logging = incoming.Logging ?? new LoggingSettings();
            updated.Actions = incoming.Actions ?? [];
            updated.AutoUpdate = incoming.AutoUpdate ?? current.AutoUpdate;
            updated.Integrations = incoming.Integrations ?? current.Integrations;
            updated.Normalize();
            _store.Save(updated);
            _settings = updated;
            LogSettingsChanged(_log, updated.Ups.Count);

            await _engine!.ApplyAsync(updated.Ups, updated.Power, updated.Actions).ConfigureAwait(false);
            await _integrations!.ApplyAsync(updated.Integrations).ConfigureAwait(false);
        }
        finally
        {
            _applying.Release();
        }
    }

    /// <summary>The Test button: runs an action from the settings window, which may not be saved yet.</summary>
    private Task<ActionNotice> TestActionAsync(EventAction action, IReadOnlyDictionary<string, string> secrets)
    {
        ArgumentNullException.ThrowIfNull(action);
        ActionSecrets.Merge(action, _settings.Actions.FirstOrDefault(a => a.Id == action.Id), secrets);
        return _engine!.TestActionAsync(action);
    }

    /// <summary>For a settings export: the stored secrets asked for, and the typed ones, encrypted with the passphrase.</summary>
    private EncryptedSecrets? ExportSecrets(IReadOnlyCollection<string> stored, IReadOnlyDictionary<string, string> typed, string passphrase)
    {
        var wanted = stored.ToHashSet(StringComparer.Ordinal);
        var secrets = SettingsTransfer.CollectSecrets(_settings)
            .Where(pair => wanted.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var (key, value) in typed)
        {
            secrets[key] = value;
        }

        if (secrets.Count == 0)
        {
            return null;
        }

        LogSecretsExported(_log, secrets.Count);
        return SettingsTransfer.Encrypt(secrets, passphrase);
    }

    public async ValueTask DisposeAsync()
    {
        LogStopping(_log);
        if (_autoUpdater is not null)
        {
            await _autoUpdater.DisposeAsync().ConfigureAwait(false);
        }

        if (_server is not null)
        {
            await _server.DisposeAsync().ConfigureAwait(false);
        }

        // Before the engine: "offline" goes out cleanly.
        if (_integrations is not null)
        {
            await _integrations.DisposeAsync().ConfigureAwait(false);
        }

        if (_engine is not null)
        {
            await _engine.DisposeAsync().ConfigureAwait(false);
        }

        _eventLog?.Dispose();
        _applying.Dispose();
        if (_ownsLoggers)
        {
            _loggers.Dispose();
        }
    }

    [LoggerMessage(LogLevel.Information, "WinNUT-ng service {Version} starting with {Count} UPS")]
    private static partial void LogStarting(ILogger logger, string version, int count);

    [LoggerMessage(LogLevel.Information, "WinNUT-ng service stopping")]
    private static partial void LogStopping(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "{Note}")]
    private static partial void LogFolderSetAside(ILogger logger, string note);

    [LoggerMessage(LogLevel.Error, "{Error}")]
    private static partial void LogSettingsUnreadable(ILogger logger, string error);

    [LoggerMessage(LogLevel.Information, "An administrator exported {Count} password(s) and secret(s), encrypted with a passphrase")]
    private static partial void LogSecretsExported(ILogger logger, int count);

    [LoggerMessage(LogLevel.Information, "Settings changed by an administrator; now {Count} UPS")]
    private static partial void LogSettingsChanged(ILogger logger, int count);
}
