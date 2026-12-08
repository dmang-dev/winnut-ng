using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using NutSharp;

namespace WinNutNg.Core.Settings;

/// <summary>Everything the user can configure. Persisted as JSON by <see cref="SettingsStore"/>.</summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public List<UpsProfile> Ups { get; set; } = [];

    public PowerSettings Power { get; set; } = new();

    public DisplaySettings Display { get; set; } = new();

    public GeneralSettings General { get; set; } = new();

    public LoggingSettings Logging { get; set; } = new();

    public UpdateSettings Updates { get; set; } = new();

    /// <summary>The service's: installing new versions by itself. Unused in tray mode.</summary>
    public AutoUpdateSettings AutoUpdate { get; set; } = new();

    /// <summary>Programs, webhooks and emails to run on UPS events.</summary>
    public List<EventAction> Actions { get; set; } = [];

    /// <summary>MQTT and Prometheus. In service mode, the service's.</summary>
    public IntegrationSettings Integrations { get; set; } = new();

    /// <summary>Clamps values to sane ranges after loading or editing.</summary>
    public AppSettings Normalize()
    {
        Ups ??= [];
        Power ??= new();
        Display ??= new();
        if (Display.EnergyPrice is not { } price || !double.IsFinite(price) || price < 0)
        {
            Display.EnergyPrice = null;
        }

        Display.EnergyCurrency = (Display.EnergyCurrency ?? string.Empty).Trim();
        if (Display.EnergyCurrency.Length > 8)
        {
            Display.EnergyCurrency = Display.EnergyCurrency[..8];
        }

        General ??= new();
        Logging ??= new();
        Updates ??= new();
        AutoUpdate ??= new();
        AutoUpdate.Hour = Math.Clamp(AutoUpdate.Hour, 0, 23);
        Actions ??= [];
        Integrations = (Integrations ?? new()).Normalize();
        foreach (var action in Actions)
        {
            action.Normalize();
        }

        foreach (var ups in Ups)
        {
            ups.Port = ups.Port is > 0 and <= 65535 ? ups.Port : NutClientOptions.DefaultPort;
            ups.PollIntervalSeconds = Math.Clamp(ups.PollIntervalSeconds, 0.5, 300);
            ups.BatteryTestDays = Math.Clamp(ups.BatteryTestDays, 0, 365);
            ups.BatteryTestHour = Math.Clamp(ups.BatteryTestHour, 0, 23);
            ups.ServerShutdownMinutes = Math.Clamp(ups.ServerShutdownMinutes, 0, 1_440);
            ups.BatteryReplaceYears = Math.Clamp(ups.BatteryReplaceYears, 0, 20);
            ups.ReturnDelaySeconds = Math.Clamp(ups.ReturnDelaySeconds, UpsProfile.MinimumReturnDelaySeconds, UpsProfile.MaximumReturnDelaySeconds);
            ups.Host = (ups.Host ?? string.Empty).Trim();
            ups.UpsName = (ups.UpsName ?? string.Empty).Trim();
            ups.IgnoredStatusFlags = StatusFlagFilter.Format(StatusFlagFilter.Parse(ups.IgnoredStatusFlags));
            ups.Limits?.Normalize();
            if (ups.Action is { } own && !PowerSettings.IsPowerEventAction(own))
            {
                ups.Action = null;
            }

            if (ups.Power?.Normalize().IsEmpty == true)
            {
                ups.Power = null;
            }
        }

        Power.Defaults = Power.Defaults.Normalize();
        Power.CountdownSeconds = Math.Clamp(Power.CountdownSeconds, 0, 3_600);
        Power.ExtensionSeconds = Math.Clamp(Power.ExtensionSeconds, 0, 3_600);
        Power.NormalizeGroupsAndSchedules(Ups.Select(u => u.Id));
        General.Language = GeneralSettings.CurrentLanguageName(General.Language);
        return this;
    }
}

