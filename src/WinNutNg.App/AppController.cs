using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using WinNutNg.App.Localization;
using WinNutNg.App.Services;
using WinNutNg.App.ViewModels;
using WinNutNg.App.Views;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Integrations;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;
using WinNutNg.Core.Updates;

namespace WinNutNg.App;

/// <summary>
/// Owns the tray icon and the windows, and shows what the <see cref="IUpsEngine"/> reports. In tray mode the engine
/// runs in this process; in service mode it is the WinNUT-ng service, reached through an <see cref="EngineClient"/>.
/// Engine events arrive on background threads and are marshalled here.
/// </summary>
public sealed partial class AppController : IAsyncDisposable
{
    /// <summary>GitHub repository checked for new releases. Only releases newer than this build are offered.</summary>
    public const string UpdateRepository = UpdatePackage.Repository;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>For update files, which take longer than the 20 seconds a release check may.</summary>
    private static readonly HttpClient Downloads = new() { Timeout = TimeSpan.FromMinutes(30) };

    /// <summary>How long the service may be away, as it is while it restarts, before the user is told.</summary>
    private static readonly TimeSpan ServiceRestartGrace = TimeSpan.FromSeconds(15);

    private readonly Dispatcher _dispatcher;
    private readonly SettingsStore _store;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private readonly IUpsEngine _engine;
    private readonly List<UpsProfile> _userUps;
    private readonly PowerSettings _userPower;
    private readonly Dictionary<Guid, MonitorState> _previousStates = [];
    private TrayIconService? _tray;
    private MainWindow? _mainWindow;
    private ShutdownWindow? _shutdownWindow;
    private SettingsWindow? _settingsWindow;
    private SetupWindow? _setupWindow;
    private HistoryWindow? _historyWindow;
    private bool _exiting;

    /// <summary>The newer release the last check found, which "Update now" installs.</summary>
    private UpdateInfo? _pendingUpdate;
    private DispatcherTimer? _updateTimer;

    /// <summary>Counts changes of the connection to the service, on the UI thread.</summary>
    private int _serviceLoss;
    private bool _settingsOnly;
    private Task? _savingSettings;
    /// <summary>Read on the UI thread, to keep quiet about the monitors that sleep stops.</summary>
    private volatile bool _suspended;

    /// <summary>Tray mode: Windows' sleep and wake, which the service follows by itself.</summary>
    private IDisposable? _sleep;

    public AppController(SettingsStore store, AppSettings settings, ILoggerFactory loggers, IUpsEngine engine)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _store = store;
        Settings = settings;
        _loggers = loggers;
        _log = loggers.CreateLogger("WinNUT-ng");
        Activity = new ActivityLog(loggers.CreateLogger("Activity"));
        Main = new MainViewModel(this, Activity);

        // In service mode the UPS list and power settings come from the service; the user's own stay in their file.
        _userUps = settings.Ups;
        _userPower = settings.Power;

