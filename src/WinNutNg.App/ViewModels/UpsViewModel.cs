using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using WinNutNg.App.Controls;
using WinNutNg.App.Localization;
using WinNutNg.App.Services;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;
using NutSharp;

namespace WinNutNg.App.ViewModels;

public enum Severity
{
    Neutral,
    Success,
    Caution,
    Critical,
}

/// <summary>Display state for one UPS. Lives on the UI thread; call <see cref="Update"/> when the engine reports a change.</summary>
public sealed partial class UpsViewModel(UpsInfo info, Func<AppSettings> settings, Func<PendingShutdown?>? pending = null) : ObservableObject
{
    public UpsInfo Info { get; private set; } = info;

    public UpsProfile Profile => Info.Profile;

    public string Title => Profile.Title;

    /// <summary>The UPS's name; screen readers announce items in the UPS picker with this.</summary>
    public override string ToString() => Title;

    public string Endpoint => $"{Profile.UpsName}@{Profile.Host}:{Profile.Port.ToString(CultureInfo.InvariantCulture)}";

    public MonitorState State => Info.State;

    public UpsSnapshot? Snapshot => Info.Snapshot;

    public string? LastError => Info.LastError;

    public bool IsConnected => State == MonitorState.Connected;

    public bool HasData => Snapshot is not null;

    #region Derived display values

    public string StatusText => State switch
    {
        MonitorState.Connecting => Loc.Get("State_Connecting"),
        MonitorState.Reconnecting => Loc.Get("State_Reconnecting"),
        MonitorState.Faulted => Loc.Get("State_Faulted"),
        MonitorState.Stopped => Loc.Get("State_Disconnected"),
        _ when Snapshot is null => Loc.Get("State_Connecting"),
        _ when Snapshot.IsStale => Loc.Get("Status_Stale"),
        _ when Snapshot.Status.Has(UpsStatusCodes.ForcedShutdown) => Loc.Get("Status_ForcedShutdown"),
        _ when Snapshot.IsOnBattery && Snapshot.Status.Has(UpsStatusCodes.LowBattery) => Loc.Get("Status_LowBattery"),
        _ when Snapshot.IsOnBattery => Loc.Get("Status_OnBattery"),
        _ when Snapshot.Status.Has(UpsStatusCodes.Bypass) => Loc.Get("Status_Bypass"),
        _ when Snapshot.Status.Has(UpsStatusCodes.Off) => Loc.Get("Status_Off"),
        _ when Snapshot.IsOnline => Loc.Get("Status_Online"),
        _ => string.IsNullOrEmpty(Snapshot.Status.Raw) ? Loc.Get("Status_Unknown") : Snapshot.Status.Raw,
    };

    public Severity StatusSeverity => State switch
    {
        MonitorState.Faulted => Severity.Critical,
        MonitorState.Reconnecting => Severity.Caution,
        not MonitorState.Connected => Severity.Neutral,
        _ when Snapshot is null || Snapshot.IsStale => Severity.Caution,
        _ when Snapshot.Status.Has(UpsStatusCodes.ForcedShutdown) || Snapshot.Status.Has(UpsStatusCodes.LowBattery) => Severity.Critical,
        _ when Snapshot.IsOnBattery || Snapshot.Status.Has(UpsStatusCodes.Overloaded) || Snapshot.Status.Has(UpsStatusCodes.ReplaceBattery) => Severity.Caution,
        _ when Snapshot.IsOnline => Severity.Success,
        _ => Severity.Neutral,
    };

    public TrayState TrayState => State switch
    {
        MonitorState.Connected when Snapshot is { IsStale: false } s => StatusSeverity == Severity.Critical
            ? TrayState.Critical
            : s.IsOnBattery ? TrayState.OnBattery : TrayState.Online,
        MonitorState.Connected or MonitorState.Connecting => TrayState.Connecting,
        _ => TrayState.Disconnected,
    };

