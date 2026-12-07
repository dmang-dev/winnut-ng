using Microsoft.Extensions.Logging;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.Actions;

/// <summary>Runs one action for one event. Swappable for tests; the default runs programs, webhooks and email.</summary>
public delegate Task<ActionResult> ActionRunner(EventAction action, ActionContext context, CancellationToken cancellationToken);

/// <summary>
/// Turns engine events into action runs: picks the actions that listen for the event and its UPS, waits out their delay
/// (calling it off if the event clears first), honours test mode, and never runs one action twice at once. Failures are
/// reported, never thrown: an action must not get in the way of monitoring or the shutdown. Thread-safe.
/// </summary>
public sealed partial class ActionDispatcher : IDisposable
{
    private readonly Lock _sync = new();
    private readonly Func<bool> _testMode;
    private readonly Func<Guid, string> _upsId;
    private readonly ActionRunner _runner;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Dictionary<(Guid Action, Guid Ups, UpsEventKind Kind), CancellationTokenSource> _waiting = [];
    private readonly HashSet<Guid> _running = [];
    private readonly Func<UpsEvent, string> _describe;
    private List<EventAction> _actions = [];

    /// <param name="testMode">Whether test mode is on now.</param>
    /// <param name="upsId"><c>ups@host:port</c> for a profile id.</param>
    /// <param name="describe">The event as a sentence, for <c>{message}</c>. Defaults to <see cref="EventSentences.English"/>.</param>
    public ActionDispatcher(Func<bool> testMode, Func<Guid, string> upsId, ActionRunner runner, TimeProvider? time, ILogger log,
        Func<UpsEvent, string>? describe = null)
    {
        _testMode = testMode ?? throw new ArgumentNullException(nameof(testMode));
        _upsId = upsId ?? throw new ArgumentNullException(nameof(upsId));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _time = time ?? TimeProvider.System;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _describe = describe ?? EventSentences.English;
    }

    /// <summary>Every finished, refused, skipped or simulated run. Raised on a background thread.</summary>
    public event EventHandler<ActionNotice>? ActionReported;

    /// <summary>
    /// The runner for the real thing: programs (checked as SYSTEM needs when <paramref name="requireTrustedPrograms"/>),
    /// webhooks, email, Wake-on-LAN and SSH.
    /// </summary>
    public static ActionRunner DefaultRunner(bool requireTrustedPrograms, HttpClient? http = null, TimeProvider? time = null) =>
        (action, context, ct) => action.Type switch
        {
            EventActionType.Program => ProgramRunner.RunAsync(action.Program, context, requireTrustedPrograms, ct),
            EventActionType.Webhook => WebhookSender.SendAsync(action.Webhook, context, http ?? SharedHttp, time, ct),
            EventActionType.Email => EmailSender.SendAsync(action.Email, context, time, ct),
            EventActionType.WakeOnLan => WakeOnLanSender.SendAsync(action.WakeOnLan, ct),
            EventActionType.Ssh => SshRunner.RunAsync(action.Ssh, context, ct),
            _ => Task.FromResult(new ActionResult(ActionOutcome.Failed, $"{action.Type} actions aren't supported yet.")),
        };

