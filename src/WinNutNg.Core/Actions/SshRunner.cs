using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace WinNutNg.Core.Actions;

/// <summary>A starting point for an SSH action: the command for a kind of machine, and what to know about it.</summary>
public sealed record SshPreset(string Id, string Name, string Command)
{
    /// <summary>The name, which is also what a screen reader reads for it in a list.</summary>
    public override string ToString() => Name;
}

/// <summary>
/// Runs an SSH action's command on another machine with SSH.NET, so it works the same as SYSTEM in service mode, where
/// <c>ssh.exe</c> would need keys in SYSTEM's profile. The server's host key must match the one trusted in Settings.
/// </summary>
public static class SshRunner
{
    /// <summary>How much of the command's output to keep for the log.</summary>
    public const int OutputLimit = 8 * 1024;

    /// <summary>The longest the TCP connection and key exchange may take.</summary>
    public static TimeSpan ConnectTimeout { get; } = TimeSpan.FromSeconds(15);

    public static IReadOnlyList<SshPreset> Presets { get; } =
    [
        new("linux", "Linux or NAS", "sudo poweroff"),
        new("synology", "Synology DSM", "sudo synopoweroff"),
        new("windows", "Windows (OpenSSH server)", "shutdown /s /f /t 0"),
    ];

    /// <summary>
    /// A placeholder's value for a command line: only letters, digits, spaces and <c>. , : @ % + - _ /</c> are kept, so
    /// a UPS name or a server's message can't add a command, quote or redirection, in a Unix shell or in cmd.exe.
    /// </summary>
    public static string Harmless(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var kept = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsLetterOrDigit(c) || c is ' ' or '.' or ',' or ':' or '@' or '%' or '+' or '-' or '_' or '/')
            {
                kept.Append(c);
            }
            else if (char.IsWhiteSpace(c))
            {
                kept.Append(' ');
            }
        }

        return kept.ToString();
    }

    /// <summary>The command with its placeholders filled in, made harmless.</summary>
    public static string Command(SshActionSettings settings, ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return ActionTemplate.Expand(settings.Command, context, Harmless);
    }

    /// <summary>How a host key is shown and stored: its type and SHA-256 fingerprint, as <c>ssh-keygen -l</c> shows it.</summary>
    public static string Describe(string keyType, string sha256) => $"{keyType} SHA256:{sha256}";

    /// <summary>
    /// Connects only far enough to see the server's host key, for Settings to show and trust. Nothing is logged in to.
    /// </summary>
    public static async Task<(string? HostKey, string? Problem)> FetchHostKeyAsync(string host, int port, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return (null, "No host is set.");
        }

        string? seen = null;
        var info = new ConnectionInfo(host.Trim(), port, "winnut-ng", new NoneAuthenticationMethod("winnut-ng")) { Timeout = ConnectTimeout };
        using var client = new SshClient(info);
        client.HostKeyReceived += (_, e) =>
        {
            seen = Describe(e.HostKeyName, e.FingerPrintSHA256);
            e.CanTrust = false;
        };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(ConnectTimeout);
            await client.ConnectAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionProblem(ex))
        {
            if (seen is null)
            {
                return (null, Explain(ex, host, port));
            }
        }

        return seen is null ? (null, $"{host}:{port} sent no host key.") : (seen, null);
    }

    public static async Task<ActionResult> RunAsync(SshActionSettings settings, ActionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(context);
        if (settings.Host.Length == 0 || settings.UserName.Length == 0 || settings.Command.Length == 0)
        {
            return new ActionResult(ActionOutcome.Failed, "The host, user name and command must be set.");
        }

        if (settings.HostKey.Length == 0)
        {
            return new ActionResult(ActionOutcome.Refused,
                $"The host key of {settings.Host} isn't trusted yet. Check and trust it in Settings → Actions first.");
        }

        var methods = new List<AuthenticationMethod>();
        PrivateKeyFile? key = null;
        try
        {
            if (settings.PrivateKey is { Length: > 0 } keyText)
            {
                var passphrase = settings.KeyPassphrase;
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(keyText));
                key = string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, passphrase);
                methods.Add(new PrivateKeyAuthenticationMethod(settings.UserName, key));
            }
        }
        catch (Exception ex) when (ex is SshException or InvalidOperationException or ArgumentException or FormatException or NotSupportedException)
        {
            return new ActionResult(ActionOutcome.Failed, $"The private key can't be read: {ex.Message}");
        }

        try
        {
            if (settings.Password is { Length: > 0 } password)
            {
                methods.Add(new PasswordAuthenticationMethod(settings.UserName, password));
                var interactive = new KeyboardInteractiveAuthenticationMethod(settings.UserName);
                interactive.AuthenticationPrompt += (_, e) =>
                {
                    foreach (var prompt in e.Prompts)
                    {
                        prompt.Response = password;
                    }
                };
                methods.Add(interactive);
            }

            if (methods.Count == 0)
            {
                return new ActionResult(ActionOutcome.Failed, "Neither a private key nor a password is set.");
            }

            return await RunAsync(settings, Command(settings, context), [.. methods], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var method in methods.OfType<IDisposable>())
            {
                method.Dispose();
            }

            key?.Dispose();
        }
    }

    private static async Task<ActionResult> RunAsync(SshActionSettings settings, string command, AuthenticationMethod[] methods,
        CancellationToken cancellationToken)
    {
        string? seen = null;
        var info = new ConnectionInfo(settings.Host, settings.Port, settings.UserName, methods) { Timeout = ConnectTimeout };
        using var client = new SshClient(info);
        client.HostKeyReceived += (_, e) =>
        {
            seen = Describe(e.HostKeyName, e.FingerPrintSHA256);
            e.CanTrust = string.Equals(seen, settings.HostKey, StringComparison.Ordinal);
        };

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        try
        {
            await client.ConnectAsync(limit.Token).ConfigureAwait(false);
            using var run = client.CreateCommand(command);
            await run.ExecuteAsync(limit.Token).ConfigureAwait(false);
            var output = Trim((run.Result ?? string.Empty) + (run.Error ?? string.Empty));
            var exit = run.ExitStatus;
            client.Disconnect();
            return exit is null or 0
                ? new ActionResult(ActionOutcome.Succeeded, output.Length > 0 ? $"Ran on {settings.Host}. Output: {output}" : $"Ran on {settings.Host}.")
                : new ActionResult(ActionOutcome.Failed, output.Length > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"The command ended with exit code {exit} on {settings.Host}: {output}")
                    : string.Create(CultureInfo.InvariantCulture, $"The command ended with exit code {exit} on {settings.Host}."));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ActionResult(ActionOutcome.Failed,
                string.Create(CultureInfo.InvariantCulture, $"{settings.Host} didn't finish within {settings.TimeoutSeconds} s."));
        }
        catch (Exception ex) when (IsConnectionProblem(ex))
        {
            if (seen is not null && !string.Equals(seen, settings.HostKey, StringComparison.Ordinal))
            {
                return new ActionResult(ActionOutcome.Refused,
                    $"The host key of {settings.Host} has changed: it is now {seen}, not the trusted {settings.HostKey}. If the server was reinstalled, trust its new key in Settings.");
            }

            return new ActionResult(ActionOutcome.Failed, Explain(ex, settings.Host, settings.Port));
        }
    }

    private static bool IsConnectionProblem(Exception ex) =>
        ex is SshException or SocketException or IOException or ObjectDisposedException or InvalidOperationException
            or TimeoutException or OperationCanceledException;

    private static string Explain(Exception ex, string host, int port) => ex switch
    {
        SshAuthenticationException => $"{host} refused the login: {ex.Message}",
        SocketException socket => string.Create(CultureInfo.InvariantCulture, $"Couldn't connect to {host}:{port}: {socket.Message}"),
        OperationCanceledException or SshOperationTimeoutException or TimeoutException =>
            string.Create(CultureInfo.InvariantCulture, $"{host}:{port} didn't answer in time."),
        _ => string.Create(CultureInfo.InvariantCulture, $"SSH to {host}:{port} failed: {ex.Message}"),
    };

    private static string Trim(string output)
    {
        output = output.Trim();
        return output.Length > OutputLimit ? output[..OutputLimit] + " …" : output;
    }
}