        _engine = engine;
        _engine.UpsChanged += (_, info) => _dispatcher.BeginInvoke(() => OnUpsChanged(info));
        _engine.Reconfigured += (_, _) => _dispatcher.BeginInvoke(RebuildUpses);
        _engine.CountdownStarted += (_, p) => _dispatcher.BeginInvoke(() => OnCountdownStarted(p));
        _engine.CountdownChanged += (_, p) => _dispatcher.BeginInvoke(() => _shutdownWindow?.ViewModel.Pending = p);
        _engine.CountdownCancelled += (_, c) => _dispatcher.BeginInvoke(() => OnCountdownCancelled(c));
        _engine.PowerActionReported += (_, n) => _dispatcher.BeginInvoke(() => OnPowerAction(n));
        _engine.EventRaised += (_, ev) => _dispatcher.BeginInvoke(() => OnUpsEvent(ev));
        _engine.ActionReported += (_, n) => _dispatcher.BeginInvoke(() => OnActionReported(n));
        if (_engine is EngineClient client)
        {
            client.ConnectionChanged += (_, _) => _dispatcher.BeginInvoke(OnServiceConnectionChanged);
            client.UpdateInstalling += (_, version) => _dispatcher.BeginInvoke(() => OnServiceInstallingUpdate(version));
        }
    }

    /// <summary>
    /// The service is about to install a new version and needs this app's files: close. The service starts the app again
    /// in this session once the new version is in.
    /// </summary>
    private void OnServiceInstallingUpdate(string version)
    {
        LogClosingForUpdate(_log, version);
        _ = ExitAsync();
    }

    public AppSettings Settings { get; private set; }

    /// <summary>Tray mode's MQTT and Prometheus; null in service mode and in the demo.</summary>
    private IntegrationHost? _integrations;

    /// <summary>Starts, restarts or stops MQTT and Prometheus as the settings say, and tells of a port that's taken.</summary>
    private async Task ApplyIntegrationsAsync()
    {
        if (_integrations is null)
        {
            return;
        }

        var before = _integrations.MetricsProblem;
        await _integrations.ApplyAsync(Settings.Integrations);
        if (_integrations.MetricsProblem is { } problem && problem != before)
        {
            Activity.Add("WinNUT-ng", Loc.Format("Metrics_PortTaken", Settings.Integrations.Metrics.Port, problem));
        }
    }

    /// <summary>The WinNUT-ng service does the monitoring; this app only shows it.</summary>
    public bool IsServiceMode => _engine is EngineClient;

    public IUpsEngine Engine => _engine;

    public MainViewModel Main { get; }

    public ActivityLog Activity { get; }

    /// <summary>Demo mode (<c>--demo</c>): a simulated UPS, nothing kept, nothing written outside the demo's folder.</summary>
    public static bool IsDemo { get; set; }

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

        RebuildUpses();
        if (_engine is MonitoringEngine local)
        {
            local.Start();
            _sleep = SleepNotifications.Follow(() => OnSuspending(local), () => OnResumed(local), _log);
            if (!IsDemo)
            {
                // Tray mode: MQTT and Prometheus run here, while this app runs. In service mode the service runs them.
                _integrations = new IntegrationHost(local, Version, _loggers);
                _integrations.StartStatusPipe(Core.Remote.StatusPipe.SessionName(Core.Remote.StatusPipe.CurrentSession), forEveryone: false);
                _ = ApplyIntegrationsAsync();
            }
        }
        else if (_engine is EngineClient client)
        {
            Activity.Add("WinNUT-ng", Loc.Get("Service_Mode"));
            client.Start();
            _ = WarnIfServiceUnreachableAsync(client);
        }

        if (Settings.General.StartWithWindows)
        {
            SyncStartupEntry();
        }

        if (showWindow || Settings.Ups.Count == 0)
        {
            ShowMainWindow();
        }

        // Nothing to watch yet: walk the user through setting up a UPS.
        if (Settings.Ups.Count == 0 && _engine is MonitoringEngine)
        {
            AddUps();
        }

        // At start, then every hour, so that a PC that stays on for weeks still hears of a new version within a day.
        _updateTimer = new DispatcherTimer(TimeSpan.FromHours(1), DispatcherPriority.Background, (_, _) => CheckForUpdatesIfDue(), _dispatcher);
        CheckForUpdatesIfDue();
    }

    private void CheckForUpdatesIfDue()
    {
        if (!IsDemo && Settings.Updates.CheckOnStartup && !Main.IsUpdating
            && (Settings.Updates.LastChecked is not { } last || DateTimeOffset.Now - last > TimeSpan.FromHours(20)))
        {
            _ = CheckForUpdatesAsync(userInitiated: false);
        }
    }

    #region UPSes

    /// <summary>Recreates the view models from the engine's UPS list, after start or a settings change.</summary>
    private void RebuildUpses()
    {
        var selected = Main.Selected?.Profile.Id ?? Settings.General.SelectedUps;
        var upses = _engine.Upses;
        if (IsServiceMode)
        {
            Settings.Ups = [.. upses.Select(u => u.Profile)];
            Settings.Power = _engine.Power;
        }

        Main.Upses.Clear();
        _previousStates.Clear();
        foreach (var info in upses)
        {
            Main.Upses.Add(new UpsViewModel(info, () => Settings, () => _engine.Pending));
            _previousStates[info.Profile.Id] = info.State;
        }

        Main.Selected = Main.Upses.FirstOrDefault(u => u.Profile.Id == selected) ?? Main.Upses.FirstOrDefault();
        Main.NotifySelectedChanged();
        UpdateTray();
    }

    private void OnUpsChanged(UpsInfo info)
    {
        var vm = Find(info.Profile.Id);
        if (vm is null)
        {
            return;
        }

        vm.Update(info);
        var id = info.Profile.Id;
        _previousStates.TryGetValue(id, out var before);
        if (info.State != before)
        {
            _previousStates[id] = info.State;
            OnStateChanged(vm, before, info);
        }

        Main.NotifySelectedChanged();
        UpdateTray();
    }

    /// <summary>Power and connection events, as the engine saw them (in service mode, the service).</summary>
    private void OnUpsEvent(UpsEvent e)
    {
        if (e.Cleared || Find(e.ProfileId) is not { } vm)
        {
            return;
        }

        (string Message, Severity Severity)? entry = e.Kind switch
        {
            UpsEventKind.OnBattery => (Loc.Format("Event_OnBattery", vm.ChargeText, vm.RuntimeText), Severity.Caution),
            UpsEventKind.OnLine => (Loc.Format("Event_OnLine", vm.ChargeText, vm.RuntimeText), Severity.Success),
            UpsEventKind.LowBattery => (Loc.Format("Event_LowBattery", vm.ChargeText, vm.RuntimeText), Severity.Critical),
            UpsEventKind.ReplaceBattery => (Loc.Format("Event_ReplaceBattery", vm.ChargeText, vm.RuntimeText), Severity.Caution),
            UpsEventKind.Overload => (Loc.Format("Event_Overload", vm.ChargeText, vm.RuntimeText), Severity.Critical),
            UpsEventKind.ForcedShutdown => (Loc.Format("Event_ForcedShutdown", vm.ChargeText, vm.RuntimeText), Severity.Critical),
            UpsEventKind.ConnectionLost => (Loc.Format("Event_ConnectionLost", e.Detail), Severity.Caution),
            UpsEventKind.ConnectionRestored => (Loc.Get("Event_Reconnected"), Severity.Success),
            UpsEventKind.BatteryTestStarted => (Loc.Get("Event_BatteryTestStarted"), Severity.Neutral),
            UpsEventKind.BatteryTestNotStarted => (Loc.Format("Event_BatteryTestNotStarted", e.Detail), Severity.Caution),
            UpsEventKind.BatteryTestResult => (Loc.Format("Event_BatteryTestResult", e.Detail),
                UpsEventDetector.IsPass(e.Detail) ? Severity.Success : Severity.Caution),
            UpsEventKind.BatteryAgeReached => (EventText.BatteryAge(e.Detail), Severity.Caution),
            UpsEventKind.PowerReturnRequested => (EventText.Describe(e), Severity.Caution),
            UpsEventKind.PowerReturnNotRequested => (EventText.Describe(e), Severity.Critical),

            // The countdown has its own window and Activity lines.
            _ => null,
        };
        if (entry is ({ } message, var severity))
        {
            Activity.Add(vm.Title, message, severity);
            Notify(vm.Title, message, important: severity >= Severity.Caution && e.Kind != UpsEventKind.ConnectionRestored);
        }
    }

    private void OnActionReported(ActionNotice notice)
    {
        // The detail can hold the program's output; the first line says what happened, the log has the rest.
        var detail = notice.Detail?.Split('\n', 2)[0];
        var (message, severity) = EventPresentation.DescribeAction(notice.Outcome, notice.ActionName, detail);
        Activity.Add(notice.UpsTitle, message, severity);
        if (severity >= Severity.Caution)
        {
            Notify(notice.UpsTitle, message, important: false);
        }
    }

    private void OnStateChanged(UpsViewModel vm, MonitorState before, UpsInfo info)
    {
        switch (info.State)
        {
            case MonitorState.Connected when before == MonitorState.Reconnecting:
            case MonitorState.Reconnecting when before == MonitorState.Connected:
                // Reported by the engine as ConnectionRestored / ConnectionLost events.
                break;
            case MonitorState.Connected:
                Activity.Add(vm.Title, Loc.Format("Event_Connected", info.ServerVersionShort ?? info.Profile.Host), Severity.Success);
                break;
            case MonitorState.Faulted when info.LastError == EngineClient.ServiceUnreachableMessage:
                // Said once for all UPSes by OnServiceConnectionChanged.
                break;
            case MonitorState.Faulted:
                Activity.Add(vm.Title, Loc.Format("Event_ConnectFailed", info.LastError), Severity.Critical);
                break;
            case MonitorState.Stopped when before is MonitorState.Connected && !_exiting && !_suspended:
                Activity.Add(vm.Title, Loc.Get("Event_Disconnected"));
                break;
        }
    }

    /// <summary>
    /// Without this, a service that never answers would look like "no UPS configured". Later losses of the connection
    /// are reported by <see cref="OnServiceConnectionChanged"/>.
    /// </summary>
    private async Task WarnIfServiceUnreachableAsync(EngineClient client)
    {
        await client.WaitForFirstContactAsync(TimeSpan.FromSeconds(10));
        if (!client.IsConnected && !_exiting)
        {
            Activity.Add("WinNUT-ng", Loc.Get("Service_Unreachable"), Severity.Critical);
            Main.SettingsWarning = Loc.Get("Service_Unreachable");
        }
    }

    private void OnServiceConnectionChanged()
    {
        if (_engine is not EngineClient client || _exiting)
        {
            return;
        }

        // Each change makes a pending warning out of date.
        var loss = ++_serviceLoss;
        if (client.IsConnected)
        {
            Activity.Add("WinNUT-ng", Loc.Format("Service_Connected", client.ServiceVersion ?? "?"), Severity.Success);
            if (Main.SettingsWarning == Loc.Get("Service_Unreachable"))
            {
                Main.SettingsWarning = null;
            }
        }
        else
        {
            _ = WarnIfServiceStaysAwayAsync(client, loss);
        }
    }

    /// <summary>
    /// A restart of the service, which every upgrade does, is over in seconds: telling the user to start it in
    /// services.msc would only alarm them. Warn if it is still away after <see cref="ServiceRestartGrace"/>.
    /// </summary>
    private async Task WarnIfServiceStaysAwayAsync(EngineClient client, int loss)
    {
        await Task.Delay(ServiceRestartGrace);
        if (loss != _serviceLoss || client.IsConnected || _exiting)
        {
            return;
        }

        Activity.Add("WinNUT-ng", Loc.Get("Service_Unreachable"), Severity.Critical);
        Notify("WinNUT-ng", Loc.Get("Service_Unreachable"), important: true);
    }

    public async Task ToggleConnectionAsync(UpsViewModel ups)
    {
        try
        {
            if (Main.SelectedIsRunning)
            {
                await _engine.StopMonitorAsync(ups.Profile.Id);
            }
            else
            {
                await _engine.StartMonitorAsync(ups.Profile.Id);
            }
        }
        catch (ServiceRequestException ex)
        {
            Activity.Add(ups.Title, ex.Message, Severity.Caution);
        }
    }

    public async Task ReconnectAsync(UpsViewModel ups)
    {
        try
        {
            await _engine.ReconnectAsync(ups.Profile.Id);
        }
        catch (ServiceRequestException ex)
        {
            Activity.Add(ups.Title, ex.Message, Severity.Caution);
        }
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

        var tooltip = string.Join("\n", Main.Upses.Select(u => u.TimeLeftShort is { } left ? $"{u.Summary} — {left}" : u.Summary));
        _tray.Update(primary.TrayState, primary.Charge, tooltip);
    }

    private void Notify(string title, string message, bool important)
    {
        if (Settings.General.ShowNotifications)
        {
            _tray?.Notify(title, message, important);
        }
    }

    // Tray mode only, on Windows' thread: sleep waits for this, so the monitors stop and the countdown pauses first.
    private void OnSuspending(MonitoringEngine local)
    {
        _suspended = true;
        try
        {
            local.SuspendAsync().Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // A monitor that fails to stop cleanly is closed anyway by sleep; going to sleep matters more.
        }
    }

    private void OnResumed(MonitoringEngine local)
    {
        local.Resume();

        // After the "stopped" updates that sleep queued for the UI thread, so they still count as sleep.
        _dispatcher.BeginInvoke(() => _suspended = false);
    }

    #endregion

    #region Shutdown

    /// <summary>Who a countdown is about: its UPSes, or the app itself for a schedule.</summary>
    private static string SourceOf(PendingShutdown pending) => pending.IsScheduled ? "WinNUT-ng" : pending.UpsTitle;

    private void OnCountdownStarted(PendingShutdown pending)
    {
        Activity.Add(SourceOf(pending), Loc.Get(pending.IsScheduled ? "Event_ScheduleStarted" : "Event_ShutdownStarted"), Severity.Critical);
        var power = _engine.Power;
        if (power.Immediate)
        {
            return;
        }

        _shutdownWindow?.ForceClose();
        var vm = new ShutdownViewModel(_engine, power, pending, Find);
        _shutdownWindow = new ShutdownWindow(vm);
        _shutdownWindow.Show();
        _shutdownWindow.Activate();
        Notify(SourceOf(pending), vm.Reason, important: true);
    }

    private void OnCountdownCancelled(ShutdownCancellation cancellation)
    {
        var pending = cancellation.Pending;
        if (cancellation.Reason == ShutdownCancelReason.Superseded)
        {
            // A power event's countdown replaces the scheduled one; its own start follows at once.
            _shutdownWindow?.ForceClose();
            _shutdownWindow = null;
            return;
        }

        var message = Loc.Get(cancellation.Reason switch
        {
            ShutdownCancelReason.User when pending.IsScheduled => "Event_ScheduleCancelledByUser",
            ShutdownCancelReason.User => "Event_ShutdownCancelledByUser",
            ShutdownCancelReason.ServerReachable => "Event_ShutdownCancelledServerBack",
            ShutdownCancelReason.ServiceStopped => "Event_ShutdownCancelledServiceStopped",
            ShutdownCancelReason.Resumed => "Event_ShutdownEndedOnWake",
            _ => "Event_ShutdownCancelled",
        });
        Activity.Add(SourceOf(pending), message, cancellation.Reason switch
        {
            ShutdownCancelReason.User or ShutdownCancelReason.ServiceStopped => Severity.Caution,
            ShutdownCancelReason.Resumed => Severity.Neutral,
            _ => Severity.Success,
        });
        Notify(SourceOf(pending), message, important: false);
        _shutdownWindow?.ForceClose();
        _shutdownWindow = null;
    }

    private void OnPowerAction(PowerActionNotice notice)
    {
        var pending = notice.Pending;
        switch (notice.Outcome)
        {
            case PowerActionOutcome.Preparing:
                _shutdownWindow?.ViewModel.MarkPreparing();
                Activity.Add(SourceOf(pending), Loc.Get("Shutdown_Preparing"), Severity.Caution);
                break;
            case PowerActionOutcome.Simulated:
                _shutdownWindow?.ViewModel.MarkExecuted();
                var simulated = Loc.Get("Event_TestModeExecuted_" + notice.Action);
                Activity.Add(SourceOf(pending), simulated, Severity.Caution);
                Notify(SourceOf(pending), simulated, important: true);
                break;
            case PowerActionOutcome.Executing:
                _shutdownWindow?.ViewModel.MarkExecuted();
                Activity.Add(SourceOf(pending), Loc.Get("Event_Executing_" + notice.Action), Severity.Critical);
                break;
            case PowerActionOutcome.ShuttingDownInstead:
                _shutdownWindow?.ViewModel.MarkExecuted();
                var instead = Loc.Get(notice.Action == PowerAction.Sleep ? "Event_SleepUnavailable" : "Event_HibernateUnavailable");
                Activity.Add(SourceOf(pending), notice.Error is { } why ? $"{instead} ({why})" : instead, Severity.Critical);
                Notify(SourceOf(pending), instead, important: true);
                break;
            case PowerActionOutcome.Failed:
                Activity.Add("WinNUT-ng", Loc.Format("Event_ExecuteFailed", notice.Error), Severity.Critical);
                Dialog.Show(null, Loc.Format("Event_ExecuteFailed", notice.Error), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Error);
                break;
        }
    }

