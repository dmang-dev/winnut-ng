using System.Windows;
using WinNutNg.App.Localization;
using WinNutNg.App.ViewModels;

namespace WinNutNg.App.Views;

public partial class CommandsWindow : Window
{
    public CommandsWindow(CommandsViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.Window = this;
        Title = Loc.Format("Commands_Title", vm.Ups.Title);
        Loaded += async (_, _) => await vm.LoadAsync();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
