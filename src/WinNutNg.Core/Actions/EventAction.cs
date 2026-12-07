using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.Actions;

public enum EventActionType
{
    Program,
    Webhook,
    Email,

    /// <summary>Wake other computers with a Wake-on-LAN magic packet.</summary>
    WakeOnLan,

    /// <summary>Run a command on another machine over SSH, such as shutting down a NAS.</summary>
    Ssh,
}

/// <summary>
/// Something to do when a UPS event happens: run a program, call a webhook, send an email, wake other computers or run
/// a command over SSH. Part of the settings; in
/// service mode it lives in the machine settings, so only an administrator can change it.
/// </summary>
public sealed class EventAction
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public EventActionType Type { get; set; }

    /// <summary>The events that start it. <see cref="UpsEventKind.Test"/> is never listed: the Test button sends it.</summary>
    public List<UpsEventKind> Events { get; set; } = [];

    /// <summary>The UPSes whose events count. Empty means every UPS.</summary>
    public List<Guid> Ups { get; set; } = [];

    /// <summary>Wait this long first; 0 runs it at once. Ignored for <see cref="UpsEventKind.BeforeShutdown"/>.</summary>
    public int DelaySeconds { get; set; }

    /// <summary>Call off a waiting run if the event clears first (power back before the delay is up).</summary>
    public bool CancelIfCleared { get; set; } = true;

    /// <summary>Whether it runs while test mode is on. When off, the log says what would have run.</summary>
    public bool RunInTestMode { get; set; }

    public ProgramActionSettings Program { get; set; } = new();

    public WebhookActionSettings Webhook { get; set; } = new();

    public EmailActionSettings Email { get; set; } = new();

    public WakeOnLanActionSettings WakeOnLan { get; set; } = new();

    public SshActionSettings Ssh { get; set; } = new();

    /// <summary>
    /// The encrypted fields, by name, so the service and the app can pass them around without knowing each type: the
    /// service shows them as "(stored)" and takes new ones in plain text, keyed <c>{Id}:{name}</c>.
    /// </summary>
    public IReadOnlyList<ActionSecret> Secrets() =>
    [
        new("webhook.url", () => Webhook.ProtectedUrl, v => Webhook.ProtectedUrl = v),
        new("webhook.headers", () => Webhook.ProtectedHeaders, v => Webhook.ProtectedHeaders = v),
        new("email.password", () => Email.ProtectedPassword, v => Email.ProtectedPassword = v),
        new("ssh.password", () => Ssh.ProtectedPassword, v => Ssh.ProtectedPassword = v),
        new("ssh.key", () => Ssh.ProtectedPrivateKey, v => Ssh.ProtectedPrivateKey = v),
        new("ssh.passphrase", () => Ssh.ProtectedKeyPassphrase, v => Ssh.ProtectedKeyPassphrase = v),
    ];

    /// <summary>
    /// The default for <see cref="RunInTestMode"/>: a message only informs, while a program changes this computer and a
    /// wake-up starts another one, and an SSH command changes another machine.
    /// </summary>
    public static bool DefaultRunInTestMode(EventActionType type) => type is EventActionType.Webhook or EventActionType.Email;

    public string Title => string.IsNullOrWhiteSpace(Name) ? Type.ToString() : Name;

    internal void Normalize()
    {
        Name = (Name ?? string.Empty).Trim();
        Events = [.. (Events ?? []).Where(e => e != UpsEventKind.Test).Distinct()];
        Ups = [.. (Ups ?? []).Distinct()];
        DelaySeconds = Math.Clamp(DelaySeconds, 0, 86_400);
        Program ??= new();
        Program.Normalize();
        Webhook ??= new();
        Webhook.Normalize();
        Email ??= new();
        Email.Normalize();
        WakeOnLan ??= new();
        WakeOnLan.Normalize();
        Ssh ??= new();
        Ssh.Normalize();
    }
}

/// <summary>One encrypted field of an action: its name, and how to read and replace the stored (encrypted) value.</summary>
public sealed record ActionSecret(string Name, Func<string?> Get, Action<string?> Set)
{
    public string Key(Guid actionId) => $"{actionId}:{Name}";
}

public sealed class WebhookActionSettings
{
    /// <summary>The URL, encrypted like the NUT password: webhook URLs often carry their token.</summary>
    public string? ProtectedUrl { get; set; }

