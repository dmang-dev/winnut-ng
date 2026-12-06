using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NutSharp;
using WinNutNg.App.Localization;
using WinNutNg.Core.Engine;
using WinNutNg.Core.History;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Remote;

namespace WinNutNg.App.ViewModels;

/// <summary>One UPS's battery on the Battery tab: its age, the replacement reminder, the last test and the outage trend.</summary>
public sealed class BatteryCard
{
    public required string Title { get; init; }

    public required string AgeText { get; init; }

    public required string ReplaceText { get; init; }

    /// <summary>The battery is due, or the UPS says it needs replacing.</summary>
    public bool Due { get; init; }

    public required string TestText { get; init; }

    public required string TrendText { get; init; }

    /// <summary>The charge falls clearly faster than it did.</summary>
    public bool TrendWorse { get; init; }
}

/// <summary>One battery test in the table.</summary>
public sealed class BatteryTestRow(EventRecord record)
{
    public DateTimeOffset Time { get; } = record.Time;

    public string TimeText { get; } = record.Time.LocalDateTime.ToString("g", CultureInfo.CurrentCulture);

    public string Ups { get; } = record.Ups;

    public string Result { get; } = record.Event == UpsEventKind.BatteryTestNotStarted
        ? Loc.Format("Battery_TestNotStarted", record.Detail)
        : record.Detail ?? string.Empty;

    public bool Passed { get; } = record.Event == UpsEventKind.BatteryTestResult && UpsEventDetector.IsPass(record.Detail);
}

/// <summary>The Battery tab: each UPS's battery, and every battery test of the last year.</summary>
public sealed partial class BatteryViewModel(IUpsEngine engine) : ObservableObject
{
    public ObservableCollection<BatteryCard> Cards { get; } = [];

    public ObservableCollection<BatteryTestRow> Tests { get; } = [];

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _error;

    public bool NoTests => Tests.Count == 0 && !IsLoading;

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(NoTests));

    [RelayCommand]
    public async Task LoadAsync()
    {
        IsLoading = true;
        Error = null;
        IReadOnlyList<OutageRecord> outages = [];
        IReadOnlyList<EventRecord> events = [];
        try
        {
            outages = await engine.GetHistoryAsync();
            events = await engine.GetEventsAsync(DateTimeOffset.UtcNow - EventJournal.Retention);
        }
        catch (Exception ex) when (ex is ServiceRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            Error = Loc.Format("History_LoadFailed", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }

        var tests = events.Where(e => e.Event is UpsEventKind.BatteryTestResult or UpsEventKind.BatteryTestNotStarted && e.ActionOutcome is null)
            .OrderByDescending(e => e.Time).ToList();
        Tests.Clear();
        foreach (var test in tests)
        {
            Tests.Add(new BatteryTestRow(test));
        }

        var today = DateOnly.FromDateTime(DateTime.Today);
        Cards.Clear();
        foreach (var ups in engine.Upses)
        {
            Cards.Add(CardFor(ups, outages, tests, today));
        }

        OnPropertyChanged(nameof(NoTests));
    }

    private static BatteryCard CardFor(UpsInfo ups, IReadOnlyList<OutageRecord> outages, List<EventRecord> tests, DateOnly today)
    {
        var culture = CultureInfo.CurrentCulture;
        var profile = ups.Profile;
        var date = BatteryHealth.DateOf(profile, ups.Snapshot?.Variables, today);
        var flagged = ups.Snapshot?.Status.Has(UpsStatusCodes.ReplaceBattery) == true;

        string age;
        if (date is null)
        {
            age = Loc.Get("Battery_NoDate");
        }
        else
        {
            var months = date.MonthsOld(today);
            var old = months < 24
                ? Loc.Format("Battery_AgeMonths", months)
                : Loc.Format("Battery_AgeYears", (months / 12.0).ToString("0.0", culture));
            age = Loc.Format($"Battery_Date_{date.Source}", date.Date.ToString("d", culture), old);
        }

        var replaceBy = date?.ReplaceBy(profile.BatteryReplaceYears);
        var replace = flagged
            ? Loc.Get("Battery_UpsSaysReplace")
            : replaceBy is { } by
                ? Loc.Format(by <= today ? "Battery_ReplaceOverdue" : "Battery_ReplaceBy", by.ToString("d", culture), profile.BatteryReplaceYears)
                : Loc.Get(profile.BatteryReplaceYears > 0 ? "Battery_ReminderNeedsDate" : "Battery_NoReminder");

        var last = tests.FirstOrDefault(t => t.ProfileId == profile.Id && t.Event == UpsEventKind.BatteryTestResult);
        var test = last is null
            ? Loc.Get("Battery_NoTest")
            : Loc.Format("Battery_LastTest", last.Time.LocalDateTime.ToString("d", culture), last.Detail);

        string trend;
        var worse = false;
        if (BatteryHealth.CompareDrain(outages, profile.Id) is { } comparison)
        {
            var change = comparison.Ratio - 1;
            worse = change >= 0.25;
            trend = Loc.Format(
                change >= 0.1 ? "Battery_Trend_Faster" : change <= -0.1 ? "Battery_Trend_Slower" : "Battery_Trend_Same",
                comparison.Latest.AverageLoad!.Value.ToString("0", culture),
                comparison.Earlier.Start.LocalDateTime.ToString("d", culture),
                comparison.Earlier.ChargeFallPerMinute!.Value.ToString("0.0", culture),
                comparison.Latest.Start.LocalDateTime.ToString("d", culture),
                comparison.Latest.ChargeFallPerMinute!.Value.ToString("0.0", culture),
                Math.Abs(change * 100).ToString("0", culture));
        }
        else
        {
            var telling = outages.Count(o => o.ProfileId == profile.Id && BatteryHealth.IsTelling(o));
            trend = Loc.Format("Battery_Trend_NotYet", telling);
        }

        return new BatteryCard
        {
            Title = profile.Title,
            AgeText = age,
            ReplaceText = replace,
            Due = flagged || replaceBy <= today,
            TestText = test,
            TrendText = trend,
            TrendWorse = worse,
        };
    }
}
