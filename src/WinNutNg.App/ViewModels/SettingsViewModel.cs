using System.Collections.ObjectModel;
using System.Security.Authentication;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using WinNutNg.App.Localization;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;
using NutSharp;

namespace WinNutNg.App.ViewModels;

public sealed record Choice<T>(T Value, string Label);

/// <summary>Edits a private copy of the settings; nothing changes until the window is saved.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    /// <param name="serviceMode">The service runs the actions: programs run as SYSTEM and must pass its check.</param>
    /// <param name="testAction">Runs an action for the Test button; null hides the button's effect.</param>
    /// <param name="exportSecrets">
    /// Encrypts the secrets of a settings export with a passphrase; null when there are none. Defaults to the ones in
    /// the settings being edited, which is right unless the service keeps them.
    /// </param>
    public SettingsViewModel(AppSettings working, bool serviceMode = false, Func<EventAction, Task<ActionNotice>>? testAction = null,
        Func<AppSettings, string, Task<EncryptedSecrets?>>? exportSecrets = null)
    {
        Working = working;
        _defaultLimits = working.Power.Defaults;
        IsServiceMode = serviceMode;
        _testAction = testAction;
        _exportSecrets = exportSecrets ?? ExportLocalSecrets;
        Fill();
    }

    private readonly Func<EventAction, Task<ActionNotice>>? _testAction;
    private readonly Func<AppSettings, string, Task<EncryptedSecrets?>> _exportSecrets;

    private void Fill()
    {
        Profiles.Clear();
        foreach (var profile in Working.Ups)
        {
            Profiles.Add(new UpsProfileViewModel(profile, () => DefaultLimits, () => Working.Power));
        }

        Actions.Clear();
        foreach (var action in Working.Actions)
        {
            Actions.Add(new EventActionViewModel(action, IsServiceMode, _testAction));
        }

        SelectedProfile = Profiles.FirstOrDefault();
        SelectedAction = Actions.FirstOrDefault();

        // The groups and schedules edit the lists in Working.Power in place.
        Groups.Clear();
        foreach (var group in Working.Power.Groups)
        {
            Groups.Add(new UpsGroupViewModel(group, ClaimUps));
        }

        RefreshGroupMembers();
        Schedules.Clear();
        foreach (var schedule in Working.Power.Schedules)
        {
            Schedules.Add(new PowerScheduleViewModel(schedule));
        }
    }

    #region Groups and schedules

    /// <summary>The setting on the Shutdown page; a property here so the group editor shows and hides with it.</summary>
    public PowerRedundancy Redundancy
    {
        get => Working.Power.Redundancy;
        set
        {
            if (Working.Power.Redundancy == value)
            {
                return;
            }

            Working.Power.Redundancy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowGroups));
        }
    }

    public bool ShowGroups => Redundancy == PowerRedundancy.Groups;

    public ObservableCollection<UpsGroupViewModel> Groups { get; } = [];

    public ObservableCollection<PowerScheduleViewModel> Schedules { get; } = [];

    [RelayCommand]
    private void AddGroup()
    {
        var group = new UpsGroup { Name = Loc.Format("Group_DefaultName", Groups.Count + 1) };
        Working.Power.Groups.Add(group);
        var vm = new UpsGroupViewModel(group, ClaimUps);
        vm.Refresh(Profiles);
        Groups.Add(vm);
    }

    [RelayCommand]
    private void RemoveGroup(UpsGroupViewModel? group)
    {
        if (group is not null && Groups.Remove(group))
        {
            Working.Power.Groups.Remove(group.Model);
        }
    }

    [RelayCommand]
    private void AddSchedule()
    {
        var schedule = new PowerSchedule();
        Working.Power.Schedules.Add(schedule);
        Schedules.Add(new PowerScheduleViewModel(schedule));
    }

    [RelayCommand]
    private void RemoveSchedule(PowerScheduleViewModel? schedule)
    {
        if (schedule is not null && Schedules.Remove(schedule))
        {
            Working.Power.Schedules.Remove(schedule.Model);
        }
    }

    /// <summary>A UPS ticked in <paramref name="owner"/> leaves every other group.</summary>
    private void ClaimUps(UpsGroupViewModel owner, Guid id)
    {
        foreach (var other in Groups.Where(g => g != owner))
        {
            if (other.Model.Upses.Remove(id))
            {
                other.NotifyMembers();
            }
        }
    }

    /// <summary>The UPSes are edited on another tab: names and "powers this computer" may have changed.</summary>
    private void RefreshGroupMembers()
    {
        foreach (var group in Groups)
        {
            group.Refresh(Profiles);
        }
    }

    private string? ValidatePowerPolicy()
    {
        if (ShowGroups)
        {
            var upsIds = Profiles.Select(p => p.Model.Id).ToHashSet();
            if (Groups.FirstOrDefault(g => !g.Model.Upses.Any(upsIds.Contains)) is { } empty)
            {
                SelectedTab = PowerTab;
                return Loc.Format("Validate_GroupEmpty", empty.Name);
            }
        }

        foreach (var schedule in Schedules)
        {
            if (schedule.Validate() is { } problem)
            {
                SelectedTab = PowerTab;
                return problem;
            }
        }

        return null;
    }

    #endregion

    private static Task<EncryptedSecrets?> ExportLocalSecrets(AppSettings settings, string passphrase) =>
        Task.Run(() => SettingsTransfer.CollectSecrets(settings) is { Count: > 0 } secrets
            ? SettingsTransfer.Encrypt(secrets, passphrase)
            : null);

    /// <summary>A copy of the settings as edited, for an export. Call <see cref="Validate"/> first.</summary>
    public AppSettings Snapshot()
    {
        var copy = SettingsStore.Clone(new AppSettings
        {
            Ups = [.. Profiles.Select(p => p.Model)],
            Power = Working.Power,
            Display = Working.Display,
            General = Working.General,
            Logging = Working.Logging,
            Updates = Working.Updates,
            AutoUpdate = Working.AutoUpdate,
            Actions = [.. Actions.Select(a => a.Model)],
            Integrations = Working.Integrations,
        });
        copy.Power.Defaults = DefaultLimits.Clone();
        var upsIds = copy.Ups.Select(p => p.Id).ToHashSet();
        foreach (var action in copy.Actions)
        {
            action.Ups = [.. action.Ups.Where(upsIds.Contains)];
        }

        return copy.Normalize();
    }

    /// <summary>Whether the settings as edited hold any password or other secret, kept here or by the service.</summary>
    public bool HasSecrets()
    {
        var snapshot = Snapshot();
        return SettingsTransfer.CollectSecrets(snapshot).Count > 0 || SettingsTransfer.StoredSecretKeys(snapshot).Count > 0;
    }

    /// <summary>The export file's text, with the secrets encrypted with <paramref name="passphrase"/>, or without them.</summary>
    public async Task<string> ExportAsync(string? passphrase)
    {
        var snapshot = Snapshot();
        var secrets = passphrase is null ? null : await _exportSecrets(snapshot, passphrase);
        return SettingsTransfer.Write(snapshot, secrets, AppController.Version);
    }

    /// <summary>Replaces everything being edited with imported settings. Nothing is saved until the window is.</summary>
    public void Load(AppSettings imported)
    {
        ArgumentNullException.ThrowIfNull(imported);
        Working.Ups = imported.Ups;
        Working.Power = imported.Power;
        Working.Display = imported.Display;
        Working.General = imported.General;
        Working.Logging = imported.Logging;
        Working.Updates = imported.Updates;
        Working.AutoUpdate = imported.AutoUpdate;
        Working.Actions = imported.Actions;
        Working.Integrations = imported.Integrations;
        DefaultLimits = imported.Power.Defaults;
        MqttTestResult = null;
        TestResult = null;
        TestSucceeded = null;
        UntrustedCertificate = null;
        DiscoveredUps.Clear();
        Fill();

        // Every binding on the window reads from the replaced parts.
        OnPropertyChanged(string.Empty);
    }

    public bool IsServiceMode { get; }

    public bool IsTrayMode => !IsServiceMode;

    /// <summary>The tab shown: 0 Connections, 1 Power, 2 Actions, 3 Integrations, 4 Display, 5 General.</summary>
    [ObservableProperty]
    private int _selectedTab;

    public const int PowerTab = 1;

    public const int ActionsTab = 2;

    public const int DisplayTab = 4;

    // The countdown and the default limits are on another tab; coming back shows the warning as they are now.
    partial void OnSelectedTabChanged(int value)
    {
        SelectedProfile?.RefreshServerOrder();
        if (value == PowerTab)
        {
            RefreshGroupMembers();
        }
    }

    partial void OnSelectedProfileChanged(UpsProfileViewModel? value) => value?.RefreshServerOrder();

    public ObservableCollection<EventActionViewModel> Actions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionSelection))]
    [NotifyCanExecuteChangedFor(nameof(RemoveActionCommand))]
    private EventActionViewModel? _selectedAction;

    partial void OnSelectedActionChanged(EventActionViewModel? value) => value?.RefreshUps(Profiles);

    public bool HasActionSelection => SelectedAction is not null;

    public void AddAction(EventActionType type)
    {
        var action = new EventAction
        {
            Type = type,
            Name = EventActionViewModel.TypeLabel(type) + " " + (Actions.Count(a => a.Model.Type == type) + 1),
            // A wake-up is for when the power is back for good: five minutes on mains, called off if it fails again.
            // An SSH command usually shuts another machine down: when this computer's countdown starts, so it gets its share
            // of the battery.
            Events = [type switch
            {
                EventActionType.WakeOnLan => UpsEventKind.OnLine,
                EventActionType.Ssh => UpsEventKind.ShutdownStarting,
                _ => UpsEventKind.OnBattery,
            }],
            DelaySeconds = type == EventActionType.WakeOnLan ? 300 : 0,
            RunInTestMode = EventAction.DefaultRunInTestMode(type),
        };
        var vm = new EventActionViewModel(action, IsServiceMode, _testAction);
        Actions.Add(vm);
        SelectedAction = vm;
    }

    [RelayCommand(CanExecute = nameof(HasActionSelection))]
    private void RemoveAction()
    {
        if (SelectedAction is null)
        {
            return;
        }

        var index = Actions.IndexOf(SelectedAction);
        Actions.Remove(SelectedAction);
        SelectedAction = Actions.Count == 0 ? null : Actions[Math.Min(index, Actions.Count - 1)];
    }

    public AppSettings Working { get; }

    public ObservableCollection<UpsProfileViewModel> Profiles { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(RemoveProfileCommand), nameof(TestConnectionCommand), nameof(DiscoverCommand))]
    private UpsProfileViewModel? _selectedProfile;

    public bool HasSelection => SelectedProfile is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestConnectionCommand), nameof(DiscoverCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string? _testResult;

    [ObservableProperty]
    private bool? _testSucceeded;

    /// <summary>Thumbprint of an untrusted certificate seen during the last test, offered for pinning.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TrustCertificateCommand))]
    private string? _untrustedCertificate;

    public ObservableCollection<string> DiscoveredUps { get; } = [];

    public PowerSettings Power => Working.Power;

    public static IReadOnlyList<Choice<VirtualMachineAction>> VmActionChoices { get; } =
    [
        new(VirtualMachineAction.Save, Loc.Get("Vm_Action_Save")),
        new(VirtualMachineAction.ShutDown, Loc.Get("Vm_Action_ShutDown")),
    ];

    /// <summary>The guests to stop, comma separated as typed; empty for every running one.</summary>
    public string VmNames
    {
        get => string.Join(", ", Power.VirtualMachines.Names);
        set
        {
            Power.VirtualMachines.Names = [.. (value ?? string.Empty).Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            OnPropertyChanged();
        }
    }

    /// <summary>The limits on the Shutdown page, for every UPS without its own. Written back by <see cref="Build"/>.</summary>
    [ObservableProperty]
    private ShutdownLimits _defaultLimits;

    public DisplaySettings Display => Working.Display;

    private string? _badEnergyPrice;

    /// <summary>The price of a kWh in the user's number format; empty for none.</summary>
    public string EnergyPriceText
    {
        get => _badEnergyPrice ?? Working.Display.EnergyPrice?.ToString(System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty;
        set
        {
            var text = value?.Trim() ?? string.Empty;
            _badEnergyPrice = null;
            if (text.Length == 0)
            {
                Working.Display.EnergyPrice = null;
            }
            else if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var price)
                     && double.IsFinite(price) && price >= 0)
            {
                Working.Display.EnergyPrice = price;
                if (Working.Display.EnergyCurrency.Length == 0)
                {
                    // A start the user can change: the currency of the region Windows is set to.
                    Working.Display.EnergyCurrency = new System.Globalization.RegionInfo(System.Globalization.CultureInfo.CurrentCulture.Name is { Length: > 0 } name
                        && !System.Globalization.CultureInfo.CurrentCulture.IsNeutralCulture ? name : "en-US").CurrencySymbol;
                    OnPropertyChanged(nameof(EnergyCurrency));
                }
            }
            else
            {
                _badEnergyPrice = value;
            }
        }
    }

    public string EnergyCurrency
    {
        get => Working.Display.EnergyCurrency;
        set => Working.Display.EnergyCurrency = value?.Trim() ?? string.Empty;
    }

    /// <summary>When a UPS's battery should be replaced.</summary>
    public IReadOnlyList<Choice<int>> BatteryReplaceChoices { get; } =
    [
        new(0, Loc.Get("BatteryReplace_Never")),
        .. new[] { 2, 3, 4, 5, 6, 8, 10 }.Select(years => new Choice<int>(years, Loc.Format("BatteryReplace_Years", years))),
    ];

    private string? ValidateDisplay()
    {
        if (_badEnergyPrice is null)
        {
            return null;
        }

        SelectedTab = DisplayTab;
        return Loc.Get("Validate_EnergyPrice");
    }

    public GeneralSettings General => Working.General;

    public LoggingSettings Logging => Working.Logging;

    public UpdateSettings Updates => Working.Updates;

    /// <summary>The service's automatic updates, shown in service mode only.</summary>
    public AutoUpdateSettings AutoUpdate => Working.AutoUpdate;

    /// <summary>The hours of the day, in the user's time format.</summary>
    public IReadOnlyList<Choice<int>> Hours { get; } =
        [.. Enumerable.Range(0, 24).Select(h => new Choice<int>(h, new DateTime(2000, 1, 1, h, 0, 0, DateTimeKind.Local).ToString("t", System.Globalization.CultureInfo.CurrentCulture)))];

    /// <summary>How often a UPS's battery is tested.</summary>
    public IReadOnlyList<Choice<int>> BatteryTestIntervals { get; } =
    [
        new(0, Loc.Get("BatteryTest_Never")),
        new(7, Loc.Get("BatteryTest_Weekly")),
        new(14, Loc.Get("BatteryTest_TwoWeeks")),
        new(30, Loc.Get("BatteryTest_Monthly")),
        new(91, Loc.Get("BatteryTest_Quarterly")),
    ];

    public IReadOnlyList<Choice<PowerAction>> PowerActions { get; } =
    [
        new(PowerAction.Shutdown, Loc.Get("PowerAction_Shutdown")),
        new(PowerAction.Hibernate, Loc.Get("PowerAction_Hibernate")),
        new(PowerAction.Sleep, Loc.Get("PowerAction_Sleep")),
    ];

    public IReadOnlyList<Choice<PowerRedundancy>> RedundancyChoices { get; } =
    [
        new(PowerRedundancy.Any, Loc.Get("Redundancy_Any")),
        new(PowerRedundancy.All, Loc.Get("Redundancy_All")),
        new(PowerRedundancy.Groups, Loc.Get("Redundancy_Groups")),
    ];

    /// <summary>A schedule can also restart the computer.</summary>
    public IReadOnlyList<Choice<PowerAction>> ScheduleActions { get; } =
    [
        new(PowerAction.Shutdown, Loc.Get("PowerAction_Shutdown")),
        new(PowerAction.Restart, Loc.Get("PowerAction_Restart")),
        new(PowerAction.Hibernate, Loc.Get("PowerAction_Hibernate")),
        new(PowerAction.Sleep, Loc.Get("PowerAction_Sleep")),
    ];

    /// <summary>A UPS's own action; -1 for the default on the Shutdown page (a null value wouldn't select in WPF).</summary>
    public IReadOnlyList<Choice<int>> UpsActions { get; } =
    [
        new(UpsProfileViewModel.DefaultAction, Loc.Get("UpsAction_Default")),
        new((int)PowerAction.Shutdown, Loc.Get("PowerAction_Shutdown")),
        new((int)PowerAction.Hibernate, Loc.Get("PowerAction_Hibernate")),
        new((int)PowerAction.Sleep, Loc.Get("PowerAction_Sleep")),
    ];

    public IReadOnlyList<Choice<AppTheme>> Themes { get; } =
    [
        new(AppTheme.System, Loc.Get("Theme_System")),
        new(AppTheme.Light, Loc.Get("Theme_Light")),
        new(AppTheme.Dark, Loc.Get("Theme_Dark")),
    ];

    public IReadOnlyList<Choice<string>> Languages { get; } =
        [new(string.Empty, Loc.Get("Language_System")), .. Loc.AvailableLanguages.Select(l => new Choice<string>(l.Culture, l.Reviewed ? l.Name : Loc.Format("Language_Draft", l.Name)))];

    public IReadOnlyList<Choice<LogLevel>> LogLevels { get; } =
    [
        new(LogLevel.Debug, Loc.Get("LogLevel_Debug")),
        new(LogLevel.Information, Loc.Get("LogLevel_Information")),
        new(LogLevel.Warning, Loc.Get("LogLevel_Warning")),
        new(LogLevel.Error, Loc.Get("LogLevel_Error")),
    ];

    [RelayCommand]
    public void AddProfile()
    {
        var vm = new UpsProfileViewModel(new UpsProfile { PowersThisComputer = Profiles.Count == 0 }, () => DefaultLimits, () => Working.Power);
        Profiles.Add(vm);
        SelectedProfile = vm;
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void RemoveProfile()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var index = Profiles.IndexOf(SelectedProfile);
        Profiles.Remove(SelectedProfile);
        SelectedProfile = Profiles.Count == 0 ? null : Profiles[Math.Min(index, Profiles.Count - 1)];
    }

    private bool CanTalkToServer => SelectedProfile is not null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanTalkToServer))]
    private async Task TestConnectionAsync()
    {
        var profile = SelectedProfile!.Model;
        IsBusy = true;
        TestResult = Loc.Get("Test_Running");
        TestSucceeded = null;
        UntrustedCertificate = null;
        var lines = new List<string>();
        var ok = true;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await NutClient.ConnectAsync(profile.ToClientOptions(), cts.Token);
            var version = await client.GetServerVersionAsync(cts.Token);
            lines.Add("✓ " + Loc.Format("Test_Connected", version));
            lines.Add(client.IsEncrypted
                ? "✓ " + Loc.Format("Test_Tls", client.ServerCertificateSha256)
                : "• " + Loc.Get("Test_Plain"));

            // Some servers (UniFi UPS Tower) only list their UPSes to an authenticated user.
            var authenticated = await TryAuthenticateAsync(client, profile, lines, cts.Token);
            var devices = await ListUpsAsync(client, profile, cts.Token);
            ReplaceDiscovered(devices);
            if (devices.Any(d => d.Name == profile.UpsName))
            {
                lines.Add("✓ " + Loc.Format("Test_UpsFound", profile.UpsName));
            }
            else
            {
                ok = false;
                lines.Add("✗ " + Loc.Format("Test_UpsMissing", profile.UpsName, string.Join(", ", devices.Select(d => d.Name))));
            }

            if (authenticated && ok)
            {
                try
                {
                    await client.LoginAsync(profile.UpsName, cts.Token);
                    lines.Add("✓ " + Loc.Format("Test_LoginOk", profile.Username));
                }
                catch (NutException ex)
                {
                    ok = false;
                    lines.Add("✗ " + ErrorText.Describe(ex, profile));
                }
            }
        }
        catch (AuthenticationException ex)
        {
            ok = false;
            lines.Add("✗ " + ErrorText.Describe(ex, profile));
            UntrustedCertificate = await FetchCertificateThumbprintAsync(profile);
            if (UntrustedCertificate is not null)
            {
                lines.Add(Loc.Format("Test_CertificateSeen", UntrustedCertificate));
            }
        }
