using WinNutNg.Core.Actions;
using WinNutNg.Core.Control;
using WinNutNg.Core.History;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.Engine;

/// <summary>What the UI needs to know about one monitored UPS at one moment. Immutable.</summary>
public sealed record UpsInfo(
    UpsProfile Profile,
    MonitorState State,
    UpsSnapshot? Snapshot,
    string? LastError,
    string? ServerVersionShort,
    bool IsEncrypted,
    bool IsLoggedIn)
{
    public static UpsInfo Of(UpsMonitor monitor, UpsSnapshot? snapshot = null)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        return new(monitor.Profile, monitor.State, snapshot ?? monitor.Latest, monitor.LastError, monitor.ServerVersionShort,
            monitor.IsEncrypted, monitor.IsLoggedIn);
    }
}

public enum PowerActionOutcome
{
    /// <summary>The countdown has ended; waiting for pre-shutdown programs before the action. One of the others follows.</summary>
    Preparing,

    /// <summary>Test mode (or a debug build under the debugger): the action was only logged.</summary>
    Simulated,

    /// <summary>The action is being carried out now.</summary>
    Executing,

    /// <summary>Carrying out the action failed; <see cref="PowerActionNotice.Error"/> says why.</summary>
    Failed,

    /// <summary>
    /// <see cref="PowerActionNotice.Action"/> (sleep or hibernate) isn't available on this computer, or failed (then
    /// <see cref="PowerActionNotice.Error"/> says why), so the computer is shutting down instead.
    /// </summary>
    ShuttingDownInstead,
}

public sealed record PowerActionNotice(PendingShutdown Pending, PowerAction Action, PowerActionOutcome Outcome, string? Error = null);

/// <summary>
/// Something happened to a UPS: a power event, the connection, or the shutdown countdown. The same stream feeds the
/// Activity list, the outage history and event actions.
/// </summary>
/// <param name="Snapshot">The reading the event came from, or the latest one.</param>
/// <param name="Detail">For a lost connection the error, for the countdown its trigger or why it was cancelled.</param>
/// <param name="Cleared">The condition named by <paramref name="Kind"/> ended (its status flag went away).</param>
public sealed record UpsEvent(
    UpsEventKind Kind,
    Guid ProfileId,
    string UpsTitle,
    DateTimeOffset Time,
    UpsSnapshot? Snapshot = null,
    string? Detail = null,
    bool Cleared = false);

/// <summary>
/// The monitors, the shutdown decision and the power action, as the UI sees them. <see cref="MonitoringEngine"/> runs
/// them in this process (tray mode); <c>Remote.EngineClient</c> talks to the Windows service that runs them.
/// Events arrive on background threads.
/// </summary>
public interface IUpsEngine : IAsyncDisposable
{
    IReadOnlyList<UpsInfo> Upses { get; }

    PowerSettings Power { get; }

    PendingShutdown? Pending { get; }

    /// <summary>A UPS's state or data changed.</summary>
    event EventHandler<UpsInfo>? UpsChanged;

    /// <summary>The set of UPSes or the power settings changed; re-read <see cref="Upses"/> and <see cref="Power"/>.</summary>
    event EventHandler? Reconfigured;

    event EventHandler<PendingShutdown>? CountdownStarted;

    event EventHandler<PendingShutdown>? CountdownChanged;

    event EventHandler<ShutdownCancellation>? CountdownCancelled;

    event EventHandler<PowerActionNotice>? PowerActionReported;

    /// <summary>A power, connection or countdown event, in the order they happened.</summary>
    event EventHandler<UpsEvent>? EventRaised;

    /// <summary>An event action ran, failed, was refused, skipped or only logged in test mode.</summary>
    event EventHandler<ActionNotice>? ActionReported;

    Task StartMonitorAsync(Guid profileId);

    Task StopMonitorAsync(Guid profileId);

    Task ReconnectAsync(Guid profileId);

    Task<bool> ExtendAsync();

    Task<bool> CancelCountdownAsync();

    Task ExecuteNowAsync();

    Task<IReadOnlyDictionary<string, string>> GetDescriptionsAsync(Guid profileId, IReadOnlyCollection<string> variables,
        CancellationToken cancellationToken = default);

    /// <summary>The UPS's instant commands, common ones first. Throws if the server can't be reached.</summary>
    Task<IReadOnlyList<UpsCommandInfo>> ListCommandsAsync(Guid profileId, CancellationToken cancellationToken = default);

    /// <summary>The variables the UPS lets clients change. Throws if the server can't be reached.</summary>
    Task<IReadOnlyList<WritableVariable>> ListWritableAsync(Guid profileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs an instant command with <paramref name="login"/>, or the login stored with the UPS. In service mode only an
    /// administrator may use the stored login.
    /// </summary>
    Task<ControlResult> RunCommandAsync(Guid profileId, string command, string? value, ControlLogin? login,
        CancellationToken cancellationToken = default);

    /// <summary>Changes a writable variable, like <see cref="RunCommandAsync"/>.</summary>
    Task<ControlResult> SetVariableAsync(Guid profileId, string variable, string value, ControlLogin? login,
        CancellationToken cancellationToken = default);

    /// <summary>Outages that started in the range (finished ones oldest first, then any still going).</summary>
    Task<IReadOnlyList<OutageRecord>> GetHistoryAsync(DateTimeOffset? since = null, DateTimeOffset? until = null,
        CancellationToken cancellationToken = default);

    /// <summary>The event log in the range, oldest first.</summary>
    Task<IReadOnlyList<EventRecord>> GetEventsAsync(DateTimeOffset? since = null, DateTimeOffset? until = null,
        CancellationToken cancellationToken = default);

    /// <summary>Chart samples of one UPS in the range, in at most about <paramref name="maxPoints"/> buckets.</summary>
    Task<SampleSeries> GetSamplesAsync(Guid profileId, DateTimeOffset since, DateTimeOffset until, int maxPoints,
        CancellationToken cancellationToken = default);

    /// <summary>The energy each UPS delivered per local day since <paramref name="since"/>, oldest first.</summary>
    Task<IReadOnlyList<EnergyDay>> GetEnergyAsync(DateOnly since, CancellationToken cancellationToken = default);

    /// <summary>
    /// Everything counted for a UPS so far, in watt-hours, for MQTT and Prometheus, which run beside the engine. Null
    /// before the first count, and always null over the service pipe.
    /// </summary>
    double? EnergyTotal(Guid profileId);
}
