using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.App.Localization;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.App.ViewModels;

/// <summary>Drives the countdown window.</summary>
public sealed partial class ShutdownViewModel : ObservableObject, IDisposable
{
    private readonly ShutdownCoordinator _coordinator;
    private readonly PowerSettings _settings;
    private readonly Func<Guid, UpsViewModel?> _findUps;
    private readonly DispatcherTimer _tick;

    public ShutdownViewModel(ShutdownCoordinator coordinator, PowerSettings settings, PendingShutdown pending, Func<Guid, UpsViewModel?> findUps)
    {
        _coordinator = coordinator;
        _settings = settings;
        _findUps = findUps;
        Pending = pending;
        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => Tick(), Dispatcher.CurrentDispatcher);
        _tick.Start();
        Tick();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExtendText), nameof(CanCancel), nameof(SaveWorkText))]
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

    public bool IsTestMode => _settings.TestMode;

    public string Heading => _settings.Action switch
    {
        PowerAction.Hibernate => Loc.Get("Shutdown_Heading_Hibernate"),
        PowerAction.Sleep => Loc.Get("Shutdown_Heading_Sleep"),
        _ => Loc.Get("Shutdown_Heading_Shutdown"),
    };

    public string ActNowText => _settings.Action switch
    {
        PowerAction.Hibernate => Loc.Get("Shutdown_Now_Hibernate"),
        PowerAction.Sleep => Loc.Get("Shutdown_Now_Sleep"),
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
        _ => "Shutdown_SaveWork",
    });

    private bool CanAct => !Executed;

    public event EventHandler? CloseRequested;

    [RelayCommand(CanExecute = nameof(CanExtend))]
    private void Extend() => _coordinator.Extend();

    [RelayCommand(CanExecute = nameof(CanAct))]
    private void ExecuteNow() => _coordinator.ExecuteNow();

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _coordinator.Cancel();

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);

    public void MarkExecuted()
    {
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
        var charge = ups?.ChargeText ?? "—";
        var runtime = ups?.Snapshot?.BatteryRuntime is { } r ? UpsViewModel.FormatDuration(r) : "—";
        return Pending.Trigger switch
        {
            ShutdownTrigger.ForcedShutdown => Loc.Format("Reason_Fsd", Pending.UpsTitle),
            ShutdownTrigger.LowBatteryFlag => Loc.Format("Reason_LowBattery", Pending.UpsTitle, charge, runtime),
            ShutdownTrigger.ChargeBelowThreshold => Loc.Format("Reason_Charge", Pending.UpsTitle, charge, _settings.BatteryChargeFloorPercent),
            ShutdownTrigger.RuntimeBelowThreshold => Loc.Format("Reason_Runtime", Pending.UpsTitle, runtime,
                UpsViewModel.FormatDuration(TimeSpan.FromSeconds(_settings.RuntimeFloorSeconds))),
            ShutdownTrigger.TimeOnBattery => Loc.Format("Reason_TimeOnBattery", Pending.UpsTitle,
                UpsViewModel.FormatDuration(TimeSpan.FromMinutes(_settings.OnBatteryLimitMinutes)), charge),
            ShutdownTrigger.ServerLost => Loc.Format("Reason_ServerLost", Pending.UpsTitle,
                UpsViewModel.FormatDuration(TimeSpan.FromSeconds(_settings.ServerLostSeconds))),
            _ => string.Empty,
        };
    }

    public void Dispose() => _tick.Stop();
}
