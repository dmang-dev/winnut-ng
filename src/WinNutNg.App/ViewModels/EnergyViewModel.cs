using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.App.Localization;
using WinNutNg.Core.Engine;
using WinNutNg.Core.History;
using WinNutNg.Core.Remote;
using WinNutNg.Core.Settings;

namespace WinNutNg.App.ViewModels;

/// <summary>One day or month in the energy table.</summary>
public sealed class EnergyRow(DateOnly start, string label, double kwh, bool estimated, double fraction, string? cost)
{
    public DateOnly Start { get; } = start;

    public string Label { get; } = label;

    public double Kwh { get; } = kwh;

    public string KwhText { get; } = EnergyViewModel.FormatKwh(kwh) + (estimated ? " *" : string.Empty);

    public bool Estimated { get; } = estimated;

    /// <summary>This row's share of the largest one, for the bar.</summary>
    public double Fraction { get; } = fraction;

    public string CostText { get; } = cost ?? string.Empty;
}

/// <summary>The Energy tab: kWh per day or month, per UPS or all together, with the cost when a price is set.</summary>
public sealed partial class EnergyViewModel : ObservableObject
{
    private readonly IUpsEngine _engine;
    private readonly DisplaySettings _display;
    private IReadOnlyList<EnergyDay> _days = [];

    public EnergyViewModel(IUpsEngine engine, DisplaySettings display)
    {
        _engine = engine;
        _display = display;
        Upses.Add(AllUps);
        foreach (var ups in engine.Upses)
        {
            Upses.Add(new(ups.Profile.Id, ups.Profile.Title));
        }

        _selectedUps = AllUps;
        Periods = [new(false, Loc.Get("Energy_Days")), new(true, Loc.Get("Energy_Months"))];
        _selectedPeriod = Periods[0];
    }

    private static HistoryChoice<Guid?> AllUps { get; } = new(null, Loc.Get("History_AllUps"));

    public ObservableCollection<HistoryChoice<Guid?>> Upses { get; } = [];

    /// <summary>False for days, true for months.</summary>
    public IReadOnlyList<HistoryChoice<bool>> Periods { get; }

    public ObservableCollection<EnergyRow> Rows { get; } = [];

    public bool HasPrice => _display.EnergyPrice is not null;

    [ObservableProperty]
    private HistoryChoice<Guid?> _selectedUps;

    [ObservableProperty]
    private HistoryChoice<bool> _selectedPeriod;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private string _last30DaysText = string.Empty;

    [ObservableProperty]
    private string _last12MonthsText = string.Empty;

    [ObservableProperty]
    private bool _anyEstimated;

    public bool IsEmpty => Rows.Count == 0 && !IsLoading && Error is null;

    partial void OnSelectedUpsChanged(HistoryChoice<Guid?> value)
    {
        if (value is null)
        {
            SelectedUps = AllUps;
            return;
        }

        Apply();
    }

    partial void OnSelectedPeriodChanged(HistoryChoice<bool> value)
    {
        if (value is null)
        {
            SelectedPeriod = Periods[0];
            return;
        }

        Apply();
    }

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

    [RelayCommand]
    public async Task LoadAsync()
    {
        IsLoading = true;
        Error = null;
        try
        {
            _days = await _engine.GetEnergyAsync(DateOnly.FromDateTime(DateTime.Today).AddDays(-EnergyMeter.KeepDays));
        }
        catch (Exception ex) when (ex is ServiceRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            // The service went away mid-request, or is an older one that keeps no energy counts.
            Error = Loc.Format("History_LoadFailed", ex.Message);
            _days = [];
        }
        finally
        {
            IsLoading = false;
        }

        Apply();
    }

    /// <summary>The days of the UPS shown (or all of them).</summary>
    public IEnumerable<EnergyDay> Shown => _days.Where(d => SelectedUps.Value is not { } id || d.ProfileId == id);

