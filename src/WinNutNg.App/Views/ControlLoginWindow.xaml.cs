using System.Windows;
using WinNutNg.Core.Control;

namespace WinNutNg.App.Views;

/// <summary>Asks for a NUT login for commands and changes, saying why the last one wasn't enough.</summary>
public partial class ControlLoginWindow : Window
{
    private ControlLoginWindow(string reason, string? username)
    {
        InitializeComponent();
        ReasonText.Text = reason;
        UsernameInput.Text = username ?? string.Empty;
        Loaded += (_, _) =>
        {
            if (UsernameInput.Text.Length > 0)
            {
                PasswordInput.Focus();
            }
            else
            {
                UsernameInput.Focus();
            }
        };
    }

    public ControlLogin? Login { get; private set; }

    /// <summary>The login the user typed, or null if they cancelled.</summary>
    public static ControlLogin? Ask(Window? owner, string reason, string? username)
    {
        var window = new ControlLoginWindow(reason, username) { Owner = owner };
        return window.ShowDialog() == true ? window.Login : null;
    }

    private void OnChanged(object sender, RoutedEventArgs e) => OkButton.IsEnabled = UsernameInput.Text.Trim().Length > 0;

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Login = new ControlLogin(UsernameInput.Text.Trim(), PasswordInput.Password.Length > 0 ? PasswordInput.Password : null);
        DialogResult = true;
    }
}
