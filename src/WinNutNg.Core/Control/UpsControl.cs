using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Nut;

namespace WinNutNg.Core.Control;

/// <summary>A NUT login typed in for commands and changes, instead of the one stored with the UPS.</summary>
public sealed record ControlLogin(string Username, string? Password);

/// <summary>Why a command needs a second confirmation.</summary>
public enum CommandRisk
{
    None,

    /// <summary>It runs the UPS on battery for a long time, such as a calibration or a deep battery test.</summary>
    DrainsBattery,

    /// <summary>It turns off the power to what is plugged into the UPS, now or after a delay.</summary>
    CutsPower,
}

/// <summary>An instant command a UPS offers, from <c>LIST CMD</c> and <c>GET CMDDESC</c>.</summary>
/// <param name="TakesDelay">The command takes an optional number of seconds, such as <c>load.off.delay</c>.</param>
/// <param name="IsCommon">One of the commands most people want, listed first.</param>
public sealed record UpsCommandInfo(string Name, string? Description, CommandRisk Risk, bool TakesDelay, bool IsCommon);

/// <summary>A variable the UPS lets clients change, with what it accepts.</summary>
public sealed record WritableVariable(
    string Name,
    string Value,
    string? Description,
    VariableKind Kind,
    int? MaxLength,
    IReadOnlyList<string> Choices,
    IReadOnlyList<ValueRange> Ranges);

public enum ControlOutcome
{
    /// <summary>The UPS carried it out (upsd tracked it to the end).</summary>
    Succeeded,

    /// <summary>upsd accepted it and passed it on, but can't say whether the UPS carried it out.</summary>
    Sent,

    Failed,
}

/// <summary>Why a command or change failed, so the app can say what to do about it.</summary>
public enum ControlProblem
{
    None,

    /// <summary>upsd wants a login first: none is stored with the UPS, or its password can't be read here.</summary>
    LoginNeeded,

    /// <summary>
    /// upsd refused the login: the username or password is wrong, or upsd.users doesn't grant it the command
    /// (<c>instcmds</c>) or changes (<c>actions = SET</c>). upsd doesn't say which.
    /// </summary>
    NotPermitted,

    /// <summary>In service mode, only an administrator may use the login stored in the service.</summary>
    AdministratorNeeded,

    /// <summary>The UPS doesn't offer this command or variable (any more).</summary>
    NotSupported,

    /// <summary>The variable can't be changed.</summary>
    ReadOnly,

    /// <summary>The value isn't one the variable accepts.</summary>
    InvalidValue,

    /// <summary>upsd couldn't pass it on to the UPS driver, or the driver has lost the UPS.</summary>
    DriverFailed,

    /// <summary>The UPS driver reports that the UPS didn't carry it out.</summary>
    UpsFailed,

    /// <summary>The NUT server couldn't be reached; <see cref="ControlResult.Detail"/> says why.</summary>
    Unreachable,

    /// <summary>Something else; <see cref="ControlResult.Detail"/> has upsd's answer.</summary>
    Other,
}

/// <summary>Why a value won't do, found before it is sent.</summary>
public enum ValueProblem
{
    None,
    NotANumber,
    OutOfRange,
    TooLong,
    NotAChoice,
}

/// <param name="Detail">upsd's answer or the connection error, in English, for the log and for problems without a sentence of their own.</param>
public sealed record ControlResult(ControlOutcome Outcome, ControlProblem Problem = ControlProblem.None, string? Detail = null)
{
    public static ControlResult Failed(ControlProblem problem, string? detail = null) => new(ControlOutcome.Failed, problem, detail);
}

/// <summary>
/// Instant commands and writable variables, each over a short connection of its own, so the monitoring connection is
/// never held up and a typed-in login doesn't replace the stored one.
/// </summary>
public static partial class UpsControl
{
    /// <summary>How long to wait for the UPS to report back on a tracked command or change.</summary>
    public static TimeSpan TrackingTimeout { get; set; } = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan TrackingPoll = TimeSpan.FromMilliseconds(400);

