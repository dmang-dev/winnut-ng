using System.Collections.ObjectModel;
using System.IO;
using System.Net.Mail;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.App.Localization;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Remote;

namespace WinNutNg.App.ViewModels;

/// <summary>A tick box in a list: an event the action listens for, or a UPS it is limited to.</summary>
public sealed partial class Tick<T>(T value, string label, bool isChecked, Action changed) : ObservableObject
{
    public T Value { get; } = value;

    public string Label { get; } = label;

    [ObservableProperty]
    private bool _isChecked = isChecked;

    partial void OnIsCheckedChanged(bool value) => changed();
}

/// <summary>Edits one event action in place, for the Actions page.</summary>
public sealed partial class EventActionViewModel : ObservableObject
{
    /// <summary>The events an action can listen for, in the order shown.</summary>
    public static IReadOnlyList<UpsEventKind> Listenable { get; } =
    [
        UpsEventKind.OnBattery, UpsEventKind.OnLine, UpsEventKind.LowBattery, UpsEventKind.ReplaceBattery, UpsEventKind.Overload,
        UpsEventKind.ForcedShutdown, UpsEventKind.ConnectionLost, UpsEventKind.ConnectionRestored, UpsEventKind.ShutdownStarting,
        UpsEventKind.ShutdownCancelled, UpsEventKind.BeforeShutdown, UpsEventKind.BatteryTestResult, UpsEventKind.BatteryTestNotStarted,
        UpsEventKind.BatteryAgeReached, UpsEventKind.PowerReturnRequested, UpsEventKind.PowerReturnNotRequested,
    ];

    private readonly bool _serviceMode;
    private readonly Func<EventAction, Task<ActionNotice>>? _test;

    public EventActionViewModel(EventAction model, bool serviceMode, Func<EventAction, Task<ActionNotice>>? test)
    {
        Model = model;
        _serviceMode = serviceMode;
        _test = test;
        Events = [.. Listenable.Select(k => new Tick<UpsEventKind>(k, Loc.Get("ActionEvent_" + k), model.Events.Contains(k), OnEventsTicked))];
        UpdateProgramWarning();
    }

    public EventAction Model { get; }

    public static string TypeLabel(EventActionType type) => Loc.Get("ActionType_" + type);

    public string Title => Model.Title;

    public string Summary => Model.Events.Count == 0
        ? TypeLabel(Model.Type)
        : $"{TypeLabel(Model.Type)} · {string.Join(", ", Model.Events.Select(e => Loc.Get("ActionEvent_" + e)))}";

    public bool IsProgram => Model.Type == EventActionType.Program;

    public bool IsWebhook => Model.Type == EventActionType.Webhook;

    public bool IsEmail => Model.Type == EventActionType.Email;

    public bool IsWakeOnLan => Model.Type == EventActionType.WakeOnLan;

    public bool IsServiceMode => _serviceMode;

    #region Common

    public string Name { get => Model.Name; set => Set(Model.Name, value, v => Model.Name = v); }

    public bool Enabled { get => Model.Enabled; set => Set(Model.Enabled, value, v => Model.Enabled = v); }

    public ObservableCollection<Tick<UpsEventKind>> Events { get; }

    public ObservableCollection<Tick<Guid>> UpsChoices { get; } = [];

    public int DelaySeconds { get => Model.DelaySeconds; set => Set(Model.DelaySeconds, Math.Clamp(value, 0, 86_400), v => Model.DelaySeconds = v); }

    public bool CancelIfCleared { get => Model.CancelIfCleared; set => Set(Model.CancelIfCleared, value, v => Model.CancelIfCleared = v); }

    public bool RunInTestMode { get => Model.RunInTestMode; set => Set(Model.RunInTestMode, value, v => Model.RunInTestMode = v); }

    /// <summary>Rebuilds the UPS ticks from the Connections page, which may have changed since.</summary>
    public void RefreshUps(IEnumerable<UpsProfileViewModel> profiles)
    {
        var list = profiles.ToList();
        Model.Ups = [.. Model.Ups.Where(id => list.Any(p => p.Model.Id == id))];
        UpsChoices.Clear();
        foreach (var p in list)
        {
            UpsChoices.Add(new Tick<Guid>(p.Model.Id, p.Title, Model.Ups.Contains(p.Model.Id), OnUpsTicked));
        }
    }