    public IReadOnlyList<string> Chips
    {
        get
        {
            if (Snapshot is not { } s || !IsConnected)
            {
                return [];
            }

            var chips = new List<string>();
            void Add(UpsStatusCodes code, string key)
            {
                if (s.Status.Has(code))
                {
                    chips.Add(Loc.Get(key));
                }
            }

            Add(UpsStatusCodes.Charging, "Chip_Charging");
            Add(UpsStatusCodes.Discharging, "Chip_Discharging");
            Add(UpsStatusCodes.ReplaceBattery, "Chip_ReplaceBattery");
            Add(UpsStatusCodes.Overloaded, "Chip_Overloaded");
            Add(UpsStatusCodes.Trimming, "Chip_Trimming");
            Add(UpsStatusCodes.Boosting, "Chip_Boosting");
            Add(UpsStatusCodes.Calibrating, "Chip_Calibrating");
            Add(UpsStatusCodes.Testing, "Chip_Testing");
            Add(UpsStatusCodes.Eco, "Chip_Eco");
            Add(UpsStatusCodes.Alarm, "Chip_Alarm");
            chips.AddRange(s.Status.UnknownTokens);
            chips.AddRange(StatusFlagFilter.Ignorable.Where(f => (s.IgnoredFlags & f.Flag) != 0)
                .Select(f => Loc.Format("Chip_Ignored", FlagLabel(f.Flag))));
            return chips;
        }
    }

    /// <summary>What the main window and Settings call a flag that can be ignored (<see cref="StatusFlagFilter.Ignorable"/>).</summary>
    public static string FlagLabel(UpsStatusCodes flag) => Loc.Get(flag switch
    {
        UpsStatusCodes.ReplaceBattery => "Chip_ReplaceBattery",
        UpsStatusCodes.Alarm => "Chip_Alarm",
        UpsStatusCodes.Overloaded => "Chip_Overloaded",
        UpsStatusCodes.Bypass => "Status_Bypass",
        UpsStatusCodes.Charging => "Chip_Charging",
        UpsStatusCodes.Discharging => "Chip_Discharging",
        _ => throw new ArgumentOutOfRangeException(nameof(flag), flag, null),
    });

    /// <summary>
    /// When the UPS's flags contradict each other (no battery, yet charged), a hint that its flags can be ignored in
    /// Settings; otherwise null.
    /// </summary>
    public string? StatusHint => IsConnected && Snapshot is { } s && StatusFlagFilter.ContradictsItself(s)
        ? Loc.Format("Hint_FlagsContradict", s.Variables["ups.alarm"].Trim(), ChargeText)
            + (StatusFlagFilter.IsReadThroughWinhid(s) ? " " + Loc.Get("Hint_FlagsContradict_Winhid") : string.Empty)
        : null;

    public double? Charge => Snapshot?.BatteryCharge;

    public string ChargeText => Snapshot?.BatteryCharge is { } c ? c.ToString("0", CultureInfo.CurrentCulture) : "—";

    public string ChargeNote => Snapshot?.BatteryChargeEstimated == true ? Loc.Get("Note_EstimatedFromVoltage") : string.Empty;

    public string RuntimeText => Snapshot?.BatteryRuntime is { } r
        ? Loc.Format(Snapshot.BatteryRuntimeEstimated ? "Runtime_RemainingEstimated" : "Runtime_Remaining", FormatDuration(r))
        : Loc.Get("Runtime_Unknown");

    public Severity ChargeSeverityLevel
    {
        get
        {
            var floor = settings().Power.LimitsFor(Profile).BatteryChargeFloorPercent;
            return Snapshot switch
            {
                { BatteryCharge: { } c } when c <= floor => Severity.Critical,
                { IsOnBattery: true } => Severity.Caution,
                { BatteryCharge: < 50 } => Severity.Caution,
                null => Severity.Neutral,
                _ => Severity.Success,
            };
        }
    }

    public GaugeSeverity ChargeGaugeSeverity => ToGauge(ChargeSeverityLevel);