    // One client for the process, as HttpClient is meant to be used. Headers may carry a UPS's non-ASCII name.
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        RequestHeaderEncodingSelector = (_, _) => System.Text.Encoding.UTF8,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan, // each try has its own
    };

    /// <summary>Replaces the actions. Runs already waiting carry on with the settings they started with.</summary>
    public void SetActions(IEnumerable<EventAction> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        lock (_sync)
        {
            _actions = [.. actions];
            var kept = _actions.Where(a => a.Enabled).Select(a => a.Id).ToHashSet();
            foreach (var key in _waiting.Keys.Where(k => !kept.Contains(k.Action)).ToList())
            {
                // Removed or turned off: don't run it later.
                _waiting.Remove(key, out var cts);
                cts?.Cancel();
            }
        }
    }

    public void OnEvent(UpsEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        List<EventAction> matching;
        lock (_sync)
        {
            foreach (var kind in Clears(e))
            {
                CallOff(e.ProfileId, kind);
            }

            // BeforeShutdown actions are run by the engine through RunBeforeShutdown, which it waits on.
            if (e.Cleared || e.Kind == UpsEventKind.BeforeShutdown || _stopping.IsCancellationRequested)
            {
                return;
            }

            matching = Matching(e);
        }

        foreach (var action in matching)
        {
            _ = ScheduleAsync(action, e);
        }
    }

    /// <summary>
    /// Starts the <see cref="UpsEventKind.BeforeShutdown"/> actions at once, ignoring any delay. Returns how many the
    /// power action should wait for (programs with "wait for it" that will really run) and a task that ends when they
    /// have finished, or after their time limit, never more than <see cref="MaxBeforeShutdownWait"/>.
    /// </summary>
    public (int Count, Task Done) RunBeforeShutdown(UpsEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        List<EventAction> matching;
        lock (_sync)
        {
            if (_stopping.IsCancellationRequested)
            {
                return (0, Task.CompletedTask);
            }

            matching = Matching(e);
        }

        var waits = new List<Task>();
        var testMode = _testMode();
        foreach (var action in matching)
        {
            var run = RunUnlessTestModeAsync(action, e);
            if (action is { Type: EventActionType.Program, Program.WaitForIt: true } && (!testMode || action.RunInTestMode))
            {
                var limit = TimeSpan.FromSeconds(Math.Min(action.Program.TimeLimitSeconds, MaxBeforeShutdownWait.TotalSeconds));
                waits.Add(run.WaitAsync(limit, _time));
            }
        }

        return (waits.Count, Task.WhenAll(waits).ContinueWith(_ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
    }

    /// <summary>The longest the power action waits for pre-shutdown programs, whatever their time limit.</summary>
    public static TimeSpan MaxBeforeShutdownWait { get; } = TimeSpan.FromMinutes(10);

    private List<EventAction> Matching(UpsEvent e) =>
        [.. _actions.Where(a => a.Enabled && a.Events.Contains(e.Kind) && (a.Ups.Count == 0 || a.Ups.Contains(e.ProfileId)))];

    /// <summary>Runs one action now with this event, ignoring its delay and test mode setting. For the Test button.</summary>
    public Task<ActionNotice> RunNowAsync(EventAction action, UpsEvent e, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(e);
        return RunAsync(action, e, isTest: true, cancellationToken);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            // Waiting runs don't outlive WinNUT-ng; running ones finish or hit their time limit.
            _stopping.Cancel();
            foreach (var cts in _waiting.Values)
            {
                cts.Cancel();
            }

            _waiting.Clear();
        }
    }

    /// <summary>The waiting runs an event calls off: its own kind when it clears, or the kinds it ends.</summary>
    private static UpsEventKind[] Clears(UpsEvent e) => e.Cleared
        ? [e.Kind]
        : e.Kind switch
        {
            UpsEventKind.OnLine => [UpsEventKind.OnBattery, UpsEventKind.LowBattery],

            // Power gone again before a "power is back" run's delay is up: mains isn't back for good yet.
            UpsEventKind.OnBattery => [UpsEventKind.OnLine],
            UpsEventKind.ConnectionRestored => [UpsEventKind.ConnectionLost],
            UpsEventKind.ShutdownCancelled => [UpsEventKind.ShutdownStarting],
            _ => [],
        };

    private void CallOff(Guid ups, UpsEventKind kind)
    {
        foreach (var key in _waiting.Keys.Where(k => k.Ups == ups && k.Kind == kind).ToList())
        {
            var action = _actions.FirstOrDefault(a => a.Id == key.Action);
            if (action is { CancelIfCleared: false })
            {
                continue;
            }

            _waiting.Remove(key, out var cts);
            cts?.Cancel();
            LogCalledOff(_log, action?.Title ?? key.Action.ToString(), kind);
        }
    }

    private async Task ScheduleAsync(EventAction action, UpsEvent e)
    {
        if (action.DelaySeconds > 0)
        {
            var key = (action.Id, e.ProfileId, e.Kind);
            CancellationTokenSource wait;
            lock (_sync)
            {
                if (_waiting.ContainsKey(key))
                {
                    return; // already waiting for the same event
                }

                wait = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                _waiting[key] = wait;
            }

            LogWaiting(_log, action.Title, e.Kind, e.UpsTitle, action.DelaySeconds);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(action.DelaySeconds), _time, wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                lock (_sync)
                {
                    if (_waiting.TryGetValue(key, out var current) && current == wait)
                    {
                        _waiting.Remove(key);
                    }
                }

                wait.Dispose();
            }
        }

        await RunUnlessTestModeAsync(action, e).ConfigureAwait(false);
    }

    private Task<ActionNotice> RunUnlessTestModeAsync(EventAction action, UpsEvent e)
    {
        var testMode = _testMode();
        if (testMode && !action.RunInTestMode)
        {
            LogSimulated(_log, action.Title, e.Kind, e.UpsTitle);
            return Task.FromResult(Report(new ActionNotice(action.Id, action.Title, e.Kind, e.UpsTitle, ActionOutcome.Simulated, ProfileId: e.ProfileId)));
        }

        return RunAsync(action, e, testMode, _stopping.Token);
    }

    private async Task<ActionNotice> RunAsync(EventAction action, UpsEvent e, bool isTest, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (!_running.Add(action.Id))
            {
                LogSkipped(_log, action.Title, e.Kind);
                return Report(new ActionNotice(action.Id, action.Title, e.Kind, e.UpsTitle, ActionOutcome.Skipped, ProfileId: e.ProfileId));
            }
        }

        ActionResult result;
        try
        {
            LogRunning(_log, action.Title, e.Kind, e.UpsTitle);
            result = await _runner(action, new ActionContext(e, _upsId(e.ProfileId), isTest, Describe(e)), cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // An action's failure is reported, never allowed into the engine.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            result = new ActionResult(ActionOutcome.Failed, ex.Message);
        }
        finally
        {
            lock (_sync)
            {
                _running.Remove(action.Id);
            }
        }

        switch (result.Outcome)
        {
            case ActionOutcome.Succeeded:
                LogSucceeded(_log, action.Title, result.Detail);
                break;
            case ActionOutcome.Refused:
                LogRefused(_log, action.Title, result.Detail);
                break;
            default:
                LogFailed(_log, action.Title, result.Detail);
                break;
        }

        return Report(new ActionNotice(action.Id, action.Title, e.Kind, e.UpsTitle, result.Outcome, result.Detail, e.ProfileId));
    }

    private string Describe(UpsEvent e)
    {
        try
        {
            return _describe(e);
        }
#pragma warning disable CA1031 // A translation problem must not stop the action; say it in English instead.
        catch (Exception)
#pragma warning restore CA1031
        {
            return EventSentences.English(e);
        }
    }

    private ActionNotice Report(ActionNotice notice)
    {
        ActionReported?.Invoke(this, notice);
        return notice;
    }

    [LoggerMessage(LogLevel.Information, "Action {Action}: {Event} on {Ups}; running in {Seconds} s unless it clears")]
    private static partial void LogWaiting(ILogger logger, string action, UpsEventKind @event, string ups, int seconds);

    [LoggerMessage(LogLevel.Information, "Action {Action} called off: {Event} cleared")]
    private static partial void LogCalledOff(ILogger logger, string action, UpsEventKind @event);

    [LoggerMessage(LogLevel.Warning, "Test mode: action {Action} would run now for {Event} on {Ups}")]
    private static partial void LogSimulated(ILogger logger, string action, UpsEventKind @event, string ups);

    [LoggerMessage(LogLevel.Information, "Action {Action}: running for {Event} on {Ups}")]
    private static partial void LogRunning(ILogger logger, string action, UpsEventKind @event, string ups);

    [LoggerMessage(LogLevel.Warning, "Action {Action} skipped for {Event}: the previous run hasn't finished")]
    private static partial void LogSkipped(ILogger logger, string action, UpsEventKind @event);

    [LoggerMessage(LogLevel.Information, "Action {Action}: {Detail}")]
    private static partial void LogSucceeded(ILogger logger, string action, string? detail);

    [LoggerMessage(LogLevel.Warning, "Action {Action} failed: {Detail}")]
    private static partial void LogFailed(ILogger logger, string action, string? detail);

    [LoggerMessage(LogLevel.Error, "Action {Action} refused: {Detail}")]
    private static partial void LogRefused(ILogger logger, string action, string? detail);
}
