using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;
using WinNutNg.App.Localization;
using WinNutNg.App.ViewModels;
using WinNutNg.Core.History;

namespace WinNutNg.App.Views;

public enum HistoryTab
{
    Chart,
    Events,
    Outages,
    Energy,
    Battery,
}

/// <summary>The chart, the event log, the outage history, energy and the battery, each in its own tab, loaded when first shown.</summary>
public partial class HistoryWindow : Window
{
    private readonly ChartViewModel _chart;
    private readonly EventLogViewModel _events;
    private readonly HistoryViewModel _outages;
    private readonly EnergyViewModel _energy;
    private readonly BatteryViewModel _battery;
    private readonly HashSet<HistoryTab> _loaded = [];
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMinutes(1) };

    public HistoryWindow(ChartViewModel chart, EventLogViewModel events, HistoryViewModel outages, EnergyViewModel energy,
        BatteryViewModel battery, HistoryTab tab)
    {
        InitializeComponent();
        _chart = chart;
        _events = events;
        _outages = outages;
        _energy = energy;
        _battery = battery;
        ChartTab.DataContext = chart;
        EventsTab.DataContext = events;
        OutagesTab.DataContext = outages;
        EnergyTab.DataContext = energy;
        BatteryTab.DataContext = battery;

        // A DataGrid column isn't in the element tree, so it can't bind to the tab's DataContext.
        CostColumn.Visibility = energy.HasPrice ? Visibility.Visible : Visibility.Collapsed;
        SelectTab(tab);
        Loaded += async (_, _) => await LoadSelectedAsync();

        // New samples arrive every minute; the chart keeps up while it is shown.
        _refresh.Tick += async (_, _) =>
        {
            if (Tabs.SelectedItem == ChartTab && !_chart.IsLoading)
            {
                await _chart.LoadAsync();
            }
        };
        _refresh.Start();
        Closed += (_, _) => _refresh.Stop();
    }

    public void SelectTab(HistoryTab tab) => Tabs.SelectedItem = tab switch
    {
        HistoryTab.Events => EventsTab,
        HistoryTab.Outages => OutagesTab,
        HistoryTab.Energy => EnergyTab,
        HistoryTab.Battery => BatteryTab,
        _ => ChartTab,
    };

    private async void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        // Selection changes in the combo boxes and tables inside the tabs bubble up here too.
        if (e.OriginalSource == Tabs && IsLoaded)
        {
            await LoadSelectedAsync();
        }
    }

    /// <summary>Loads the tab that is shown, the first time it is.</summary>
    private async Task LoadSelectedAsync()
    {
        var tab = Tabs.SelectedItem == EventsTab ? HistoryTab.Events
            : Tabs.SelectedItem == OutagesTab ? HistoryTab.Outages
            : Tabs.SelectedItem == EnergyTab ? HistoryTab.Energy
            : Tabs.SelectedItem == BatteryTab ? HistoryTab.Battery
            : HistoryTab.Chart;
        if (!_loaded.Add(tab))
        {
            return;
        }

        await (tab switch
        {
            HistoryTab.Events => _events.LoadAsync(),
            HistoryTab.Outages => _outages.LoadAsync(),
            HistoryTab.Energy => _energy.LoadAsync(),
            HistoryTab.Battery => _battery.LoadAsync(),
            _ => _chart.LoadAsync(),
        });
    }

    // The notes as a row tooltip. Set here rather than in a row style, which would replace the theme's row style and
    // leave the rows white in dark mode.
    private void OnLoadingRow(object? sender, DataGridRowEventArgs e) =>
        e.Row.SetBinding(ToolTipProperty, new Binding(nameof(OutageRow.NotesTip)));

    private void OnExport(object sender, RoutedEventArgs e) =>
        Save($"winnut-ng-outages-{DateTime.Now:yyyyMMdd}.csv", () => OutageCsv.Write(_outages.Shown));

    private void OnExportEvents(object sender, RoutedEventArgs e) =>
        Save($"winnut-ng-events-{DateTime.Now:yyyyMMdd}.csv", () => EventLogViewModel.ToCsv(_events.Shown));

    private void OnExportEnergy(object sender, RoutedEventArgs e) =>
        Save($"winnut-ng-energy-{DateTime.Now:yyyyMMdd}.csv", _energy.ToCsv);

    private void Save(string name, Func<string> content)
    {
        var dialog = new SaveFileDialog { FileName = name, Filter = "CSV (*.csv)|*.csv" };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            // With a BOM, so Excel reads it as UTF-8.
            File.WriteAllText(dialog.FileName, content(), new System.Text.UTF8Encoding(true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialog.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