    public GaugeSeverity LoadSeverity => Snapshot switch
    {
        { Load: >= 90 } => GaugeSeverity.Critical,
        { } s when s.Status.Has(UpsStatusCodes.Overloaded) => GaugeSeverity.Critical,
        { Load: >= 75 } => GaugeSeverity.Caution,
        _ => GaugeSeverity.Normal,
    };

    public GaugeSeverity InputSeverity => Snapshot switch
    {
        { IsOnBattery: true } => GaugeSeverity.Caution,
        { InputVoltage: { } v } when InputVoltageNominal is { } n && Math.Abs(v - n) > n * 0.1 => GaugeSeverity.Caution,
        _ => GaugeSeverity.Normal,
    };

    public string? PowerDetail => Snapshot?.OutputPower is { } w ? $"{w.ToString("0", CultureInfo.CurrentCulture)} W" : null;

    private double? InputVoltageNominal =>
        Snapshot?.InputVoltageNominal ?? (Snapshot?.InputVoltage is { } m and > 0 ? (m < 160 ? 120 : 230) : null);

    public (double Min, double Max) InputVoltageRange => VoltageRange(Snapshot?.InputVoltageNominal, Snapshot?.InputVoltage,
        settings().Display.InputVoltageMin, settings().Display.InputVoltageMax);

    public (double Min, double Max) OutputVoltageRange => VoltageRange(Snapshot?.InputVoltageNominal, Snapshot?.OutputVoltage,
        settings().Display.OutputVoltageMin, settings().Display.OutputVoltageMax);

    public (double Min, double Max) FrequencyRange
    {
        get
        {
            var d = settings().Display;
            var nominal = Snapshot?.FrequencyNominal ?? (Snapshot?.InputFrequency is { } f and > 0 ? (f >= 55 ? 60 : 50) : null);
            return d.AutoScaleGauges && nominal is { } n ? (n - 10, n + 10) : (d.FrequencyMin, d.FrequencyMax);
        }
    }

    public (double Min, double Max) BatteryVoltageRange
    {
        get
        {
            // The user's own limits win: they are what the charge estimate uses too.
            if (Profile.Power is { BatteryVoltageEmpty: { } empty, BatteryVoltageFull: { } full })
            {
                return (empty, full);
            }

            var d = settings().Display;
            var nominal = Snapshot?.BatteryVoltageNominal
                ?? (Snapshot?.BatteryVoltage is { } v and > 0 ? 12 * Math.Max(1, Math.Round(v / 13.2)) : null);
            return d.AutoScaleGauges && nominal is { } n
                ? (Math.Floor(n * 0.75), Math.Ceiling(n * 1.25))
                : (d.BatteryVoltageMin, d.BatteryVoltageMax);
        }
    }

    // Flattened for XAML bindings, which cannot reach tuple fields.
    public double InputVoltageMin => InputVoltageRange.Min;

    public double InputVoltageMax => InputVoltageRange.Max;

    public double OutputVoltageMin => OutputVoltageRange.Min;

    public double OutputVoltageMax => OutputVoltageRange.Max;

    public double FrequencyMin => FrequencyRange.Min;

    public double FrequencyMax => FrequencyRange.Max;

    public double BatteryVoltageMin => BatteryVoltageRange.Min;

    public double BatteryVoltageMax => BatteryVoltageRange.Max;

    public string Manufacturer => Snapshot?.Manufacturer ?? "—";

    public string Model => Snapshot?.Model ?? "—";

    public string Serial => Snapshot?.Serial ?? "—";

    public string Firmware => Snapshot?.Firmware ?? "—";

    public string ServerText => Info.ServerVersionShort ?? "—";

    public string SecurityText => !IsConnected ? "—" : Info.IsEncrypted ? Loc.Get("Security_Tls") : Loc.Get("Security_Plain");

