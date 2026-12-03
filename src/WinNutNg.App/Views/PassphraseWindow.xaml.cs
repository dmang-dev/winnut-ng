using System.Windows;
using WinNutNg.App.Localization;
using WinNutNg.Core.Settings;

namespace WinNutNg.App.Views;

/// <summary>
/// Asks for the passphrase of a settings export. Exporting, the secrets can also be left out; importing, the passphrase
/// is tried before the window closes, and the passwords can be skipped.
/// </summary>
public partial class PassphraseWindow : Window
{
    private readonly bool _export;
    private readonly Func<string, Task<bool>>? _tryPassphrase;

    private PassphraseWindow(bool export, Func<string, Task<bool>>? tryPassphrase)
    {
        InitializeComponent();
        _export = export;
        _tryPassphrase = tryPassphrase;
        if (export)
        {
            Title = Loc.Get("Export_Title");
            IntroText.Text = Loc.Get("Export_HasSecrets");
            HelpText.Text = Loc.Format("Passphrase_Help", SettingsTransfer.MinPassphraseLength);
            OkButton.Content = Loc.Get("Action_Continue");
            WithoutButton.Visibility = Visibility.Collapsed;
            UpdateFields();
        }
        else
        {
            Title = Loc.Get("Import_Title");
            IntroText.Text = Loc.Get("Import_HasSecrets");
            OkButton.Content = Loc.Get("Action_Import");
            ExportChoices.Visibility = Visibility.Collapsed;
            RepeatLabel.Visibility = Visibility.Collapsed;
            RepeatInput.Visibility = Visibility.Collapsed;
            HelpText.Visibility = Visibility.Collapsed;
        }

        Loaded += (_, _) =>
        {
            if (!export)
            {
                PassphraseInput.Focus();
            }
        };
    }

    /// <summary>The passphrase chosen, or null to leave the secrets out (export) or skip them (import).</summary>
    public string? Passphrase { get; private set; }

    /// <summary>Asks how to export secrets. Null if cancelled; otherwise <see cref="Passphrase"/> says.</summary>
    public static PassphraseWindow? AskForExport(Window owner)
    {
        var window = new PassphraseWindow(export: true, tryPassphrase: null) { Owner = owner };
        return window.ShowDialog() == true ? window : null;
    }

    /// <summary>
    /// Asks for the passphrase of a file being imported, trying each one with <paramref name="tryPassphrase"/>.
    /// Null if cancelled; otherwise <see cref="Passphrase"/> is the right one, or null to skip the secrets.
    /// </summary>
    public static PassphraseWindow? AskForImport(Window owner, Func<string, Task<bool>> tryPassphrase)
    {
        var window = new PassphraseWindow(export: false, tryPassphrase) { Owner = owner };
        return window.ShowDialog() == true ? window : null;
    }

    private void OnChoiceChanged(object sender, RoutedEventArgs e)
    {
        if (IsInitialized)
        {
            UpdateFields();
        }
    }

    private void UpdateFields()
    {
        var include = IncludeChoice.IsChecked == true;
        PassphraseFields.IsEnabled = include;
        HelpText.IsEnabled = include;
        ErrorText.Visibility = Visibility.Collapsed;
        if (include)
        {
            PassphraseInput.Focus();
        }
    }

    private void OnPassphraseChanged(object sender, RoutedEventArgs e) => ErrorText.Visibility = Visibility.Collapsed;

    private async void OnOk(object sender, RoutedEventArgs e)
    {
        if (_export)
        {
            if (IncludeChoice.IsChecked != true)
            {
                Passphrase = null;
                DialogResult = true;
                return;
            }

            if (PassphraseInput.Password.Length < SettingsTransfer.MinPassphraseLength)
            {
                ShowError(Loc.Format("Passphrase_TooShort", SettingsTransfer.MinPassphraseLength));
                return;
            }

            if (PassphraseInput.Password != RepeatInput.Password)
            {
                ShowError(Loc.Get("Passphrase_Mismatch"));
                return;
            }

            Passphrase = PassphraseInput.Password;
            DialogResult = true;
            return;
        }

        // Deriving the key takes a moment: keep the window from being used twice meanwhile.
        IsEnabled = false;
        var right = await _tryPassphrase!(PassphraseInput.Password);
        IsEnabled = true;
        if (!right)
        {
            ShowError(Loc.Get("Passphrase_Wrong"));
            PassphraseInput.SelectAll();
            PassphraseInput.Focus();
            return;
        }

        Passphrase = PassphraseInput.Password;
        DialogResult = true;
    }

    private void OnWithout(object sender, RoutedEventArgs e)
    {
        Passphrase = null;
        DialogResult = true;
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