/// <summary>One UPS on one NUT server.</summary>
public sealed class UpsProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Optional friendly name; <see cref="Title"/> falls back to <c>ups@host</c>.</summary>
    public string DisplayName { get; set; } = string.Empty;

    public string Host { get; set; } = "localhost";

    public int Port { get; set; } = NutClientOptions.DefaultPort;

    public string UpsName { get; set; } = "ups";

    public string? Username { get; set; }

    /// <summary>The password, encrypted with Windows DPAPI for the current user. Never stored in plain text.</summary>
    public string? ProtectedPassword { get; set; }

    [JsonIgnore]
    public string? Password
    {
        get => SecretProtector.Unprotect(ProtectedPassword);
        set => ProtectedPassword = SecretProtector.Protect(value);
    }

    /// <summary>A password is stored but can't be decrypted here (saved by another Windows user or computer).</summary>
    [JsonIgnore]
    public bool PasswordUnreadable => SecretProtector.IsUnreadable(ProtectedPassword);

    public bool UseTls { get; set; }

    public bool AllowUntrustedCertificate { get; set; }

    public string? PinnedCertificateSha256 { get; set; }

    public double PollIntervalSeconds { get; set; } = 2;

    public bool AutoReconnect { get; set; } = true;

    /// <summary>This computer draws power from this UPS, so its battery state can trigger a shutdown.</summary>
    public bool PowersThisComputer { get; set; } = true;

    /// <summary>
    /// Send LOGIN when credentials are set, so the NUT primary counts this computer and waits for it during a
    /// forced shutdown (like a secondary upsmon).
    /// </summary>
    public bool RegisterAsClient { get; set; } = true;

    /// <summary>This UPS's own shutdown limits, or null to use <see cref="PowerSettings.Defaults"/>.</summary>
    public ShutdownLimits? Limits { get; set; }

    /// <summary>What to do when this UPS starts a shutdown, or null for <see cref="PowerSettings.Action"/>.</summary>
    public PowerAction? Action { get; set; }

    /// <summary>Rated power and battery voltages the user entered, for a UPS that reports them wrongly or not at all.</summary>
    public PowerOverrides? Power { get; set; }

    /// <summary>Days between scheduled battery tests, or 0 for none.</summary>
    public int BatteryTestDays { get; set; }

    /// <summary>The hour of the day, in local time, when a scheduled battery test may start.</summary>
    public int BatteryTestHour { get; set; } = 10;

    /// <summary>
    /// After how many minutes on battery the NUT server shuts itself down (a NAS often does), or 0 if unknown. Shown
    /// beside this computer's time left, and Settings warns when this computer might go second.
    /// </summary>
    public int ServerShutdownMinutes { get; set; }

    /// <summary>
    /// When the battery was installed, as the user entered it; null to use the date the UPS reports (<c>battery.date</c>,
    /// else <c>battery.mfr.date</c>).
    /// </summary>
    public DateOnly? BatteryDate { get; set; }

    /// <summary>The battery's age, in years, at which WinNUT-ng reminds you to replace it, or 0 for no reminder.</summary>
    public int BatteryReplaceYears { get; set; }

    /// <summary>
    /// As the last step before this computer shuts down or hibernates because of this UPS's power, ask the UPS to turn its
    /// output off after <see cref="ReturnDelaySeconds"/> and on again when mains returns (<c>shutdown.return</c>), so the
    /// computer's "restore on AC power" starts it again. Cuts everything plugged into the UPS. Needs the stored login
    /// to be allowed the command (and <c>SET</c>, for the delay).
    /// </summary>
    public bool ReturnAfterShutdown { get; set; }

    /// <summary>How long the UPS waits before turning its output off (<c>ups.delay.shutdown</c>).</summary>
    public int ReturnDelaySeconds { get; set; } = DefaultReturnDelaySeconds;

    /// <summary>
    /// Status flags this UPS reports wrongly, by their NUT names (<c>"RB ALARM"</c>), from
    /// <see cref="StatusFlagFilter.Ignorable"/>. They raise no event and change nothing; the main window shows them as
    /// ignored, and MQTT, Prometheus and <c>--status</c> still pass on what the UPS sent.
    /// </summary>
    public string IgnoredStatusFlags { get; set; } = string.Empty;

    [JsonIgnore]
    public UpsStatusCodes IgnoredFlags => StatusFlagFilter.Parse(IgnoredStatusFlags);

    public const int DefaultReturnDelaySeconds = 120;

    public const int MinimumReturnDelaySeconds = 30;

    public const int MaximumReturnDelaySeconds = 900;

    [JsonIgnore]
    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? $"{UpsName}@{Host}" : DisplayName;

    public NutClientOptions ToClientOptions() => new()
    {
        Host = Host,
        Port = Port,
        Tls = UseTls ? NutTlsMode.Required : NutTlsMode.Disabled,
        AllowUntrustedCertificate = AllowUntrustedCertificate,
        PinnedCertificateSha256 = PinnedCertificateSha256,
    };

    public UpsProfile Clone()
    {
        var copy = (UpsProfile)MemberwiseClone();
        copy.Limits = Limits?.Clone();
        copy.Power = Power?.Clone();
        return copy;
    }
}

