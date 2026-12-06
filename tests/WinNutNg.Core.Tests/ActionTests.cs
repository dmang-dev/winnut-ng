using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.Tests;

public sealed class ActionDispatcherTests : IDisposable
{
    private static readonly Guid Office = Guid.NewGuid();
    private static readonly Guid Lab = Guid.NewGuid();

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T12:00:00Z", CultureInfo.InvariantCulture));
    private readonly ConcurrentQueue<(EventAction Action, ActionContext Context)> _runs = new();
    private readonly ConcurrentQueue<ActionNotice> _notices = new();
    private readonly ActionDispatcher _sut;
    private bool _testMode;
    private Func<EventAction, Task<ActionResult>> _result = _ => Task.FromResult(new ActionResult(ActionOutcome.Succeeded));

    public ActionDispatcherTests()
    {
        _sut = new ActionDispatcher(() => _testMode, id => id == Office ? "ups@nas:3493" : "lab@nas:3493",
            (action, context, _) =>
            {
                _runs.Enqueue((action, context));
                return _result(action);
            },
            _time, NullLogger.Instance);
        _sut.ActionReported += (_, n) => _notices.Enqueue(n);
    }

    public void Dispose() => _sut.Dispose();

    private static EventAction Action(UpsEventKind kind, int delay = 0, EventActionType type = EventActionType.Program) => new()
    {
        Name = $"{kind} after {delay}",
        Type = type,
        Events = [kind],
        DelaySeconds = delay,
        RunInTestMode = EventAction.DefaultRunInTestMode(type),
    };

    private UpsEvent Event(UpsEventKind kind, Guid? ups = null, bool cleared = false) =>
        new(kind, ups ?? Office, ups == Lab ? "Lab" : "Office", _time.GetUtcNow(), Cleared: cleared);

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    // Gives fire-and-forget work a chance to run, to show that it didn't.
    private static Task Settle() => Task.Delay(100);

    [Fact]
    public async Task Runs_the_actions_for_the_event_and_ups()
    {
        var any = Action(UpsEventKind.OnBattery);
        var labOnly = Action(UpsEventKind.OnBattery);
        labOnly.Ups = [Lab];
        var other = Action(UpsEventKind.LowBattery);
        var off = Action(UpsEventKind.OnBattery);
        off.Enabled = false;
        _sut.SetActions([any, labOnly, other, off]);

        _sut.OnEvent(Event(UpsEventKind.OnBattery));

        await Until(() => _notices.Count == 1);
        await Settle();
        var (action, context) = Assert.Single(_runs);
        Assert.Same(any, action);
        Assert.Equal("ups@nas:3493", context.UpsId);
        Assert.False(context.IsTest);
        var notice = Assert.Single(_notices);
        Assert.Equal((any.Id, ActionOutcome.Succeeded, UpsEventKind.OnBattery, "Office"), (notice.ActionId, notice.Outcome, notice.Event, notice.UpsTitle));
    }

    [Fact]
    public async Task Waits_out_the_delay()
    {
        _sut.SetActions([Action(UpsEventKind.OnBattery, delay: 120)]);
        _sut.OnEvent(Event(UpsEventKind.OnBattery));
        _sut.OnEvent(Event(UpsEventKind.OnBattery)); // already waiting: not a second run

        _time.Advance(TimeSpan.FromSeconds(119));
        await Settle();
        Assert.Empty(_runs);

        _time.Advance(TimeSpan.FromSeconds(1));
        await Until(() => _runs.Count == 1);
        await Settle();
        Assert.Single(_runs);
    }

    [Theory]
    [InlineData(UpsEventKind.OnBattery, UpsEventKind.OnLine, false)]
    [InlineData(UpsEventKind.LowBattery, UpsEventKind.OnLine, false)]
    [InlineData(UpsEventKind.LowBattery, UpsEventKind.LowBattery, true)]
    [InlineData(UpsEventKind.ConnectionLost, UpsEventKind.ConnectionRestored, false)]
    [InlineData(UpsEventKind.ShutdownStarting, UpsEventKind.ShutdownCancelled, false)]
    [InlineData(UpsEventKind.OnLine, UpsEventKind.OnBattery, false)]
    public async Task Waiting_run_is_called_off_when_the_event_clears(UpsEventKind kind, UpsEventKind clearedBy, bool flagGone)
    {
        _sut.SetActions([Action(kind, delay: 60)]);
        _sut.OnEvent(Event(kind));
        _sut.OnEvent(Event(clearedBy, cleared: flagGone));
        _sut.OnEvent(Event(kind, Lab)); // another UPS: its own wait, not called off

        _time.Advance(TimeSpan.FromSeconds(60));
        await Until(() => _runs.Count == 1);
        await Settle();
        Assert.Equal("Lab", Assert.Single(_runs).Context.Event.UpsTitle);
    }

