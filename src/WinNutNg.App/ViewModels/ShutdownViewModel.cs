using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.App.Localization;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.App.ViewModels;

/// <summary>Drives the countdown window.</summary>
public sealed partial class ShutdownViewModel : ObservableObject, IDisposable
{
    private readonly IUpsEngine _engine;
    private readonly PowerSettings _settings;
    private readonly Func<Guid, UpsViewModel?> _findUps;
    private readonly DispatcherTimer _tick;

    public ShutdownViewModel(IUpsEngine engine, PowerSettings settings, PendingShutdown pending, Func<Guid, UpsViewModel?> findUps)
    {
        _engine = engine;
        _settings = settings;
        _findUps = findUps;
        Pending = pending;
        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => Tick(), Dispatcher.CurrentDispatcher);
        _tick.Start();
        Tick();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExtendText), nameof(CanCancel), nameof(SaveWorkText), nameof(Heading), nameof(ActNowText))]
    [NotifyCanExecuteChangedFor(nameof(ExtendCommand), nameof(CancelCommand))]
    private PendingShutdown _pending;

    [ObservableProperty]
    private string _remaining = string.Empty;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyCanExecuteChangedFor(nameof(ExtendCommand), nameof(ExecuteNowCommand), nameof(CancelCommand))]
    private bool _executed;

    [ObservableProperty]
    private string _reason = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DoneText))]
    private bool _preparing;

    /// <summary>What the window says once the countdown is over.</summary>
    public string DoneText => Loc.Get(Preparing ? "Shutdown_Preparing" : "Shutdown_TestModeDone");

    public bool IsTestMode => _settings.TestMode;

    /// <summary>
    /// What will happen: the countdown's own action (a UPS's or a schedule's), else the default; a shutdown if this
    /// computer can't sleep or hibernate.
    /// </summary>
    private PowerAction Action => PowerActions.Effective(Pending.ActionOr(_settings.Action));

    public string Heading => Action switch
    {
        PowerAction.Hibernate => Loc.Get("Shutdown_Heading_Hibernate"),
        PowerAction.Sleep => Loc.Get("Shutdown_Heading_Sleep"),
        PowerAction.Restart => Loc.Get("Shutdown_Heading_Restart"),
        _ => Loc.Get("Shutdown_Heading_Shutdown"),
    };

    public string ActNowText => Action switch
    {
        PowerAction.Hibernate => Loc.Get("Shutdown_Now_Hibernate"),
        PowerAction.Sleep => Loc.Get("Shutdown_Now_Sleep"),
        PowerAction.Restart => Loc.Get("Shutdown_Now_Restart"),
        _ => Loc.Get("Shutdown_Now_Shutdown"),
    };

    public string ExtendText => Loc.Format("Shutdown_Extend", UpsViewModel.FormatDuration(TimeSpan.FromSeconds(_settings.ExtensionSeconds)));

    public bool CanExtend => Pending.CanExtend && !Executed;

    /// <summary>Only the limits the user set can be called off; FSD and the UPS's low-battery flag can't.</summary>
    public bool CanCancel => Pending.CanCancel && !Executed;

    /// <summary>The footnote: what stops this countdown by itself.</summary>
    public string SaveWorkText => Loc.Get(Pending.Trigger switch
    {
        ShutdownTrigger.ForcedShutdown => "Shutdown_SaveWork_Fsd",
        ShutdownTrigger.ServerLost => "Shutdown_SaveWork_ServerLost",
        ShutdownTrigger.Scheduled => "Shutdown_SaveWork_Scheduled",
        _ => "Shutdown_SaveWork",
    });

    private bool CanAct => !Executed;

    public event EventHandler? CloseRequested;

    [RelayCommand(CanExecute = nameof(CanExtend))]
    private Task ExtendAsync() => SafelyAsync(_engine.ExtendAsync);

    [RelayCommand(CanExecute = nameof(CanAct))]
    private Task ExecuteNowAsync() => SafelyAsync(_engine.ExecuteNowAsync);

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private Task CancelAsync() => SafelyAsync(_engine.CancelCountdownAsync);

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Lost contact with the service: it runs the countdown and tells every app when it ends.</summary>
    private static async Task SafelyAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Core.Remote.ServiceRequestException)
        {
        }
    }

    /// <summary>The countdown is over and pre-shutdown programs are running; the power action follows.</summary>
    public void MarkPreparing()
    {
        MarkExecuted();
        Preparing = true;
    }

    public void MarkExecuted()
    {
        Preparing = false;
        Executed = true;
        Remaining = "0:00";
        Progress = 1;
        _tick.Stop();
    }

    private void Tick()
    {
        var total = (Pending.Deadline - Pending.StartedAt).TotalSeconds;
        var left = Math.Max(0, (Pending.Deadline - DateTimeOffset.UtcNow).TotalSeconds);
        var span = TimeSpan.FromSeconds(Math.Ceiling(left));
        Remaining = span.TotalHours >= 1
            ? span.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : span.ToString(@"m\:ss", CultureInfo.InvariantCulture);
        Progress = total <= 0 ? 1 : Math.Clamp(1 - (left / total), 0, 1);
        Reason = BuildReason();
    }

    private string BuildReason()
    {
        var ups = _findUps(Pending.ProfileId);
        var limits = ups is null ? _settings.Defaults : _settings.LimitsFor(ups.Profile);
        var charge = ups?.ChargeText ?? "—";
        var runtime = ups?.Snapshot?.BatteryRuntime is { } r ? UpsViewModel.FormatDuration(r) : "—";
        if (Pending.IsScheduled)
        {
            return Loc.Get("Reason_Scheduled");
        }

        if (Pending.Upses.Count > 1)
        {
            return Loc.Format("Reason_AllDown", Pending.UpsTitle);
        }

        return Pending.Trigger switch
        {
            ShutdownTrigger.ForcedShutdown => Loc.Format("Reason_Fsd", Pending.UpsTitle),
            ShutdownTrigger.LowBatteryFlag => Loc.Format("Reason_LowBattery", Pending.UpsTitle, charge, runtime),
            ShutdownTrigger.ChargeBelowThreshold => Loc.Format("Reason_Charge", Pending.UpsTitle, charge, limits.BatteryChargeFloorPercent),
            ShutdownTrigger.RuntimeBelowThreshold => Loc.Format("Reason_Runtime", Pending.UpsTitle, runtime,
                UpsViewModel.FormatDuration(TimeSpan.FromSeconds(limits.RuntimeFloorSeconds))),
            ShutdownTrigger.TimeOnBattery => Loc.Format("Reason_TimeOnBattery", Pending.UpsTitle,
                UpsViewModel.FormatDuration(TimeSpan.FromMinutes(limits.OnBatteryLimitMinutes)), charge),
            ShutdownTrigger.ServerLost => Loc.Format("Reason_ServerLost", Pending.UpsTitle,
                UpsViewModel.FormatDuration(TimeSpan.FromSeconds(limits.ServerLostSeconds))),
            _ => string.Empty,
        };
    }

    public void Dispose() => _tick.Stop();
}
