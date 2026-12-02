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
    /// <summary>Test mode (or a debug build under the debugger): the action was only logged.</summary>
    Simulated,

    /// <summary>The action is being carried out now.</summary>
    Executing,

    /// <summary>Carrying out the action failed; <see cref="PowerActionNotice.Error"/> says why.</summary>
    Failed,
}

public sealed record PowerActionNotice(PendingShutdown Pending, PowerAction Action, PowerActionOutcome Outcome, string? Error = null);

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

    Task StartMonitorAsync(Guid profileId);

    Task StopMonitorAsync(Guid profileId);

    Task ReconnectAsync(Guid profileId);

    Task<bool> ExtendAsync();

    Task<bool> CancelCountdownAsync();

    Task ExecuteNowAsync();

    Task<IReadOnlyDictionary<string, string>> GetDescriptionsAsync(Guid profileId, IReadOnlyCollection<string> variables,
        CancellationToken cancellationToken = default);
}
