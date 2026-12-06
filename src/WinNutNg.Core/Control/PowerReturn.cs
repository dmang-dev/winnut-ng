using System.Globalization;
using WinNutNg.Core.Platform;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.Control;

/// <summary>What became of asking one UPS to turn its output off and on again when mains returns.</summary>
/// <param name="Requested">The UPS accepted <c>shutdown.return</c>.</param>
/// <param name="DelaySeconds">The delay before the output goes off: the one set, or the UPS's own when it can't be set.</param>
/// <param name="Problem">Why it wasn't asked, as an English sentence; null when it was.</param>
public sealed record PowerReturnResult(bool Requested, int? DelaySeconds, string? Problem);

/// <summary>
/// Starting this computer again after an outage (upstream discussion #95). A computer that shut down while its UPS kept
/// it powered never sees the power go, so the firmware's "restore on AC power" never fires. As the last step before
/// shutting down, the UPS is asked to turn its output off after a delay and on again once mains is back.
/// </summary>
public static class PowerReturn
{
    public const string Command = "shutdown.return";

    public const string DelayVariable = "ups.delay.shutdown";

    /// <summary>What upsd.users must grant the stored login.</summary>
    public const string Permission = "instcmds = shutdown.return";

    /// <summary>What upsd.users must grant to set the delay.</summary>
    public const string DelayPermission = "actions = SET";

    /// <summary>The longest the requests may hold up the power action, whatever the NUT servers do.</summary>
    public static TimeSpan TimeLimit { get; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Whether to ask for this countdown: a power problem (not a schedule), and an action after which the computer is off
    /// and loses nothing when the power goes, so not sleep.
    /// </summary>
    public static bool Suits(PendingShutdown pending, PowerAction action)
    {
        ArgumentNullException.ThrowIfNull(pending);
        return !pending.IsScheduled && action is PowerAction.Shutdown or PowerAction.Hibernate;
    }

    /// <summary>
    /// The UPSes to ask: every one that powers this computer and has it turned on, not only the one behind the
    /// countdown, since power from any of them would keep the computer from seeing mains come back.
    /// </summary>
    public static IReadOnlyList<UpsProfile> Upses(IEnumerable<UpsProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        return [.. profiles.Where(p => p.ReturnAfterShutdown && p.PowersThisComputer)];
    }

    /// <summary>
    /// Sets the UPS's delay to the profile's, unless it is already that, then sends <c>shutdown.return</c> with the stored
    /// login. Where the delay can't be set, goes ahead only if the UPS's own delay (from <paramref name="variables"/>) is
    /// at least as long, so the power never goes before this computer is off.
    /// </summary>
    public static async Task<PowerReturnResult> RequestAsync(UpsProfile profile, IReadOnlyDictionary<string, string>? variables,
        TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.Username))
        {
            return new(false, null, $"no login is stored for this UPS. It needs one with \"{Permission}\" in upsd.users.");
        }

        var wanted = profile.ReturnDelaySeconds;
        int? current = variables?.TryGetValue(DelayVariable, out var text) == true
            && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
        var delay = wanted;
        if (current != wanted)
        {
            var set = await UpsControl.SetVariableAsync(profile, DelayVariable, wanted.ToString(CultureInfo.InvariantCulture), null, time,
                cancellationToken).ConfigureAwait(false);
            if (set.Outcome == ControlOutcome.Failed)
            {
                if (current is not { } own || own < wanted)
                {
                    var why = set.Problem is ControlProblem.NotSupported or ControlProblem.ReadOnly
                        ? "the UPS doesn't let it be changed."
                        : UpsControl.Explain(set, DelayPermission);
                    return new(false, current, current is { } c
                        ? $"its delay ({DelayVariable}) is {c} s and couldn't be set to {wanted} s: {why}"
                        : $"its delay ({DelayVariable}) couldn't be set to {wanted} s, and the UPS doesn't report its own: {why}");
                }

                delay = own;
            }
        }

        var run = await UpsControl.RunCommandAsync(profile, Command, null, null, time, cancellationToken).ConfigureAwait(false);
        return run.Outcome == ControlOutcome.Failed
            ? new(false, delay, UpsControl.Explain(run, Permission))
            : new(true, delay, null);
    }
}