public sealed class PowerSettings
{
    /// <summary>Shut down when the battery charge falls to this percentage while on battery. 0 turns this off.</summary>
    public int BatteryChargeFloorPercent { get; set; } = 30;

    /// <summary>Shut down when the remaining runtime falls to this many seconds while on battery. 0 turns this off.</summary>
    public int RuntimeFloorSeconds { get; set; } = 120;

    /// <summary>Shut down once the UPS has been on battery for this many minutes. 0 turns this off.</summary>
    public int OnBatteryLimitMinutes { get; set; }

    /// <summary>
    /// Let charge and runtime that WinNUT-ng estimated (because the UPS doesn't report them) trigger a shutdown.
    /// Off by default: an estimate from battery voltage can be far off.
    /// </summary>
    public bool TrustEstimatedValues { get; set; }

    /// <summary>
    /// Fail-safe, like upsmon's DEADTIME: if the UPS was last seen on battery and the server stays unreachable, or its
    /// data stale, for this many seconds, shut down. 0 turns this off.
    /// </summary>
    public int ServerLostSeconds { get; set; }

    /// <summary>Shut down when the UPS itself reports low battery (OB LB), as NUT's upsmon does.</summary>
    public bool ShutdownOnLowBatteryFlag { get; set; } = true;

    /// <summary>Shut down when the NUT primary declares a forced shutdown (FSD).</summary>
    public bool RespectForcedShutdown { get; set; } = true;

    public PowerAction Action { get; set; } = PowerAction.Shutdown;

    /// <summary>Close applications without waiting for them (shutdown /f).</summary>
    public bool ForceCloseApplications { get; set; } = true;

    /// <summary>Act at once instead of showing a countdown.</summary>
    public bool Immediate { get; set; }

    public int CountdownSeconds { get; set; } = 30;

    /// <summary>Let the user postpone the action once from the countdown window.</summary>
    public bool AllowExtension { get; set; } = true;

    public int ExtensionSeconds { get; set; } = 60;

    /// <summary>Go through the whole sequence but only log the action. For testing a configuration safely.</summary>
    public bool TestMode { get; set; }

    /// <summary>With several UPSes powering this computer: shut down when any of them triggers, or only when all are down.</summary>
    public PowerRedundancy Redundancy { get; set; }

    /// <summary>
    /// For <see cref="PowerRedundancy.Groups"/>: UPSes that stand in for each other. The computer shuts down when any
    /// group has no UPS left that can carry it. A UPS in no group is a group of its own.
    /// </summary>
    public List<UpsGroup> Groups { get; set; } = [];

