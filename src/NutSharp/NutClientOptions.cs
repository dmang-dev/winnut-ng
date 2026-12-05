namespace NutSharp;

/// <summary>Whether to encrypt the connection with STARTTLS.</summary>
public enum NutTlsMode
{
    /// <summary>Plain TCP, as most upsd installations are configured.</summary>
    Disabled,

    /// <summary>Send STARTTLS and refuse to continue if the server does not support it.</summary>
    Required,
}

/// <summary>How to reach a NUT server.</summary>
public sealed record NutClientOptions
{
    /// <summary>upsd's usual port.</summary>
    public const int DefaultPort = 3493;

    /// <summary>The server's host name or IP address.</summary>
    public required string Host { get; init; }

    /// <summary>The server's port; <see cref="DefaultPort"/> unless set.</summary>
    public int Port { get; init; } = DefaultPort;

    /// <summary>How long to wait for the TCP connection before giving up with a <see cref="TimeoutException"/>.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long to wait for the reply to a single command before the connection is treated as broken.</summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Longest reply line accepted, in characters. A longer one means a broken or hostile server: the connection is
    /// dropped instead of buffering without limit.
    /// </summary>
    public int MaxLineLength { get; init; } = 8_192;

    /// <summary>Most items accepted in one <c>LIST</c> reply. Real UPSes have a few hundred variables at most.</summary>
    public int MaxListItems { get; init; } = 10_000;

    /// <summary>Whether to send STARTTLS right after connecting.</summary>
    public NutTlsMode Tls { get; init; } = NutTlsMode.Disabled;

    /// <summary>Name expected on the server certificate; defaults to <see cref="Host"/>.</summary>
    public string? TlsServerName { get; init; }

    /// <summary>
    /// SHA-256 thumbprint (hex; colons, spaces and dashes are ignored) of the only certificate to accept. When set,
    /// any other certificate is refused, even one that a trusted CA signed and even with
    /// <see cref="AllowUntrustedCertificate"/> on. The certificate does not need to pass normal validation, so this is
    /// how to trust one specific self-signed upsd certificate.
    /// </summary>
    public string? PinnedCertificateSha256 { get; init; }

    /// <summary>
    /// Accept any server certificate when no pin is set. Encrypts traffic but does not authenticate the server.
    /// Ignored when <see cref="PinnedCertificateSha256"/> is set.
    /// </summary>
    public bool AllowUntrustedCertificate { get; init; }
}
