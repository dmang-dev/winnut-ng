using System.Windows;
using WinNutNg.App.ViewModels;

namespace WinNutNg.App.Views;

public partial class SetupWindow : Window
{
    private readonly SetupViewModel _vm;

    public SetupWindow(SetupViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        Loaded += async (_, _) => await _vm.SearchAsync();
        Closed += (_, _) => _vm.Dispose();
    }

    // PasswordBox does not support binding (by design), so copy the value by hand.
    private void OnPasswordChanged(object sender, RoutedEventArgs e) => _vm.Password = PasswordInput.Password;
}
