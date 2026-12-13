using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Updates;

namespace WinNutNg.Service;

/// <summary>
/// Installs new versions by itself, once a day at the hour in <see cref="AutoUpdateSettings"/>, when no UPS is on
/// battery or out of touch and no shutdown is pending. Windows Installer can't close the apps in users' sessions from
/// the service's session, so the service asks them to close first and starts them again once the new version is in.
/// </summary>
internal sealed partial class AutoUpdater : IAsyncDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AppsCloseTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InstallerTimeout = TimeSpan.FromMinutes(10);

    private readonly Func<AutoUpdateSettings> _settings;
    private readonly IUpsEngine _engine;
    private readonly EngineServer _server;
    private readonly string _version;
    private readonly string _dataDirectory;
    private readonly ILogger _log;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly CancellationTokenSource _stopping = new();
    private readonly string _installFolder;

    /// <summary>One install at a time: the daily one or one an app asked for.</summary>
    private readonly SemaphoreSlim _installing = new(1, 1);
    private DateTime? _handledWindow;
    private DateTime? _heldBackWindow;
    private Task? _loop;

    public AutoUpdater(Func<AutoUpdateSettings> settings, IUpsEngine engine, EngineServer server, string version, string dataDirectory, ILogger log)
    {
        _settings = settings;
        _engine = engine;
        _server = server;
        _version = version;
        _dataDirectory = dataDirectory;
        _log = log;
        _installFolder = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
    }

    private string UpdateFolder => Path.Combine(_dataDirectory, "update");

    /// <summary>Written before the installer runs; whoever runs next (the new service, or this one if it failed) finishes up.</summary>
    private string MarkerPath => Path.Combine(_dataDirectory, "update-pending.json");

    private string AppExe => Path.Combine(_installFolder, UpdatePackage.ExeName);

    public void Start() => _loop = Task.Run(() => RunAsync(_stopping.Token));

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await FinishPreviousUpdateAsync(null, ct).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Tick);
            do
            {
                try
                {
                    await TickAsync(ct).ConfigureAwait(false);
                }
                catch (UpdateException ex)
                {
                    LogUpdateFailed(_log, ex.Message);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException
                                           or UnauthorizedAccessException or Win32Exception or InvalidOperationException or TaskCanceledException)
                {
                    LogUpdateFailed(_log, ex.Message);
                }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The service is stopping, perhaps for the installer.
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var settings = _settings();
        if (!settings.Enabled || AutoUpdateSchedule.CurrentWindow(DateTime.Now, settings.Hour) is not { } window || window == _handledWindow)
        {
            return;
        }

        if (HeldBackBy() is { } reason)
        {
            if (_heldBackWindow != window)
            {
                _heldBackWindow = window;
                LogHeldBack(_log, reason);
            }

            return;
        }

        // One try a day from here on, so that a failing download or installer isn't repeated every few minutes.
        _handledWindow = window;
        if (!await _installing.WaitAsync(0, ct).ConfigureAwait(false))
        {
            // An app asked for an update, which is under way.
            return;
        }

        try
        {
            var update = await new UpdateChecker(_http, UpdatePackage.Repository).CheckAsync(_version, includePrereleases: false, ct).ConfigureAwait(false);
            if (update is null)
            {
                LogUpToDate(_log, _version);
                return;
            }

            if (UpdatePackage.PickAsset(update, InstallKind.Msi, RuntimeInformation.ProcessArchitecture) is not { } asset)
            {
                LogNoFile(_log, update.Version);
                return;
            }

            var msi = await DownloadAsync(update, asset, ct).ConfigureAwait(false);
            if (HeldBackBy() is { } late)
            {
                // The power went while downloading: try again later in the window.
                _handledWindow = null;
                LogHeldBack(_log, late);
                return;
            }

            await InstallAsync(update.Version, msi, ct).ConfigureAwait(false);
        }
        finally
        {
            _installing.Release();
        }
    }

    /// <summary>
    /// Installs <paramref name="version"/> for an app that asked (its Update now), the same way as the automatic update
    /// but at once and whatever <see cref="AutoUpdateSettings"/> say. Returns once the release is downloaded and its
    /// checksum matches, and installs in the background; throws, with a message for the user, if it can't go ahead.
    /// </summary>
    public async Task InstallNowAsync(string version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        var ct = linked.Token;
        if (!await _installing.WaitAsync(0, ct).ConfigureAwait(false))
        {
            throw new UpdateException("An update is already being installed.");
        }

        var handedOver = false;
        try
        {
            if (HeldBackBy() is { } reason)
            {
                throw new UpdateException($"Not now: {reason}.");
            }

            // Only the newest release above this one, from the project's own repository: an app can't pick an older
            // or a foreign one.
            var update = await new UpdateChecker(_http, UpdatePackage.Repository)
                .CheckAsync(_version, includePrereleases: UpdateChecker.IsPrerelease(version), ct).ConfigureAwait(false);
            if (update is null)
            {
                throw new UpdateException($"{version} isn't newer than the installed {_version}.");
            }

            if (UpdateChecker.CompareVersions(update.Version, version) != 0)
            {
                throw new UpdateException($"The newest release is now {update.Version}. Check for updates again.");
            }

            if (UpdatePackage.PickAsset(update, InstallKind.Msi, RuntimeInformation.ProcessArchitecture) is not { } asset)
            {
                throw new UpdateException($"Release {update.Version} has no installer for this computer.");
            }

            LogRequested(_log, update.Version);
            var msi = await DownloadAsync(update, asset, ct).ConfigureAwait(false);
            if (HeldBackBy() is { } late)
            {
                throw new UpdateException($"Not now: {late}.");
            }

            handedOver = true;
            _ = Task.Run(() => InstallRequestedAsync(update.Version, msi), CancellationToken.None);
        }
        finally
        {
            if (!handedOver)
            {
                _installing.Release();
            }
        }
    }

    private async Task InstallRequestedAsync(string version, string msi)
    {
        try
        {
            // Let the reply reach the app before it is told to close.
            await Task.Delay(TimeSpan.FromSeconds(1), _stopping.Token).ConfigureAwait(false);
            await InstallAsync(version, msi, _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // The service is stopping, most likely for the installer.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException
                                   or JsonException)
        {
            LogUpdateFailed(_log, ex.Message);
        }
        finally
        {
            _installing.Release();
        }
    }

    /// <summary>
    /// Downloads the MSI and checks it against the release's signed SHA-256 and the one GitHub published; throws
    /// <see cref="UpdateException"/> if the release isn't signed or the file doesn't match.
    /// </summary>
    private async Task<string> DownloadAsync(UpdateInfo update, UpdateAsset asset, CancellationToken ct)
    {
        // The data folder is open to Administrators and SYSTEM only, so nobody can swap the file between the check and
        // the install.
        DeleteFolder(UpdateFolder);
        try
        {
            var download = await UpdatePackage.DownloadAsync(_http, update, asset, UpdateFolder, cancellationToken: ct).ConfigureAwait(false);
            LogSigned(_log, update.Version, download.Signer.Fingerprint);
            return download.Path;
        }
        catch (UpdateException ex) when (ex.Failure is UpdateFailure.NotSigned or UpdateFailure.BadSignature)
        {
            LogRefused(_log, update.Version, ex.Message);
            throw;
        }
    }

    /// <summary>Closes the apps, runs the installer and, if this service is still running afterwards, finishes up.</summary>
    private async Task InstallAsync(string version, string msi, CancellationToken ct)
    {
        var sessions = await CloseAppsAsync(version, ct).ConfigureAwait(false);
        var log = Path.Combine(UpdateFolder, "install.log");
        var marker = new PendingUpdate(version, sessions, log);
        await File.WriteAllTextAsync(MarkerPath, JsonSerializer.Serialize(marker), ct).ConfigureAwait(false);

        LogInstalling(_log, version, sessions.Count);
        using var installer = Process.Start(new ProcessStartInfo("msiexec.exe")
        {
            ArgumentList = { "/i", msi, "/qn", "/norestart", "/l*v", log },
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("msiexec didn't start.");

        // The installer stops this service on its way; the new one finishes up. Still here when it ends means it failed
        // early, or that it wants Windows restarted.
        await installer.WaitForExitAsync(ct).ConfigureAwait(false);
        await FinishPreviousUpdateAsync(installer.ExitCode, ct).ConfigureAwait(false);
    }

    /// <summary>Why updating has to wait, or null if it may go ahead.</summary>
    private string? HeldBackBy()
    {
        if (_engine.Pending is not null)
        {
            return "a shutdown is pending";
        }

        foreach (var ups in _engine.Upses)
        {
            if (ups.Snapshot?.IsOnBattery == true)
            {
                return $"{ups.Profile.DisplayName} is on battery";
            }

            if (ups.State == MonitorState.Reconnecting)
            {
                return $"{ups.Profile.DisplayName} has lost its connection";
            }
        }

        return null;
    }

    /// <summary>Asks every app from the install folder to close, and returns the sessions they ran in.</summary>
    private async Task<List<int>> CloseAppsAsync(string version, CancellationToken ct)
    {
        var apps = RunningApps();
        var sessions = apps.Select(p => p.SessionId).Where(s => s != 0).Distinct().Order().ToList();
        try
        {
            _server.NotifyUpdating(version);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(AppsCloseTimeout);
            try
            {
                await Task.WhenAll(apps.Select(p => p.WaitForExitAsync(timeout.Token))).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // An app that didn't answer, an older version, say: it is started again with the others.
                foreach (var app in apps.Where(p => !p.HasExited))
                {
                    LogEndingApp(_log, app.Id, app.SessionId);
                    try
                    {
                        app.Kill();
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    {
                        LogEndAppFailed(_log, app.Id, ex.Message);
                    }
                }
            }
        }
        finally
        {
            foreach (var app in apps)
            {
                app.Dispose();
            }
        }

        return sessions;
    }

    private List<Process> RunningApps()
    {
        var apps = new List<Process>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(UpdatePackage.ExeName)))
        {
            string? path = null;
            try
            {
                path = process.MainModule?.FileName;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // Gone, or not ours to look at.
            }

            if (path is not null && string.Equals(path, AppExe, StringComparison.OrdinalIgnoreCase))
            {
                apps.Add(process);
            }
            else
            {
                process.Dispose();
            }
        }

        return apps;
    }

    /// <summary>
    /// After an install: logs how it went and starts the apps again in the sessions they were closed in. Called by the
    /// new service when it starts (<paramref name="exitCode"/> null), or by this one if the installer ended and left it running.
    /// </summary>
    private async Task FinishPreviousUpdateAsync(int? exitCode, CancellationToken ct)
    {
        PendingUpdate? marker;
        try
        {
            marker = File.Exists(MarkerPath) ? JsonSerializer.Deserialize<PendingUpdate>(await File.ReadAllTextAsync(MarkerPath, ct).ConfigureAwait(false)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            LogUpdateFailed(_log, ex.Message);
            marker = null;
        }

        if (marker is null)
        {
            return;
        }

        if (exitCode is null)
        {
            // Started by the installer, which is still finishing: start the apps once it is done.
            await WaitForInstallerAsync(ct).ConfigureAwait(false);
        }

        var updated = string.Equals(_version, marker.Version, StringComparison.OrdinalIgnoreCase);
        if (updated)
        {
            LogUpdated(_log, marker.Version);
        }
        else if (exitCode == 3010)
        {
            LogNeedsRestart(_log, marker.Version);
        }
        else
        {
            LogInstallFailed(_log, marker.Version, exitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?", marker.Log);
        }

        foreach (var session in marker.Sessions)
        {
            try
            {
                SessionLauncher.Start(session, AppExe, "--autostart");
                LogAppStarted(_log, session);
            }
            catch (Win32Exception ex)
            {
                // Logged off in the meantime, most likely: the app starts at the next logon.
                LogAppStartFailed(_log, session, ex.Message);
            }
        }

        File.Delete(MarkerPath);
        if (updated)
        {
            DeleteFolder(UpdateFolder);
        }
    }

    private static async Task WaitForInstallerAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + InstallerTimeout;
        while (DateTime.UtcNow < deadline && IsInstallerRunning())
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Windows Installer holds this mutex while it installs anything.</summary>
    private static bool IsInstallerRunning()
    {
        if (Mutex.TryOpenExisting(@"Global\_MSIExecute", out var mutex))
        {
            mutex.Dispose();
            return true;
        }

        return false;
    }

    private void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogUpdateFailed(_log, ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _stopping.Dispose();
        _installing.Dispose();
        _http.Dispose();
    }

    private sealed record PendingUpdate(string Version, List<int> Sessions, string Log);

    [LoggerMessage(LogLevel.Information, "Update: release {Version} is signed by {Fingerprint}, a WinNUT-ng release key")]
    private static partial void LogSigned(ILogger logger, string version, string fingerprint);

    [LoggerMessage(LogLevel.Warning, "Update: refused release {Version}: {Reason}")]
    private static partial void LogRefused(ILogger logger, string version, string reason);

    [LoggerMessage(LogLevel.Information, "Automatic update: holding back, {Reason}")]
    private static partial void LogHeldBack(ILogger logger, string reason);

    [LoggerMessage(LogLevel.Information, "Update: an app asked for {Version}; downloading it")]
    private static partial void LogRequested(ILogger logger, string version);

    [LoggerMessage(LogLevel.Information, "Automatic update: {Version} is the latest version")]
    private static partial void LogUpToDate(ILogger logger, string version);

    [LoggerMessage(LogLevel.Warning, "Automatic update: release {Version} has no MSI for this computer")]
    private static partial void LogNoFile(ILogger logger, string version);

    [LoggerMessage(LogLevel.Warning, "Automatic update failed: {Message}")]
    private static partial void LogUpdateFailed(ILogger logger, string message);

    [LoggerMessage(LogLevel.Information, "Automatic update: installing {Version}, after closing the app in {Sessions} session(s)")]
    private static partial void LogInstalling(ILogger logger, string version, int sessions);

    [LoggerMessage(LogLevel.Warning, "Automatic update: ending app process {Id} in session {Session}, which didn't close")]
    private static partial void LogEndingApp(ILogger logger, int id, int session);

    [LoggerMessage(LogLevel.Warning, "Automatic update: could not end app process {Id}: {Message}")]
    private static partial void LogEndAppFailed(ILogger logger, int id, string message);

    [LoggerMessage(LogLevel.Information, "Automatic update: now running {Version}")]
    private static partial void LogUpdated(ILogger logger, string version);

    [LoggerMessage(LogLevel.Warning, "Automatic update: {Version} is installed once Windows restarts")]
    private static partial void LogNeedsRestart(ILogger logger, string version);

    [LoggerMessage(LogLevel.Error, "Automatic update: installing {Version} failed (code {Code}); the installer's log is {Log}")]
    private static partial void LogInstallFailed(ILogger logger, string version, string code, string log);

    [LoggerMessage(LogLevel.Information, "Automatic update: started the app again in session {Session}")]
    private static partial void LogAppStarted(ILogger logger, int session);

    [LoggerMessage(LogLevel.Warning, "Automatic update: could not start the app in session {Session}: {Message}")]
    private static partial void LogAppStartFailed(ILogger logger, int session, string message);
}
