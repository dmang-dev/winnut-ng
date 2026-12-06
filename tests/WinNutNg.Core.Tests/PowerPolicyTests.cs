using System.Globalization;
using Microsoft.Extensions.Time.Testing;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;
using Xunit;

namespace WinNutNg.Core.Tests;

/// <summary>3.7: groups of UPSes, a power action per UPS, and scheduled shutdowns.</summary>
public class GroupsCoordinatorTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T12:00:00Z", CultureInfo.InvariantCulture));
    private readonly PowerSettings _settings = new() { Redundancy = PowerRedundancy.Groups, CountdownSeconds = 30 };
    private readonly UpsProfile _a = new() { DisplayName = "A" };
    private readonly UpsProfile _b = new() { DisplayName = "B" };
    private readonly UpsProfile _c = new() { DisplayName = "C" };
    private readonly List<string> _events = [];
    private readonly ShutdownCoordinator _sut;

    public GroupsCoordinatorTests()
    {
        // A and B stand in for each other; C is on its own.
        _settings.Groups = [new UpsGroup { Name = "Server", Upses = [_a.Id, _b.Id] }];
        _sut = new ShutdownCoordinator(() => _settings, _time);
        _sut.CountdownStarted += (_, p) => _events.Add($"started:{p.Trigger}");
        _sut.CountdownChanged += (_, p) => _events.Add($"changed:{p.Trigger}");
        _sut.CountdownCancelled += (_, c) => _events.Add($"cancelled:{c.Reason}");
        _sut.ExecuteRequested += (_, _) => _events.Add("execute");
        _sut.SetUpses([_a, _b, _c]);
    }

    private void Feed(UpsProfile ups, string status, double? charge = null) =>
        _sut.Evaluate(ups, ShutdownPolicyTests.Snap(status, charge));

    private void AllOnline()
    {
        Feed(_a, "OL", 100);
        Feed(_b, "OL", 100);
        Feed(_c, "OL", 100);
    }

    [Fact]
    public void One_ups_of_a_group_running_low_doesnt_shut_down_while_the_other_carries_the_computer()
    {
        AllOnline();
        Feed(_a, "OB", 20);

        Assert.Null(_sut.Pending);
        Assert.Empty(_events);
    }

    [Fact]
    public void A_ups_on_its_own_shuts_down_as_in_any_mode()
    {
        AllOnline();
        Feed(_c, "OB", 20);

        Assert.Equal(_c.Id, _sut.Pending?.ProfileId);
        Assert.Equal(["started:ChargeBelowThreshold"], _events);
    }

    [Fact]
    public void A_group_with_no_ups_left_shuts_down_and_one_coming_back_cancels_it()
    {
        AllOnline();
        Feed(_a, "OB", 20);
        Feed(_b, "OB", 25);

        Assert.Equal([_a.Id, _b.Id], _sut.Pending?.Upses);
        Assert.Equal("A, B", _sut.Pending?.UpsTitle);

        Feed(_b, "OL", 26);

        Assert.Null(_sut.Pending);
        Assert.Equal(["started:ChargeBelowThreshold", "cancelled:PowerRestored"], _events);
    }

    [Fact]
    public void A_countdown_for_one_group_isnt_cancelled_by_another_group_being_fine()
    {
        AllOnline();
        Feed(_c, "OB", 20);
        Feed(_a, "OL", 100);
        Feed(_b, "OL", 100);

        Assert.NotNull(_sut.Pending);
        Feed(_c, "OL", 21);
        Assert.Null(_sut.Pending);
    }

    [Fact]
    public void When_one_group_recovers_another_that_is_down_starts_its_own_countdown()
    {
        AllOnline();
        Feed(_c, "OB", 20);
        Feed(_a, "OB", 20);
        Feed(_b, "OB", 20);
        Assert.Equal(_c.Id, _sut.Pending?.ProfileId);

        Feed(_c, "OL", 21);

        Assert.Equal([_a.Id, _b.Id], _sut.Pending?.Upses);
        Assert.Equal(["started:ChargeBelowThreshold", "cancelled:PowerRestored", "started:ChargeBelowThreshold"], _events);
    }

    [Fact]
    public void A_group_waits_for_a_member_that_hasnt_answered_yet()
    {
        Feed(_a, "OB", 20);

        Assert.Null(_sut.Pending);
        _time.Advance(ShutdownCoordinator.UnknownGrace);

        Assert.Equal([_a.Id], _sut.Pending?.Upses);
    }

    [Fact]
    public void Low_battery_in_a_group_that_lost_its_power_makes_the_countdown_uncancellable()
    {
        AllOnline();
        Feed(_a, "OB", 20);
        Feed(_b, "OB", 25);
        Feed(_b, "OB LB", 10);

        Assert.Equal(ShutdownTrigger.LowBatteryFlag, _sut.Pending?.Trigger);
        Assert.False(_sut.Pending?.CanCancel);
    }

    [Fact]
    public void Low_battery_on_a_ups_whose_group_is_fine_doesnt_upgrade_another_groups_countdown()
    {
        AllOnline();
        Feed(_c, "OB", 20);
        Feed(_a, "OB LB", 5);

        Assert.Equal(ShutdownTrigger.ChargeBelowThreshold, _sut.Pending?.Trigger);
        Assert.True(_sut.Pending?.CanCancel);
    }
}

