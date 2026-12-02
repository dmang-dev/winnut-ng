using System.Net.Sockets;
using System.Security.Authentication;
using WinNutNg.Core.Settings;
using WinNutNg.Nut;

namespace WinNutNg.Core.Monitoring;

/// <summary>Turns connection failures into a sentence a user can act on.</summary>
public static class ErrorText
{
    public static string Describe(Exception ex, UpsProfile profile)
    {
        ArgumentNullException.ThrowIfNull(ex);
        ArgumentNullException.ThrowIfNull(profile);
        var endpoint = $"{profile.Host}:{profile.Port}";

        return ex switch
        {
            SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
                $"{endpoint} refused the connection. Is upsd running and listening on that address?",
            SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } =>
                $"The host name '{profile.Host}' could not be resolved.",
            SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable } =>
                $"{endpoint} is unreachable.",
            SocketException s => $"Network error talking to {endpoint}: {s.Message}",
            TimeoutException t => t.Message,
            AuthenticationException =>
                $"TLS handshake with {endpoint} failed: the server certificate is not trusted. Pin its thumbprint or allow untrusted certificates.",
            NutException { Code: NutErrorCode.UnknownUps } =>
                $"The server has no UPS named '{profile.UpsName}'. Use 'Discover' in Settings to list the UPSes it knows.",
            NutException { Code: NutErrorCode.AccessDenied or NutErrorCode.InvalidPassword or NutErrorCode.InvalidUsername } =>
                $"The NUT server rejected user '{profile.Username}'. Check the username and password (upsd.users).",
            NutException { Code: NutErrorCode.FeatureNotConfigured or NutErrorCode.FeatureNotSupported } =>
                "The NUT server does not have TLS (STARTTLS) configured.",
            NutException n => n.Message,
            EndOfStreamException => $"{endpoint} closed the connection.",
            IOException io => $"Connection to {endpoint} was lost: {io.Message}",
            _ => ex.Message,
        };
    }
}