    /// <summary>Shutdowns and restarts at set times, with the countdown and the pre-shutdown programs a power event gets.</summary>
    public List<PowerSchedule> Schedules { get; set; } = [];

    /// <summary>Hyper-V guests to save or shut down before this computer goes down (service mode only).</summary>
    public VirtualMachineSettings VirtualMachines { get; set; } = new();

    /// <summary>
    /// The default limits, for every UPS without <see cref="UpsProfile.Limits"/> of its own. They stay flat in this class
    /// so that a settings file from beta.2 and older keeps its meaning both ways.
    /// </summary>
    [JsonIgnore]
    public ShutdownLimits Defaults
    {
        get => new()
        {
            BatteryChargeFloorPercent = BatteryChargeFloorPercent,
            RuntimeFloorSeconds = RuntimeFloorSeconds,
            OnBatteryLimitMinutes = OnBatteryLimitMinutes,
            TrustEstimatedValues = TrustEstimatedValues,
            ServerLostSeconds = ServerLostSeconds,
            ShutdownOnLowBatteryFlag = ShutdownOnLowBatteryFlag,
            RespectForcedShutdown = RespectForcedShutdown,
        };
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            BatteryChargeFloorPercent = value.BatteryChargeFloorPercent;
            RuntimeFloorSeconds = value.RuntimeFloorSeconds;
            OnBatteryLimitMinutes = value.OnBatteryLimitMinutes;
            TrustEstimatedValues = value.TrustEstimatedValues;
            ServerLostSeconds = value.ServerLostSeconds;
            ShutdownOnLowBatteryFlag = value.ShutdownOnLowBatteryFlag;
            RespectForcedShutdown = value.RespectForcedShutdown;
        }
    }

    /// <summary>The limits that apply to <paramref name="profile"/>: its own, or the defaults.</summary>
    public ShutdownLimits LimitsFor(UpsProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Limits ?? Defaults;
    }

    /// <summary>What <paramref name="profile"/> does when it starts a shutdown: its own action, or the default.</summary>
    public PowerAction ActionFor(UpsProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Action ?? Action;
    }

    /// <summary>
    /// What a countdown for several UPSes at once does: the most thorough of their actions (shut down, then hibernate,
    /// then sleep), since a UPS that wants the computer off shouldn't be overruled by one that would let it sleep.
    /// </summary>
    public PowerAction ActionFor(IEnumerable<UpsProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var actions = profiles.Select(ActionFor).ToList();
        return actions.Count == 0 ? Action
            : actions.Contains(PowerAction.Shutdown) ? PowerAction.Shutdown
            : actions.Contains(PowerAction.Hibernate) ? PowerAction.Hibernate
            : PowerAction.Sleep;
    }

    /// <summary>The actions a power event may take. A restart is only for schedules: it would come back on battery.</summary>
    public static bool IsPowerEventAction(PowerAction action) =>
        action is PowerAction.Shutdown or PowerAction.Hibernate or PowerAction.Sleep;

    /// <summary>
    /// Drops what can't be right: a restart as the power action, groups members that aren't UPSes any more or are
    /// already in an earlier group, empty groups, and schedules without a day.
    /// </summary>
    public void NormalizeGroupsAndSchedules(IEnumerable<Guid> upses)
    {
        ArgumentNullException.ThrowIfNull(upses);
        if (!IsPowerEventAction(Action))
        {
            Action = PowerAction.Shutdown;
        }

        var known = upses.ToHashSet();
        var placed = new HashSet<Guid>();
        Groups = [.. (Groups ?? []).Where(g => g is not null).Select(g =>
        {
            g.Name = (g.Name ?? string.Empty).Trim();
            g.Upses = [.. (g.Upses ?? []).Where(id => known.Contains(id) && placed.Add(id))];
            return g;
        }).Where(g => g.Upses.Count > 0)];

        Schedules = [.. (Schedules ?? []).Where(s => s is not null).Select(s => s.Normalize()).Where(s => s.Days.Count > 0)];
        VirtualMachines = (VirtualMachines ?? new()).Normalize();
    }

    /// <summary>The group <paramref name="profileId"/> is in, if any.</summary>
    public UpsGroup? GroupOf(Guid profileId) => Groups.FirstOrDefault(g => g.Upses.Contains(profileId));
}