public class PowerActionPerUpsTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T12:00:00Z", CultureInfo.InvariantCulture));

    [Fact]
    public void A_ups_with_its_own_action_puts_it_in_the_countdown()
    {
        var settings = new PowerSettings { Action = PowerAction.Shutdown };
        var ups = new UpsProfile { Action = PowerAction.Hibernate };
        using var sut = new ShutdownCoordinator(() => settings, _time);
        sut.SetUpses([ups]);

        sut.Evaluate(ups, ShutdownPolicyTests.Snap("OB", 10));

        Assert.Equal(PowerAction.Hibernate, sut.Pending?.Action);
    }

    [Fact]
    public void A_ups_without_its_own_action_uses_the_default()
    {
        var settings = new PowerSettings { Action = PowerAction.Sleep };
        var ups = new UpsProfile();
        using var sut = new ShutdownCoordinator(() => settings, _time);
        sut.SetUpses([ups]);

        sut.Evaluate(ups, ShutdownPolicyTests.Snap("OB", 10));

        Assert.Equal(PowerAction.Sleep, sut.Pending?.Action);
    }

    [Theory]
    [InlineData(PowerAction.Sleep, PowerAction.Hibernate, PowerAction.Hibernate)]
    [InlineData(PowerAction.Sleep, null, PowerAction.Shutdown)]
    [InlineData(PowerAction.Sleep, PowerAction.Sleep, PowerAction.Sleep)]
    public void Several_upses_together_take_the_most_thorough_action(PowerAction a, PowerAction? b, PowerAction expected)
    {
        var first = new UpsProfile { Action = a };
        var second = new UpsProfile { Action = b };
        var settings = new PowerSettings { Redundancy = PowerRedundancy.All, Action = PowerAction.Shutdown };
        using var sut = new ShutdownCoordinator(() => settings, _time);
        sut.SetUpses([first, second]);

        sut.Evaluate(first, ShutdownPolicyTests.Snap("OB", 10));
        sut.Evaluate(second, ShutdownPolicyTests.Snap("OB", 10));

        Assert.Equal(expected, sut.Pending?.Action);
    }

    [Fact]
    public void A_restart_is_never_a_power_events_action()
    {
        var settings = new AppSettings
        {
            Ups = [new UpsProfile { Action = PowerAction.Restart }],
            Power = new PowerSettings { Action = PowerAction.Restart },
        }.Normalize();

        Assert.Null(settings.Ups[0].Action);
        Assert.Equal(PowerAction.Shutdown, settings.Power.Action);
    }
}