#pragma warning disable CA1031 // Reported to the user verbatim.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ok = false;
            lines.Add("✗ " + ErrorText.Describe(ex, profile));
        }
        finally
        {
            IsBusy = false;
        }

        TestSucceeded = ok;
        TestResult = string.Join(Environment.NewLine, lines);
    }

    [RelayCommand(CanExecute = nameof(CanTalkToServer))]
    private async Task DiscoverAsync()
    {
        var profile = SelectedProfile!.Model;
        IsBusy = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var client = await NutClient.ConnectAsync(profile.ToClientOptions(), cts.Token);
            await TryAuthenticateAsync(client, profile, lines: null, cts.Token);
            var devices = await ListUpsAsync(client, profile, cts.Token);
            ReplaceDiscovered(devices);
            TestSucceeded = devices.Count > 0;
            TestResult = devices.Count == 0
                ? Loc.Get("Discover_None")
                : Loc.Format("Discover_Found", string.Join(Environment.NewLine, devices.Select(d =>
                    string.IsNullOrEmpty(d.Description) ? "• " + d.Name : $"• {d.Name} — {d.Description}")));
            if (devices.Count == 1 || (devices.Count > 0 && !devices.Any(d => d.Name == profile.UpsName)))
            {
                SelectedProfile!.UpsName = devices[0].Name;
            }
        }