/// <summary>UPSes that can each carry this computer alone (redundant power supplies on different UPSes, say).</summary>
public sealed class UpsGroup
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public List<Guid> Upses { get; set; } = [];
}

/// <summary>A shutdown, restart, sleep or hibernation at a set time on chosen days.</summary>
public sealed class PowerSchedule
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public bool Enabled { get; set; } = true;

    public PowerAction Action { get; set; } = PowerAction.Shutdown;

    /// <summary>The days it runs on, in local time.</summary>
    public List<DayOfWeek> Days { get; set; } = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];

    /// <summary>The time of day, local time, when the countdown starts.</summary>
    public int Hour { get; set; } = 23;

    public int Minute { get; set; }

    /// <summary>How long the countdown runs, so whoever is at the computer can postpone or cancel it.</summary>
    public int CountdownMinutes { get; set; } = 5;

    public PowerSchedule Normalize()
    {
        Hour = Math.Clamp(Hour, 0, 23);
        Minute = Math.Clamp(Minute, 0, 59);
        CountdownMinutes = Math.Clamp(CountdownMinutes, 1, 60);
        Days = [.. (Days ?? []).Where(Enum.IsDefined).Distinct().Order()];
        return this;
    }
}

/// <summary>
/// Values the user knows better than the UPS. Each one left null keeps what the UPS reports. Measured watts
/// (<c>output.realpower</c>, <c>ups.realpower</c>) always win over these. See <see cref="Monitoring.PowerEstimator"/>.
/// </summary>
public sealed class PowerOverrides
{
    /// <summary>Rated real power in W: watts = load × this.</summary>
    public double? NominalWatts { get; set; }

    /// <summary>Rated apparent power in VA: watts = load × this × power factor.</summary>
    public double? NominalVa { get; set; }

    /// <summary>W ÷ VA, for the UPS's rated VA as well as this one; <see cref="Monitoring.PowerEstimator.PowerFactor"/> when null.</summary>
    public double? PowerFactor { get; set; }

    /// <summary>Battery voltage at 0 % for the charge estimate and the gauge.</summary>
    public double? BatteryVoltageEmpty { get; set; }

    /// <summary>Battery voltage at 100 % for the charge estimate and the gauge.</summary>
    public double? BatteryVoltageFull { get; set; }

    [JsonIgnore]
    public bool IsEmpty => NominalWatts is null && NominalVa is null && PowerFactor is null
        && BatteryVoltageEmpty is null && BatteryVoltageFull is null;

    public PowerOverrides Clone() => (PowerOverrides)MemberwiseClone();

    /// <summary>Drops values that can't be right, so a hand-edited file can't break the estimates.</summary>
    public PowerOverrides Normalize()
    {
        NominalWatts = NominalWatts is > 0 and <= 10_000_000 ? NominalWatts : null;
        NominalVa = NominalVa is > 0 and <= 10_000_000 ? NominalVa : null;
        PowerFactor = PowerFactor is >= 0.1 and <= 1 ? PowerFactor : null;
        BatteryVoltageEmpty = BatteryVoltageEmpty is > 0 and <= 1_000 ? BatteryVoltageEmpty : null;
        BatteryVoltageFull = BatteryVoltageFull is > 0 and <= 1_000 ? BatteryVoltageFull : null;
        if (BatteryVoltageEmpty >= BatteryVoltageFull)
        {
            BatteryVoltageEmpty = BatteryVoltageFull = null;
        }

        return this;
    }
}

