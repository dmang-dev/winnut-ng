using System.ComponentModel;
using System.Windows;
using WinNutNg.App.ViewModels;

namespace WinNutNg.App.Views;

/// <summary>Countdown before the power action. Cannot be closed while counting down, only acted on or postponed.</summary>
public partial class ShutdownWindow : Window
{
    private bool _allowClose;

    public ShutdownWindow(ShutdownViewModel vm)
    {
        InitializeComponent();
        ViewModel = vm;
        DataContext = vm;
        vm.CloseRequested += (_, _) => ForceClose();
    }

    public ShutdownViewModel ViewModel { get; }

    public void ForceClose()
    {
        _allowClose = true;
        ViewModel.Dispose();
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // After a test-mode "execution" the user may dismiss it; during a real countdown only power returning closes it.
        if (!_allowClose && !ViewModel.Executed)
        {
            e.Cancel = true;
        }

        base.OnClosing(e);
    }
}