    private void OnEventsTicked()
    {
        Model.Events = [.. Events.Where(t => t.IsChecked).Select(t => t.Value)];
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(WaitForItEnabled));
    }

    private void OnUpsTicked() => Model.Ups = [.. UpsChoices.Where(t => t.IsChecked).Select(t => t.Value)];

    #endregion

    #region Program

    public string ProgramPath
    {
        get => Model.Program.Path;
        set
        {
            Set(Model.Program.Path, value, v => Model.Program.Path = v);
            UpdateProgramWarning();
        }
    }

    public string ProgramArguments { get => Model.Program.Arguments; set => Set(Model.Program.Arguments, value, v => Model.Program.Arguments = v); }

    public string WorkingDirectory { get => Model.Program.WorkingDirectory; set => Set(Model.Program.WorkingDirectory, value, v => Model.Program.WorkingDirectory = v); }

    public int TimeLimitSeconds
    {
        get => Model.Program.TimeLimitSeconds;
        set => Set(Model.Program.TimeLimitSeconds, Math.Clamp(value, 1, 3600), v => Model.Program.TimeLimitSeconds = v);
    }

    public bool WaitForIt { get => Model.Program.WaitForIt; set => Set(Model.Program.WaitForIt, value, v => Model.Program.WaitForIt = v); }

    /// <summary>"Wait for it" only means something before a shutdown.</summary>
    public bool WaitForItEnabled => Model.Events.Contains(UpsEventKind.BeforeShutdown);

    /// <summary>In service mode, why the service would refuse to run this program as SYSTEM.</summary>
    [ObservableProperty]
    private string? _programWarning;

    private void UpdateProgramWarning()
    {
        if (!_serviceMode || !IsProgram)
        {
            ProgramWarning = null;
            return;
        }

        var (path, error) = ProgramRunner.Resolve(Model.Program);
        if (path is null || error is not null || !File.Exists(path))
        {
            ProgramWarning = null; // Saving says what is wrong with the path itself.
            return;
        }

        try
        {
            ProgramWarning = TrustedFile.Check(path) is { } reason ? Loc.Format("Action_ProgramUntrusted", reason) : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            ProgramWarning = Loc.Format("Action_ProgramUntrusted", ex.Message);
        }
    }

    #endregion

    #region Webhook

    public static IReadOnlyList<WebhookPreset> Presets => WebhookPresets.All;

    [ObservableProperty]
    private WebhookPreset? _selectedPreset;

    partial void OnSelectedPresetChanged(WebhookPreset? value)
    {
        if (value is null)
        {
            return;
        }

        value.ApplyTo(Model.Webhook);
        foreach (var name in new[] { nameof(WebhookUrl), nameof(WebhookUrlStored), nameof(WebhookMethod), nameof(ContentType), nameof(WebhookBody),
                     nameof(WebhookHeaders), nameof(WebhookHeadersStored), nameof(HttpWarning), nameof(WebhookUrlUnreadable),
                     nameof(WebhookHeadersUnreadable) })
        {
            OnPropertyChanged(name);
        }
    }

    public static IReadOnlyList<string> Methods { get; } = ["POST", "GET"];

    /// <summary>Empty while the service keeps one it doesn't show; typing replaces it.</summary>
    public string WebhookUrl
    {
        get => WebhookUrlStored ? string.Empty : Model.Webhook.Url ?? string.Empty;
        set
        {
            if (WebhookUrlStored && string.IsNullOrEmpty(value))
            {
                return;
            }

            // No change notice for the box being typed in: it would move the caret.
            Model.Webhook.ProtectedUrl = string.IsNullOrWhiteSpace(value) ? null : WinNutNg.Core.Settings.SecretProtector.Protect(value);
            OnPropertyChanged(nameof(WebhookUrlStored));
            OnPropertyChanged(nameof(WebhookUrlUnreadable));
            OnPropertyChanged(nameof(HttpWarning));
        }
    }

    public bool WebhookUrlStored => Model.Webhook.ProtectedUrl == ServiceProtocol.StoredPasswordMarker;

    /// <summary>Saved by another Windows user or computer, so it can't be read here (#224).</summary>
    public bool WebhookUrlUnreadable => WinNutNg.Core.Settings.SecretProtector.IsUnreadable(Model.Webhook.ProtectedUrl);

    public bool HttpWarning => WebhookUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    public string WebhookMethod
    {
        get => Model.Webhook.Method;
        set
        {
            Set(Model.Webhook.Method, value, v => Model.Webhook.Method = v);
            OnPropertyChanged(nameof(HasBody));
        }
    }

    public bool HasBody => Model.Webhook.Method != "GET";

    public string ContentType { get => Model.Webhook.ContentType; set => Set(Model.Webhook.ContentType, value, v => Model.Webhook.ContentType = v); }

    public string WebhookBody { get => Model.Webhook.Body; set => Set(Model.Webhook.Body, value, v => Model.Webhook.Body = v); }

    public string WebhookHeaders
    {
        get => WebhookHeadersStored ? string.Empty : Model.Webhook.Headers ?? string.Empty;
        set
        {
            if (WebhookHeadersStored && string.IsNullOrEmpty(value))
            {
                return;
            }

            Model.Webhook.ProtectedHeaders = string.IsNullOrWhiteSpace(value) ? null : WinNutNg.Core.Settings.SecretProtector.Protect(value);
            OnPropertyChanged(nameof(WebhookHeadersStored));
            OnPropertyChanged(nameof(WebhookHeadersUnreadable));
        }
    }

    public bool WebhookHeadersStored => Model.Webhook.ProtectedHeaders == ServiceProtocol.StoredPasswordMarker;

    public bool WebhookHeadersUnreadable => WinNutNg.Core.Settings.SecretProtector.IsUnreadable(Model.Webhook.ProtectedHeaders);

    #endregion

    #region Email

    public static IReadOnlyList<Choice<EmailSecurity>> SecurityChoices { get; } =
    [
        new(EmailSecurity.StartTls, Loc.Get("Email_Security_StartTls")),
        new(EmailSecurity.None, Loc.Get("Email_Security_None")),
    ];

    public string Server { get => Model.Email.Server; set => Set(Model.Email.Server, value, v => Model.Email.Server = v); }

    public int Port { get => Model.Email.Port; set => Set(Model.Email.Port, value, v => Model.Email.Port = v); }

    public EmailSecurity Security
    {
        get => Model.Email.Security;
        set
        {
            // Follow the usual port for the choice, unless one was typed in.
            if (Set(Model.Email.Security, value, v => Model.Email.Security = v) && Port is 25 or 587)
            {
                Port = value == EmailSecurity.StartTls ? 587 : 25;
            }
        }
    }

    public string UserName { get => Model.Email.UserName; set => Set(Model.Email.UserName, value, v => Model.Email.UserName = v); }

    /// <summary>Set from the PasswordBox. Empty while the service keeps one; typing replaces it.</summary>
    public string? EmailPassword
    {
        get => EmailPasswordStored ? null : Model.Email.Password;
        set
        {
            if (EmailPasswordStored && string.IsNullOrEmpty(value))
            {
                return;
            }

            Model.Email.Password = string.IsNullOrEmpty(value) ? null : value;
            OnPropertyChanged(nameof(EmailPasswordStored));
            OnPropertyChanged(nameof(EmailPasswordUnreadable));
        }
    }

    public bool EmailPasswordStored => Model.Email.ProtectedPassword == ServiceProtocol.StoredPasswordMarker;

    public bool EmailPasswordUnreadable => WinNutNg.Core.Settings.SecretProtector.IsUnreadable(Model.Email.ProtectedPassword);

    public string From { get => Model.Email.From; set => Set(Model.Email.From, value, v => Model.Email.From = v); }

    /// <summary>The recipients as typed, separated by commas or semicolons.</summary>
    public string To
    {
        get => string.Join("; ", Model.Email.To);
        set => Model.Email.To = [.. value.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    public string Subject { get => Model.Email.Subject; set => Set(Model.Email.Subject, value, v => Model.Email.Subject = v); }

    public string EmailBody { get => Model.Email.Body; set => Set(Model.Email.Body, value, v => Model.Email.Body = v); }

    #endregion

    #region Wake-on-LAN

    /// <summary>One per line as shown; commas, semicolons and spaces also separate them when typed.</summary>
    public string MacAddresses
    {
        get => string.Join(Environment.NewLine, Model.WakeOnLan.MacAddresses);
        set
        {
            Model.WakeOnLan.MacAddresses = [.. value.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            OnPropertyChanged();
        }
    }

    public string WakeAddress { get => Model.WakeOnLan.Address; set => Set(Model.WakeOnLan.Address, value, v => Model.WakeOnLan.Address = v); }

    public int WakePort { get => Model.WakeOnLan.Port; set => Set(Model.WakeOnLan.Port, value, v => Model.WakeOnLan.Port = v); }

    #endregion

    #region Test

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCommand))]
    private bool _isTesting;

    [ObservableProperty]
    private string? _testResult;

    [ObservableProperty]
    private bool? _testSucceeded;

    private bool CanTest => _test is not null && !IsTesting;

    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAsync()
    {
        if (Validate() is { } problem)
        {
            TestSucceeded = false;
            TestResult = "✗ " + problem;
            return;
        }

        IsTesting = true;
        TestSucceeded = null;
        TestResult = Loc.Get("Action_Testing");
        try
        {
            var notice = await _test!(Normalized());
            TestSucceeded = notice.Outcome == ActionOutcome.Succeeded;
            // Refused and Failed have the reason in the sentence; a success puts what happened below it.
            var line = Loc.Format("Action_" + notice.Outcome, notice.ActionName, notice.Detail ?? string.Empty);
            TestResult = (TestSucceeded == true ? "✓ " : "✗ ") + line
                + (notice.Outcome == ActionOutcome.Succeeded && !string.IsNullOrEmpty(notice.Detail) ? Environment.NewLine + notice.Detail : string.Empty);
        }
#pragma warning disable CA1031 // Reported to the user verbatim.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            TestSucceeded = false;
            TestResult = "✗ " + ex.Message;
        }
        finally
        {
            IsTesting = false;
        }
    }

    #endregion

    /// <summary>A copy as it will be saved: trimmed, recipients split. Secrets stay as they are.</summary>
    private EventAction Normalized()
    {
        var copy = ActionSecrets.Clone(Model);
        new WinNutNg.Core.Settings.AppSettings { Actions = [copy] }.Normalize();
        return copy;
    }

    /// <summary>What stops this action from being saved, or null.</summary>
    public string? Validate()
    {
        var model = Normalized();
        if (model.Events.Count == 0)
        {
            return Loc.Format("Validate_ActionNoEvents", Title);
        }

        switch (model.Type)
        {
            case EventActionType.Program when ProgramRunner.Resolve(model.Program).Error is not null:
                return Loc.Format("Validate_ProgramPath", Title);
            case EventActionType.Webhook:
                if (!WebhookUrlStored && string.IsNullOrWhiteSpace(model.Webhook.Url))
                {
                    return Loc.Format("Validate_WebhookUrl", Title);
                }

                // Placeholders become values when it runs; any word will do to check the rest.
                if (!WebhookUrlStored && (!Uri.TryCreate(Placeholder().Replace(model.Webhook.Url!.Trim(), "x"), UriKind.Absolute, out var url)
                    || url.Scheme is not ("http" or "https")))
                {
                    return Loc.Format("Validate_WebhookUrlInvalid", Title);
                }

                if (!WebhookHeadersStored && WebhookSender.ParseHeaders(model.Webhook.Headers) is null)
                {
                    return Loc.Format("Validate_WebhookHeaders", Title);
                }

                break;
            case EventActionType.Email:
                var mail = model.Email;
                if (string.IsNullOrWhiteSpace(mail.Server))
                {
                    return Loc.Format("Validate_EmailServer", Title);
                }

                if (mail.Port == 465)
                {
                    return Loc.Format("Validate_EmailPort465", Title);
                }

                if (!MailAddress.TryCreate(mail.From, out _))
                {
                    return Loc.Format("Validate_EmailFrom", Title);
                }

                if (mail.To.Count == 0 || mail.To.Any(t => !MailAddress.TryCreate(t, out _)))
                {
                    return Loc.Format("Validate_EmailTo", Title);
                }

                if (mail.UserName.Length > 0 && !EmailPasswordStored && string.IsNullOrEmpty(mail.Password))
                {
                    return Loc.Format("Validate_EmailPassword", Title);
                }

                break;
            case EventActionType.WakeOnLan:
                if (model.WakeOnLan.MacAddresses.Count == 0 || model.WakeOnLan.MacAddresses.Any(m => WakeOnLanSender.NormalizeMac(m) is null))
                {
                    return Loc.Format("Validate_WakeMac", Title);
                }

                if (model.WakeOnLan.Address.Any(char.IsWhiteSpace))
                {
                    return Loc.Format("Validate_WakeAddress", Title);
                }

                break;
        }

        return null;
    }

    private bool Set<T>(T current, T value, Action<T> apply, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
        {
            return false;
        }

        apply(value);
        OnPropertyChanged(name);
        OnPropertyChanged(nameof(Title));
        return true;
    }

    [GeneratedRegex(@"\{[a-z_]+\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
