using System.Windows;
using System.Windows.Navigation;
using WinNutNg.App.Localization;

namespace WinNutNg.App.Views;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = Loc.Format("About_Version", AppController.Version, Environment.Version);
    }

    private void OnNavigate(object sender, RequestNavigateEventArgs e)
    {
        AppController.OpenUrl(e.Uri);
        e.Handled = true;
    }
}
