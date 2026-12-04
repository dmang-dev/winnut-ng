using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.App.Localization;
using WinNutNg.Core.Demo;
using WinNutNg.Core.Discovery;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Nut;

namespace WinNutNg.App.ViewModels;

/// <summary>A NUT server found on the network, as the setup lists it.</summary>
public sealed record FoundServerItem(FoundServer Server)
{
    public string Title => Server.HostName is { } name ? $"{name} ({Server.Address})" : Server.Address;

    public string Detail => Server.Problem switch
    {
        FoundServerProblem.Refused => Loc.Get("Setup_Server_Refused"),
        FoundServerProblem.NeedsLogin => Loc.Get("Setup_Server_NeedsLogin"),
        FoundServerProblem.Failed => Loc.Format("Setup_Server_Failed", Server.Error ?? string.Empty),
        _ when Server.Upses.Count == 0 => Loc.Get("Discover_None"),
        _ => Loc.Format("Setup_Server_Upses", string.Join(", ", Server.Upses.Select(u => u.Name))),
    };

    public string? Version => Server.Version;
}

/// <summary>
/// The first-run setup: find or type the NUT server, log in and pick the UPS, then set when to shut down. The known
/// pitfalls (Synology's allow list and user, Asustor's and Synology's UPS names, UniFi's login) are explained at the
/// step where they bite.
/// </summary>
public sealed partial class SetupViewModel : ObservableObject, IDisposable
{
    public const int Steps = 3;

    private const int MaxDisplayName = 32;

    private readonly AppSettings _working;
    private CancellationTokenSource? _search;
    private string _connectedTo = string.Empty;

    public SetupViewModel(AppSettings current)
    {
        _working = SettingsStore.Clone(current);
        var limits = _working.Power.Defaults;
        BatteryChargeFloorPercent = limits.BatteryChargeFloorPercent;
        RuntimeFloorMinutes = (int)Math.Round(limits.RuntimeFloorSeconds / 60.0);
        CountdownSeconds = _working.Power.CountdownSeconds;
        SelectedAction = PowerActions.First(a => a.Value == _working.Power.Action);

        // A UPS monitor that isn't running protects nothing.
        StartWithWindows = true;
    }