/// <summary>How the UPSes that power this computer combine. See <see cref="Shutdown.ShutdownCoordinator"/>.</summary>
public enum PowerRedundancy
{
    /// <summary>Any UPS that triggers starts a shutdown.</summary>
    Any,

    /// <summary>
    /// Redundant power supplies: shut down only when at least one UPS has triggered and none can still carry the computer.
    /// </summary>
    All,

    /// <summary>
    /// <see cref="PowerSettings.Groups"/>: shut down when any group has a UPS that triggered and none that can still carry
    /// the computer. A UPS in no group counts on its own, as in <see cref="Any"/>.
    /// </summary>
    Groups,
}

/// <summary>When a UPS that powers this computer should start a shutdown. See <see cref="Shutdown.ShutdownPolicy"/>.</summary>
public sealed class ShutdownLimits
{
    /// <summary>Shut down when the battery charge falls to this percentage while on battery. 0 turns this off.</summary>
    public int BatteryChargeFloorPercent { get; set; } = 30;

    /// <summary>Shut down when the remaining runtime falls to this many seconds while on battery. 0 turns this off.</summary>
    public int RuntimeFloorSeconds { get; set; } = 120;

    /// <summary>Shut down once the UPS has been on battery for this many minutes. 0 turns this off.</summary>
    public int OnBatteryLimitMinutes { get; set; }

    /// <summary>Let charge and runtime that WinNUT-ng estimated trigger a shutdown.</summary>
    public bool TrustEstimatedValues { get; set; }

    /// <summary>Fail-safe, like upsmon's DEADTIME. 0 turns this off.</summary>
    public int ServerLostSeconds { get; set; }

    /// <summary>Shut down when the UPS itself reports low battery (OB LB).</summary>
    public bool ShutdownOnLowBatteryFlag { get; set; } = true;

    /// <summary>Shut down when the NUT primary declares a forced shutdown (FSD).</summary>
    public bool RespectForcedShutdown { get; set; } = true;

    public ShutdownLimits Clone() => (ShutdownLimits)MemberwiseClone();

    public ShutdownLimits Normalize()
    {
        BatteryChargeFloorPercent = Math.Clamp(BatteryChargeFloorPercent, 0, 100);
        RuntimeFloorSeconds = Math.Clamp(RuntimeFloorSeconds, 0, 86_400);
        OnBatteryLimitMinutes = Math.Clamp(OnBatteryLimitMinutes, 0, 1_440);
        ServerLostSeconds = Math.Clamp(ServerLostSeconds, 0, 3_600);
        return this;
    }
}

public sealed class DisplaySettings
{
    /// <summary>Derive gauge ranges from the UPS's nominal values (e.g. 120 V vs 230 V) when it reports them.</summary>
    public bool AutoScaleGauges { get; set; } = true;

    public int InputVoltageMin { get; set; } = 210;

    public int InputVoltageMax { get; set; } = 270;

    public int FrequencyMin { get; set; } = 40;

    public int FrequencyMax { get; set; } = 60;

    public int OutputVoltageMin { get; set; } = 210;

    public int OutputVoltageMax { get; set; } = 270;

    public int BatteryVoltageMin { get; set; } = 6;

    public int BatteryVoltageMax { get; set; } = 18;

    /// <summary>The price of a kWh, for the energy table in History; null to show no cost.</summary>
    public double? EnergyPrice { get; set; }

    /// <summary>The currency the price is in, as shown after the cost, such as "€" or "USD".</summary>
    public string EnergyCurrency { get; set; } = string.Empty;
}

public enum AppTheme
{
    System,
    Light,
    Dark,
}

public sealed class GeneralSettings
{
    public bool StartWithWindows { get; set; }

    public bool StartMinimized { get; set; }

    public bool MinimizeToTray { get; set; } = true;

    public bool CloseToTray { get; set; } = true;