#pragma warning disable CA1031 // Reported to the user verbatim.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            TestSucceeded = false;
            TestResult = "✗ " + ErrorText.Describe(ex, profile);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanTrust => UntrustedCertificate is not null && SelectedProfile is not null;

    [RelayCommand(CanExecute = nameof(CanTrust))]
    private void TrustCertificate()
    {
        SelectedProfile!.PinnedCertificateSha256 = UntrustedCertificate;
        UntrustedCertificate = null;
        TestResult += Environment.NewLine + "✓ " + Loc.Get("Test_CertificatePinned");
    }

    /// <summary>Returns a message describing the first problem, or null when the settings can be saved.</summary>
    public string? Validate()
    {
        foreach (var p in Profiles)
        {
            if (string.IsNullOrWhiteSpace(p.Host))
            {
                SelectedProfile = p;
                SelectedTab = 0;
                return Loc.Get("Validate_HostRequired");
            }

            if (string.IsNullOrWhiteSpace(p.UpsName))
            {
                SelectedProfile = p;
                SelectedTab = 0;
                return Loc.Get("Validate_UpsRequired");
            }

            if (p.ValidatePower() is { } problem)
            {
                SelectedProfile = p;
                SelectedTab = 0;
                return problem;
            }

            if (p.ValidateReturn() is { } returnProblem)
            {
                SelectedProfile = p;
                SelectedTab = 0;
                return returnProblem;
            }
        }

        foreach (var a in Actions)
        {
            if (a.Validate() is { } problem)
            {
                SelectedAction = a;
                SelectedTab = ActionsTab;
                return problem;
            }
        }

        return ValidatePowerPolicy() ?? ValidateIntegrations() ?? ValidateDisplay();
    }

    public AppSettings Build()
    {
        Working.Ups = Profiles.Select(p => p.Model).ToList();
        var upsIds = Working.Ups.Select(p => p.Id).ToHashSet();
        foreach (var a in Actions)
        {
            // A UPS removed on the Connections page no longer limits the action.
            a.Model.Ups = [.. a.Model.Ups.Where(upsIds.Contains)];
        }

        Working.Actions = Actions.Select(a => a.Model).ToList();
        Working.Power.Defaults = DefaultLimits;
        return Working.Normalize();
    }

    private static async Task<bool> TryAuthenticateAsync(NutClient client, UpsProfile profile, List<string>? lines, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(profile.Username))
        {
            return false;
        }

        try
        {
            await client.AuthenticateAsync(profile.Username, profile.Password, ct);
            return true;
        }
        catch (NutException ex)
        {
            lines?.Add("✗ " + ErrorText.Describe(ex, profile));
            return false;
        }
    }

    private static async Task<IReadOnlyList<UpsDevice>> ListUpsAsync(NutClient client, UpsProfile profile, CancellationToken ct)
    {
        try
        {
            return await client.ListUpsAsync(ct);
        }
        catch (TimeoutException) when (string.IsNullOrEmpty(profile.Username))
        {
            // The list started but never ended: the UniFi behaviour for anonymous clients (#239).
            throw new TimeoutException(Loc.Get("Discover_NeedsLogin"));
        }
    }

    private void ReplaceDiscovered(IReadOnlyList<UpsDevice> devices)
    {
        DiscoveredUps.Clear();
        foreach (var d in devices)
        {
            DiscoveredUps.Add(d.Name);
        }
    }

    private static async Task<string?> FetchCertificateThumbprintAsync(UpsProfile profile)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var probe = await NutClient.ConnectAsync(
                // Drop any old pin: this probe exists to read a certificate that doesn't match it.
                profile.ToClientOptions() with { AllowUntrustedCertificate = true, PinnedCertificateSha256 = null }, cts.Token);
            return probe.ServerCertificateSha256;
        }
