using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.App.Localization;
using WinNutNg.Core.Integrations;
using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;

namespace WinNutNg.App.ViewModels;

/// <summary>The Integrations page: MQTT and the Prometheus endpoint.</summary>
public sealed partial class SettingsViewModel
{
    public const int IntegrationsTab = 3;

    public MqttSettings Mqtt => Working.Integrations.Mqtt;

    public MetricsSettings Metrics => Working.Integrations.Metrics;

    public bool MqttEnabled
    {
        get => Mqtt.Enabled;
        set
        {
            Mqtt.Enabled = value;
            OnPropertyChanged();
        }
    }

    public string MqttHost
    {
        get => Mqtt.Host;
        set
        {
            Mqtt.Host = value;
            OnPropertyChanged();
            MqttTestResult = null;
        }
    }

    public int MqttPort
    {
        get => Mqtt.Port;
        set
        {
            Mqtt.Port = value;
            OnPropertyChanged();
            MqttTestResult = null;
        }
    }

    /// <summary>Turning TLS on or off moves the port between the usual two, unless another one was set.</summary>
    public bool MqttUseTls
    {
        get => Mqtt.UseTls;
        set
        {
            Mqtt.UseTls = value;
            if (value && Mqtt.Port == MqttSettings.DefaultPort)
            {
                MqttPort = MqttSettings.DefaultTlsPort;
            }
            else if (!value && Mqtt.Port == MqttSettings.DefaultTlsPort)
            {
                MqttPort = MqttSettings.DefaultPort;
            }

            OnPropertyChanged();
            MqttTestResult = null;
        }
    }

    public string MqttTopicPrefix
    {
        get => Mqtt.TopicPrefix;
        set
        {
            Mqtt.TopicPrefix = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MqttTopicPreview));
        }
    }

    /// <summary>Where things go, with this computer's name, so the user knows what to subscribe to.</summary>
    public string MqttTopicPreview
    {
        get
        {
            var prefix = string.Join('/', (Mqtt.TopicPrefix ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            var root = $"{(prefix.Length == 0 ? MqttSettings.DefaultTopicPrefix : prefix)}/{IntegrationState.Slug(Environment.MachineName, "computer")}";
            return Loc.Format("Mqtt_TopicPreview", root);
        }
    }

    /// <summary>The password, typed in; written encrypted for this user (the service re-encrypts it for the machine).</summary>
    public string? MqttPassword
    {
        get => Mqtt.Password;
        set
        {
            Mqtt.Password = string.IsNullOrEmpty(value) ? null : value;
            OnPropertyChanged(nameof(MqttPasswordUnreadable));
            MqttTestResult = null;
        }
    }

    /// <summary>Service mode: the service keeps a password it doesn't hand out.</summary>
    public bool MqttPasswordStored => Mqtt.ProtectedPassword == ServiceProtocol.StoredPasswordMarker;

    public bool MqttPasswordUnreadable => Mqtt.PasswordUnreadable;

    public int MetricsPort
    {
        get => Metrics.Port;
        set
        {
            Metrics.Port = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MetricsAddress));
        }
    }

    public string MetricsAddress => Loc.Format("Metrics_Address", $"http://localhost:{Metrics.Port}/metrics");

    [ObservableProperty]
    private string? _mqttTestResult;

    [ObservableProperty]
    private bool? _mqttTestSucceeded;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestMqttCommand))]
    private bool _isTestingMqtt;

    private bool CanTestMqtt() => !IsTestingMqtt;

    /// <summary>Connects to the broker from here (in service mode too: the network is the same computer's).</summary>
    [RelayCommand(CanExecute = nameof(CanTestMqtt))]
    private async Task TestMqttAsync()
    {
        if (string.IsNullOrWhiteSpace(Mqtt.Host))
        {
            (MqttTestSucceeded, MqttTestResult) = (false, Loc.Get("Mqtt_NeedsHost"));
            return;
        }

        if (MqttPasswordStored && !string.IsNullOrEmpty(Mqtt.Username))
        {
            (MqttTestSucceeded, MqttTestResult) = (null, Loc.Get("Mqtt_TestStoredPassword"));
            return;
        }

        IsTestingMqtt = true;
        MqttTestResult = Loc.Get("Mqtt_Testing");
        MqttTestSucceeded = null;
        try
        {
            var settings = SettingsStore.Clone(new AppSettings { Integrations = Working.Integrations }).Integrations.Mqtt;
            var problem = await MqttPublisher.TestAsync(settings, Mqtt.Password);
            (MqttTestSucceeded, MqttTestResult) = problem is null
                ? (true, Loc.Get("Mqtt_TestOk"))
                : (false, Loc.Format("Mqtt_TestFailed", problem));
        }
        finally
        {
            IsTestingMqtt = false;
        }
    }

    private string? ValidateIntegrations()
    {
        if (Mqtt.Enabled && string.IsNullOrWhiteSpace(Mqtt.Host))
        {
            SelectedTab = IntegrationsTab;
            return Loc.Get("Mqtt_NeedsHost");
        }

        return null;
    }
}
