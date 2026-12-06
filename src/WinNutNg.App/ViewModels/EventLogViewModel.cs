using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.App.Localization;
using WinNutNg.Core.Engine;
using WinNutNg.Core.History;
using WinNutNg.Core.Remote;

namespace WinNutNg.App.ViewModels;

/// <summary>One line of the event log as the table shows it, in local time and the app's language.</summary>
public sealed class EventRow
{
    public EventRow(EventRecord record)
    {
        Record = record;
        (Message, Severity) = EventPresentation.Describe(record);
        Group = EventPresentation.GroupOf(record);
    }

    public EventRecord Record { get; }

    public DateTime Time => Record.Time.LocalDateTime;

    public string TimeText => Time.ToString("g", CultureInfo.CurrentCulture);

    /// <summary>The UPS, or the app itself for what isn't about one (a schedule's countdown).</summary>
    public string Ups => Record.Ups.Length == 0 ? "WinNUT-ng" : Record.Ups;

    public string Message { get; }

    public Severity Severity { get; }

    public EventGroup Group { get; }
}

/// <summary>The event log tab: everything the engine recorded, filterable and exportable.</summary>
public sealed partial class EventLogViewModel : ObservableObject
{
    private readonly IUpsEngine _engine;
    private List<EventRecord> _records = [];

    public EventLogViewModel(IUpsEngine engine)
    {
        _engine = engine;
        Periods =
        [
            new(TimeSpan.FromDays(1), Loc.Get("Chart_Day")),
            new(TimeSpan.FromDays(7), Loc.Get("Chart_Week")),
            new(TimeSpan.FromDays(30), Loc.Get("Chart_Month")),
            new(TimeSpan.Zero, Loc.Get("Events_AllKept")),
        ];
        _selectedPeriod = Periods[1];
        Groups =
        [
            new(null, Loc.Get("Events_AllTypes")),
            .. Enum.GetValues<EventGroup>().Select(g => new HistoryChoice<EventGroup?>(g, Loc.Get($"Events_Group_{g}"))),
        ];
        _selectedGroup = Groups[0];
        _selectedUps = AllUps;
        Upses.Add(AllUps);
    }

    private static HistoryChoice<Guid?> AllUps { get; } = new(null, Loc.Get("History_AllUps"));

    public ObservableCollection<HistoryChoice<Guid?>> Upses { get; } = [];

    public IReadOnlyList<HistoryChoice<TimeSpan>> Periods { get; }

    public IReadOnlyList<HistoryChoice<EventGroup?>> Groups { get; }

    public ObservableCollection<EventRow> Rows { get; } = [];

    [ObservableProperty]
    private HistoryChoice<Guid?> _selectedUps;

    [ObservableProperty]
    private HistoryChoice<TimeSpan> _selectedPeriod;

    [ObservableProperty]
    private HistoryChoice<EventGroup?> _selectedGroup;

    [ObservableProperty]
    private string _filter = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private string _countText = string.Empty;

    public bool IsEmpty => Rows.Count == 0 && !IsLoading;

    partial void OnSelectedUpsChanged(HistoryChoice<Guid?> value)
    {
        if (value is null)
        {
            SelectedUps = AllUps;
            return;
        }

        Apply();
    }

    partial void OnSelectedGroupChanged(HistoryChoice<EventGroup?> value)
    {
        if (value is null)
        {
            SelectedGroup = Groups[0];
            return;
        }

        Apply();
    }

    partial void OnSelectedPeriodChanged(HistoryChoice<TimeSpan> value)
    {
        if (value is null)
        {
            SelectedPeriod = Periods[1];
            return;
        }

        _ = LoadAsync();
    }

    partial void OnFilterChanged(string value) => Apply();

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

    [RelayCommand]
    public async Task LoadAsync()
    {
        IsLoading = true;
        Error = null;
        try
        {
            var since = SelectedPeriod.Value == TimeSpan.Zero ? (DateTimeOffset?)null : DateTimeOffset.UtcNow - SelectedPeriod.Value;
            _records = [.. await _engine.GetEventsAsync(since)];
        }
        catch (Exception ex) when (ex is ServiceRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            // The service went away mid-request, or is an older one that keeps no event log.
            Error = Loc.Format("History_LoadFailed", ex.Message);
            _records = [];
        }
        finally
        {
            IsLoading = false;
        }

        // Newest name per UPS. Actions from a service older than 3.5 have no UPS id and are found by name only.
        var keep = SelectedUps.Value;
        SelectedUps = AllUps;
        while (Upses.Count > 1)
        {
            Upses.RemoveAt(1);
        }

        foreach (var ups in _records.Where(r => r.ProfileId != Guid.Empty).GroupBy(r => r.ProfileId)
                     .Select(g => g.MaxBy(r => r.Time)!).OrderBy(r => r.Ups, StringComparer.CurrentCulture))
        {
            Upses.Add(new(ups.ProfileId, ups.Ups));
        }

        SelectedUps = Upses.FirstOrDefault(u => u.Value == keep) ?? AllUps;
        Apply();
    }

    /// <summary>The rows the table shows now, oldest first, for export.</summary>
    public IEnumerable<EventRow> Shown => Rows.Reverse();

    private void Apply()
    {
        var ups = SelectedUps?.Value;
        var title = ups is null ? null : SelectedUps!.Title;
        var group = SelectedGroup?.Value;
        var text = Filter.Trim();
        var rows = _records
            .Where(r => ups is null || r.ProfileId == ups || (r.ProfileId == Guid.Empty && r.Ups == title))
            .Select(r => new EventRow(r))
            .Where(r => group is null || r.Group == group)
            .Where(r => text.Length == 0 || r.Message.Contains(text, StringComparison.CurrentCultureIgnoreCase)
                        || r.Ups.Contains(text, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(r => r.Record.Time)
            .ToList();
        Rows.Clear();
        foreach (var row in rows)
        {
            Rows.Add(row);
        }

        CountText = Loc.Format("Events_Count", rows.Count);
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>The rows as CSV: time in UTC (ISO 8601) and local, UPS, type, severity and the sentence.</summary>
    public static string ToCsv(IEnumerable<EventRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        static string Q(string s) => "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        var sb = new StringBuilder("time_utc,time_local,ups,type,severity,message").AppendLine();
        foreach (var r in rows)
        {
            var type = r.Record.Event?.ToString()
                ?? (r.Record.ActionOutcome is { } a ? $"Action{a}" : r.Record.PowerOutcome is { } p ? $"Power{p}" : string.Empty);
            sb.Append(r.Record.Time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)).Append(',')
              .Append(Q(r.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',')
              .Append(Q(r.Ups)).Append(',')
              .Append(type).Append(',')
              .Append(r.Severity).Append(',')
              .AppendLine(Q(r.Message));
        }

        return sb.ToString();
    }
}