#if DEBUG
    public const bool IsDebugBuild = true;
#else
    public const bool IsDebugBuild = false;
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

    /// <summary>
    /// The first UPS in tray mode gets the setup, which finds the server on the network; any other, and the service's,
    /// get Settings.
    /// </summary>
    public void AddUps()
    {
        if (_setupWindow is not null)
        {
            _setupWindow.Activate();
            return;
        }

        if (Settings.Ups.Count > 0 || _engine is not MonitoringEngine || IsDemo)
        {
            OpenSettings(addNew: true);
            return;
        }

        var vm = new SetupViewModel(Settings);
        _setupWindow = new SetupWindow(vm) { Owner = _mainWindow is { IsVisible: true } ? _mainWindow : null };
        vm.Finished += async (_, finished) =>
        {
            _setupWindow?.Close();
            await ApplySettingsAsync(finished);
        };
        _setupWindow.Closed += (_, _) => _setupWindow = null;
        _setupWindow.Show();
        _setupWindow.Activate();
    }

    public void OpenSettings(bool addNew = false)
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }

        if (_engine is EngineClient client)
        {
            _ = OpenServiceSettingsAsync(client, addNew);
            return;
        }

        var vm = new SettingsViewModel(SettingsStore.Clone(Settings), serviceMode: false,
            testAction: _engine is MonitoringEngine local ? a => local.TestActionAsync(a) : null);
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

    /// <summary>
    /// The settings window in service mode. The UPS list, shutdown and logging settings are the service's and need an
    /// administrator: without elevation, a second copy of the app is started elevated with <c>--service-settings</c>.
    /// </summary>
    private async Task OpenServiceSettingsAsync(EngineClient client, bool addNew)
    {
        if (!client.IsConnected)
        {
            Dialog.Show(null, Loc.Get("Service_Unreachable"), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
            EndSettingsOnly();
            return;
        }

        if (!client.IsAdministrator)
        {
            if (_settingsOnly)
            {
                Dialog.Show(null, Loc.Get("Service_NeedsAdmin"), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
                EndSettingsOnly();
            }
            else
            {
                RelaunchElevatedForSettings();
            }

            return;
        }

        ServiceSettings remote;
        try
        {
            remote = await client.GetSettingsAsync();
        }
        catch (ServiceRequestException ex)
        {
            Dialog.Show(null, Loc.Format("Service_RequestFailed", ex.Message), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
            EndSettingsOnly();
            return;
        }

        var working = SettingsStore.Clone(Settings);
        working.Ups = remote.Ups;
        working.Power = remote.Power;
        working.Logging = remote.Logging;
        working.Actions = remote.Actions;
        working.AutoUpdate = remote.AutoUpdate ?? new AutoUpdateSettings();
        working.Integrations = remote.Integrations ?? new IntegrationSettings();
        if (working.Ups.Count == 0 && _userUps.Count > 0)
        {
            // A new service: start from the UPSes this user set up in tray mode. Their passwords are encrypted for this
            // user, so they are decrypted here and sent along when the settings are saved.
            var copy = SettingsStore.Clone(new AppSettings { Ups = _userUps, Power = _userPower });
            working.Ups = copy.Ups;
            working.Power = copy.Power;
        }

        // Stored secrets stay in the service: it encrypts them for an export.
        var vm = new SettingsViewModel(working, serviceMode: true, testAction: a => client.TestActionAsync(a),
            exportSecrets: (settings, passphrase) => client.ExportSecretsAsync(settings, passphrase));
        if (addNew || vm.Profiles.Count == 0)
        {
            vm.AddProfile();
        }

        _settingsWindow = new SettingsWindow(vm) { Owner = _mainWindow is { IsVisible: true } ? _mainWindow : null };
        _settingsWindow.Saved += (_, saved) => _savingSettings = ApplyServiceSettingsAsync(client, saved);
        _settingsWindow.Closed += async (_, _) =>
        {
            _settingsWindow = null;
            if (_savingSettings is { } saving)
            {
                await saving;
            }

            EndSettingsOnly();
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private async Task ApplyServiceSettingsAsync(EngineClient client, AppSettings saved)
    {
        // Passwords typed in here are encrypted for this user; the service needs them in plain text to encrypt for the
        // machine. A profile still marked as stored keeps the password the service has.
        var passwords = new Dictionary<Guid, string>();
        foreach (var profile in saved.Ups)
        {
            if (profile.ProtectedPassword is null || ServiceProtocol.IsMarker(profile.ProtectedPassword))
            {
                continue;
            }

            if (profile.Password is { Length: > 0 } plain)
            {
                passwords[profile.Id] = plain;
            }

            profile.ProtectedPassword = null;
        }

        // The same for webhook URLs and other action secrets, and the MQTT password.
        var secrets = ActionSecrets.TakeForService(saved.Actions);
        IntegrationSecrets.TakeForService(saved.Integrations, secrets);

        try
        {
            await client.SetSettingsAsync(new ServiceSettings
                {
                    Ups = saved.Ups, Power = saved.Power, Logging = saved.Logging, Actions = saved.Actions, AutoUpdate = saved.AutoUpdate,
                    Integrations = saved.Integrations,
                },
                passwords, secrets);
        }
        catch (ServiceRequestException ex)
        {
            Dialog.Show(null, Loc.Format("Service_RequestFailed", ex.Message), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // The rest is this user's own.
        var languageChanged = saved.General.Language != Settings.General.Language;
        Settings.General = saved.General;
        Settings.Display = saved.Display;
        Settings.Updates = saved.Updates;
        SaveUserSettings(takeStored: false);
        SyncStartupEntry();
        App.ApplyTheme(Settings.General.Theme);
        Activity.Add("WinNUT-ng", Loc.Get("Event_SettingsSaved"));
        if (languageChanged && !_settingsOnly)
        {
            Dialog.Show(null, Loc.Get("Settings_LanguageRestart"), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void RelaunchElevatedForSettings()
    {
        var args = "--service-settings";
        if (Environment.GetEnvironmentVariable(ServiceProtocol.PipeNameVariable) is { Length: > 0 } pipe)
        {
            // An elevated process doesn't inherit this process's environment.
            args += $" --pipe \"{pipe}\"";
        }

        try
        {
            if (Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = true, Verb = "runas" }) is { } elevated)
            {
                _ = ReloadUserSettingsAfterAsync(elevated);
            }
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // The user said no to the elevation prompt.
        }
    }

    /// <summary>
    /// The elevated copy saves this user's own settings (General, Display, Updates) as well as the service's. Once it
    /// has closed, take them, so this copy works with them and doesn't write its older ones back.
    /// </summary>
    private async Task ReloadUserSettingsAfterAsync(Process elevated)
    {
        using (elevated)
        {
            try
            {
                await elevated.WaitForExitAsync();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // No handle to wait on: SaveUserSettings still takes the saved settings before it writes.
            }
        }

        if (_exiting || StoredUserSettings() is not { } stored)
        {
            return;
        }

        var languageChanged = stored.General.Language != Settings.General.Language;
        TakeUserSettings(stored);
        App.ApplyTheme(Settings.General.Theme);
        if (languageChanged)
        {
            Dialog.Show(null, Loc.Get("Settings_LanguageRestart"), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    /// <summary>This user's settings as saved, or null when there are none or they can't be read just now.</summary>
    private AppSettings? StoredUserSettings()
    {
        if (!_store.Exists)
        {
            return null;
        }

        try
        {
            var stored = _store.Load();
            return _store.LoadError is null ? stored : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Takes this user's own settings as saved, keeping what only this copy changes: the selected UPS and the last update check.</summary>
    private void TakeUserSettings(AppSettings stored)
    {
        var selected = Settings.General.SelectedUps;
        var lastChecked = Settings.Updates.LastChecked;
        Settings.General = stored.General;
        Settings.Display = stored.Display;
        Settings.Updates = stored.Updates;
        Settings.General.SelectedUps = selected ?? stored.General.SelectedUps;
        if (lastChecked > (stored.Updates.LastChecked ?? DateTimeOffset.MinValue))
        {
            Settings.Updates.LastChecked = lastChecked;
        }
    }

    /// <summary>
    /// Runs only the service's settings window, in the elevated copy started by <see cref="RelaunchElevatedForSettings"/>.
    /// The app exits when the window closes.
    /// </summary>
    public async Task RunSettingsOnlyAsync()
    {
        _settingsOnly = true;
        if (_engine is not EngineClient client)
        {
            EndSettingsOnly();
            return;
        }

        client.Start();
        await client.WaitForFirstContactAsync(TimeSpan.FromSeconds(5));
        OpenSettings();
    }

    private void EndSettingsOnly()
    {
        if (_settingsOnly)
        {
            _ = ExitAsync();
        }
    }

    public void OpenVariables(UpsViewModel ups)
    {
        var window = new VariablesWindow(new VariablesViewModel(ups, _engine)) { Owner = _mainWindow };
        window.Show();
    }

    public void OpenCommands(UpsViewModel ups)
    {
        var window = new CommandsWindow(new CommandsViewModel(ups, _engine)) { Owner = _mainWindow };
        window.Show();
    }

    public void OpenHistory(HistoryTab tab)
    {
        if (_historyWindow is { IsLoaded: true })
        {
            _historyWindow.SelectTab(tab);
            _historyWindow.Activate();
            return;
        }

        _historyWindow = new HistoryWindow(new ChartViewModel(_engine, Main.Selected?.Profile.Id), new EventLogViewModel(_engine),
            new HistoryViewModel(_engine), new EnergyViewModel(_engine, Settings.Display), new BatteryViewModel(_engine), tab)
        {
            Owner = _mainWindow is { IsVisible: true } ? _mainWindow : null,
        };
        _historyWindow.Closed += (_, _) => _historyWindow = null;
        _historyWindow.Show();
    }

    public void OpenAbout() => new AboutWindow { Owner = _mainWindow, DataContext = Main }.ShowDialog();

    public static void OpenUrl(Uri url) =>
        Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    public static void OpenLogFolder()
    {
        Directory.CreateDirectory(AppPaths.LogDirectory);
        Process.Start(new ProcessStartInfo(AppPaths.LogDirectory) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>
    /// Saves this user's own settings. In service mode the UPS list and power settings in memory are the service's;
    /// the user's file keeps its own, for when the service is removed.
    /// </summary>
    /// <param name="takeStored">False when these settings were just edited here and are the ones to keep.</param>
    private void SaveUserSettings(bool takeStored = true)
    {
        if (!IsServiceMode)
        {
            _store.Save(Settings);
            return;
        }

        // The elevated copy may have saved this user's settings since this copy read them: start from those, so a save here
        // (on exit, or after an update check) doesn't put the older ones back.
        if (takeStored && !_settingsOnly && StoredUserSettings() is { } stored)
        {
            TakeUserSettings(stored);
        }

        var copy = SettingsStore.Clone(Settings);
        copy.Ups = [.. _userUps.Select(u => u.Clone())];
        copy.Power = _userPower;
        _store.Save(copy);
    }

    /// <summary>The session is ending or an installer is closing the app: keep the selected UPS and any unsaved state.</summary>
    public void SaveOnSessionEnd()
    {
        if (_exiting || _settingsOnly)
        {
            return;
        }

        Settings.General.SelectedUps = Main.Selected?.Profile.Id;
        try
        {
            SaveUserSettings();
        }
        catch (IOException ex)
        {
            LogSaveFailed(_log, ex);
        }
    }

    #endregion

    /// <summary>
    /// Writes or removes the "Start with Windows" entry. Called on every start too, so the entry follows the exe when
    /// it is moved or a portable build is unpacked somewhere new (#67).
    /// </summary>
    private void SyncStartupEntry()
    {
        // The demo's settings are thrown away; an entry would start the real app without them.
        if (IsDemo)
        {
            return;
        }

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
        if (_engine is MonitoringEngine local)
        {
            // Raises Reconfigured, which rebuilds the view models.
            await local.ApplyAsync(Settings.Ups, Settings.Power, Settings.Actions);
            await ApplyIntegrationsAsync();
        }

        Activity.Add("WinNUT-ng", Loc.Get("Event_SettingsSaved"));

        if (languageChanged)
        {
            Dialog.Show(null, Loc.Get("Settings_LanguageRestart"), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    public async Task CheckForUpdatesAsync(bool userInitiated)
    {
        try
        {
            if (IsServiceMode && !_settingsOnly && StoredUserSettings() is { } stored)
            {
                // Include pre-releases may have been changed in the elevated settings window since.
                TakeUserSettings(stored);
            }

            var checker = new UpdateChecker(Http, UpdateRepository);
            var update = await checker.CheckAsync(Version, Settings.Updates.IncludePrereleases);
            Settings.Updates.LastChecked = DateTimeOffset.Now;
            SaveUserSettings();

            if (Main.IsUpdating)
            {
                // Installing what an earlier check found: leave the banner showing that.
            }
            else if (update is not null)
            {
                var known = _pendingUpdate?.Version == update.Version;
                _pendingUpdate = update;
                Main.AvailableUpdate = update.Version;
                Main.UpdateMessage = Loc.Format("Update_Available", update.Version);
                Main.UpdateUrl = update.Page;
                if (!known)
                {
                    Activity.Add("WinNUT-ng", Main.UpdateMessage, Severity.Success);
                }
            }
            else if (userInitiated)
            {
                Dialog.Show(null, Loc.Format("Update_None", Version), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            LogUpdateFailed(_log, ex);
            if (userInitiated)
            {
                Dialog.Show(null, Loc.Format("Update_Failed", ex.Message), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    /// <summary>
    /// Downloads the release found by the last check, checks it against the SHA-256 GitHub published and installs it: the
    /// MSI upgrades in place, a portable copy swaps its exe and starts again. A package manager's install is left to the
    /// package manager. Never while a UPS is on battery or a shutdown is pending, when a restart could cost the shutdown.
    /// </summary>
    public async Task InstallUpdateAsync()
    {
        if (_pendingUpdate is not { } update || Main.IsUpdating)
        {
            return;
        }

        if (_shutdownWindow is not null || Main.Upses.Any(u => u.Snapshot?.IsOnBattery == true || u.State == MonitorState.Reconnecting))
        {
            Dialog.Show(_mainWindow, Loc.Get("Update_NotDuringOutage"), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var kind = Updater.Kind;
        if (UpdatePackage.PackageManagerCommand(kind) is { } command)
        {
            try
            {
                Clipboard.SetText(command);
            }
            catch (ExternalException)
            {
                // Another app has the clipboard open; the command is in the message anyway.
            }

            Dialog.Show(_mainWindow, Loc.Format("Update_PackageManager", command), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (UpdatePackage.PickAsset(update, kind, RuntimeInformation.ProcessArchitecture) is not { } asset)
        {
            Dialog.Show(_mainWindow, Loc.Get("Update_NoFile"), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (kind == InstallKind.Msi && _engine is EngineClient service && await InstallThroughServiceAsync(service, update))
        {
            return;
        }

        Main.IsUpdating = true;
        Main.UpdateProgress = 0;
        Main.UpdateMessage = Loc.Format("Update_Downloading", update.Version);
        try
        {
            var download = await UpdatePackage.DownloadAsync(Downloads, update, asset, Updater.DownloadFolder, new Progress<double>(p => Main.UpdateProgress = p));
            var file = download.Path;
            LogUpdateSigned(_log, update.Version, download.Signer.Fingerprint);
            Main.UpdateProgress = null;
            Main.UpdateMessage = Loc.Format("Update_Installing", update.Version);
            LogInstallingUpdate(_log, update.Version, kind, file);
            if (kind == InstallKind.Msi)
            {
                await InstallMsiAsync(update, file);
            }
            else
            {
                await InstallPortableAsync(file);
            }
        }
        catch (UpdateException ex)
        {
            LogUpdateInstallFailed(_log, ex);
            var message = ex.Failure switch
            {
                UpdateFailure.Download => Loc.Format("Update_DownloadFailed", ex.Message),
                UpdateFailure.NoChecksum => Loc.Get("Update_NoChecksum"),
                UpdateFailure.ChecksumMismatch => Loc.Get("Update_ChecksumMismatch"),
                UpdateFailure.NotSigned => Loc.Format("Update_NotSigned", update.Version),
                UpdateFailure.BadSignature => Loc.Format("Update_BadSignature", update.Version),
                _ => Loc.Format("Update_InstallFailed", ex.Message),
            };
            Dialog.Show(_mainWindow, message, "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception)
        {
            LogUpdateInstallFailed(_log, ex);
            Dialog.Show(_mainWindow, Loc.Format("Update_InstallFailed", ex.Message), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (!_exiting)
            {
                Main.IsUpdating = false;
                Main.UpdateProgress = null;
                Main.UpdateMessage = Loc.Format("Update_Available", update.Version);
            }
        }
    }

    /// <summary>
    /// In service mode the service installs the update, as it does its automatic ones: no permission prompt and no
    /// installer window, either of which can open unseen behind other windows. It tells this app to close once it starts
    /// the installer and starts it again afterwards. False when the service won't (a standard user's account, or a
    /// service too old to know how), to install from here as before.
    /// </summary>
    private async Task<bool> InstallThroughServiceAsync(EngineClient service, UpdateInfo update)
    {
        Main.IsUpdating = true;
        Main.UpdateProgress = null;
        Main.UpdateMessage = Loc.Format("Update_Installing", update.Version);
        try
        {
            await service.InstallUpdateAsync(update.Version);
            LogServiceInstalling(_log, update.Version);

            // Normally closed by the service within seconds; should that never come, don't say "Installing" forever.
            _ = Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ => ShowUpdateAvailable(update), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
            return true;
        }
        catch (ServiceRequestException ex) when (ex.IsDenied || ex.IsUnsupported)
        {
            LogServiceWontInstall(_log, ex.Message);
            ShowUpdateAvailable(update);
            return false;
        }
        catch (Exception ex) when (ex is ServiceRequestException or TimeoutException)
        {
            LogUpdateInstallFailed(_log, ex);
            ShowUpdateAvailable(update);
            Dialog.Show(_mainWindow, Loc.Format("Update_InstallFailed", ex.Message), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
            return true;
        }
    }

    private void ShowUpdateAvailable(UpdateInfo update)
    {
        if (!_exiting)
        {
            Main.IsUpdating = false;
            Main.UpdateProgress = null;
            Main.UpdateMessage = Loc.Format("Update_Available", update.Version);
        }
    }

    private async Task InstallMsiAsync(UpdateInfo update, string msi)
    {
        var log = Path.Combine(Updater.DownloadFolder, "install.log");
        int code;
        Main.UpdateMessage = Loc.Format("Update_InstallingAskPermission", update.Version);
        using (var installer = Updater.StartMsi(msi, log))
        {
            // Restart Manager usually closes this app part way through, and starts the new version afterwards.
            await installer.WaitForExitAsync();
            code = installer.ExitCode;
        }

        LogMsiFinished(_log, code);
        switch (code)
        {
            case 0:
                // Still running, so Restart Manager didn't need to close this copy: start the new one.
                Updater.StartReplacement();
                await ExitAsync();
                break;
            case 3010:
                Dialog.Show(_mainWindow, Loc.Format("Update_RestartWindows", update.Version), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Information);
                break;
            case 1602:
                // Cancelled, at the permission prompt or in the installer's window.
                break;
            default:
                Dialog.Show(_mainWindow, Loc.Format("Update_MsiFailed", code, log), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
                break;
        }
    }

    private async Task InstallPortableAsync(string zip)
    {
        var exe = UpdatePackage.ExtractPortableExe(zip, Path.Combine(Updater.DownloadFolder, "new"));
        try
        {
            Updater.ReplacePortableExe(exe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Most likely a folder that needs administrator rights to change, such as Program Files.
            LogUpdateInstallFailed(_log, ex);
            Dialog.Show(_mainWindow, Loc.Format("Update_PortableFailed", ex.Message), "WinNUT-ng", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Updater.StartReplacement();
        await ExitAsync();
    }

    public async Task ExitAsync()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _updateTimer?.Stop();
        Settings.General.SelectedUps = Main.Selected?.Profile.Id;
        try
        {
            SaveUserSettings();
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
        _sleep?.Dispose();
        _sleep = null;

        // Before the engine, so MQTT says "offline" cleanly.
        if (_integrations is not null)
        {
            await _integrations.DisposeAsync();
            _integrations = null;
        }

        await _engine.DisposeAsync();
        _tray?.Dispose();
        _tray = null;
        _shutdownWindow?.ForceClose();
    }

    [LoggerMessage(LogLevel.Information, "Closing: the service is installing WinNUT-ng {Version} and starts the app again afterwards")]
    private static partial void LogClosingForUpdate(ILogger logger, string version);

    [LoggerMessage(LogLevel.Warning, "Update check failed")]
    private static partial void LogUpdateFailed(ILogger logger, Exception ex);

    [LoggerMessage(LogLevel.Information, "Release {Version} is signed by {Fingerprint}, a WinNUT-ng release key")]
    private static partial void LogUpdateSigned(ILogger logger, string version, string fingerprint);

    [LoggerMessage(LogLevel.Information, "Installing WinNUT-ng {Version} ({Kind}) from {File}")]
    private static partial void LogInstallingUpdate(ILogger logger, string version, InstallKind kind, string file);

    [LoggerMessage(LogLevel.Information, "The service downloaded WinNUT-ng {Version} and is installing it")]
    private static partial void LogServiceInstalling(ILogger logger, string version);

    [LoggerMessage(LogLevel.Information, "The service won't install the update ({Reason}); installing it from here")]
    private static partial void LogServiceWontInstall(ILogger logger, string reason);

    [LoggerMessage(LogLevel.Information, "The installer finished with code {Code}")]
    private static partial void LogMsiFinished(ILogger logger, int code);

    [LoggerMessage(LogLevel.Warning, "Update failed")]
    private static partial void LogUpdateInstallFailed(ILogger logger, Exception ex);

    [LoggerMessage(LogLevel.Error, "Could not save settings")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex);
}