#pragma warning disable CA1031 // Only a convenience; the real error was already reported.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }
}

/// <summary>Write-through wrapper so the list title updates while typing.</summary>
public sealed class UpsProfileViewModel(UpsProfile model, Func<ShutdownLimits> defaultLimits, Func<PowerSettings>? power = null) : ObservableObject
{
    public UpsProfile Model { get; } = model;

    private readonly Dictionary<string, string> _badNumbers = [];

    /// <summary>Always there while editing; <see cref="AppSettings.Normalize"/> drops it again if left empty.</summary>
    private PowerOverrides Power => Model.Power ??= new();

    // Text, parsed in the user's own number format: WPF would parse a double binding as en-US whatever the language.
    public string NominalWattsText { get => NumberText(Power.NominalWatts); set => SetNumber(value, v => Power.NominalWatts = v); }

    public string NominalVaText { get => NumberText(Power.NominalVa); set => SetNumber(value, v => Power.NominalVa = v); }

    public string PowerFactorText { get => NumberText(Power.PowerFactor); set => SetNumber(value, v => Power.PowerFactor = v); }

    public string BatteryVoltageEmptyText
    {
        get => NumberText(Power.BatteryVoltageEmpty);
        set => SetNumber(value, v => Power.BatteryVoltageEmpty = v);
    }

