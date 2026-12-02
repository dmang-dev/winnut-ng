using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.App.Localization;
using WinNutNg.Core.Engine;
using WinNutNg.Core.History;
using WinNutNg.Core.Remote;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.App.ViewModels;

/// <summary>One outage as the History table shows it, in local time and the app's language.</summary>
public sealed class OutageRow(OutageRecord record, DateTimeOffset now)
{
    public OutageRecord Record { get; } = record;

    public DateTime Start => Record.Start.LocalDateTime;

    public string StartText => Start.ToString("g", CultureInfo.CurrentCulture);

    public string EndText => Record.End is { } end
        ? end.LocalDateTime.ToString(end.LocalDateTime.Date == Start.Date ? "T" : "g", CultureInfo.CurrentCulture)
        : Loc.Get("History_Ongoing");

    /// <summary>For sorting and the short-outage filter; an ongoing outage counts up to now.</summary>
    public TimeSpan Duration { get; } = record.Duration ?? (now - record.Start);

    public string DurationText => (Record.Notes.HasFlag(OutageNotes.StartedBeforeMonitoring) ? "≥ " : string.Empty)
        + UpsViewModel.FormatDuration(Duration);

    public string Ups => Record.Ups;

    public string LowestChargeText => Record.LowestCharge is { } c ? $"{c.ToString("0", CultureInfo.CurrentCulture)} %" : "—";

    public string LowestRuntimeText => Record.LowestRuntimeSeconds is { } s ? UpsViewModel.FormatDuration(TimeSpan.FromSeconds(s)) : "—";

    public string OutcomeText
    {
        get
        {
            var parts = new List<string>();
            if (Record.Countdown is { } trigger and not ShutdownTrigger.None)
            {
                parts.Add(Loc.Format("History_Countdown", Loc.Get($"History_Trigger_{trigger}")));
            }

            if (Record.Shutdown != OutageShutdown.None)
            {
                parts.Add(Loc.Get($"History_Shutdown_{Record.Shutdown}"));
            }

            parts.Add(Loc.Get($"History_End_{Record.EndedBy}"));
            if (Record.Notes.HasFlag(OutageNotes.EndApproximate))
            {
                parts.Add(Loc.Get("History_EndApproximate"));
            }

            return string.Join("; ", parts);
        }
    }

    public string? NotesTip => Record.Notes.HasFlag(OutageNotes.StartedBeforeMonitoring) ? Loc.Get("History_StartedBefore_Tip") : null;
}

public sealed record HistoryChoice<T>(T Value, string Title)
{
    // Screen readers and the closed ComboBox read this.
    public override string ToString() => Title;
}

/// <summary>The outage history window: a filterable table, totals and CSV export.</summary>
public sealed partial class HistoryViewModel : ObservableObject
{
    private readonly IUpsEngine _engine;
    private List<OutageRecord> _records = [];

    public HistoryViewModel(IUpsEngine engine)
    {
        _engine = engine;
        Lengths =
        [
            new(TimeSpan.Zero, Loc.Get("History_ShowAll")),
            new(TimeSpan.FromSeconds(10), Loc.Format("History_HideShorter", UpsViewModel.FormatDuration(TimeSpan.FromSeconds(10)))),
            new(TimeSpan.FromMinutes(1), Loc.Format("History_HideShorter", UpsViewModel.FormatDuration(TimeSpan.FromMinutes(1)))),
            new(TimeSpan.FromMinutes(5), Loc.Format("History_HideShorter", UpsViewModel.FormatDuration(TimeSpan.FromMinutes(5)))),
        ];
        _selectedLength = Lengths[0];
        _selectedUps = AllUps;
        Upses.Add(AllUps);
    }

    private static HistoryChoice<Guid?> AllUps { get; } = new(null, Loc.Get("History_AllUps"));

    public ObservableCollection<HistoryChoice<Guid?>> Upses { get; } = [];

    public IReadOnlyList<HistoryChoice<TimeSpan>> Lengths { get; }

    public ObservableCollection<OutageRow> Rows { get; } = [];

    [ObservableProperty]
    private HistoryChoice<Guid?> _selectedUps;

    [ObservableProperty]
    private HistoryChoice<TimeSpan> _selectedLength;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private string _last30DaysText = string.Empty;

    [ObservableProperty]
    private string _last12MonthsText = string.Empty;

    [ObservableProperty]
    private string _countText = string.Empty;

    public bool IsEmpty => Rows.Count == 0 && !IsLoading;

    // A ComboBox can push null while its list changes; keep a real choice.
    partial void OnSelectedUpsChanged(HistoryChoice<Guid?> value)
    {
        if (value is null)
        {
            SelectedUps = AllUps;
            return;
        }

        Apply();
    }

    partial void OnSelectedLengthChanged(HistoryChoice<TimeSpan> value)
    {
        if (value is null)
        {
            SelectedLength = Lengths[0];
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
            _records = [.. await _engine.GetHistoryAsync()];
        }
        catch (Exception ex) when (ex is ServiceRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            // The service went away mid-request, or is an older one without history.
            Error = Loc.Format("History_LoadFailed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }

        // Newest title per UPS, so a renamed one shows once under its current name. "All UPSes" stays in the list
        // throughout: removing the selected item would have the ComboBox clear the selection.
        var keep = SelectedUps.Value;
        SelectedUps = AllUps;
        while (Upses.Count > 1)
        {
            Upses.RemoveAt(1);
        }

        foreach (var ups in _records.GroupBy(r => r.ProfileId).Select(g => g.MaxBy(r => r.Start)!).OrderBy(r => r.Ups, StringComparer.CurrentCulture))
        {
            Upses.Add(new(ups.ProfileId, ups.Ups));
        }

        SelectedUps = Upses.FirstOrDefault(u => u.Value == keep) ?? AllUps;
        Apply();
    }

    /// <summary>The rows the table shows now, oldest first, for export.</summary>
    public IEnumerable<OutageRecord> Shown => Rows.Select(r => r.Record).Reverse();

    private void Apply()
    {
        var now = DateTimeOffset.UtcNow;
        var rows = _records
            .Where(r => SelectedUps.Value is null || r.ProfileId == SelectedUps.Value)
            .Select(r => new OutageRow(r, now))
            .Where(r => r.Duration >= SelectedLength.Value)
            .OrderByDescending(r => r.Record.Start)
            .ToList();
        Rows.Clear();
        foreach (var row in rows)
        {
            Rows.Add(row);
        }

        Last30DaysText = Summary(rows, now.AddDays(-30));
        Last12MonthsText = Summary(rows, now.AddYears(-1));
        CountText = Loc.Format("History_Count", rows.Count);
        OnPropertyChanged(nameof(IsEmpty));
    }

    private static string Summary(IReadOnlyCollection<OutageRow> rows, DateTimeOffset since)
    {
        var inRange = rows.Where(r => r.Record.Start >= since).ToList();
        if (inRange.Count == 0)
        {
            return Loc.Get("History_NoOutages");
        }

        var total = TimeSpan.FromTicks(inRange.Sum(r => r.Duration.Ticks));
        var longest = inRange.Max(r => r.Duration);
        return Loc.Format("History_Summary", inRange.Count, UpsViewModel.FormatDuration(total), UpsViewModel.FormatDuration(longest));
    }
}
