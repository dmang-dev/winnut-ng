using System.ComponentModel;
using System.Windows;
using WinNutNg.App.Localization;
using WinNutNg.App.ViewModels;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Settings;

namespace WinNutNg.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _vm;
    private bool _syncingPassword;

    public SettingsWindow(SettingsViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.PropertyChanged += OnViewModelChanged;
        SyncPasswordBox();
        SyncEmailPasswordBox();
        SyncMqttPasswordBox();
    }

    public event EventHandler<AppSettings>? Saved;

    // The UPS's own limits are plain settings without change notifications; after the binding has written a change,
    // check again whether the server might shut down first.
    private void OnProfileTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        Dispatcher.BeginInvoke(() => _vm.SelectedProfile?.RefreshServerOrder(), System.Windows.Threading.DispatcherPriority.Background);

    // PasswordBox does not support binding (by design), so copy the value by hand.
    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedProfile))
        {
            SyncPasswordBox();
        }
        else if (e.PropertyName == nameof(SettingsViewModel.SelectedAction))
        {
            SyncEmailPasswordBox();
        }
    }

    private void SyncEmailPasswordBox()
    {
        _syncingPassword = true;
        EmailPasswordInput.Password = _vm.SelectedAction is { EmailPasswordStored: true }
            ? StoredPasswordPlaceholder
            : _vm.SelectedAction?.EmailPassword ?? string.Empty;
        SshPasswordInput.Password = _vm.SelectedAction is { SshPasswordStored: true }
            ? StoredPasswordPlaceholder
            : _vm.SelectedAction?.SshPassword ?? string.Empty;
        SshPassphraseInput.Password = _vm.SelectedAction is { SshKeyPassphraseStored: true }
            ? StoredPasswordPlaceholder
            : _vm.SelectedAction?.SshKeyPassphrase ?? string.Empty;
        _syncingPassword = false;
    }

    private void SyncMqttPasswordBox()
    {
        _syncingPassword = true;
        MqttPasswordInput.Password = _vm.MqttPasswordStored ? StoredPasswordPlaceholder : _vm.MqttPassword ?? string.Empty;
        _syncingPassword = false;
    }

    private void OnMqttPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_syncingPassword && MqttPasswordInput.Password != StoredPasswordPlaceholder)
        {
            _vm.MqttPassword = MqttPasswordInput.Password;
        }
    }

    private void OnEmailPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_syncingPassword && EmailPasswordInput.Password != StoredPasswordPlaceholder && _vm.SelectedAction is { } action)
        {
            action.EmailPassword = EmailPasswordInput.Password;
        }
    }

    private void OnSshPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_syncingPassword && SshPasswordInput.Password != StoredPasswordPlaceholder && _vm.SelectedAction is { } action)
        {
            action.SshPassword = SshPasswordInput.Password;
        }
    }

    private void OnSshPassphraseChanged(object sender, RoutedEventArgs e)
    {
        if (!_syncingPassword && SshPassphraseInput.Password != StoredPasswordPlaceholder && _vm.SelectedAction is { } action)
        {
            action.SshKeyPassphrase = SshPassphraseInput.Password;
        }
    }

    /// <summary>Reads a private key file into the action, where it is kept encrypted; the file itself isn't needed afterwards.</summary>
    private void OnLoadSshKey(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedAction is not { } action)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog { CheckFileExists = true };
        var ssh = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        if (System.IO.Directory.Exists(ssh))
        {
            dialog.InitialDirectory = ssh;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        string? problem;
        try
        {
            var info = new System.IO.FileInfo(dialog.FileName);
            problem = info.Length > 64 * 1024 ? Localization.Loc.Get("Ssh_Key_NotAKey") : action.LoadSshKey(System.IO.File.ReadAllText(dialog.FileName));
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            problem = ex.Message;
        }

        if (problem is not null)
        {
            Dialog.Show(this, problem, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnAddAction(object sender, RoutedEventArgs e)
    {
        var menu = AddActionButton.ContextMenu!;
        menu.PlacementTarget = AddActionButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnAddActionType(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse<EventActionType>(tag, out var type))
        {
            _vm.AddAction(type);
        }
    }

    private void OnBrowseProgram(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedAction is not { } action)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = Localization.Loc.Get("Action_ProgramFilter") + "|*.exe;*.bat;*.cmd;*.ps1|*.*|*.*",
            CheckFileExists = true,
        };
        if (System.IO.Path.GetDirectoryName(action.ProgramPath) is { Length: > 0 } folder && System.IO.Directory.Exists(folder))
        {
            dialog.InitialDirectory = folder;
        }

        if (dialog.ShowDialog(this) == true)
        {
            action.ProgramPath = dialog.FileName;
        }
    }

    // Shown, as dots, for a password the service keeps but doesn't hand out. Left as is, the stored password stays.
    private const string StoredPasswordPlaceholder = "\u2022stored\u2022";

    private void SyncPasswordBox()
    {
        _syncingPassword = true;
        PasswordInput.Password = _vm.SelectedProfile is { HasStoredPassword: true }
            ? StoredPasswordPlaceholder
            : _vm.SelectedProfile?.Password ?? string.Empty;
        _syncingPassword = false;
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_syncingPassword && PasswordInput.Password != StoredPasswordPlaceholder && _vm.SelectedProfile is { } profile)
        {
            profile.Password = PasswordInput.Password.Length == 0 ? null : PasswordInput.Password;
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        // Enter saves without leaving the box being typed in.
        CommitFocusedText();
        if (_vm.Validate() is { } problem)
        {
            ValidationText.Text = problem;
            return;
        }

        Saved?.Invoke(this, _vm.Build());
        Close();
    }

    // The window isn't modal, so IsCancel alone wouldn't close it (and Esc wouldn't either).
    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnOpenLogs(object sender, RoutedEventArgs e) => AppController.OpenLogFolder();

    private static string FileFilter => Localization.Loc.Get("Transfer_FileFilter") + $"|*{SettingsTransfer.FileExtension}|*.json|*.json";

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        CommitFocusedText();
        if (_vm.Validate() is { } problem)
        {
            ValidationText.Text = problem;
            return;
        }

        ValidationText.Text = string.Empty;
        string? passphrase = null;
        if (_vm.HasSecrets())
        {
            if (PassphraseWindow.AskForExport(this) is not { } answer)
            {
                return;
            }

            passphrase = answer.Passphrase;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = FileFilter,
            FileName = "WinNUT-ng " + Environment.MachineName + SettingsTransfer.FileExtension,
            AddExtension = false,
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            IsEnabled = false;
            var json = await _vm.ExportAsync(passphrase);
            await System.IO.File.WriteAllTextAsync(dialog.FileName, json);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or Core.Remote.ServiceRequestException)
        {
            ShowProblem(Localization.Loc.Format("Export_Failed", ex.Message));
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = FileFilter, CheckFileExists = true };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        SettingsExport file;
        try
        {
            file = SettingsTransfer.Read(await System.IO.File.ReadAllTextAsync(dialog.FileName));
        }
        catch (SettingsTransferException ex)
        {
            ShowProblem(ex.Error == SettingsTransferError.NewerVersion
                ? Localization.Loc.Format("Import_Newer", ex.ExportedBy ?? "?")
                : Localization.Loc.Get("Import_NotSettings"));
            return;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            ShowProblem(Localization.Loc.Format("Import_Failed", ex.Message));
            return;
        }

        if (Dialog.Show(this, Localization.Loc.Format("Import_Confirm", System.IO.Path.GetFileName(dialog.FileName)), Title,
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            return;
        }

        if (file.Secrets is { } encrypted)
        {
            Dictionary<string, string>? secrets = null;
            var problem = (string?)null;
            var answer = PassphraseWindow.AskForImport(this, async passphrase =>
            {
                try
                {
                    secrets = await Task.Run(() => SettingsTransfer.Decrypt(encrypted, passphrase));
                    return true;
                }
                catch (SettingsTransferException ex) when (ex.Error == SettingsTransferError.WrongPassphrase)
                {
                    return false;
                }
                catch (SettingsTransferException)
                {
                    // Damaged: no passphrase will do. Close and say so.
                    problem = Localization.Loc.Get("Import_NotSettings");
                    return true;
                }
            });
            if (answer is null)
            {
                return;
            }

            if (problem is not null)
            {
                ShowProblem(problem);
                return;
            }

            if (answer.Passphrase is not null && secrets is not null)
            {
                SettingsTransfer.ApplySecrets(file.Settings!, secrets);
            }
        }

        _vm.Load(file.Settings!);
        SyncPasswordBox();
        SyncEmailPasswordBox();
        SyncMqttPasswordBox();
        ValidationText.Text = string.Empty;
    }

    private void ShowProblem(string text) =>
        Dialog.Show(this, text, Title, MessageBoxButton.OK, MessageBoxImage.Warning);

    // A box bound on LostFocus must still count when a button is used without leaving it.
    private static void CommitFocusedText() =>
        (System.Windows.Input.Keyboard.FocusedElement as System.Windows.Controls.TextBox)
            ?.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
}