    /// <summary>The commands most people want, in the order they are listed.</summary>
    private static readonly string[] Common =
    [
        "test.battery.start.quick", "test.battery.start.deep", "test.battery.start", "test.battery.stop",
        "beeper.mute", "beeper.enable", "beeper.disable", "beeper.toggle", "beeper.on", "beeper.off",
        "test.panel.start", "test.panel.stop", "calibrate.start", "calibrate.stop",
    ];

    /// <summary>Turns the power off: load.off and outlet.N.load.off (with or without .delay), load.cycle, and every shutdown.* but shutdown.stop.</summary>
    [GeneratedRegex(@"^(outlet\.\d+\.)?(load\.(off|cycle)(\..*)?|shutdown\.(?!stop$).+)$", RegexOptions.CultureInvariant)]
    private static partial Regex CutsPowerPattern();

    public static CommandRisk RiskOf(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return CutsPowerPattern().IsMatch(command) ? CommandRisk.CutsPower
            : command is "calibrate.start" or "test.battery.start.deep" ? CommandRisk.DrainsBattery
            : CommandRisk.None;
    }

    /// <summary>Common commands first, in <see cref="Common"/> order, then the rest by name.</summary>
    public static IReadOnlyList<UpsCommandInfo> Describe(IEnumerable<(string Name, string? Description)> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        return commands
            .Select(c => new UpsCommandInfo(c.Name, c.Description, RiskOf(c.Name), c.Name.EndsWith(".delay", StringComparison.Ordinal),
                Array.IndexOf(Common, c.Name) >= 0))
            .OrderBy(c => c.IsCommon ? Array.IndexOf(Common, c.Name) : int.MaxValue)
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The UPS's instant commands. Needs no login.</summary>
    public static async Task<IReadOnlyList<UpsCommandInfo>> ListCommandsAsync(UpsProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        await using var client = await NutClient.ConnectAsync(profile.ToClientOptions(), cancellationToken).ConfigureAwait(false);
        var commands = await client.ListCommandsAsync(profile.UpsName, cancellationToken).ConfigureAwait(false);
        var described = new List<(string, string?)>();
        foreach (var command in commands)
        {
            described.Add((command.Name, await DescriptionAsync(() => client.GetCommandDescriptionAsync(profile.UpsName, command.Name, cancellationToken))
                .ConfigureAwait(false)));
        }

        return Describe(described);
    }

    /// <summary>The variables the UPS lets clients change, with their types, choices and ranges. Needs no login.</summary>
    public static async Task<IReadOnlyList<WritableVariable>> ListWritableAsync(UpsProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        await using var client = await NutClient.ConnectAsync(profile.ToClientOptions(), cancellationToken).ConfigureAwait(false);
        var writable = await client.ListWritableVariablesAsync(profile.UpsName, cancellationToken).ConfigureAwait(false);
        var result = new List<WritableVariable>();
        foreach (var (name, value) in writable.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            VariableType type;
            try
            {
                type = await client.GetVariableTypeAsync(profile.UpsName, name, cancellationToken).ConfigureAwait(false);
            }
            catch (NutException ex) when (ex.Code != NutErrorCode.ProtocolViolation)
            {
                // Very old servers have no GET TYPE: offer a plain text box.
                type = new VariableType(true, VariableKind.Text);
            }

            IReadOnlyList<string> choices = type.Kind == VariableKind.Choice
                ? await ListOrEmptyAsync(() => client.ListEnumAsync(profile.UpsName, name, cancellationToken)).ConfigureAwait(false)
                : [];
            IReadOnlyList<ValueRange> ranges = type.Kind == VariableKind.Range
                ? await ListOrEmptyAsync(() => client.ListRangesAsync(profile.UpsName, name, cancellationToken)).ConfigureAwait(false)
                : [];
            var description = await DescriptionAsync(() => client.GetVariableDescriptionAsync(profile.UpsName, name, cancellationToken))
                .ConfigureAwait(false);
            result.Add(new WritableVariable(name, value, description, type.Kind, type.MaxLength, choices, ranges));
        }

        return result;
    }

    /// <summary>
    /// Runs an instant command with <paramref name="login"/>, or else the login stored with the UPS, and waits for the
    /// UPS to report back where upsd can track it.
    /// </summary>
    public static Task<ControlResult> RunCommandAsync(UpsProfile profile, string command, string? value, ControlLogin? login,
        TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        return SendAsync(profile, login, time, (client, ct) => client.RunCommandAsync(profile.UpsName, command,
            string.IsNullOrWhiteSpace(value) ? null : value.Trim(), ct), cancellationToken);
    }

    /// <summary>Changes a writable variable, like <see cref="RunCommandAsync"/>.</summary>
    public static Task<ControlResult> SetVariableAsync(UpsProfile profile, string variable, string value, ControlLogin? login,
        TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(variable);
        ArgumentNullException.ThrowIfNull(value);
        return SendAsync(profile, login, time, (client, ct) => client.SetVariableAsync(profile.UpsName, variable, value, ct), cancellationToken);
    }

    /// <summary>What upsd.users must grant for a scheduled battery test.</summary>
    public const string BatteryTestPermission = "instcmds = test.battery.start.quick";

    /// <summary>
    /// Starts a quick battery test with the login stored with the UPS, or the plain battery test where the UPS has no
    /// quick one.
    /// </summary>
    public static async Task<ControlResult> RunBatteryTestAsync(UpsProfile profile, TimeProvider? time = null,
        CancellationToken cancellationToken = default)
    {
        var result = await RunCommandAsync(profile, "test.battery.start.quick", null, null, time, cancellationToken).ConfigureAwait(false);
        return result.Problem == ControlProblem.NotSupported
            ? await RunCommandAsync(profile, "test.battery.start", null, null, time, cancellationToken).ConfigureAwait(false)
            : result;
    }

    /// <summary>Why it failed, as an English sentence for the log, event actions and the Activity list.</summary>
    public static string Explain(ControlResult result, string permission)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Problem switch
        {
            ControlProblem.LoginNeeded => $"the NUT server wants a login with \"{permission}\" in upsd.users. Set one for this UPS in Settings.",
            ControlProblem.NotPermitted => $"the NUT server refused the login: the password is wrong, or the user has no \"{permission}\" in upsd.users.",
            ControlProblem.NotSupported => "the UPS doesn't offer it.",
            ControlProblem.DriverFailed => $"the NUT server couldn't pass it on to the UPS ({result.Detail}).",
            ControlProblem.UpsFailed => "the UPS reports that it didn't do it.",
            _ => result.Detail ?? result.Problem.ToString(),
        };
    }

