using System.ComponentModel;
using System.Windows;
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
    }

    public event EventHandler<AppSettings>? Saved;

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
        _syncingPassword = false;
    }

    private void OnEmailPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_syncingPassword && EmailPasswordInput.Password != StoredPasswordPlaceholder && _vm.SelectedAction is { } action)
        {
            action.EmailPassword = EmailPasswordInput.Password;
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
        // Enter saves without leaving the box being typed in; a box bound on LostFocus (To) must still count.
        (System.Windows.Input.Keyboard.FocusedElement as System.Windows.Controls.TextBox)
            ?.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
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
}
