using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppController _controller;

    public MainViewModel(AppController controller, ActivityLog activity)
    {
        _controller = controller;
        Activity = activity;
        Upses.CollectionChanged += OnUpsesChanged;
    }

    public ObservableCollection<UpsViewModel> Upses { get; } = [];

    public ActivityLog Activity { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectButtonText), nameof(ConnectButtonGlyph))]
    private UpsViewModel? _selected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AboutUpdateText))]
    private string? _updateMessage;

    /// <summary>The newer version the last check found, even after the banner was dismissed. About offers it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AboutUpdateText))]
    private string? _availableUpdate;

    [ObservableProperty]
    private Uri? _updateUrl;

    /// <summary>While an update downloads and installs: the banner shows its progress and can't be dismissed.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand), nameof(DismissUpdateCommand))]
    [NotifyPropertyChangedFor(nameof(AboutUpdateText))]
    private bool _isUpdating;

    /// <summary>The download's progress from 0 to 1, or null while the installer runs and there is none to show.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateProgressUnknown))]
    private double? _updateProgress;

    public bool IsUpdateProgressUnknown => UpdateProgress is null;

    /// <summary>About's line on updates: the download or install under way, or the version on offer.</summary>
    public string? AboutUpdateText => IsUpdating ? UpdateMessage
        : AvailableUpdate is { } version ? Localization.Loc.Format("Update_Available", version)
        : null;

    [ObservableProperty]
    private string? _settingsWarning;

    public bool HasUps => Upses.Count > 0;

    public bool HasMultipleUps => Upses.Count > 1;

    public bool SelectedIsRunning => Selected?.State is MonitorState.Connected or MonitorState.Connecting or MonitorState.Reconnecting;

    public string ConnectButtonText => SelectedIsRunning
        ? Localization.Loc.Get("Action_Disconnect")
        : Localization.Loc.Get("Action_Connect");

    public string ConnectButtonGlyph => SelectedIsRunning ? "" : "";

    /// <summary>Called by the controller when any UPS changed, so header bindings follow the selected one.</summary>
    public void NotifySelectedChanged() =>
        RaiseChanged(nameof(Selected), nameof(SelectedIsRunning), nameof(ConnectButtonText), nameof(ConnectButtonGlyph));

    [RelayCommand]
    private Task ToggleConnectionAsync() => Selected is null ? Task.CompletedTask : _controller.ToggleConnectionAsync(Selected);

    [RelayCommand]
    private Task ReconnectAsync() => Selected is null ? Task.CompletedTask : _controller.ReconnectAsync(Selected);

    [RelayCommand]
    private void OpenSettings() => _controller.OpenSettings();

    [RelayCommand]
    private void AddUps() => _controller.AddUps();

    [RelayCommand]
    private void OpenVariables()
    {
        if (Selected is not null)
        {
            _controller.OpenVariables(Selected);
        }
    }

    [RelayCommand]
    private void OpenCommands()
    {
        if (Selected is not null)
        {
            _controller.OpenCommands(Selected);
        }
    }

    [RelayCommand]
    private void OpenHistory() => _controller.OpenHistory(Views.HistoryTab.Outages);

    [RelayCommand]
    private void OpenChart() => _controller.OpenHistory(Views.HistoryTab.Chart);

    [RelayCommand]
    private void OpenEventLog() => _controller.OpenHistory(Views.HistoryTab.Events);

    [RelayCommand]
    private void OpenAbout() => _controller.OpenAbout();

    [RelayCommand]
    private Task CheckForUpdatesAsync() => _controller.CheckForUpdatesAsync(userInitiated: true);

    [RelayCommand]
    private void OpenUpdate()
    {
        if (UpdateUrl is not null)
        {
            AppController.OpenUrl(UpdateUrl);
        }
    }

    [RelayCommand(CanExecute = nameof(IsNotUpdating))]
    private Task InstallUpdateAsync() => _controller.InstallUpdateAsync();

    [RelayCommand(CanExecute = nameof(IsNotUpdating))]
    private void DismissUpdate() => UpdateMessage = null;

    private bool IsNotUpdating() => !IsUpdating;

    [RelayCommand]
    private void DismissSettingsWarning() => SettingsWarning = null;

    [RelayCommand]
    private void OpenLogFolder() => AppController.OpenLogFolder();

    [RelayCommand]
    private Task ExitAsync() => _controller.ExitAsync();

    private void OnUpsesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasUps));
        OnPropertyChanged(nameof(HasMultipleUps));
    }

    private void RaiseChanged(params string[] names)
    {
        foreach (var name in names)
        {
            OnPropertyChanged(name);
        }
    }
}
