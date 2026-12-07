using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.App.Localization;
using WinNutNg.Core.Engine;
using WinNutNg.Core.History;
using WinNutNg.Core.Remote;

namespace WinNutNg.App.ViewModels;

/// <summary>One value the chart tab draws, in its own panel.</summary>
public sealed partial class ChartPanel(string title, Func<Sample, double?> valueOf, Func<double, string> format, double? minimum, double? maximum)
    : ObservableObject
{
    public string Title { get; } = title;

    public Func<Sample, double?> ValueOf { get; } = valueOf;

    public Func<double, string> FormatValue { get; } = format;

    public double? Minimum { get; } = minimum;

    public double? Maximum { get; } = maximum;

    /// <summary>Only the last panel labels the time axis.</summary>
    [ObservableProperty]
    private bool _showTimeAxis;

    [ObservableProperty]
    private bool _hasData;
}

/// <summary>The chart tab: charge, runtime, load and input voltage of one UPS over a day, a week or a month.</summary>
public sealed partial class ChartViewModel : ObservableObject
{
    /// <summary>About one point per pixel on a wide screen; the engine averages the rest.</summary>
    private const int MaxPoints = 1500;

    private readonly IUpsEngine _engine;

    public ChartViewModel(IUpsEngine engine, Guid? selected)
    {
        _engine = engine;
        foreach (var ups in engine.Upses)
        {
            Upses.Add(new(ups.Profile.Id, ups.Profile.Title));
        }

        _selectedUps = Upses.FirstOrDefault(u => u.Value == selected) ?? Upses.FirstOrDefault();
        Ranges =
        [
            new(TimeSpan.FromDays(1), Loc.Get("Chart_Day")),
            new(TimeSpan.FromDays(7), Loc.Get("Chart_Week")),
            new(TimeSpan.FromDays(30), Loc.Get("Chart_Month")),
        ];
        _selectedRange = Ranges[0];

        var culture = CultureInfo.CurrentCulture;
        Panels =
        [
            new(Loc.Get("Gauge_BatteryCharge"), s => s.Charge, v => $"{v.ToString("0", culture)} %", 0, 100),
            new(Loc.Get("Chart_Runtime"), s => s.RuntimeSeconds / 60, FormatMinutes, 0, null),
            new(Loc.Get("Gauge_Load"), s => s.Load, v => $"{v.ToString("0", culture)} %", 0, null),
            new(Loc.Get("Gauge_InputVoltage"), s => s.InputVoltage, v => $"{v.ToString("0", culture)} V", null, null),
        ];
        UpdateAxes();
    }

    public ObservableCollection<HistoryChoice<Guid>> Upses { get; } = [];

    public IReadOnlyList<HistoryChoice<TimeSpan>> Ranges { get; }

    public IReadOnlyList<ChartPanel> Panels { get; }

    [ObservableProperty]
    private HistoryChoice<Guid>? _selectedUps;

    [ObservableProperty]
    private HistoryChoice<TimeSpan> _selectedRange;

    [ObservableProperty]
    private SampleSeries _series = SampleSeries.Empty;

    [ObservableProperty]
    private DateTimeOffset _from;

    [ObservableProperty]
    private DateTimeOffset _to;

    /// <summary>Shared by the panels, so the hover line runs through all of them.</summary>
    [ObservableProperty]
    private DateTimeOffset? _hoverTime;

    /// <summary>Where a drag to zoom started, shared so every panel shades the stretch.</summary>
    [ObservableProperty]
    private DateTimeOffset? _selectionStart;

    /// <summary>Showing a stretch picked on the chart rather than the whole range.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResetZoomCommand))]
    private bool _isZoomed;

    /// <summary>The shortest stretch to zoom into: a few samples at the finest resolution.</summary>
    private static readonly TimeSpan ShortestZoom = TimeSpan.FromMinutes(5);

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private string _summary = string.Empty;

    public bool IsEmpty => Series.Samples.Count == 0 && !IsLoading && Error is null;

    partial void OnSelectedUpsChanged(HistoryChoice<Guid>? value) => _ = LoadAsync();

    partial void OnSelectedRangeChanged(HistoryChoice<TimeSpan> value)
    {
        if (value is null)
        {
            SelectedRange = Ranges[0];
            return;
        }

        _ = LoadAsync();
    }

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

    partial void OnErrorChanged(string? value) => OnPropertyChanged(nameof(IsEmpty));

    partial void OnSeriesChanged(SampleSeries value)
    {
        foreach (var panel in Panels)
        {
            panel.HasData = value.Samples.Any(s => panel.ValueOf(s) is not null);
        }

        UpdateAxes();
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>The time axis goes under the last panel that is shown.</summary>
    private void UpdateAxes()
    {
        var last = Panels.LastOrDefault(p => p.HasData) ?? Panels[^1];
        foreach (var panel in Panels)
        {
            panel.ShowTimeAxis = panel == last;
        }
    }

    /// <summary>The whole range picked above, up to now.</summary>
    [RelayCommand]
    public Task LoadAsync()
    {
        var to = DateTimeOffset.UtcNow;
        return LoadRangeAsync(to - SelectedRange.Value, to, zoomed: false);
    }

    /// <summary>A stretch dragged across on the chart, with its samples at a finer resolution.</summary>
    [RelayCommand]
    private Task ZoomAsync(Controls.ChartZoom? zoom)
    {
        if (zoom is null || Series.Samples.Count == 0)
        {
            return Task.CompletedTask;
        }

        var (from, to) = (zoom.From, zoom.To);
        if (to - from < ShortestZoom)
        {
            var middle = from + ((to - from) / 2);
            (from, to) = (middle - (ShortestZoom / 2), middle + (ShortestZoom / 2));
        }

        return LoadRangeAsync(from, to, zoomed: true);
    }

    private bool CanResetZoom => IsZoomed;

    [RelayCommand(CanExecute = nameof(CanResetZoom))]
    private Task ResetZoomAsync() => LoadAsync();

    private async Task LoadRangeAsync(DateTimeOffset from, DateTimeOffset to, bool zoomed)
    {
        if (SelectedUps is not { } ups)
        {
            Series = SampleSeries.Empty;
            return;
        }

        IsLoading = true;
        Error = null;
        try
        {
            var series = await _engine.GetSamplesAsync(ups.Value, from, to, MaxPoints);
            if (SelectedUps != ups)
            {
                return; // Another UPS was picked meanwhile; its own load sets the chart.
            }

            From = from;
            To = to;
            IsZoomed = zoomed;
            Series = series;
            Summary = Summarise(series);
        }
        catch (Exception ex) when (ex is ServiceRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            // The service went away mid-request, or is an older one that keeps no samples.
            Error = Loc.Format("History_LoadFailed", ex.Message);
            Series = SampleSeries.Empty;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Since when there are samples, and roughly how long the UPS was on battery in them.</summary>
    private static string Summarise(SampleSeries series)
    {
        var samples = series.Samples;
        if (samples.Count == 0)
        {
            return string.Empty;
        }

        var since = Loc.Format("Chart_RecordedSince", samples[0].Time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
        return series.Outages == 0
            ? $"{since} {Loc.Get("Chart_NoTimeOnBattery")}"
            : $"{since} {Loc.Format("Chart_TimeOnBattery", series.Outages, UpsViewModel.FormatDuration(series.TimeOnBattery))}";
    }

    private static string FormatMinutes(double minutes) =>
        minutes >= 120
            ? $"{(minutes / 60).ToString("0.#", CultureInfo.CurrentCulture)} h"
            : $"{minutes.ToString("0", CultureInfo.CurrentCulture)} min";
}