    public bool ShowNotifications { get; set; } = true;

    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>UI language as a neutral culture such as "fr" or "zh-Hans"; empty follows Windows.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// The language names before 3.1, which named a country too ("de-DE"), mapped to the neutral ones the translations
    /// now use, so that the language picker finds them.
    /// </summary>
    public static string CurrentLanguageName(string? language) => (language ?? string.Empty).Trim() switch
    {
        var l when l.Equals("en-US", StringComparison.OrdinalIgnoreCase) => "en",
        var l when l.Equals("de-DE", StringComparison.OrdinalIgnoreCase) => "de",
        var l when l.Equals("fr-FR", StringComparison.OrdinalIgnoreCase) => "fr",
        var l when l.Equals("ru-RU", StringComparison.OrdinalIgnoreCase) => "ru",
        var l when l.Equals("uk-UA", StringComparison.OrdinalIgnoreCase) => "uk",
        var l when l.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) => "zh-Hans",
        var l when l.Equals("zh-TW", StringComparison.OrdinalIgnoreCase) => "zh-Hant",
        var l => l,
    };

    /// <summary>The UPS shown when the app opens.</summary>
    public Guid? SelectedUps { get; set; }
}

public sealed class LoggingSettings
{
    public bool LogToFile { get; set; } = true;

    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;

    public int RetainDays { get; set; } = 14;

    /// <summary>
    /// Also write power, connection and shutdown events to the Windows Application log (source WinNUT-ng), where the
    /// installer has registered the source.
    /// </summary>
    public bool WriteEventLog { get; set; } = true;
}

public sealed class UpdateSettings
{
    public bool CheckOnStartup { get; set; }

    public bool IncludePrereleases { get; set; }

    public DateTimeOffset? LastChecked { get; set; }
}

/// <summary>
/// Service mode: the service looks for a new version once a day and installs it by itself. A stable version installs
/// only stable releases; a prerelease also installs newer prereleases.
/// </summary>
public sealed class AutoUpdateSettings
{
    public bool Enabled { get; set; }

    /// <summary>The hour of the day, in local time (0 to 23), when the service looks.</summary>
    public int Hour { get; set; } = 3;
}

/// <summary>What to do with a Hyper-V guest before this computer shuts down.</summary>
public enum VirtualMachineAction
{
    /// <summary>Save its state, as Hyper-V's "Save" stop action does: quick, and it resumes where it was.</summary>
    Save,

    /// <summary>Shut the guest system down through its integration services; one without them is saved instead.</summary>
    ShutDown,
}

/// <summary>
/// Saving or shutting down this computer's running Hyper-V guests when the countdown has run out, alongside the
/// pre-shutdown programs and before the power action, while there is still battery to spare. Hyper-V would stop them
/// during Windows shutdown anyway, by each guest's own "automatic stop action"; this starts sooner and lets the time be
/// set. Needs the service, which runs as SYSTEM: only an administrator can control guests.
/// </summary>
public sealed class VirtualMachineSettings
{
    public const int DefaultTimeLimitSeconds = 180;
    public const int MinimumTimeLimitSeconds = 30;
    public const int MaximumTimeLimitSeconds = 1800;

    public bool Enabled { get; set; }

    public VirtualMachineAction Action { get; set; } = VirtualMachineAction.Save;

    /// <summary>The guests to stop, by name as Hyper-V Manager shows it; empty means every running guest.</summary>
    public List<string> Names { get; set; } = [];

    /// <summary>How long to wait for the guests before going ahead; Hyper-V then handles any still running.</summary>
    public int TimeLimitSeconds { get; set; } = DefaultTimeLimitSeconds;

    internal VirtualMachineSettings Normalize()
    {
        Names = [.. (Names ?? []).Select(n => (n ?? string.Empty).Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        TimeLimitSeconds = Math.Clamp(TimeLimitSeconds, MinimumTimeLimitSeconds, MaximumTimeLimitSeconds);
        if (!Enum.IsDefined(Action))
        {
            Action = VirtualMachineAction.Save;
        }

        return this;
    }
}