    /// <summary>Whether <paramref name="value"/> is one the variable accepts, as far as the client can tell.</summary>
    public static ValueProblem CheckValue(WritableVariable variable, string value)
    {
        ArgumentNullException.ThrowIfNull(variable);
        ArgumentNullException.ThrowIfNull(value);
        switch (variable.Kind)
        {
            case VariableKind.Choice:
                return variable.Choices.Count > 0 && !variable.Choices.Contains(value, StringComparer.Ordinal) ? ValueProblem.NotAChoice : ValueProblem.None;
            case VariableKind.Text:
                return variable.MaxLength is { } max && value.Length > max ? ValueProblem.TooLong : ValueProblem.None;
            default:
                if (!TryNumber(value, out var number))
                {
                    return ValueProblem.NotANumber;
                }

                return variable.Kind == VariableKind.Range && variable.Ranges.Count > 0
                       && !variable.Ranges.Any(r => TryNumber(r.Minimum, out var min) && TryNumber(r.Maximum, out var top) && number >= min && number <= top)
                    ? ValueProblem.OutOfRange
                    : ValueProblem.None;
        }

        // NUT numbers: a dot for decimals, no exponent or thousands separator.
        static bool TryNumber(string s, out double n) => double.TryParse(s.Trim(),
            System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture, out n);
    }