    /// <summary>Raised with the finished settings when the user clicks Finish.</summary>
    public event EventHandler<AppSettings>? Finished;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepText), nameof(IsServerStep), nameof(IsUpsStep), nameof(IsShutdownStep), nameof(IsLastStep))]
    [NotifyCanExecuteChangedFor(nameof(BackCommand), nameof(NextCommand), nameof(FinishCommand))]
    private int _step;

    public string StepText => Loc.Format("Setup_Step", Step + 1, Steps);

    public bool IsServerStep => Step == 0;

    public bool IsUpsStep => Step == 1;

    public bool IsShutdownStep => Step == 2;

    public bool IsLastStep => Step == Steps - 1;

    #region Step 1: the server

    public ObservableCollection<FoundServerItem> Servers { get; } = [];

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private double _searchProgress;

    [ObservableProperty]
    private string? _searchMessage;

    [ObservableProperty]
    private FoundServerItem? _selectedServer;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    private string _host = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    private string _port = NutClientOptions.DefaultPort.ToString(System.Globalization.CultureInfo.InvariantCulture);

    partial void OnSelectedServerChanged(FoundServerItem? value)
    {
        if (value is null)
        {
            return;
        }

        Host = value.Server.Address;
        Port = value.Server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    [RelayCommand]
    public async Task SearchAsync()
    {
        _search?.Cancel();
        _search = new CancellationTokenSource();
        var token = _search.Token;
        Servers.Clear();
        IsSearching = true;
        SearchProgress = 0;
        SearchMessage = Loc.Get("Setup_Searching");
        try
        {
            // Servers show as they answer (the gateway and this computer first), so the user needn't wait for the sweep.
            var progress = new Progress<double>(p => SearchProgress = p);
            var answered = new Progress<FoundServer>(server =>
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                Servers.Add(new FoundServerItem(server));
                if (Servers.Count == 1 && string.IsNullOrWhiteSpace(Host))
                {
                    SelectedServer = Servers[0];
                }
            });
            var found = await Task.Run(() => NutDiscovery.FindAsync(progress: progress, found: answered, cancellationToken: token), token);
            SearchMessage = found.Count == 0 ? Loc.Get("Setup_FoundNone") : null;
        }
        catch (OperationCanceledException)
        {
            // A new search, or the window closed.
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsSearching = false;
            }
        }
    }

    public void StopSearching() => _search?.Cancel();

    public void Dispose()
    {
        _search?.Cancel();
        _search?.Dispose();
        _search = null;
    }

    [RelayCommand]
    private static void TryDemo()
    {
        if (Environment.ProcessPath is { } exe)
        {
            Process.Start(new ProcessStartInfo(exe, DemoMode.Switch) { UseShellExecute = false });
        }
    }

    private bool ServerIsValid =>
        !string.IsNullOrWhiteSpace(Host) && int.TryParse(Port, out var port) && port is > 0 and < 65536;

    #endregion

    #region Step 2: login and UPS

    [ObservableProperty]
    private string _username = string.Empty;

    /// <summary>Set from the PasswordBox, which can't be bound.</summary>
    public string Password { get; set; } = string.Empty;

    [ObservableProperty]
    private bool _isConnecting;

    [ObservableProperty]
    private string? _connectResult;

    [ObservableProperty]
    private bool? _connectSucceeded;

    public ObservableCollection<UpsDevice> Upses { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    private UpsDevice? _selectedUps;

    [RelayCommand]
    public async Task ConnectAsync()
    {
        var profile = Profile();
        IsConnecting = true;
        ConnectSucceeded = null;
        ConnectResult = Loc.Get("Test_Running");
        var lines = new List<string>();
        var previous = SelectedUps?.Name;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var client = await NutClient.ConnectAsync(profile.ToClientOptions(), cts.Token);
            lines.Add("✓ " + Loc.Format("Test_Connected", (await client.GetServerVersionAsync(cts.Token)).Split(" - ")[0]));

            var loggedIn = false;
            if (!string.IsNullOrEmpty(profile.Username))
            {
                await client.AuthenticateAsync(profile.Username, profile.Password, cts.Token);
                loggedIn = true;
            }

            IReadOnlyList<UpsDevice> devices;
            try
            {
                devices = await client.ListUpsAsync(cts.Token);
            }
            catch (TimeoutException) when (!loggedIn)
            {
                throw new TimeoutException(Loc.Get("Discover_NeedsLogin"));
            }

            Upses.Clear();
            foreach (var device in devices)
            {
                Upses.Add(device);
            }

            SelectedUps = Upses.FirstOrDefault(u => u.Name == previous) ?? (Upses.Count == 1 ? Upses[0] : null);
            lines.Add(devices.Count == 0
                ? "✗ " + Loc.Get("Discover_None")
                : "✓ " + Loc.Format("Setup_Server_Upses", string.Join(", ", devices.Select(d => d.Name))));

            if (loggedIn && SelectedUps is { } ups)
            {
                await client.LoginAsync(ups.Name, cts.Token);
                lines.Add("✓ " + Loc.Format("Test_LoginOk", profile.Username));
            }

            ConnectSucceeded = devices.Count > 0;
            _connectedTo = Endpoint;
        }
#pragma warning disable CA1031 // Reported to the user verbatim.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            lines.Add("✗ " + ErrorText.Describe(ex, profile));
            ConnectSucceeded = false;
        }
        finally
        {
            IsConnecting = false;
        }

        ConnectResult = string.Join(Environment.NewLine, lines);
    }

    private string Endpoint => $"{Host.Trim()}:{Port.Trim()}";

    #endregion

    #region Step 3: when to shut down

    public IReadOnlyList<Choice<PowerAction>> PowerActions { get; } =
    [
        new(PowerAction.Shutdown, Loc.Get("PowerAction_Shutdown")),
        new(PowerAction.Hibernate, Loc.Get("PowerAction_Hibernate")),
        new(PowerAction.Sleep, Loc.Get("PowerAction_Sleep")),
    ];

    [ObservableProperty]
    private Choice<PowerAction> _selectedAction = null!;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FinishCommand))]
    private int _batteryChargeFloorPercent;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FinishCommand))]
    private int _runtimeFloorMinutes;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FinishCommand))]
    private int _countdownSeconds;

    [ObservableProperty]
    private bool _startWithWindows;

    private bool LimitsAreValid =>
        BatteryChargeFloorPercent is >= 0 and <= 100 && RuntimeFloorMinutes is >= 0 and <= 1440 && CountdownSeconds is >= 0 and <= 3600;

    #endregion

    #region Navigation

    private bool CanGoBack => Step > 0;

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void Back() => Step--;

    private bool CanGoNext => Step switch
    {
        0 => ServerIsValid,
        1 => SelectedUps is not null,
        _ => false,
    };

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private async Task NextAsync()
    {
        if (Step == 0)
        {
            StopSearching();
            Step = 1;
            if (_connectedTo != Endpoint)
            {
                Upses.Clear();
                ConnectResult = null;
                ConnectSucceeded = null;

                // Ask the server straight away; a found server's list is already known, but this also checks the way in.
                await ConnectAsync();
            }

            return;
        }

        Step++;
    }

    private bool CanFinish => IsLastStep && SelectedUps is not null && LimitsAreValid;

    [RelayCommand(CanExecute = nameof(CanFinish))]
    private void Finish()
    {
        var profile = Profile();
        profile.UpsName = SelectedUps!.Name;
        // A short description ("Rack UPS") names the UPS well; a long one (model, place and host) is left to the UPS's
        // details, and the title falls back to the UPS's name.
        var description = SelectedUps.Description.Trim();
        profile.DisplayName = description.Length is > 0 and <= MaxDisplayName ? description : string.Empty;
        profile.PowersThisComputer = true;
        _working.Ups.Add(profile);
        var limits = _working.Power.Defaults.Clone();
        limits.BatteryChargeFloorPercent = BatteryChargeFloorPercent;
        limits.RuntimeFloorSeconds = RuntimeFloorMinutes * 60;
        _working.Power.Defaults = limits;
        _working.Power.Action = SelectedAction.Value;
        _working.Power.CountdownSeconds = CountdownSeconds;
        _working.General.StartWithWindows = StartWithWindows;
        Finished?.Invoke(this, _working.Normalize());
    }

    #endregion

    private UpsProfile Profile()
    {
        var profile = new UpsProfile
        {
            Host = Host.Trim(),
            Port = int.TryParse(Port, out var port) ? port : NutClientOptions.DefaultPort,
            UpsName = SelectedUps?.Name ?? "ups",
            Username = string.IsNullOrWhiteSpace(Username) ? null : Username.Trim(),
        };
        if (profile.Username is not null && Password.Length > 0)
        {
            profile.Password = Password;
        }

        return profile;
    }
}
