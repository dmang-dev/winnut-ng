using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using WinNutNg.App.Localization;
using WinNutNg.App.Services;
using WinNutNg.App.ViewModels;
using WinNutNg.App.Views;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;
using WinNutNg.Core.Updates;

namespace WinNutNg.App;

/// <summary>
/// Owns the running pieces: one <see cref="UpsMonitor"/> per configured UPS, the shutdown coordinator, the tray
/// icon and the windows. Monitor and coordinator events arrive on background threads and are marshalled here.
/// </summary>
public sealed partial class AppController : IAsyncDisposable
{
    /// <summary>GitHub repository checked for new releases. Only releases newer than this build are offered.</summary>
    public const string UpdateRepository = "dmang-dev/winnut-ng";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private readonly Dispatcher _dispatcher;
    private readonly SettingsStore _store;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private readonly ShutdownCoordinator _coordinator;
    private readonly Dictionary<Guid, UpsSnapshot?> _previousSnapshots = [];
    private readonly Dictionary<Guid, MonitorState> _previousStates = [];
    private TrayIconService? _tray;
    private MainWindow? _mainWindow;
    private ShutdownWindow? _shutdownWindow;
    private SettingsWindow? _settingsWindow;
    private bool _exiting;
    private bool _suspended;

    public AppController(SettingsStore store, AppSettings settings, ILoggerFactory loggers)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _store = store;
        Settings = settings;
        _loggers = loggers;
        _log = loggers.CreateLogger("WinNUT-ng");
        Activity = new ActivityLog(loggers.CreateLogger("Activity"));
        Main = new MainViewModel(this, Activity);

