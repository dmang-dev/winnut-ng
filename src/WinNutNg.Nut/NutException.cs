namespace WinNutNg.Nut;

/// <summary>Error codes upsd returns as <c>ERR &lt;CODE&gt;</c>, plus client-side protocol failures.</summary>
public enum NutErrorCode
{
    /// <summary>The server sent an <c>ERR</c> code this client does not know.</summary>
    Unknown = 0,

    /// <summary>The server's reply did not match the protocol (client-side error, not sent by upsd).</summary>
    ProtocolViolation,

    AccessDenied,
    UnknownUps,
    VarNotSupported,
    CmdNotSupported,
    InvalidArgument,
    InstCmdFailed,
    SetFailed,
    Readonly,
    TooLong,
    FeatureNotSupported,
    FeatureNotConfigured,
    AlreadySslMode,
    DriverNotConnected,
    DataStale,
    AlreadyLoggedIn,
    InvalidPassword,
    AlreadySetPassword,
    InvalidUsername,
    AlreadySetUsername,
    UsernameRequired,
    PasswordRequired,
    UnknownCommand,
    InvalidValue,
}

/// <summary>Thrown when upsd answers with an error, or with a reply that does not fit the protocol.</summary>
public class NutException : Exception
{
    public NutException()
    {
    }

    public NutException(string message)
        : base(message)
    {
    }

    public NutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public NutException(NutErrorCode code, string command, string? response)
        : base(BuildMessage(code, command, response))
    {
        Code = code;
        Command = Redact(command);
        Response = response;
    }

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
