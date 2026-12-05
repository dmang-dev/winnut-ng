namespace NutSharp;

/// <summary>Error codes upsd returns as <c>ERR &lt;CODE&gt;</c>, plus client-side protocol failures.</summary>
public enum NutErrorCode
{
    /// <summary>The server sent an <c>ERR</c> code this client does not know.</summary>
    Unknown = 0,

    /// <summary>The server's reply did not match the protocol (client-side error, not sent by upsd).</summary>
    ProtocolViolation,

    /// <summary><c>ACCESS-DENIED</c>: this host or login may not run the command.</summary>
    AccessDenied,

    /// <summary><c>UNKNOWN-UPS</c>: upsd has no UPS by that name.</summary>
    UnknownUps,

    /// <summary><c>VAR-NOT-SUPPORTED</c>: the UPS has no such variable.</summary>
    VarNotSupported,

    /// <summary><c>CMD-NOT-SUPPORTED</c>: the UPS has no such instant command.</summary>
    CmdNotSupported,

    /// <summary><c>INVALID-ARGUMENT</c>: an argument was not understood or does not fit the command.</summary>
    InvalidArgument,

    /// <summary><c>INSTCMD-FAILED</c>: upsd could not pass the instant command to the driver.</summary>
    InstCmdFailed,

    /// <summary><c>SET-FAILED</c>: upsd could not pass the new value to the driver.</summary>
    SetFailed,

    /// <summary><c>READONLY</c>: the variable cannot be set.</summary>
    Readonly,

    /// <summary><c>TOO-LONG</c>: the value is longer than the variable allows.</summary>
    TooLong,

    /// <summary><c>FEATURE-NOT-SUPPORTED</c>: this upsd does not have the feature (for example STARTTLS).</summary>
    FeatureNotSupported,

    /// <summary><c>FEATURE-NOT-CONFIGURED</c>: this upsd has the feature but it is not set up (for example no certificate).</summary>
    FeatureNotConfigured,

    /// <summary><c>ALREADY-SSL-MODE</c>: the connection is already encrypted.</summary>
    AlreadySslMode,

    /// <summary><c>DRIVER-NOT-CONNECTED</c>: the UPS's driver is not running or not talking to upsd.</summary>
    DriverNotConnected,

    /// <summary><c>DATA-STALE</c>: the driver has stopped sending fresh values.</summary>
    DataStale,

    /// <summary><c>ALREADY-LOGGED-IN</c>: this connection has already sent <c>LOGIN</c>.</summary>
    AlreadyLoggedIn,

    /// <summary><c>INVALID-PASSWORD</c>: the password was not accepted.</summary>
    InvalidPassword,

    /// <summary><c>ALREADY-SET-PASSWORD</c>: this connection has already sent a password.</summary>
    AlreadySetPassword,

    /// <summary><c>INVALID-USERNAME</c>: the user name was not accepted.</summary>
    InvalidUsername,

    /// <summary><c>ALREADY-SET-USERNAME</c>: this connection has already sent a user name.</summary>
    AlreadySetUsername,

    /// <summary><c>USERNAME-REQUIRED</c>: the command needs a login (<see cref="NutClient.AuthenticateAsync"/>) first.</summary>
    UsernameRequired,

    /// <summary><c>PASSWORD-REQUIRED</c>: the command needs a password as well as a user name.</summary>
    PasswordRequired,

    /// <summary><c>UNKNOWN-COMMAND</c>: upsd does not know the command (an older server, usually).</summary>
    UnknownCommand,

    /// <summary><c>INVALID-VALUE</c>: the value is not one the variable accepts.</summary>
    InvalidValue,
}

/// <summary>Thrown when upsd answers with an error, or with a reply that does not fit the protocol.</summary>
public class NutException : Exception
{
    /// <summary>Creates an exception with no code (<see cref="NutErrorCode.Unknown"/>).</summary>
    public NutException()
    {
    }

    /// <summary>Creates an exception with a message and no code.</summary>
    public NutException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an exception with a message, an inner exception and no code.</summary>
    public NutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates an exception for a command upsd refused, or answered with a reply that does not fit.</summary>
    /// <param name="code">The error, as parsed from the reply.</param>
    /// <param name="command">The command sent; a password in it is removed.</param>
    /// <param name="response">The line the server sent, if any.</param>
    public NutException(NutErrorCode code, string command, string? response)
        : base(BuildMessage(code, command, response))
    {
        Code = code;
        Command = Redact(command);
        Response = response;
    }

    /// <summary>What went wrong; <see cref="NutErrorCode.Unknown"/> for a code this client does not know.</summary>
    public NutErrorCode Code { get; }

    /// <summary>The command that failed, with any password removed.</summary>
    public string? Command { get; }

    /// <summary>The raw line the server sent, if any.</summary>
    public string? Response { get; }

    internal static NutErrorCode ParseCode(string code)
    {
        var normalized = code.Replace("-", string.Empty, StringComparison.Ordinal);
        return Enum.TryParse<NutErrorCode>(normalized, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : NutErrorCode.Unknown;
    }

    internal static string Redact(string command) =>
        command.StartsWith("PASSWORD ", StringComparison.OrdinalIgnoreCase) ? "PASSWORD ****" : command;

    private static string BuildMessage(NutErrorCode code, string command, string? response) =>
        code == NutErrorCode.ProtocolViolation
            ? $"Unexpected reply to '{Redact(command)}': {response ?? "<none>"}"
            : $"upsd refused '{Redact(command)}': {response ?? code.ToString()}";
}