        _coordinator = new ShutdownCoordinator(() => Settings.Power, logger: loggers.CreateLogger<ShutdownCoordinator>());
        _coordinator.CountdownStarted += (_, p) => _dispatcher.BeginInvoke(() => OnCountdownStarted(p));
        _coordinator.CountdownChanged += (_, p) => _dispatcher.BeginInvoke(() => _shutdownWindow?.ViewModel.Pending = p);
        _coordinator.CountdownCancelled += (_, c) => _dispatcher.BeginInvoke(() => OnCountdownCancelled(c));
        _coordinator.ExecuteRequested += (_, p) => _dispatcher.BeginInvoke(() => OnExecuteRequested(p));
    }

    public AppSettings Settings { get; private set; }

    public MainViewModel Main { get; }

    public ActivityLog Activity { get; }

    public static string Version =>
        typeof(AppController).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public void Start(bool showWindow)
    {
        _tray = new TrayIconService(this);
        _mainWindow = new MainWindow { DataContext = Main };
        _mainWindow.Closing += OnMainWindowClosing;
        _mainWindow.StateChanged += OnMainWindowStateChanged;

        BuildMonitors();
        UpdateTray();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        if (Settings.General.StartWithWindows)
        {
            SyncStartupEntry();
        }

        if (showWindow || Settings.Ups.Count == 0)
        {
            ShowMainWindow();
        }

        if (Settings.Updates.CheckOnStartup && (Settings.Updates.LastChecked is not { } last || DateTimeOffset.Now - last > TimeSpan.FromHours(20)))
        {
            _ = CheckForUpdatesAsync(userInitiated: false);
        }
    }

    #region Monitors

    private void BuildMonitors()
    {
        foreach (var profile in Settings.Ups)
        {
            var monitor = new UpsMonitor(profile, _loggers.CreateLogger($"Ups.{profile.UpsName}"));
            var vm = new UpsViewModel(monitor, () => Settings);
            monitor.SnapshotReceived += OnSnapshot;
            monitor.StateChanged += OnMonitorStateChanged;
            Main.Upses.Add(vm);
            monitor.Start();
        }

        Main.Selected = Main.Upses.FirstOrDefault(u => u.Profile.Id == Settings.General.SelectedUps) ?? Main.Upses.FirstOrDefault();
    }

    private async Task TearDownMonitorsAsync()
    {
        var upses = Main.Upses.ToList();
        Main.Upses.Clear();
        foreach (var vm in upses)
        {
            vm.Monitor.SnapshotReceived -= OnSnapshot;
            vm.Monitor.StateChanged -= OnMonitorStateChanged;
            _coordinator.ReportMonitorStopped(vm.Profile.Id);
        }

        await Task.WhenAll(upses.Select(u => u.Monitor.StopAsync()));
        _previousSnapshots.Clear();
        _previousStates.Clear();
    }

    private void OnSnapshot(object? sender, UpsSnapshot snapshot)
    {
        var monitor = (UpsMonitor)sender!;

        // Evaluate shutdown on the monitor thread so a busy UI can never delay it.
        _coordinator.Evaluate(monitor.Profile, snapshot);
        _dispatcher.BeginInvoke(() => OnSnapshotUi(monitor, snapshot));
    }

    private void OnSnapshotUi(UpsMonitor monitor, UpsSnapshot snapshot)
    {
        var vm = Find(monitor.Profile.Id);
        if (vm is null)
        {
            return;
        }

        vm.Refresh();
        _previousSnapshots.TryGetValue(monitor.Profile.Id, out var previous);
        foreach (var kind in UpsEventDetector.Detect(previous, snapshot))
        {
            var (key, severity) = kind switch
            {
                UpsEventKind.OnBattery => ("Event_OnBattery", Severity.Caution),
                UpsEventKind.OnLine => ("Event_OnLine", Severity.Success),
                UpsEventKind.LowBattery => ("Event_LowBattery", Severity.Critical),
                UpsEventKind.ReplaceBattery => ("Event_ReplaceBattery", Severity.Caution),
                UpsEventKind.Overload => ("Event_Overload", Severity.Critical),
                _ => ("Event_ForcedShutdown", Severity.Critical),
            };
            var message = Loc.Format(key, vm.ChargeText, vm.RuntimeText);
            Activity.Add(vm.Title, message, severity);
            Notify(vm.Title, message, severity >= Severity.Caution);
        }

        _previousSnapshots[monitor.Profile.Id] = snapshot;
        Main.NotifySelectedChanged();
        UpdateTray();
    }

    private void OnMonitorStateChanged(object? sender, MonitorState state)
    {
        var monitor = (UpsMonitor)sender!;

        // Like OnSnapshot, tell the coordinator on the monitor thread.
        switch (state)
        {
            case MonitorState.Reconnecting or MonitorState.Faulted:
                _coordinator.ReportConnectionLost(monitor.Profile, monitor.Latest);
                break;
            case MonitorState.Stopped:
                _coordinator.ReportMonitorStopped(monitor.Profile.Id);
                break;
        }

        _dispatcher.BeginInvoke(() =>
        {
            var vm = Find(monitor.Profile.Id);
            if (vm is null)
            {
                return;
            }

            vm.Refresh();
            _previousStates.TryGetValue(monitor.Profile.Id, out var before);
            _previousStates[monitor.Profile.Id] = state;

            switch (state)
            {
                case MonitorState.Connected when before == MonitorState.Reconnecting:
                    Activity.Add(vm.Title, Loc.Get("Event_Reconnected"), Severity.Success);
                    Notify(vm.Title, Loc.Get("Event_Reconnected"), important: false);
                    break;
                case MonitorState.Connected:
                    Activity.Add(vm.Title, Loc.Format("Event_Connected", monitor.ServerVersionShort ?? monitor.Profile.Host), Severity.Success);
                    break;
                case MonitorState.Reconnecting when before == MonitorState.Connected:
                    Activity.Add(vm.Title, Loc.Format("Event_ConnectionLost", monitor.LastError), Severity.Caution);
                    Notify(vm.Title, Loc.Format("Event_ConnectionLost", monitor.LastError), important: true);
                    break;
                case MonitorState.Faulted:
                    Activity.Add(vm.Title, Loc.Format("Event_ConnectFailed", monitor.LastError), Severity.Critical);
                    break;
                case MonitorState.Stopped when before is MonitorState.Connected && !_exiting && !_suspended:
                    Activity.Add(vm.Title, Loc.Get("Event_Disconnected"));
                    break;
            }

            Main.NotifySelectedChanged();
            UpdateTray();
        });
    }

    public async Task ToggleConnectionAsync(UpsViewModel ups)
    {
        if (Main.SelectedIsRunning)
        {
            await ups.Monitor.StopAsync();
        }
        else
        {
            ups.Monitor.Start();
        }

        ups.Refresh();
        Main.NotifySelectedChanged();
    }

    public async Task ReconnectAsync(UpsViewModel ups)
    {
        await ups.Monitor.StopAsync();
        ups.Monitor.Start();
        ups.Refresh();
    }

    public async Task ReconnectAllAsync()
    {
        foreach (var ups in Main.Upses.ToList())
        {
            await ReconnectAsync(ups);
        }
    }

    private UpsViewModel? Find(Guid id) => Main.Upses.FirstOrDefault(u => u.Profile.Id == id);

    private void UpdateTray()
    {
        if (_tray is null)
        {
            return;
        }

        // Show the UPS that powers this computer, falling back to the one selected in the window.
        var primary = Main.Upses.FirstOrDefault(u => u.Profile.PowersThisComputer) ?? Main.Selected;
        if (primary is null)
        {
            _tray.Update(TrayState.Disconnected, null, $"WinNUT-ng — {Loc.Get("Empty_Title")}");
            return;
        }

        var tooltip = string.Join("\n", Main.Upses.Select(u => u.Summary));
        _tray.Update(primary.TrayState, primary.Charge, tooltip);
    }

    private void Notify(string title, string message, bool important)
    {
        if (Settings.General.ShowNotifications)
        {
            _tray?.Notify(title, message, important);
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        _dispatcher.BeginInvoke(async () =>
        {
            if (e.Mode == PowerModes.Suspend)
            {
                _suspended = true;
                LogSuspend(_log);
                await Task.WhenAll(Main.Upses.Select(u => u.Monitor.StopAsync()));
            }
            else if (e.Mode == PowerModes.Resume && _suspended)
            {
                _suspended = false;
                LogResume(_log);
                foreach (var ups in Main.Upses)
                {
                    ups.Monitor.Start();
                }
            }
        });
    }

    #endregion

    #region Shutdown

    private void OnCountdownStarted(PendingShutdown pending)
    {
        Activity.Add(pending.UpsTitle, Loc.Get("Event_ShutdownStarted"), Severity.Critical);
        if (Settings.Power.Immediate)
        {
            return;
        }

        _shutdownWindow?.ForceClose();
        var vm = new ShutdownViewModel(_coordinator, Settings.Power, pending, Find);
        _shutdownWindow = new ShutdownWindow(vm);
        _shutdownWindow.Show();
        _shutdownWindow.Activate();
        Notify(pending.UpsTitle, vm.Reason, important: true);
    }

    private void OnCountdownCancelled(ShutdownCancellation cancellation)
    {
        var message = Loc.Get(cancellation.Reason switch
        {
            ShutdownCancelReason.User => "Event_ShutdownCancelledByUser",
            ShutdownCancelReason.ServerReachable => "Event_ShutdownCancelledServerBack",
            _ => "Event_ShutdownCancelled",
        });
        var pending = cancellation.Pending;
        Activity.Add(pending.UpsTitle, message, cancellation.Reason == ShutdownCancelReason.User ? Severity.Caution : Severity.Success);
        Notify(pending.UpsTitle, message, important: false);
        _shutdownWindow?.ForceClose();
        _shutdownWindow = null;
    }

    private void OnExecuteRequested(PendingShutdown pending)
    {
        var power = Settings.Power;
        _shutdownWindow?.ViewModel.MarkExecuted();

        if (power.TestMode || (Debugger.IsAttached && IsDebugBuild))
        {
            var message = Loc.Format("Event_TestModeExecuted", Loc.Get("PowerVerb_" + power.Action));
            Activity.Add(pending.UpsTitle, message, Severity.Caution);
            Notify(pending.UpsTitle, message, important: true);
            return;
        }

        Activity.Add(pending.UpsTitle, Loc.Format("Event_Executing", Loc.Get("PowerAction_" + power.Action)), Severity.Critical);
        _ = ExecutePowerActionAsync(power);
    }

    private async Task ExecutePowerActionAsync(PowerSettings power)
    {
        // Close our sessions cleanly first so upsd sees this client leave, but never let that delay the shutdown much.
        // A timeout or a failed stop is ignored: shutting down matters more than a tidy goodbye.
        await Task.WhenAll(Main.Upses.Select(u => u.Monitor.StopAsync()))
            .WaitAsync(TimeSpan.FromSeconds(3))
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        try
        {
            PowerActions.Execute(power.Action, power.ForceCloseApplications);
        }
#pragma warning disable CA1031 // Last resort: report it; there is nothing else to do.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogPowerActionFailed(_log, ex, power.Action);
            Activity.Add("WinNUT-ng", Loc.Format("Event_ExecuteFailed", ex.Message), Severity.Critical);
            MessageBox.Show(Loc.Format("Event_ExecuteFailed", ex.Message), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

#if DEBUG
    private const bool IsDebugBuild = true;
#else
    private const bool IsDebugBuild = false;
#endif

    #endregion

    #region Windows

    public void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    public void ToggleMainWindow()
    {
        if (_mainWindow is { IsVisible: true, WindowState: not WindowState.Minimized })
        {
            _mainWindow.Hide();
        }
        else
        {
            ShowMainWindow();
        }
    }

    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_exiting)
        {
            return;
        }

        if (Settings.General.CloseToTray)
        {
            e.Cancel = true;
            _mainWindow!.Hide();
        }
        else
        {
            e.Cancel = true;
            _ = ExitAsync();
        }
    }

    private void OnMainWindowStateChanged(object? sender, EventArgs e)
    {
        if (_mainWindow!.WindowState == WindowState.Minimized && Settings.General.MinimizeToTray)
        {
            _mainWindow.Hide();
        }
    }

    public void OpenSettings(bool addNew = false)
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }

        var vm = new SettingsViewModel(SettingsStore.Clone(Settings));
        if (addNew || vm.Profiles.Count == 0)
        {
            vm.AddProfile();
        }

        _settingsWindow = new SettingsWindow(vm) { Owner = _mainWindow is { IsVisible: true } ? _mainWindow : null };
        _settingsWindow.Saved += async (_, saved) => await ApplySettingsAsync(saved);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    public void OpenVariables(UpsViewModel ups)
    {
        var window = new VariablesWindow(new VariablesViewModel(ups)) { Owner = _mainWindow };
        window.Show();
    }

    public void OpenAbout() => new AboutWindow { Owner = _mainWindow }.ShowDialog();

    public static void OpenUrl(Uri url) =>
        Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    public static void OpenLogFolder()
    {
        Directory.CreateDirectory(AppPaths.LogDirectory);
        Process.Start(new ProcessStartInfo(AppPaths.LogDirectory) { UseShellExecute = true })?.Dispose();
    }

    #endregion

    /// <summary>
    /// Writes or removes the "Start with Windows" entry. Called on every start too, so the entry follows the exe when
    /// it is moved or a portable build is unpacked somewhere new (#67).
    /// </summary>
    private void SyncStartupEntry()
    {
        try
        {
            if (Environment.ProcessPath is { } exe)
            {
                StartupRegistration.Set(Settings.General.StartWithWindows, exe);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Activity.Add("WinNUT-ng", ex.Message, Severity.Caution);
        }
    }

    public async Task ApplySettingsAsync(AppSettings updated)
    {
        var languageChanged = updated.General.Language != Settings.General.Language;
        Settings = updated;
        Settings.General.SelectedUps = Main.Selected?.Profile.Id;
        _store.Save(Settings);

        SyncStartupEntry();

        App.ApplyTheme(Settings.General.Theme);
        await TearDownMonitorsAsync();
        BuildMonitors();
        UpdateTray();
        Activity.Add("WinNUT-ng", Loc.Get("Event_SettingsSaved"));

        if (languageChanged)
        {
            MessageBox.Show(Loc.Get("Settings_LanguageRestart"), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    public async Task CheckForUpdatesAsync(bool userInitiated)
    {
        try
        {
            var checker = new UpdateChecker(Http, UpdateRepository);
            var update = await checker.CheckAsync(Version, Settings.Updates.IncludePrereleases);
            Settings.Updates.LastChecked = DateTimeOffset.Now;
            _store.Save(Settings);

            if (update is not null)
            {
                Main.UpdateMessage = Loc.Format("Update_Available", update.Version);
                Main.UpdateUrl = update.Page;
                Activity.Add("WinNUT-ng", Main.UpdateMessage, Severity.Success);
            }
            else if (userInitiated)
            {
                MessageBox.Show(Loc.Format("Update_None", Version), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            LogUpdateFailed(_log, ex);
            if (userInitiated)
            {
                MessageBox.Show(Loc.Format("Update_Failed", ex.Message), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    public async Task ExitAsync()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        Settings.General.SelectedUps = Main.Selected?.Profile.Id;
        try
        {
            _store.Save(Settings);
        }
        catch (IOException ex)
        {
            LogSaveFailed(_log, ex);
        }

        await DisposeAsync();
        Application.Current.Shutdown();
    }

    public async ValueTask DisposeAsync()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        await TearDownMonitorsAsync();
        _coordinator.Dispose();
        _tray?.Dispose();
        _tray = null;
        _shutdownWindow?.ForceClose();
    }

    [LoggerMessage(LogLevel.Information, "System is suspending; pausing monitors")]
    private static partial void LogSuspend(ILogger logger);

    [LoggerMessage(LogLevel.Information, "System resumed; restarting monitors")]
    private static partial void LogResume(ILogger logger);

    [LoggerMessage(LogLevel.Critical, "Power action {Action} failed")]
    private static partial void LogPowerActionFailed(ILogger logger, Exception ex, PowerAction action);

    [LoggerMessage(LogLevel.Warning, "Update check failed")]
    private static partial void LogUpdateFailed(ILogger logger, Exception ex);

    [LoggerMessage(LogLevel.Error, "Could not save settings")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex);
}