public class ScheduledCountdownTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T12:00:00Z", CultureInfo.InvariantCulture));
    private readonly PowerSettings _settings = new() { CountdownSeconds = 30, ExtensionSeconds = 60 };
    private readonly UpsProfile _ups = new() { DisplayName = "A" };
    private readonly List<string> _events = [];
    private readonly ShutdownCoordinator _sut;
    private readonly PowerSchedule _restart = new() { Action = PowerAction.Restart, CountdownMinutes = 5 };

    public ScheduledCountdownTests()
    {
        _sut = new ShutdownCoordinator(() => _settings, _time);
        _sut.CountdownStarted += (_, p) => _events.Add($"started:{p.Trigger}");
        _sut.CountdownChanged += (_, p) => _events.Add($"changed:{p.Trigger}");
        _sut.CountdownCancelled += (_, c) => _events.Add($"cancelled:{c.Reason}");
        _sut.ExecuteRequested += (_, p) => _events.Add($"execute:{p.Action}");
        _sut.SetUpses([_ups]);
    }

    [Fact]
    public void A_schedule_counts_down_with_its_own_length_and_action()
    {
        Assert.True(_sut.StartScheduled(_restart));

        var pending = _sut.Pending!;
        Assert.True(pending.IsScheduled);
        Assert.Equal(Guid.Empty, pending.ProfileId);
        Assert.Equal(PowerAction.Restart, pending.Action);
        Assert.Equal(_restart.Id, pending.ScheduleId);
        Assert.Equal(TimeSpan.FromMinutes(5), pending.Deadline - pending.StartedAt);
        Assert.True(pending.CanCancel);
        Assert.True(pending.CanExtend);

        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(["started:Scheduled", "execute:Restart"], _events);
    }

    [Fact]
    public void Mains_power_doesnt_cancel_a_scheduled_countdown()
    {
        _sut.StartScheduled(_restart);

        _sut.Evaluate(_ups, ShutdownPolicyTests.Snap("OL", 100));

        Assert.NotNull(_sut.Pending);
        Assert.Equal(["started:Scheduled"], _events);
    }

    [Theory]
    [InlineData(PowerRedundancy.Any)]
    [InlineData(PowerRedundancy.All)]
    [InlineData(PowerRedundancy.Groups)]
    public void A_ups_running_low_takes_over_a_scheduled_countdown(PowerRedundancy mode)
    {
        _settings.Redundancy = mode;
        _sut.SetUpses([_ups]);
        _sut.StartScheduled(_restart);

        _sut.Evaluate(_ups, ShutdownPolicyTests.Snap("OB LB", 10));

        var pending = _sut.Pending!;
        Assert.Equal(ShutdownTrigger.LowBatteryFlag, pending.Trigger);
        Assert.Equal(PowerAction.Shutdown, pending.Action);
        Assert.Equal(TimeSpan.FromSeconds(30), pending.Deadline - _time.GetUtcNow());
        Assert.Equal(["started:Scheduled", "cancelled:Superseded", "started:LowBatteryFlag"], _events);
    }

    [Fact]
    public void A_schedule_doesnt_start_during_a_power_countdown()
    {
        _sut.Evaluate(_ups, ShutdownPolicyTests.Snap("OB", 10));

        Assert.False(_sut.StartScheduled(_restart));
        Assert.Equal(ShutdownTrigger.ChargeBelowThreshold, _sut.Pending?.Trigger);
    }

    [Fact]
    public void Cancelling_a_scheduled_countdown_doesnt_silence_the_upses()
    {
        _sut.StartScheduled(_restart);
        Assert.True(_sut.Cancel());

        _sut.Evaluate(_ups, ShutdownPolicyTests.Snap("OB", 10));

        Assert.Equal(ShutdownTrigger.ChargeBelowThreshold, _sut.Pending?.Trigger);
        Assert.Equal(["started:Scheduled", "cancelled:User", "started:ChargeBelowThreshold"], _events);
    }

    [Fact]
    public void A_scheduled_countdown_can_be_postponed()
    {
        _sut.StartScheduled(_restart);

        Assert.True(_sut.Extend());
        Assert.Equal(TimeSpan.FromMinutes(6), _sut.Pending!.Deadline - _time.GetUtcNow());
    }
}