    /// <summary>"POST" or "GET".</summary>
    public string Method { get; set; } = "POST";

    public string ContentType { get; set; } = "application/json";

    /// <summary>Template for the body (POST only); see <see cref="ActionTemplate"/>.</summary>
    public string Body { get; set; } = string.Empty;

    /// <summary>Extra headers, one <c>Name: value</c> per line, encrypted: an Authorization header holds a token.</summary>
    public string? ProtectedHeaders { get; set; }

    /// <summary>The URL in plain text (decrypted for this user or the machine). Setting it encrypts for this user.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Url
    {
        get => Settings.SecretProtector.Unprotect(ProtectedUrl);
        set => ProtectedUrl = Settings.SecretProtector.Protect(value?.Trim());
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? Headers
    {
        get => Settings.SecretProtector.Unprotect(ProtectedHeaders);
        set => ProtectedHeaders = Settings.SecretProtector.Protect(value);
    }

    internal void Normalize()
    {
        Method = string.Equals(Method, "GET", StringComparison.OrdinalIgnoreCase) ? "GET" : "POST";
        ContentType = string.IsNullOrWhiteSpace(ContentType) ? "application/json" : ContentType.Trim();
        Body ??= string.Empty;
    }
}

/// <summary>How to protect the connection to the mail server. TLS from the first byte (port 465) isn't supported.</summary>
public enum EmailSecurity
{
    /// <summary>Upgrade with STARTTLS (port 587); fail if the server doesn't offer it.</summary>
    StartTls,

    /// <summary>Plain text, for a relay on the LAN (port 25).</summary>
    None,
}

public sealed class EmailActionSettings
{
    public const int DefaultPort = 587;

    public string Server { get; set; } = string.Empty;

    public int Port { get; set; } = DefaultPort;

    public EmailSecurity Security { get; set; } = EmailSecurity.StartTls;

    /// <summary>Empty sends without signing in, as a LAN relay usually wants.</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>The password, encrypted like the NUT password.</summary>
    public string? ProtectedPassword { get; set; }

    public string From { get; set; } = string.Empty;

    public List<string> To { get; set; } = [];

    /// <summary>Templates; see <see cref="ActionTemplate"/>. Nothing is escaped: the mail is plain text.</summary>
    public string Subject { get; set; } = "{ups}: {event}";

    public string Body { get; set; } = "{message}";

    [System.Text.Json.Serialization.JsonIgnore]
    public string? Password
    {
        get => Settings.SecretProtector.Unprotect(ProtectedPassword);
        set => ProtectedPassword = Settings.SecretProtector.Protect(value);
    }

