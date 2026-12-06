using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using WinNutNg.App.Localization;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.App.ViewModels;

/// <summary>A named group of UPSes that back each other up, on the Shutdown page.</summary>
public sealed class UpsGroupViewModel(UpsGroup model, Action<UpsGroupViewModel, Guid> claim) : ObservableObject
{
    public UpsGroup Model { get; } = model;

    public string Name { get => Model.Name; set => SetProperty(Model.Name, value, Model, (m, v) => m.Name = v); }

    /// <summary>The UPSes that can be in it: those that power this computer, and any already in it.</summary>
    public ObservableCollection<GroupMemberViewModel> Members { get; } = [];

    public bool HasNoCandidates => Members.Count == 0;

    public void Refresh(IEnumerable<UpsProfileViewModel> profiles)
    {
        Members.Clear();
        foreach (var p in profiles.Where(p => p.PowersThisComputer || Model.Upses.Contains(p.Model.Id)))
        {
            Members.Add(new GroupMemberViewModel(this, p.Model.Id, p.Title));
        }

        OnPropertyChanged(nameof(HasNoCandidates));
    }

    internal void SetMember(Guid id, bool member)
    {
        if (!member)
        {
            Model.Upses.Remove(id);
            return;
        }

        if (!Model.Upses.Contains(id))
        {
            Model.Upses.Add(id);
        }

        // A UPS is in one group at most: ticking it here takes it out of any other.
        claim(this, id);
    }

    internal void NotifyMembers()
    {
        foreach (var m in Members)
        {
            m.Notify();
        }
    }
}

public sealed class GroupMemberViewModel(UpsGroupViewModel group, Guid id, string title) : ObservableObject
{
    public string Title { get; } = title;

    public bool IsMember
    {
        get => group.Model.Upses.Contains(id);
        set
        {
            group.SetMember(id, value);
            OnPropertyChanged();
        }
    }

    internal void Notify() => OnPropertyChanged(nameof(IsMember));
}

/// <summary>A scheduled shutdown or restart, on the Shutdown page.</summary>
public sealed class PowerScheduleViewModel : ObservableObject
{
    private string _timeText;

    public PowerScheduleViewModel(PowerSchedule model)
    {
        Model = model;
        _timeText = FormatTime(model.Hour, model.Minute);
        var first = (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        Days = [.. Enumerable.Range(0, 7).Select(i => new DayToggleViewModel(this, (DayOfWeek)((first + i) % 7)))];
    }

    public PowerSchedule Model { get; }

    public bool Enabled
    {
        get => Model.Enabled;
        set
        {
            if (SetProperty(Model.Enabled, value, Model, (m, v) => m.Enabled = v))
            {
                OnPropertyChanged(nameof(NextText));
            }
        }
    }

    public PowerAction Action { get => Model.Action; set => SetProperty(Model.Action, value, Model, (m, v) => m.Action = v); }

    /// <summary>The time in the user's format; anything <see cref="TryParseTime"/> reads is taken.</summary>
    public string TimeText
    {
        get => _timeText;
        set
        {
            if (!SetProperty(ref _timeText, value))
            {
                return;
            }

            if (TryParseTime(value, out var hour, out var minute))
            {
                Model.Hour = hour;
                Model.Minute = minute;
                TimeValid = true;
            }
            else
            {
                TimeValid = false;
            }

            OnPropertyChanged(nameof(NextText));
        }
    }

    public bool TimeValid { get; private set; } = true;

    public int CountdownMinutes
    {
        get => Model.CountdownMinutes;
        set => SetProperty(Model.CountdownMinutes, value, Model, (m, v) => m.CountdownMinutes = v);
    }

    /// <summary>The week, from the first day in the user's culture.</summary>
    public IReadOnlyList<DayToggleViewModel> Days { get; }

    /// <summary>When it runs next, or nothing when it is off, has no days or its time can't be read.</summary>
    public string NextText
    {
        get
        {
            if (!TimeValid || PowerScheduler.Next(Model, DateTimeOffset.Now, TimeZoneInfo.Local) is not { } next)
            {
                return string.Empty;
            }

            var local = next.LocalDateTime;
            var culture = CultureInfo.CurrentCulture;
            return Loc.Format("Schedule_Next", local.ToString("dddd", culture) + " " + local.ToString("t", culture));
        }
    }

    public string? Validate() =>
        !TimeValid ? Loc.Format("Validate_ScheduleTime", FormatTime(23, 0))
        : Model.Days.Count == 0 ? Loc.Get("Validate_ScheduleDays")
        : null;

    internal void DaysChanged() => OnPropertyChanged(nameof(NextText));

    public static string FormatTime(int hour, int minute) =>
        new DateTime(2000, 1, 1, hour, minute, 0, DateTimeKind.Local).ToString("t", CultureInfo.CurrentCulture);

    /// <summary>Reads a time of day in the user's format, or as 23:00 or 2300.</summary>
    public static bool TryParseTime(string? text, out int hour, out int minute)
    {
        hour = minute = 0;
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (text.Length is 3 or 4 && text.All(char.IsAsciiDigit))
        {
            var number = int.Parse(text, CultureInfo.InvariantCulture);
            (hour, minute) = (number / 100, number % 100);
            return hour < 24 && minute < 60;
        }

        foreach (var culture in new[] { CultureInfo.CurrentCulture, CultureInfo.InvariantCulture })
        {
            if (DateTime.TryParse(text, culture, DateTimeStyles.NoCurrentDateDefault, out var time) && time.Date == DateTime.MinValue.Date)
            {
                (hour, minute) = (time.Hour, time.Minute);
                return true;
            }
        }

        return false;
    }
}

public sealed class DayToggleViewModel(PowerScheduleViewModel schedule, DayOfWeek day) : ObservableObject
{
    public string Label { get; } = CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(day);

    public string Name { get; } = CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(day);

    public bool IsChecked
    {
        get => schedule.Model.Days.Contains(day);
        set
        {
            if (value == IsChecked)
            {
                return;
            }

            if (value)
            {
                schedule.Model.Days.Add(day);
                schedule.Model.Days.Sort();
            }
            else
            {
                schedule.Model.Days.Remove(day);
            }

            OnPropertyChanged();
            schedule.DaysChanged();
        }
    }
}