public sealed class PowerSchedulerTests : IDisposable
{
    // A Monday, 23:00 in UTC+1 (no summer time, so the tests don't depend on the date).
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(1), "Test", "Test");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-11-30T22:00:00Z", CultureInfo.InvariantCulture));
    private readonly string _path = Path.Combine(Path.GetTempPath(), "winnutng-tests", Guid.NewGuid().ToString("N"), PowerScheduler.FileName);
    private readonly List<PowerSchedule> _schedules = [];
    private readonly List<PowerSchedule> _started = [];
    private bool _accept = true;

    public PowerSchedulerTests() => _time.SetLocalTimeZone(Zone);

    private PowerScheduler Scheduler() => new(() => _schedules, s =>
    {
        _started.Add(s);
        return _accept;
    }, _time, _path);

    private static PowerSchedule At(int hour, int minute, params DayOfWeek[] days) =>
        new() { Hour = hour, Minute = minute, Days = [.. days] };

    [Fact]
    public void A_schedule_starts_at_its_time_once()
    {
        _schedules.Add(At(23, 0, DayOfWeek.Monday));
        using var sut = Scheduler();

        sut.Check();
        _time.Advance(TimeSpan.FromSeconds(30));
        sut.Check();

        Assert.Single(_started);
    }

    [Fact]
    public void A_schedule_doesnt_start_on_other_days_or_before_its_time()
    {
        _schedules.Add(At(23, 0, DayOfWeek.Tuesday));
        _schedules.Add(At(23, 1, DayOfWeek.Monday));
        using var sut = Scheduler();

        sut.Check();

        Assert.Empty(_started);
    }

    [Fact]
    public void A_computer_that_was_off_at_the_time_doesnt_act_late()
    {
        _schedules.Add(At(22, 57, DayOfWeek.Monday));
        using var sut = Scheduler();

        sut.Check();

        Assert.Empty(_started);
    }

    [Fact]
    public void Just_before_midnight_still_counts_just_after()
    {
        _schedules.Add(At(23, 59, DayOfWeek.Monday));
        _time.Advance(TimeSpan.FromMinutes(60) + TimeSpan.FromSeconds(30)); // 00:00:30 on Tuesday
        using var sut = Scheduler();

        sut.Check();

        Assert.Single(_started);
    }

    [Fact]
    public void A_disabled_schedule_doesnt_start()
    {
        var schedule = At(23, 0, DayOfWeek.Monday);
        schedule.Enabled = false;
        _schedules.Add(schedule);
        using var sut = Scheduler();

        sut.Check();

        Assert.Empty(_started);
    }

    [Fact]
    public void After_a_restart_the_same_schedule_doesnt_start_again_that_day()
    {
        _schedules.Add(At(23, 0, DayOfWeek.Monday));
        using (var first = Scheduler())
        {
            first.Check();
        }

        _time.Advance(TimeSpan.FromSeconds(70));
        using var second = Scheduler();
        second.Check();

        Assert.Single(_started);
    }

    [Fact]
    public void A_schedule_skipped_for_a_running_countdown_isnt_tried_again()
    {
        _accept = false;
        _schedules.Add(At(23, 0, DayOfWeek.Monday));
        using var sut = Scheduler();

        sut.Check();
        _time.Advance(TimeSpan.FromSeconds(30));
        sut.Check();

        Assert.Single(_started);
    }

    [Fact]
    public void Next_finds_the_next_day_it_runs()
    {
        var next = PowerScheduler.Next(At(8, 30, DayOfWeek.Wednesday), _time.GetUtcNow(), Zone);

        Assert.Equal(DateTimeOffset.Parse("2026-12-02T08:30:00+01:00", CultureInfo.InvariantCulture), next);
    }

    public void Dispose()
    {
        var directory = Path.GetDirectoryName(_path)!;
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public class GroupsAndSchedulesSettingsTests
{
    [Fact]
    public void Normalize_keeps_each_ups_in_one_group_and_drops_what_cant_be_right()
    {
        var a = new UpsProfile();
        var b = new UpsProfile();
        var settings = new AppSettings
        {
            Ups = [a, b],
            Power = new PowerSettings
            {
                Groups =
                [
                    new UpsGroup { Name = " One ", Upses = [a.Id, Guid.NewGuid()] },
                    new UpsGroup { Name = "Two", Upses = [a.Id, b.Id] },
                    new UpsGroup { Name = "Empty", Upses = [Guid.NewGuid()] },
                ],
                Schedules =
                [
                    new PowerSchedule { Hour = 30, Minute = -5, CountdownMinutes = 0, Days = [DayOfWeek.Friday, DayOfWeek.Monday, DayOfWeek.Friday] },
                    new PowerSchedule { Days = [] },
                ],
            },
        }.Normalize();

        Assert.Equal(["One", "Two"], settings.Power.Groups.Select(g => g.Name));
        Assert.Equal([a.Id], settings.Power.Groups[0].Upses);
        Assert.Equal([b.Id], settings.Power.Groups[1].Upses);
        var schedule = Assert.Single(settings.Power.Schedules);
        Assert.Equal((23, 0, 1), (schedule.Hour, schedule.Minute, schedule.CountdownMinutes));
        Assert.Equal([DayOfWeek.Monday, DayOfWeek.Friday], schedule.Days);
    }

    [Fact]
    public void Groups_and_schedules_survive_a_save()
    {
        var a = new UpsProfile();
        var settings = new AppSettings
        {
            Ups = [a],
            Power = new PowerSettings
            {
                Redundancy = PowerRedundancy.Groups,
                Groups = [new UpsGroup { Name = "G", Upses = [a.Id] }],
                Schedules = [new PowerSchedule { Action = PowerAction.Restart, Hour = 3, Minute = 15, Days = [DayOfWeek.Sunday] }],
            },
        };
        a.Action = PowerAction.Hibernate;

        var copy = SettingsStore.Clone(settings).Normalize();

        Assert.Equal(PowerRedundancy.Groups, copy.Power.Redundancy);
        Assert.Equal([a.Id], copy.Power.Groups.Single().Upses);
        Assert.Equal((PowerAction.Restart, 3, 15), (copy.Power.Schedules[0].Action, copy.Power.Schedules[0].Hour, copy.Power.Schedules[0].Minute));
        Assert.Equal(PowerAction.Hibernate, copy.Ups[0].Action);
    }
}