    public string BatteryVoltageFullText
    {
        get => NumberText(Power.BatteryVoltageFull);
        set => SetNumber(value, v => Power.BatteryVoltageFull = v);
    }

    /// <summary>Whether the rated power and battery section has anything in it, so it starts open.</summary>
    public bool HasPowerOverrides => Model.Power is { IsEmpty: false };

    /// <summary>The status flags this UPS can be told to ignore, each with whether it is.</summary>
    public IReadOnlyList<IgnoredFlagChoice> IgnoredFlagChoices =>
        _ignoredFlagChoices ??= [.. StatusFlagFilter.Ignorable.Select(f => new IgnoredFlagChoice(Model, f))];

    private IReadOnlyList<IgnoredFlagChoice>? _ignoredFlagChoices;

    public bool HasIgnoredFlags => Model.IgnoredFlags != UpsStatusCodes.None;

    /// <summary>The first problem with the rated power and battery values, or null.</summary>
    public string? ValidatePower()
    {
        var p = Model.Power;
        return _badNumbers.Count > 0 ? Loc.Format("Validate_Number", Title)
            : p is null ? null
            : p.NominalWatts <= 0 || p.NominalVa <= 0 ? Loc.Format("Validate_RatedPower", Title)
            : p.PowerFactor is < 0.1 or > 1 ? Loc.Format("Validate_PowerFactor", Title)
            : p.BatteryVoltageEmpty <= 0 || p.BatteryVoltageFull <= 0 || p.BatteryVoltageEmpty >= p.BatteryVoltageFull
                ? Loc.Format("Validate_BatteryVoltages", Title)
            : null;
    }

