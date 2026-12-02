using System.ComponentModel;
using System.Windows;
using Microsoft.Win32;
using WinNutNg.App.Localization;
using WinNutNg.App.ViewModels;

namespace WinNutNg.App.Views;

public partial class VariablesWindow : Window
{
    private readonly VariablesViewModel _vm;

    public VariablesWindow(VariablesViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Title = Loc.Format("Variables_Title", vm.Ups.Title);
        vm.Ups.PropertyChanged += OnUpsChanged;
        Loaded += async (_, _) =>
        {
            FilterBox.Focus();
            await vm.LoadDescriptionsAsync();
        };
        Closed += (_, _) => vm.Ups.PropertyChanged -= OnUpsChanged;
    }

    // The UPS view model raises a blanket change after every poll; mirror the new values live.
    private void OnUpsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(UpsViewModel.Snapshot))
        {
            _vm.Update(_vm.Ups.Snapshot);
        }
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        var rows = Grid.SelectedItems.Count > 0 ? Grid.SelectedItems.Cast<VariableRow>() : _vm.View.Cast<VariableRow>();
        try
        {
            Clipboard.SetText(VariablesViewModel.ToTsv(rows));
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            // Another program (often an RDP session) holds the clipboard: CLIPBRD_E_CANT_OPEN.
            MessageBox.Show(this, Loc.Format("Variables_ClipboardBusy", ex.Message), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnExport(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            FileName = $"{_vm.Ups.Profile.UpsName}-variables-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            Filter = "CSV (*.csv)|*.csv",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, _vm.ToCsv(), new System.Text.UTF8Encoding(true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
