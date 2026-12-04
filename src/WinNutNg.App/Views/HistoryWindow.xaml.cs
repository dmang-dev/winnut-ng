using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using WinNutNg.App.Localization;
using WinNutNg.App.ViewModels;
using WinNutNg.Core.History;

namespace WinNutNg.App.Views;

public partial class HistoryWindow : Window
{
    private readonly HistoryViewModel _vm;

    public HistoryWindow(HistoryViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Loaded += async (_, _) => await vm.LoadAsync();
    }

    // The notes as a row tooltip. Set here rather than in a row style, which would replace the theme's row style and
    // leave the rows white in dark mode.
    private void OnLoadingRow(object? sender, DataGridRowEventArgs e) =>
        e.Row.SetBinding(ToolTipProperty, new Binding(nameof(OutageRow.NotesTip)));

    private void OnExport(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            FileName = $"winnut-ng-outages-{DateTime.Now:yyyyMMdd}.csv",
            Filter = "CSV (*.csv)|*.csv",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            // With a BOM, so Excel reads it as UTF-8.
            File.WriteAllText(dialog.FileName, OutageCsv.Write(_vm.Shown), new System.Text.UTF8Encoding(true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialog.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
