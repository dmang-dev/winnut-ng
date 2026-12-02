namespace WinNutNg.Nut;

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
    public const int DefaultPort = 3493;

    public required string Host { get; init; }

    public int Port { get; init; } = DefaultPort;

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long to wait for the reply to a single command before the connection is treated as broken.</summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public NutTlsMode Tls { get; init; } = NutTlsMode.Disabled;

    /// <summary>Name expected on the server certificate; defaults to <see cref="Host"/>.</summary>
    public string? TlsServerName { get; init; }

    /// <summary>
    /// SHA-256 thumbprint (hex) of a certificate to trust even if it fails normal validation. Lets you trust a
    /// specific self-signed upsd certificate without trusting every certificate.
    /// </summary>
    public string? PinnedCertificateSha256 { get; init; }

    /// <summary>Accept any server certificate. Encrypts traffic but does not authenticate the server.</summary>
    public bool AllowUntrustedCertificate { get; init; }
}