    private void Apply()
    {
        var culture = CultureInfo.CurrentCulture;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var days = Shown.GroupBy(d => d.Day).ToDictionary(g => g.Key, g => (Wh: g.Sum(d => d.WattHours), Estimated: g.Any(d => d.Estimated)));

        List<(DateOnly Start, string Label, double Wh, bool Estimated)> rows = [];
        if (SelectedPeriod.Value)
        {
            var first = new DateOnly(today.Year, today.Month, 1);
            for (var i = 0; i < 24; i++)
            {
                var month = first.AddMonths(-i);
                var inMonth = days.Where(d => d.Key.Year == month.Year && d.Key.Month == month.Month).ToList();
                if (inMonth.Count > 0)
                {
                    rows.Add((month, month.ToString("Y", culture), inMonth.Sum(d => d.Value.Wh), inMonth.Any(d => d.Value.Estimated)));
                }
            }
        }
        else
        {
            for (var i = 0; i < 31; i++)
            {
                var day = today.AddDays(-i);
                if (days.TryGetValue(day, out var entry))
                {
                    rows.Add((day, day.ToString("D", culture), entry.Wh, entry.Estimated));
                }
            }
        }

        var largest = rows.Count == 0 ? 0 : rows.Max(r => r.Wh);
        Rows.Clear();
        foreach (var (start, label, wh, estimated) in rows)
        {
            Rows.Add(new EnergyRow(start, label, wh / 1000, estimated, largest > 0 ? wh / largest : 0, CostOf(wh / 1000)));
        }

        AnyEstimated = rows.Any(r => r.Estimated);
        Last30DaysText = Total(days, today.AddDays(-29));
        Last12MonthsText = Total(days, today.AddMonths(-12).AddDays(1));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasPrice));
    }

    private string Total(Dictionary<DateOnly, (double Wh, bool Estimated)> days, DateOnly since)
    {
        var inRange = days.Where(d => d.Key >= since).ToList();
        if (inRange.Count == 0)
        {
            return Loc.Get("Energy_NoData");
        }

        var kwh = inRange.Sum(d => d.Value.Wh) / 1000;
        var text = Loc.Format("Energy_Total", FormatKwh(kwh), inRange.Count);
        return CostOf(kwh) is { } cost ? $"{text} {Loc.Format("Energy_Cost", cost)}" : text;
    }

    private string? CostOf(double kwh) => _display.EnergyPrice is { } price
        ? $"{(kwh * price).ToString("N2", CultureInfo.CurrentCulture)} {_display.EnergyCurrency}".TrimEnd()
        : null;

    public static string FormatKwh(double kwh) =>
        $"{kwh.ToString(kwh < 10 ? "0.00" : kwh < 100 ? "0.0" : "N0", CultureInfo.CurrentCulture)} kWh";

    /// <summary>The days shown as CSV: date, UPS, kWh, whether estimated. Invariant numbers, like the other exports.</summary>
    public string ToCsv()
    {
        var titles = Upses.Where(u => u.Value is not null).ToDictionary(u => u.Value!.Value, u => u.Title);
        var csv = new StringBuilder("date,ups,kwh,estimated,cost\r\n");
        foreach (var d in Shown.OrderBy(d => d.Day).ThenBy(d => titles.GetValueOrDefault(d.ProfileId)))
        {
            var kwh = d.WattHours / 1000;
            csv.Append(d.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
                .Append(Quote(titles.GetValueOrDefault(d.ProfileId, d.ProfileId.ToString()))).Append(',')
                .Append(Math.Round(kwh, 3).ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(d.Estimated ? "yes" : "no").Append(',')
                .Append(_display.EnergyPrice is { } price ? Math.Round(kwh * price, 2).ToString(CultureInfo.InvariantCulture) : string.Empty)
                .Append("\r\n");
        }

        return csv.ToString();
    }

    private static string Quote(string text) =>
        text.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : text;
}