    [Fact]
    public async Task Runs_anyway_when_told_not_to_call_off()
    {
        var action = Action(UpsEventKind.OnBattery, delay: 60);
        action.CancelIfCleared = false;
        _sut.SetActions([action]);
        _sut.OnEvent(Event(UpsEventKind.OnBattery));
        _sut.OnEvent(Event(UpsEventKind.OnLine));

        _time.Advance(TimeSpan.FromSeconds(60));
        await Until(() => _runs.Count == 1);
    }

    [Fact]
    public async Task Removing_an_action_drops_its_waiting_run()
    {
        _sut.SetActions([Action(UpsEventKind.OnBattery, delay: 60)]);
        _sut.OnEvent(Event(UpsEventKind.OnBattery));
        _sut.SetActions([]);

        _time.Advance(TimeSpan.FromSeconds(60));
        await Settle();
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task Test_mode_only_logs_programs_but_sends_messages()
    {
        _testMode = true;
        var program = Action(UpsEventKind.OnBattery);
        var webhook = Action(UpsEventKind.OnBattery, type: EventActionType.Webhook);
        _sut.SetActions([program, webhook]);

        _sut.OnEvent(Event(UpsEventKind.OnBattery));

        await Until(() => _notices.Count == 2);
        var (action, context) = Assert.Single(_runs);
        Assert.Same(webhook, action);
        Assert.True(context.IsTest);
        Assert.Contains(_notices, n => n.ActionId == program.Id && n.Outcome == ActionOutcome.Simulated);
    }

    [Fact]
    public async Task Runs_one_at_a_time_and_reports_failures()
    {
        var release = new TaskCompletionSource<ActionResult>();
        _result = _ => release.Task;
        var action = Action(UpsEventKind.ReplaceBattery);
        _sut.SetActions([action]);

        _sut.OnEvent(Event(UpsEventKind.ReplaceBattery));
        await Until(() => _runs.Count == 1);
        _sut.OnEvent(Event(UpsEventKind.ReplaceBattery, Lab));
        await Until(() => _notices.Any(n => n.Outcome == ActionOutcome.Skipped));

        release.SetResult(new ActionResult(ActionOutcome.Failed, "exit code 2"));
        await Until(() => _notices.Any(n => n.Outcome == ActionOutcome.Failed));
        Assert.Equal("exit code 2", _notices.Single(n => n.Outcome == ActionOutcome.Failed).Detail);

        _result = _ => throw new InvalidOperationException("boom");
        _sut.OnEvent(Event(UpsEventKind.ReplaceBattery));
        await Until(() => _notices.Any(n => n.Detail == "boom"));
    }

    [Fact]
    public async Task Before_shutdown_waits_only_for_programs_that_ask_and_ignores_delays()
    {
        var finish = new TaskCompletionSource<ActionResult>();
        var waited = Action(UpsEventKind.BeforeShutdown, delay: 300);
        var notWaited = Action(UpsEventKind.BeforeShutdown);
        notWaited.Program.WaitForIt = false;
        var webhook = Action(UpsEventKind.BeforeShutdown, type: EventActionType.Webhook);
        _result = a => a == waited ? finish.Task : Task.FromResult(new ActionResult(ActionOutcome.Succeeded));
        _sut.SetActions([waited, notWaited, webhook]);

        var e = Event(UpsEventKind.BeforeShutdown);
        _sut.OnEvent(e); // the engine's ordinary event: not how these run
        await Settle();
        Assert.Empty(_runs);

        var (count, done) = _sut.RunBeforeShutdown(e);

        Assert.Equal(1, count);
        await Until(() => _runs.Count == 3);
        Assert.False(done.IsCompleted);
        finish.SetResult(new ActionResult(ActionOutcome.Failed, "exit code 1"));
        await done.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Before_shutdown_wait_ends_at_the_time_limit()
    {
        var hung = Action(UpsEventKind.BeforeShutdown);
        hung.Program.TimeLimitSeconds = 60;
        _result = _ => new TaskCompletionSource<ActionResult>().Task; // never finishes
        _sut.SetActions([hung]);

        var (count, done) = _sut.RunBeforeShutdown(Event(UpsEventKind.BeforeShutdown));
        Assert.Equal(1, count);
        await Until(() => _runs.Count == 1);

        _time.Advance(TimeSpan.FromSeconds(59));
        await Settle();
        Assert.False(done.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(1));
        await done.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Before_shutdown_in_test_mode_waits_for_nothing_that_only_logs()
    {
        _testMode = true;
        _sut.SetActions([Action(UpsEventKind.BeforeShutdown)]);

        var (count, done) = _sut.RunBeforeShutdown(Event(UpsEventKind.BeforeShutdown));

        Assert.Equal(0, count);
        Assert.True(done.IsCompleted);
        await Until(() => _notices.Any(n => n.Outcome == ActionOutcome.Simulated));
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task Test_button_runs_at_once_and_says_it_is_a_test()
    {
        var action = Action(UpsEventKind.OnBattery, delay: 600);
        var notice = await _sut.RunNowAsync(action, Event(UpsEventKind.Test));

        Assert.Equal(ActionOutcome.Succeeded, notice.Outcome);
        Assert.True(Assert.Single(_runs).Context.IsTest);
    }
}

public sealed class ProgramRunnerTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "winnutng-tests", Guid.NewGuid().ToString("N"));

    public ProgramRunnerTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Script(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static ActionContext Context(bool test = false)
    {
        var snapshot = ShutdownPolicyTests.Snap("OB DISCHRG", 64.5, 1234);
        return new ActionContext(new UpsEvent(UpsEventKind.OnBattery, Guid.NewGuid(), "Office UPS", DateTimeOffset.Parse("2026-12-01T12:00:00Z",
            CultureInfo.InvariantCulture), snapshot), "ups@nas:3493", test);
    }

    [Fact]
    public async Task Batch_file_gets_the_event_and_its_arguments()
    {
        var path = Script("notify me.cmd", "@echo %WINNUTNG_EVENT%#%WINNUTNG_UPS%#%WINNUTNG_UPS_ID%#%WINNUTNG_STATUS%#%WINNUTNG_CHARGE%#%WINNUTNG_RUNTIME%#%WINNUTNG_TIME%#%WINNUTNG_TEST%#%1#%2\r\n");

        var result = await ProgramRunner.RunAsync(new ProgramActionSettings { Path = path, Arguments = "first \"second arg\"" }, Context(test: true),
            requireTrusted: false);

        Assert.True(result.Outcome == ActionOutcome.Succeeded, result.Detail);
        Assert.Contains("OnBattery#Office UPS#ups@nas:3493#OB DISCHRG#64.5#1234#2026-12-01T12:00:00Z#1#first#\"second arg\"", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PowerShell_script_runs_without_a_profile()
    {
        var path = Script("notify.ps1", "Write-Output \"charge=$env:WINNUTNG_CHARGE args=$($args -join ',')\"\r\nexit 0\r\n");

        var result = await ProgramRunner.RunAsync(new ProgramActionSettings { Path = path, Arguments = "a b" }, Context(), requireTrusted: false);

        Assert.True(result.Outcome == ActionOutcome.Succeeded, result.Detail);
        Assert.Contains("charge=64.5 args=a,b", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exit_code_and_time_limit_are_failures()
    {
        var failing = await ProgramRunner.RunAsync(new ProgramActionSettings { Path = Script("fail.cmd", "@echo oops\r\n@exit /b 3\r\n") }, Context(),
            requireTrusted: false);
        Assert.Equal(ActionOutcome.Failed, failing.Outcome);
        Assert.StartsWith("fail.cmd exited with code 3. Output:\noops", failing.Detail, StringComparison.Ordinal);

        var slow = await ProgramRunner.RunAsync(
            new ProgramActionSettings { Path = Script("slow.cmd", "@ping -n 30 127.0.0.1 >nul\r\n"), TimeLimitSeconds = 1 }, Context(), requireTrusted: false);
        Assert.Equal(ActionOutcome.Failed, slow.Outcome);
        Assert.Contains("time limit of 1 s", slow.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("notify.cmd", "isn't a full path")]
    [InlineData(@"C:\does\not\exist.exe", "doesn't exist")]
    [InlineData("", "No program")]
    public async Task Bad_paths_fail_without_running_anything(string path, string reason)
    {
        var result = await ProgramRunner.RunAsync(new ProgramActionSettings { Path = path }, Context(), requireTrusted: false);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Contains(reason, result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Service_refuses_a_program_a_user_can_change()
    {
        // Made by this (non-admin, unelevated) test run, so owned and writable by a user.
        var path = Script("user.cmd", "@echo should not run\r\n");
        Assert.NotNull(TrustedFile.Check(path));

        var result = await ProgramRunner.RunAsync(new ProgramActionSettings { Path = path }, Context(), requireTrusted: true);

        Assert.Equal(ActionOutcome.Refused, result.Outcome);
        Assert.Contains("administrators", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void System_programs_are_trusted()
    {
        Assert.Null(TrustedFile.Check(Path.Combine(Environment.SystemDirectory, "cmd.exe")));
        Assert.Null(TrustedFile.Check(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe")));

        // Installed under Program Files: owned by TrustedInstaller or Administrators, read-only for users.
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"dotnet\dotnet.exe");
        if (File.Exists(dotnet))
        {
            Assert.Null(TrustedFile.Check(dotnet));
        }
    }
}