    private string NumberText(double? value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null) =>
        _badNumbers.TryGetValue(name!, out var raw) ? raw : value?.ToString(System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty;

    /// <summary>
    /// Stores the number, or remembers text that isn't one for <see cref="ValidatePower"/>. Doesn't raise PropertyChanged:
    /// reformatting the text while it is being typed would move the caret.
    /// </summary>
    private void SetNumber(string? text, Action<double?> apply, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            _badNumbers.Remove(name!);
            apply(null);
        }
        else if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var value)
                 && double.IsFinite(value))
        {
            _badNumbers.Remove(name!);
            apply(value);
        }
        else
        {
            _badNumbers[name!] = text;
        }
    }

    /// <summary>This UPS's own shutdown limits; null while it uses the defaults.</summary>
    public ShutdownLimits? Limits => Model.Limits;

    /// <summary>Choosing own limits starts from a copy of the defaults as they are now.</summary>
    public bool HasOwnLimits
    {
        get => Model.Limits is not null;
        set
        {
            if (value == HasOwnLimits)
            {
                return;
            }

            Model.Limits = value ? defaultLimits().Clone() : null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Limits));
            RefreshServerOrder();
        }
    }

    public string Title => Model.Title;

    public string DisplayName { get => Model.DisplayName; set => Set(Model.DisplayName, value, (m, v) => m.DisplayName = v); }

    public string Host { get => Model.Host; set => Set(Model.Host, value, (m, v) => m.Host = v); }

    public int Port { get => Model.Port; set => Set(Model.Port, value, (m, v) => m.Port = v); }

    public string UpsName { get => Model.UpsName; set => Set(Model.UpsName, value, (m, v) => m.UpsName = v); }

    public string? Username { get => Model.Username; set => Set(Model.Username, value, (m, v) => m.Username = string.IsNullOrWhiteSpace(v) ? null : v); }

    public string? Password
    {
        get => Model.Password;
        set
        {
            Set(Model.Password, value, (m, v) => m.Password = v);
            OnPropertyChanged(nameof(PasswordUnreadable));
        }
    }

    /// <summary>The stored password was encrypted by another Windows user or computer (#224); typing one replaces it.</summary>
    public bool PasswordUnreadable => Model.PasswordUnreadable;

    /// <summary>The service keeps a password for this UPS that isn't shown here (service mode).</summary>
    public bool HasStoredPassword => Model.ProtectedPassword == WinNutNg.Core.Remote.ServiceProtocol.StoredPasswordMarker;

    public bool UseTls { get => Model.UseTls; set => Set(Model.UseTls, value, (m, v) => m.UseTls = v); }

    public bool AllowUntrustedCertificate
    {
        get => Model.AllowUntrustedCertificate;
        set => Set(Model.AllowUntrustedCertificate, value, (m, v) => m.AllowUntrustedCertificate = v);
    }

    public string? PinnedCertificateSha256
    {
        get => Model.PinnedCertificateSha256;
        set => Set(Model.PinnedCertificateSha256, value, (m, v) => m.PinnedCertificateSha256 = string.IsNullOrWhiteSpace(v) ? null : v.Trim());
    }

    public double PollIntervalSeconds
    {
        get => Model.PollIntervalSeconds;
        set => Set(Model.PollIntervalSeconds, value, (m, v) => m.PollIntervalSeconds = v);
    }

    public bool AutoReconnect { get => Model.AutoReconnect; set => Set(Model.AutoReconnect, value, (m, v) => m.AutoReconnect = v); }

    public bool PowersThisComputer
    {
        get => Model.PowersThisComputer;
        set
        {
            Set(Model.PowersThisComputer, value, (m, v) => m.PowersThisComputer = v);
            RefreshServerOrder();
        }
    }

    public const int DefaultAction = -1;

    /// <summary>What this computer does when this UPS starts the shutdown, or <see cref="DefaultAction"/>.</summary>
    public int Action
    {
        get => Model.Action is { } action ? (int)action : DefaultAction;
        set => Set(Model.Action, value < 0 ? (PowerAction?)null : (PowerAction)value, (m, v) => m.Action = v);
    }

    public bool RegisterAsClient
    {
        get => Model.RegisterAsClient;
        set => Set(Model.RegisterAsClient, value, (m, v) => m.RegisterAsClient = v);
    }

    public int BatteryTestDays
    {
        get => Model.BatteryTestDays;
        set => Set(Model.BatteryTestDays, value, (m, v) => m.BatteryTestDays = v);
    }

    public int BatteryTestHour
    {
        get => Model.BatteryTestHour;
        set => Set(Model.BatteryTestHour, value, (m, v) => m.BatteryTestHour = v);
    }

    /// <summary>The battery's date as entered, for the date picker; null to use the UPS's own.</summary>
    public DateTime? BatteryDate
    {
        get => Model.BatteryDate?.ToDateTime(TimeOnly.MinValue);
        set => Set(Model.BatteryDate, value is { } date ? DateOnly.FromDateTime(date) : (DateOnly?)null, (m, v) => m.BatteryDate = v);
    }

    public int BatteryReplaceYears
    {
        get => Model.BatteryReplaceYears;
        set => Set(Model.BatteryReplaceYears, value, (m, v) => m.BatteryReplaceYears = v);
    }

    public bool ReturnAfterShutdown
    {
        get => Model.ReturnAfterShutdown;
        set => Set(Model.ReturnAfterShutdown, value, (m, v) => m.ReturnAfterShutdown = v);
    }

    public int ReturnDelaySeconds
    {
        get => Model.ReturnDelaySeconds;
        set => Set(Model.ReturnDelaySeconds, value, (m, v) => m.ReturnDelaySeconds = v);
    }

    /// <summary>Why the return-after-shutdown settings can't be saved, or null.</summary>
    public string? ValidateReturn() =>
        !Model.ReturnAfterShutdown || !Model.PowersThisComputer ? null
        : string.IsNullOrWhiteSpace(Model.Username) ? Loc.Format("Validate_ReturnNeedsLogin", Title)
        : Model.ReturnDelaySeconds is < UpsProfile.MinimumReturnDelaySeconds or > UpsProfile.MaximumReturnDelaySeconds
            ? Loc.Format("Validate_ReturnDelay", Title, UpsProfile.MinimumReturnDelaySeconds, UpsProfile.MaximumReturnDelaySeconds)
            : null;

    public int ServerShutdownMinutes
    {
        get => Model.ServerShutdownMinutes;
        set
        {
            Set(Model.ServerShutdownMinutes, Math.Clamp(value, 0, 1_440), (m, v) => m.ServerShutdownMinutes = v);
            RefreshServerOrder();
        }
    }

    /// <summary>Why this computer might still be running when the NUT server shuts itself down, or null.</summary>
    public string? ServerOrderWarning
    {
        get
        {
            if (power is null || ShutdownForecast.CheckOrder(Model, power(), Model.Limits ?? defaultLimits()) is not { } problem)
            {
                return null;
            }

            var server = (int)problem.Server.TotalMinutes;
            var fix = problem.MostMinutes > 0
                ? Loc.Format("ServerOrder_SetLimit", problem.MostMinutes)
                : Loc.Get("ServerOrder_ShortenCountdown");
            return problem.Reason == ServerOrderReason.NoTimeLimit
                ? $"{Loc.Format("ServerOrder_NoTimeLimit", server)} {fix}"
                : $"{Loc.Format("ServerOrder_TooLate", server, UpsViewModel.FormatDuration(problem.Computer))} {fix}";
        }
    }

    /// <summary>The warning depends on limits and the countdown, which are edited elsewhere without notifications.</summary>
    public void RefreshServerOrder() => OnPropertyChanged(nameof(ServerOrderWarning));

    private void Set<T>(T current, T value, Action<UpsProfile, T> apply, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (SetProperty(current, value, Model, apply, name))
        {
            OnPropertyChanged(nameof(Title));
        }
    }
}

/// <summary>One status flag in a UPS's settings, checked when the UPS ignores it.</summary>
public sealed class IgnoredFlagChoice(UpsProfile model, IgnorableFlag flag) : ObservableObject
{
    public string Label => $"{flag.Token}: {UpsViewModel.FlagLabel(flag.Flag)}";

    public bool IsChecked
    {
        get => (model.IgnoredFlags & flag.Flag) != 0;
        set
        {
            var flags = value ? model.IgnoredFlags | flag.Flag : model.IgnoredFlags & ~flag.Flag;
            if (flags != model.IgnoredFlags)
            {
                model.IgnoredStatusFlags = StatusFlagFilter.Format(flags);
                OnPropertyChanged();
            }
        }
    }
}
