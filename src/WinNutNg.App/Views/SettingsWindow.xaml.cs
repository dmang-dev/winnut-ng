using System.ComponentModel;
using System.Windows;
using WinNutNg.App.ViewModels;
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
    }

    public event EventHandler<AppSettings>? Saved;

    // PasswordBox does not support binding (by design), so copy the value by hand.
    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedProfile))
        {
            SyncPasswordBox();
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
