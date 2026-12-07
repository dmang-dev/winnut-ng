using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace WinNutNg.Core.Remote;

/// <summary>
/// A read-only pipe for <c>WinNUT-ng.exe --status</c>: whoever connects gets the status document (JSON on one line) and
/// the pipe closes. Nothing is read from the client. The service serves it to every local user, as it serves the UPS
/// data; the app in tray mode serves its own session's user.
/// </summary>
public sealed partial class StatusPipe : IAsyncDisposable
{
    private readonly string _name;
    private readonly bool _forEveryone;
    private readonly Func<string> _render;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stopping = new();
    private Task? _loop;

    public StatusPipe(string name, bool forEveryone, Func<string> render, ILogger? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(render);
        _name = name;
        _forEveryone = forEveryone;
        _render = render;
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>This process's Windows session.</summary>
    public static int CurrentSession
    {
        get
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            return self.SessionId;
        }
    }

    /// <summary>The service's status pipe.</summary>
    public static string ServiceName => ServiceProtocol.PipeName + ".status";

    /// <summary>The tray app's status pipe in one Windows session.</summary>
    public static string SessionName(int sessionId) => $"{ServiceProtocol.PipeName}.status.{sessionId}";

    /// <summary>Starts serving. Throws <see cref="UnauthorizedAccessException"/> (or <see cref="IOException"/>) when another process already serves the name.</summary>
    public void Start()
    {
        var first = Create(first: true);
        _loop = Task.Run(() => ServeAsync(first, _stopping.Token));
    }

    private NamedPipeServerStream Create(bool first) =>
        NamedPipeServerStreamAcl.Create(_name, PipeDirection.Out, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None), 0, 0, Security());

    private PipeSecurity Security()
    {
        var security = new PipeSecurity();
        using (var self = WindowsIdentity.GetCurrent())
        {
            security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        if (_forEveryone)
        {
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.Read | PipeAccessRights.Synchronize, AccessControlType.Allow));
        }

        return security;
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        while (true)
        {
            NamedPipeServerStream? next = null;
            try
            {
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);

                // The next instance first, so another client can connect while this one reads.
                next = Create(first: false);
                var line = Encoding.UTF8.GetBytes(_render() + "\n");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await pipe.WriteAsync(line, timeout.Token).ConfigureAwait(false);
                await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);

                // Closing before the client has read would lose the line.
                await Task.Run(pipe.WaitForPipeDrain, CancellationToken.None).WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                if (next is not null)
                {
                    await next.DisposeAsync().ConfigureAwait(false);
                }

                return;
            }
#pragma warning disable CA1031 // A client that left early, or a status that couldn't be read, mustn't stop the pipe.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogServeFailed(_log, ex);
            }

            await pipe.DisposeAsync().ConfigureAwait(false);
            try
            {
                pipe = next ?? Create(first: false);
            }
            catch (IOException ex)
            {
                LogServeFailed(_log, ex);
                return;
            }
        }
    }

    /// <summary>
    /// Reads the status from the service's pipe, or else from this session's app; null when neither answers. The
    /// service's pipe counts only when served from session 0 and the app's only from this session, so another user
    /// can't stand in for either.
    /// </summary>
    public static async Task<string?> ReadAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var session = CurrentSession;
        return await ReadOneAsync(ServiceName, 0, timeout, cancellationToken).ConfigureAwait(false)
            ?? await ReadOneAsync(SessionName(session), (uint)session, timeout, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string?> ReadOneAsync(string name, uint session, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
            if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var served) || served != session)
            {
                return null;
            }

            using var reader = new StreamReader(pipe, Encoding.UTF8);
            return await reader.ReadLineAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _stopping.Dispose();
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerSessionId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverSessionId);

    [LoggerMessage(LogLevel.Debug, "Couldn't serve the status pipe")]
    private static partial void LogServeFailed(ILogger logger, Exception ex);
}