    internal void Normalize()
    {
        Server = (Server ?? string.Empty).Trim();
        Port = Port is > 0 and <= 65535 ? Port : DefaultPort;
        UserName = (UserName ?? string.Empty).Trim();
        From = (From ?? string.Empty).Trim();

        // "a@example.com, b@example.com" typed into one line still means two people.
        To = [.. (To ?? []).SelectMany(t => (t ?? string.Empty).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        Subject ??= string.Empty;
        Body ??= string.Empty;
    }
}

public sealed class WakeOnLanActionSettings
{
    public const int DefaultPort = 9;

    /// <summary>The MAC addresses of the computers to wake, as <c>AA:BB:CC:DD:EE:FF</c>.</summary>
    public List<string> MacAddresses { get; set; } = [];

    /// <summary>
    /// Where to send the packets: a broadcast address such as <c>192.168.1.255</c>, or a host behind a router that
    /// forwards them. Empty sends to the broadcast address of every network this computer is on.
    /// </summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>UDP port: 9 (discard) is usual, 7 (echo) for some network cards.</summary>
    public int Port { get; set; } = DefaultPort;

    internal void Normalize()
    {
        // Kept as typed when they can't be read, so Settings can say which one is wrong.
        MacAddresses = [.. (MacAddresses ?? []).SelectMany(m => (m ?? string.Empty).Split([',', ';', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
            .Select(m => WakeOnLanSender.NormalizeMac(m) ?? m.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        Address = (Address ?? string.Empty).Trim();
        Port = Port is > 0 and <= 65535 ? Port : DefaultPort;
    }
}

public sealed class ProgramActionSettings
{
    public const int DefaultTimeLimitSeconds = 300;

    /// <summary>The program or script, as a full path. Environment variables such as <c>%ProgramData%</c> are expanded.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Passed as typed. Nothing from the UPS goes in here.</summary>
    public string Arguments { get; set; } = string.Empty;

    /// <summary>Empty runs it in the program's own folder.</summary>
    public string WorkingDirectory { get; set; } = string.Empty;

    /// <summary>Killed after this long.</summary>
    public int TimeLimitSeconds { get; set; } = DefaultTimeLimitSeconds;

    /// <summary>For <see cref="UpsEventKind.BeforeShutdown"/>: hold the power action until it finishes or hits its time limit.</summary>
    public bool WaitForIt { get; set; } = true;

    internal void Normalize()
    {
        Path = (Path ?? string.Empty).Trim().Trim('"');
        Arguments ??= string.Empty;
        WorkingDirectory = (WorkingDirectory ?? string.Empty).Trim().Trim('"');
        TimeLimitSeconds = Math.Clamp(TimeLimitSeconds, 1, 3_600);
    }
}

public enum ActionOutcome
{
    /// <summary>It ran and reported success.</summary>
    Succeeded,

    /// <summary>It ran and failed: a non-zero exit code, an error, or its time limit.</summary>
    Failed,

    /// <summary>It was not run because it isn't safe to: a program others can change, run as SYSTEM.</summary>
    Refused,

    /// <summary>Test mode: it was only logged.</summary>
    Simulated,

    /// <summary>The previous run of the same action hadn't finished.</summary>
    Skipped,
}

/// <summary>What became of one run of an action.</summary>
/// <param name="Detail">Why it failed or was refused, or a short summary of what it did.</param>
/// <param name="ProfileId">The UPS of the event; empty from a service older than 3.5.</param>
public sealed record ActionNotice(Guid ActionId, string ActionName, UpsEventKind Event, string UpsTitle, ActionOutcome Outcome,
    string? Detail = null, Guid ProfileId = default);

public sealed class SshActionSettings
{
    public const int DefaultPort = 22;
    public const int DefaultTimeoutSeconds = 60;
    public const int MinimumTimeoutSeconds = 5;
    public const int MaximumTimeoutSeconds = 600;

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = DefaultPort;

    public string UserName { get; set; } = string.Empty;

    /// <summary>The password, encrypted like the NUT password. Used when there is no key, or the key is refused.</summary>
    public string? ProtectedPassword { get; set; }

    /// <summary>The private key file's contents (OpenSSH or PEM), encrypted like the passwords.</summary>
    public string? ProtectedPrivateKey { get; set; }

    /// <summary>The key's passphrase, if it has one, encrypted.</summary>
    public string? ProtectedKeyPassphrase { get; set; }

    /// <summary>
    /// The server's host key as trusted in Settings, such as <c>ssh-ed25519 SHA256:abc…</c>. Empty: not trusted yet, and
    /// the action refuses to run. Another key stops it, as a changed NUT certificate does.
    /// </summary>
    public string HostKey { get; set; } = string.Empty;

    /// <summary>The command; placeholders are filled in with their values made harmless, see <see cref="SshRunner"/>.</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>How long connecting and the command may take together before the action is reported as failed.</summary>
    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    [System.Text.Json.Serialization.JsonIgnore]
    public string? Password
    {
        get => Settings.SecretProtector.Unprotect(ProtectedPassword);
        set => ProtectedPassword = Settings.SecretProtector.Protect(value);
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? PrivateKey
    {
        get => Settings.SecretProtector.Unprotect(ProtectedPrivateKey);
        set => ProtectedPrivateKey = Settings.SecretProtector.Protect(value);
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? KeyPassphrase
    {
        get => Settings.SecretProtector.Unprotect(ProtectedKeyPassphrase);
        set => ProtectedKeyPassphrase = Settings.SecretProtector.Protect(value);
    }

    internal void Normalize()
    {
        Host = (Host ?? string.Empty).Trim();
        Port = Port is > 0 and <= 65535 ? Port : DefaultPort;
        UserName = (UserName ?? string.Empty).Trim();
        HostKey = (HostKey ?? string.Empty).Trim();
        Command = (Command ?? string.Empty).Trim();
        TimeoutSeconds = TimeoutSeconds == 0 ? DefaultTimeoutSeconds : Math.Clamp(TimeoutSeconds, MinimumTimeoutSeconds, MaximumTimeoutSeconds);
    }
}