    /// <summary>Turns a failure from upsd or the connection into a <see cref="ControlResult"/>.</summary>
    public static ControlResult FromException(Exception ex, UpsProfile profile)
    {
        ArgumentNullException.ThrowIfNull(ex);
        ArgumentNullException.ThrowIfNull(profile);
        return ex switch
        {
            NutException { Code: NutErrorCode.UsernameRequired or NutErrorCode.PasswordRequired } n => ControlResult.Failed(ControlProblem.LoginNeeded, n.Response),
            NutException { Code: NutErrorCode.AccessDenied or NutErrorCode.InvalidPassword or NutErrorCode.InvalidUsername } n =>
                ControlResult.Failed(ControlProblem.NotPermitted, n.Response),
            NutException { Code: NutErrorCode.CmdNotSupported or NutErrorCode.VarNotSupported } n => ControlResult.Failed(ControlProblem.NotSupported, n.Response),
            NutException { Code: NutErrorCode.Readonly } n => ControlResult.Failed(ControlProblem.ReadOnly, n.Response),
            NutException { Code: NutErrorCode.InvalidValue or NutErrorCode.InvalidArgument or NutErrorCode.TooLong } n =>
                ControlResult.Failed(ControlProblem.InvalidValue, n.Response),
            NutException { Code: NutErrorCode.InstCmdFailed or NutErrorCode.SetFailed or NutErrorCode.DriverNotConnected or NutErrorCode.DataStale } n =>
                ControlResult.Failed(ControlProblem.DriverFailed, n.Response),
            NutException n when n.Code != NutErrorCode.ProtocolViolation => ControlResult.Failed(ControlProblem.Other, n.Response ?? n.Message),
            SocketException or TimeoutException or AuthenticationException or IOException or NutException =>
                ControlResult.Failed(ControlProblem.Unreachable, ErrorText.Describe(ex, profile)),
            _ => ControlResult.Failed(ControlProblem.Other, ex.Message),
        };
    }

    private static async Task<ControlResult> SendAsync(UpsProfile profile, ControlLogin? login, TimeProvider? time,
        Func<NutClient, CancellationToken, Task<string?>> send, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        time ??= TimeProvider.System;
        try
        {
            await using var client = await NutClient.ConnectAsync(profile.ToClientOptions(), cancellationToken).ConfigureAwait(false);
            var (username, password) = login is not null ? (login.Username, login.Password) : (profile.Username, profile.Password);
            if (!string.IsNullOrWhiteSpace(username))
            {
                await client.AuthenticateAsync(username.Trim(), password, cancellationToken).ConfigureAwait(false);
            }

            var tracking = await client.SetTrackingAsync(true, cancellationToken).ConfigureAwait(false);
            var id = await send(client, cancellationToken).ConfigureAwait(false);
            if (!tracking || id is null)
            {
                return new ControlResult(ControlOutcome.Sent);
            }

            var deadline = time.GetUtcNow() + TrackingTimeout;
            while (true)
            {
                switch (await client.GetTrackingStatusAsync(id, cancellationToken).ConfigureAwait(false))
                {
                    case TrackingStatus.Success:
                        return new ControlResult(ControlOutcome.Succeeded);
                    case TrackingStatus.Failed:
                        return ControlResult.Failed(ControlProblem.UpsFailed);
                    case TrackingStatus.Unknown:
                        return new ControlResult(ControlOutcome.Sent);
                }

                if (time.GetUtcNow() >= deadline)
                {
                    return new ControlResult(ControlOutcome.Sent);
                }

                await Task.Delay(TrackingPoll, time, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is NutException or IOException or TimeoutException or SocketException or AuthenticationException)
        {
            return FromException(ex, profile);
        }
    }

    private static async Task<string?> DescriptionAsync(Func<Task<string>> get)
    {
        try
        {
            var description = await get().ConfigureAwait(false);
            return description is "Description unavailable" or "Unavailable" || string.IsNullOrWhiteSpace(description) ? null : description;
        }
        catch (NutException ex) when (ex.Code != NutErrorCode.ProtocolViolation)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<T>> ListOrEmptyAsync<T>(Func<Task<IReadOnlyList<T>>> list)
    {
        try
        {
            return await list().ConfigureAwait(false);
        }
        catch (NutException ex) when (ex.Code != NutErrorCode.ProtocolViolation)
        {
            return [];
        }
    }
}
