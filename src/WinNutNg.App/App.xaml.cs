using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using WinNutNg.App.Localization;
using WinNutNg.Core.Logging;
using WinNutNg.App.Services;
using WinNutNg.Core.Demo;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;

namespace WinNutNg.App;

// The fields are disposed in OnExit, which is the WPF lifetime hook; Application itself is not IDisposable.
#pragma warning disable CA1001
public partial class App : Application
#pragma warning restore CA1001
{
    private SingleInstance? _instance;
    private ILoggerFactory? _loggers;
    private ILogger? _log;
    private AppController? _controller;
    private DemoServer? _demo;
    private WindowsEventLog? _eventLog;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // The elevated copy that only edits the service's settings runs next to the normal one.
        var settingsOnly = e.Args.Any(a => a.Equals("--service-settings", StringComparison.OrdinalIgnoreCase));
        var pipeIndex = Array.FindIndex(e.Args, a => a.Equals("--pipe", StringComparison.OrdinalIgnoreCase));
        if (pipeIndex >= 0 && pipeIndex + 1 < e.Args.Length)
        {
            Environment.SetEnvironmentVariable(ServiceProtocol.PipeNameVariable, e.Args[pipeIndex + 1]);
        }

        // Demo mode keeps its data in a folder of its own, so it runs beside the real app and leaves its settings alone.
        var demo = !settingsOnly && e.Args.Any(a => a.Equals(DemoMode.Switch, StringComparison.OrdinalIgnoreCase));
        var demoLook = demo ? DemoMode.Enter() : default;
        AppController.IsDemo = demo;

        if (!settingsOnly && !demo)
        {
            // Started by the previous version after a portable update: let it exit first, then clear it away.
            Updater.FinishPortableUpdate(e.Args);
        }

        if (!settingsOnly)
        {

            _instance = new SingleInstance();
            if (!_instance.IsFirst)
            {
                // Started at logon twice (the user's own "Start with Windows" and the service install's entry for
                // everyone): stay quiet. Started by hand: bring the running copy forward.
                if (!e.Args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)))
                {
                    _instance.SignalFirstInstance();
                }

                Shutdown();
                return;
            }

            if (demo)
            {
                DemoMode.Clear();
            }
            else
            {
                // The installer or zip of an update that has been installed, or failed: either way, not needed any more.
                Updater.DeleteDownloads();
            }
        }

        var store = new SettingsStore();
        var settings = store.Load();
        var firstRun = !store.Exists;
        if (demo)
        {
            _demo = new DemoServer().Start();
            settings = DemoMode.CreateSettings(_demo.Port, demoLook.Language, demoLook.Theme);
            store.Save(settings);
            firstRun = false;
        }

        // A new user in tray mode starts from the settings an administrator or the installer imported for the computer,
        // if any (else from WinNUT-Client's, below).
        if (firstRun && !settingsOnly && !ServiceMode.IsInstalled && SettingsDeployment.MachineDefaults() is { } deployed)
        {
            settings = deployed;
            store.Save(settings);
            firstRun = false;
        }

        ApplyLanguage(settings.General.Language);

        _loggers = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            if (settings.Logging.LogToFile)
            {
                builder.AddProvider(new FileLoggerProvider(AppPaths.LogDirectory, () => _controller?.Settings.Logging.MinimumLevel ?? LogLevel.Information, settings.Logging.RetainDays,
                    settingsOnly ? "winnut-ng-settings" : "winnut-ng"));
            }
        });
        _log = _loggers.CreateLogger("WinNUT-ng");
        LogStarting(_log, AppController.Version, Environment.OSVersion.VersionString);
        HookCrashHandlers();

        if (firstRun && !settingsOnly && TryImportLegacySettings() is { } imported)
        {
            settings = imported;
            store.Save(settings);
        }

        ApplyTheme(settings.General.Theme);

        IUpsEngine engine = !demo && (settingsOnly || ServiceMode.IsInstalled)
            ? new EngineClient(requireService: !ServiceMode.IsPipeOverridden, logger: _loggers.CreateLogger<EngineClient>())
            : new MonitoringEngine(settings.Ups, settings.Power, _loggers, new MonitoringEngineOptions
            {
                // Never shut down the developer's machine from the debugger, nor anyone's from the demo.
                SimulateOnly = demo || (Debugger.IsAttached && AppController.IsDebugBuild),
                HistoryDirectory = AppPaths.RoamingDataDirectory,
                DescribeEvent = EventText.Describe,
            }, settings.Actions);
        _controller = new AppController(store, settings, _loggers, engine);

        // In service mode the service writes the event log. Not for the demo, nor for a copy run with its own data folder
        // (development and tests).
        if (engine is MonitoringEngine && !demo && !settingsOnly && !AppPaths.IsOverridden)
        {
            _eventLog = WindowsEventLog.Attach(engine, () => _controller?.Settings.Logging.WriteEventLog == true, _log);
        }
        if (settingsOnly)
        {
            _ = _controller.RunSettingsOnlyAsync();
            return;
        }

        if (store.LoadError is { } loadError)
        {
            _controller.Main.SettingsWarning = loadError;
        }

        if (demo)
        {
            _controller.Main.SettingsWarning = Loc.Get("Demo_Notice");
        }

        _instance!.ListenForActivation(() => Dispatcher.BeginInvoke(_controller.ShowMainWindow));

        // An installer upgrade closes the app through Restart Manager; this has it started again afterwards, in the
        // tray. Not after a crash, a hang or a reboot: the logon entry covers the reboot.
        if (!demo)
        {
            _ = RegisterApplicationRestart("--autostart", RestartNoCrash | RestartNoHang | RestartNoReboot);
        }

        // Started with Windows (--autostart) or asked to (--minimized): go straight to the tray.
        var startHidden = settings.General.StartMinimized
            || e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) || a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
        _controller.Start(showWindow: !startHidden);
    }

    // Logoff, shutdown, or an installer closing the app to replace it: WPF ends the process right after this without
    // closing the windows the usual way, so save now.
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        _controller?.SaveOnSessionEnd();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_log is not null)
        {
            LogExiting(_log);
        }

        _eventLog?.Dispose();
        _loggers?.Dispose();
        _instance?.Dispose();
        _demo?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        base.OnExit(e);
    }

    public static void ApplyTheme(AppTheme theme)
    {
        Current.ThemeMode = theme switch
        {
            AppTheme.Light => ThemeMode.Light,
            AppTheme.Dark => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
    }

    private static void ApplyLanguage(string culture)
    {
        if (!string.IsNullOrWhiteSpace(culture))
        {
            try
            {
                var info = CultureInfo.GetCultureInfo(culture);
                CultureInfo.DefaultThreadCurrentUICulture = info;
                Thread.CurrentThread.CurrentUICulture = info;
            }
            catch (CultureNotFoundException)
            {
                // Unknown language in settings: stay with the Windows language.
            }
        }

        Loc.ApplyDirection();

        // WPF picks fonts (the right glyphs for Japanese, Korean and Chinese) and formats numbers in bindings by
        // Language, which is en-US unless set. Text elements such as Run inherit it from the element they are in. Once
        // only: the language changes with a restart.
        // Not for Arabic: with an Arabic Language, WPF lays out digits in Latin text as Arabic numbers, so that
        // "ups@192.168.1.10:3493" shows as "192.168.1.10:3493@ups" and "SHA-256" as "256-SHA", whatever direction marks
        // the text has. Arabic letters render and join the same without it.
        var display = DisplayCulture(CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture);
        if (display.TwoLetterISOLanguageName != "ar")
        {
            var language = XmlLanguage.GetLanguage(display.IetfLanguageTag);
            FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(language));
        }
    }

    /// <summary>
    /// The regional format when it is a variant of the UI language (German text with Austrian formats), else the UI
    /// language itself, so that text is never shown with another language's fonts.
    /// </summary>
    private static CultureInfo DisplayCulture(CultureInfo ui, CultureInfo format)
    {
        for (var c = format; !c.Equals(CultureInfo.InvariantCulture); c = c.Parent)
        {
            if (c.Equals(ui))
            {
                return format;
            }
        }

        return ui;
    }

    private AppSettings? TryImportLegacySettings()
    {
        // 2.3 keeps a user.config; 2.2 and older used the registry. Prefer the newer one.
        var legacy = LegacySettingsImporter.FindLegacyConfig();
        try
        {
            var imported = (legacy is null ? null : LegacySettingsImporter.Import(legacy)) ?? ImportRegistry();
            if (imported is null)
            {
                return null;
            }

            var answer = Dialog.Show(null, 
                Loc.Format("Import_Prompt", imported.Ups[0].Title),
                "WinNUT-ng",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            return answer == MessageBoxResult.Yes ? imported : null;
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
        {
            LogImportFailed(_log!, ex, legacy ?? "registry");
            return null;
        }
    }

    private AppSettings? ImportRegistry()
    {
        try
        {
            return LegacySettingsImporter.ImportRegistry();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            LogImportFailed(_log!, ex, @"HKCU\SOFTWARE\WinNUT");
            return null;
        }
    }

    private void HookCrashHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(_log!, args.Exception);
            Dialog.Show(null, Loc.Format("Crash_Message", args.Exception.Message, AppPaths.LogDirectory), "WinNUT-ng",
                MessageBoxButton.OK, MessageBoxImage.Error);

            // Keep running: this app may be the only thing that shuts the computer down on power loss.
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogCrash(_log!, args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash(_log!, args.Exception);
            args.SetObserved();
        };
    }

    [LoggerMessage(LogLevel.Information, "WinNUT-ng {Version} starting on {Os}")]
    private static partial void LogStarting(ILogger logger, string version, string os);

    [LoggerMessage(LogLevel.Information, "WinNUT-ng exiting")]
    private static partial void LogExiting(ILogger logger);

    [LoggerMessage(LogLevel.Critical, "Unhandled exception")]
    private static partial void LogCrash(ILogger logger, Exception? ex);

    [LoggerMessage(LogLevel.Warning, "Could not import legacy settings from {Path}")]
    private static partial void LogImportFailed(ILogger logger, Exception ex, string path);

    private const int RestartNoCrash = 1;
    private const int RestartNoHang = 2;
    private const int RestartNoReboot = 8;

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    private static partial int RegisterApplicationRestart(string commandLine, int flags);
}
