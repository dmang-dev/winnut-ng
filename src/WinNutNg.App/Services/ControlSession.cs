using System.Collections.Concurrent;
using System.Windows;
using WinNutNg.App.Localization;
using WinNutNg.App.Views;
using WinNutNg.Core.Control;
using WinNutNg.Core.Settings;

namespace WinNutNg.App.Services;

/// <summary>
/// The NUT logins typed in for commands and changes, one per UPS, kept until the app closes and never saved. When upsd
/// wants a login, or a better one, the user is asked and the request is tried again.
/// </summary>
internal static class ControlSession
{
    private static readonly ConcurrentDictionary<Guid, ControlLogin> Logins = new();

    public static ControlLogin? LoginFor(Guid profileId) => Logins.TryGetValue(profileId, out var login) ? login : null;

    /// <summary>Which login commands use, for the windows to show.</summary>
    public static string Describe(UpsProfile profile) =>
        LoginFor(profile.Id) is { } typed ? Loc.Format("Control_Login_Typed", typed.Username)
        : !string.IsNullOrWhiteSpace(profile.Username) ? Loc.Format("Control_Login_Stored", profile.Username)
        : Loc.Get("Control_Login_None");

    /// <summary>Asks for a login without a failure first, from the "Log in as" button.</summary>
    public static bool ChangeLogin(Window? owner, UpsProfile profile)
    {
        var login = ControlLoginWindow.Ask(owner, Loc.Get("Control_Login_Intro"), LoginFor(profile.Id)?.Username ?? profile.Username);
        if (login is null)
        {
            return false;
        }

        Logins[profile.Id] = login;
        return true;
    }

    /// <summary>
    /// Runs <paramref name="send"/> with the typed login, if any; when upsd refuses for want of a login, asks for one
    /// and tries again until it works or the user gives up.
    /// </summary>
    /// <param name="permission">What upsd.users must grant, such as <c>instcmds = beeper.disable</c>.</param>
    public static async Task<ControlResult> RunAsync(Window? owner, UpsProfile profile, string permission,
        Func<ControlLogin?, Task<ControlResult>> send)
    {
        while (true)
        {
            var result = await send(LoginFor(profile.Id));
            var reason = result.Problem switch
            {
                ControlProblem.LoginNeeded => Loc.Format("Control_LoginNeeded", permission),
                ControlProblem.NotPermitted => Loc.Format("Control_NotPermitted", permission),
                ControlProblem.AdministratorNeeded => Loc.Format("Control_AdministratorNeeded", permission),
                _ => null,
            };
            if (reason is null)
            {
                return result;
            }

            var login = ControlLoginWindow.Ask(owner, reason, LoginFor(profile.Id)?.Username ?? profile.Username);
            if (login is null)
            {
                return result;
            }

            Logins[profile.Id] = login;
        }
    }

    /// <summary>One line on how it went.</summary>
    public static string Outcome(ControlResult result, string permission) => result switch
    {
        { Outcome: ControlOutcome.Succeeded } => Loc.Get("Control_Done"),
        { Outcome: ControlOutcome.Sent } => Loc.Get("Control_Sent"),
        { Problem: ControlProblem.LoginNeeded or ControlProblem.NotPermitted or ControlProblem.AdministratorNeeded } =>
            Loc.Format("Control_Refused", permission),
        { Problem: ControlProblem.NotSupported } => Loc.Get("Control_NotSupported"),
        { Problem: ControlProblem.ReadOnly } => Loc.Get("Control_ReadOnly"),
        { Problem: ControlProblem.InvalidValue } => Loc.Get("Control_InvalidValue"),
        { Problem: ControlProblem.DriverFailed } => Loc.Format("Control_DriverFailed", result.Detail),
        { Problem: ControlProblem.UpsFailed } => Loc.Get("Control_UpsFailed"),
        _ => Loc.Format("Control_Failed", result.Detail),
    };
}
