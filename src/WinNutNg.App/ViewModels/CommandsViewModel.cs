using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.App.Localization;
using WinNutNg.App.Services;
using WinNutNg.Core.Control;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Remote;

namespace WinNutNg.App.ViewModels;

public enum ControlState
{
    None,
    Running,
    Succeeded,
    Sent,
    Failed,
}

/// <summary>One instant command, with its last result.</summary>
public sealed partial class CommandItem(UpsCommandInfo info) : ObservableObject
{
    public UpsCommandInfo Info { get; } = info;

    public string Name => Info.Name;

    public string? Description => Info.Description;

    public bool TakesDelay => Info.TakesDelay;

    public bool CutsPower => Info.Risk == CommandRisk.CutsPower;

    public bool DrainsBattery => Info.Risk == CommandRisk.DrainsBattery;

    [ObservableProperty]
    private string _delay = string.Empty;

    [ObservableProperty]
    private ControlState _state;

    [ObservableProperty]
    private string _result = string.Empty;
}

/// <summary>The instant commands a UPS offers, run with the stored login or one typed in.</summary>
public sealed partial class CommandsViewModel(UpsViewModel ups, IUpsEngine engine) : ObservableObject
{
    public UpsViewModel Ups { get; } = ups;

    public ObservableCollection<CommandItem> Items { get; } = [];

    /// <summary>The window, as the owner of the confirmations and the login prompt.</summary>
    public Window? Window { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private string _loadError = string.Empty;

    public bool IsEmpty => !IsLoading && LoadError.Length == 0 && Items.Count == 0;

    public string LoginText => ControlSession.Describe(Ups.Profile);

    [RelayCommand]
    public async Task LoadAsync()
    {
        IsLoading = true;
        LoadError = string.Empty;
        try
        {
            var commands = await engine.ListCommandsAsync(Ups.Profile.Id);
            Items.Clear();
            foreach (var command in commands)
            {
                Items.Add(new CommandItem(command));
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or System.Net.Sockets.SocketException
                                       or System.Security.Authentication.AuthenticationException or WinNutNg.Nut.NutException
                                       or InvalidOperationException or ServiceRequestException)
        {
            LoadError = Loc.Format("Commands_LoadFailed", ex is InvalidOperationException or ServiceRequestException
                ? ex.Message : ErrorText.Describe(ex, Ups.Profile));
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void ChangeLogin()
    {
        if (ControlSession.ChangeLogin(Window, Ups.Profile))
        {
            OnPropertyChanged(nameof(LoginText));
        }
    }

    [RelayCommand]
    private async Task RunAsync(CommandItem? item)
    {
        if (item is null || item.State == ControlState.Running)
        {
            return;
        }

        string? delay = null;
        if (item.TakesDelay && item.Delay.Trim() is { Length: > 0 } typed)
        {
            if (!int.TryParse(typed, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            {
                (item.State, item.Result) = (ControlState.Failed, Loc.Get("Commands_DelayInvalid"));
                return;
            }

            delay = seconds.ToString(CultureInfo.InvariantCulture);
        }

        var confirm = item.Info.Risk switch
        {
            CommandRisk.CutsPower => Loc.Format("Commands_ConfirmCutsPower", item.Name, Ups.Title),
            CommandRisk.DrainsBattery => Loc.Format("Commands_ConfirmDrainsBattery", item.Name, Ups.Title),
            _ => null,
        };
        if (confirm is not null
            && Dialog.Show(Window, confirm, Window?.Title ?? "WinNUT-ng", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                != MessageBoxResult.Yes)
        {
            return;
        }

        (item.State, item.Result) = (ControlState.Running, Loc.Get("Control_Running"));
        var permission = $"instcmds = {item.Name}";
        var result = await ControlSession.RunAsync(Window, Ups.Profile, permission,
            login => engine.RunCommandAsync(Ups.Profile.Id, item.Name, delay, login));
        item.State = result.Outcome switch
        {
            ControlOutcome.Succeeded => ControlState.Succeeded,
            ControlOutcome.Sent => ControlState.Sent,
            _ => ControlState.Failed,
        };
        item.Result = ControlSession.Outcome(result, permission);
        OnPropertyChanged(nameof(LoginText));
    }
}