    public string RegistrationText => !IsConnected
        ? "—"
        : Info.IsLoggedIn ? Loc.Get("Registration_Yes") : Loc.Get("Registration_No");

    public string PowerMethodText => Snapshot?.PowerMethod is { } m and not PowerMethod.Unavailable
        ? Loc.Get("PowerMethod_" + m)
        : Loc.Get("PowerMethod_Unavailable");

    public string LastUpdatedText => Snapshot is { } s
        ? Loc.Format("LastUpdated", s.Timestamp.ToLocalTime().ToString("T", CultureInfo.CurrentCulture))
        : string.Empty;

    /// <summary>About how long until this computer's power action, while on battery; see <see cref="ShutdownForecast"/>.</summary>
    public TimeSpan? ComputerTimeLeft =>
        ShutdownForecast.ComputerTimeLeft(Profile, IsConnected ? Snapshot : null, settings().Power, pending?.Invoke(), DateTimeOffset.UtcNow);

    /// <summary>About how long until the NUT server shuts itself down, if the user said when.</summary>
    public TimeSpan? ServerTimeLeft => ShutdownForecast.ServerTimeLeft(Profile, IsConnected ? Snapshot : null, DateTimeOffset.UtcNow);

    /// <summary>The two times left for the Battery card, one per line; empty on mains.</summary>
    public string TimeLeftText => string.Join(Environment.NewLine, new[]
    {
        ComputerTimeLeft is { } pc ? Loc.Format("TimeLeft_Computer", FormatDuration(pc)) : null,
        ServerTimeLeft is { } server ? Loc.Format("TimeLeft_Server", FormatDuration(server)) : null,
    }.OfType<string>());

    /// <summary>The two times left for the tray, short: "PC 2:10 · server 3:40".</summary>
    public string? TimeLeftShort
    {
        get
        {
            var parts = new[]
            {
                ComputerTimeLeft is { } pc ? Loc.Format("Tray_ComputerLeft", Clock(pc)) : null,
                ServerTimeLeft is { } server ? Loc.Format("Tray_ServerLeft", Clock(server)) : null,
            }.OfType<string>().ToList();
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }

    private static string Clock(TimeSpan t) =>
        $"{((int)t.TotalMinutes).ToString(CultureInfo.CurrentCulture)}:{t.Seconds.ToString("00", CultureInfo.CurrentCulture)}";

    /// <summary>One line for the tray tooltip and notifications.</summary>
    public string Summary => Snapshot is { } s && IsConnected
        ? $"{Title}: {StatusText}, {ChargeText} %" + (s.BatteryRuntime is { } r ? $", {FormatDuration(r)}" : string.Empty)
        : $"{Title}: {StatusText}";

    #endregion

    public void Update(UpsInfo info)
    {
        Info = info;

        // Everything is derived from Info; tell bindings to re-read all of it.
        OnPropertyChanged(string.Empty);
    }

    public static string FormatDuration(TimeSpan span) => span.TotalHours >= 1
        ? Loc.Format("Duration_HoursMinutes", (int)span.TotalHours, span.Minutes)
        : span.TotalMinutes >= 1
            ? Loc.Format("Duration_MinutesSeconds", span.Minutes, span.Seconds)
            : Loc.Format("Duration_Seconds", Math.Max(0, span.Seconds));

    private (double Min, double Max) VoltageRange(double? nominal, double? measured, int min, int max)
    {
        if (!settings().Display.AutoScaleGauges)
        {
            return (min, max);
        }

        var n = nominal ?? (measured is { } m and > 0 ? (m < 160 ? 120 : 230) : null);
        return n is { } v ? (Math.Round(v * 0.8 / 5) * 5, Math.Round(v * 1.2 / 5) * 5) : (min, max);
    }

    private static GaugeSeverity ToGauge(Severity s) => s switch
    {
        Severity.Critical => GaugeSeverity.Critical,
        Severity.Caution => GaugeSeverity.Caution,
        _ => GaugeSeverity.Normal,
    };
}
