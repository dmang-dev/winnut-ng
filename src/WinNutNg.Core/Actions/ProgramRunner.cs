using System.Diagnostics;
using System.Globalization;
using System.Text;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.Actions;

/// <summary>What a program is told about the event, through environment variables.</summary>
/// <param name="UpsId"><c>ups@host:port</c>.</param>
/// <param name="IsTest">Test mode, or the Test button.</param>
/// <param name="Message">The event as a sentence, as the Activity list says it.</param>
public sealed record ActionContext(UpsEvent Event, string UpsId, bool IsTest, string Message = "")
{
    /// <summary>The values templates and programs get, by placeholder name. Numbers use the invariant culture.</summary>
    public IReadOnlyDictionary<string, string> Values()
    {
        var snapshot = Event.Snapshot;
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["event"] = Event.Kind.ToString(),
            ["ups"] = Event.UpsTitle,
            ["ups_id"] = UpsId,
            ["status"] = snapshot?.Variables.GetValueOrDefault("ups.status") ?? string.Empty,
            ["charge"] = snapshot?.BatteryCharge?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["runtime"] = snapshot?.BatteryRuntime is { } r ? Math.Round(r.TotalSeconds).ToString(CultureInfo.InvariantCulture) : string.Empty,
            ["time"] = Event.Time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["detail"] = Event.Detail ?? string.Empty,
            ["message"] = Message,
            ["test"] = IsTest ? "true" : "false",
            ["priority"] = IsUrgent(Event.Kind) ? "1" : "0",
        };
    }

    /// <summary>
    /// The events that call for attention now: the computer is about to go down or the UPS is in trouble. A preset raises
    /// their priority (<c>{priority}</c> is 1, otherwise 0).
    /// </summary>
    public static bool IsUrgent(UpsEventKind kind) => kind is UpsEventKind.LowBattery or UpsEventKind.ForcedShutdown
        or UpsEventKind.Overload or UpsEventKind.ShutdownStarting or UpsEventKind.BeforeShutdown or UpsEventKind.PowerReturnNotRequested;

    public IReadOnlyDictionary<string, string> Environment() =>
        Values().ToDictionary(v => "WINNUTNG_" + v.Key.ToUpperInvariant(), v => v.Key == "test" ? (IsTest ? "1" : "0") : v.Value);
}

public sealed record ActionResult(ActionOutcome Outcome, string? Detail = null);

/// <summary>
/// Runs a program action: directly, without a shell or window, with the event in environment variables. A
/// <c>.bat</c>/<c>.cmd</c> goes through <c>cmd.exe</c> and a <c>.ps1</c> through Windows PowerShell, both taken from
/// System32 so the search path can't substitute them.
/// </summary>
public static class ProgramRunner
{
    /// <summary>How much output to keep for the log.</summary>
    public const int OutputLimit = 8 * 1024;

    /// <summary>The file to check before running, or why the settings can't be run.</summary>
    public static (string? Path, string? Error) Resolve(ProgramActionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // Explorer's "Copy as path" adds quotes.
        var path = System.Environment.ExpandEnvironmentVariables((settings.Path ?? string.Empty).Trim().Trim('"'));
        if (string.IsNullOrWhiteSpace(path))
        {
            return (null, "No program is set.");
        }

        if (!System.IO.Path.IsPathFullyQualified(path))
        {
            return (null, $"{path} isn't a full path.");
        }

        return File.Exists(path) ? (System.IO.Path.GetFullPath(path), null) : (null, $"{path} doesn't exist.");
    }

    public static ProcessStartInfo StartInfo(string path, ProgramActionSettings settings, ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(context);
        var system = System.Environment.SystemDirectory;
        var arguments = settings.Arguments ?? string.Empty;
        var info = System.IO.Path.GetExtension(path).ToUpperInvariant() switch
        {
            // cmd strips the outer quotes of /c "...", leaving the quoted path and the arguments as typed.
            ".BAT" or ".CMD" => new ProcessStartInfo(System.IO.Path.Combine(system, "cmd.exe"), $"/d /c \"\"{path}\" {arguments}\""),
            ".PS1" => new ProcessStartInfo(System.IO.Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe"),
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{path}\" {arguments}"),
            _ => new ProcessStartInfo(path, arguments),
        };
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.StandardOutputEncoding = Encoding.UTF8;
        info.StandardErrorEncoding = Encoding.UTF8;
        info.WorkingDirectory = string.IsNullOrWhiteSpace(settings.WorkingDirectory)
            ? System.IO.Path.GetDirectoryName(path)!
            : System.Environment.ExpandEnvironmentVariables(settings.WorkingDirectory);
        foreach (var (name, value) in context.Environment())
        {
            info.Environment[name] = value;
        }

        return info;
    }

    /// <summary>
    /// Runs it to the end or its time limit. <paramref name="requireTrusted"/> (service mode, where it would run as
    /// SYSTEM) refuses a file that anyone but Administrators, SYSTEM or TrustedInstaller could change.
    /// </summary>
    public static async Task<ActionResult> RunAsync(ProgramActionSettings settings, ActionContext context, bool requireTrusted,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var (path, error) = Resolve(settings);
        if (path is null)
        {
            return new(ActionOutcome.Failed, error);
        }

        if (requireTrusted)
        {
            string? reason;
            try
            {
                reason = TrustedFile.Check(path);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
            {
                reason = $"Couldn't check who can change {path}: {ex.Message}";
            }

            if (reason is not null)
            {
                return new(ActionOutcome.Refused, $"{reason} A program the service runs as SYSTEM must be changeable only by administrators.");
            }
        }

        using var process = new Process { StartInfo = StartInfo(path, settings, context) };
        var output = new LimitedText(OutputLimit);
        process.OutputDataReceived += (_, e) => output.AppendLine(e.Data);
        process.ErrorDataReceived += (_, e) => output.AppendLine(e.Data);
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new(ActionOutcome.Failed, $"Couldn't start {path}: {ex.Message}");
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(settings.TimeLimitSeconds));
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // It ended just now.
            }

            var why = cancellationToken.IsCancellationRequested ? "stopped" : $"stopped after its time limit of {settings.TimeLimitSeconds} s";
            return new(ActionOutcome.Failed, Summary($"{System.IO.Path.GetFileName(path)} was {why}.", output));
        }

        // The output readers can trail the exit by a moment.
        process.WaitForExit();
        return process.ExitCode == 0
            ? new(ActionOutcome.Succeeded, Summary($"{System.IO.Path.GetFileName(path)} finished.", output))
            : new(ActionOutcome.Failed, Summary($"{System.IO.Path.GetFileName(path)} exited with code {process.ExitCode}.", output));
    }

    private static string Summary(string what, LimitedText output) =>
        output.ToString() is { Length: > 0 } text ? $"{what} Output:\n{text}" : what;

    private sealed class LimitedText(int limit)
    {
        private readonly StringBuilder _text = new();
        private bool _truncated;

        public void AppendLine(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (_text)
            {
                if (_text.Length + line.Length + 1 > limit)
                {
                    _truncated = true;
                    return;
                }

                _text.Append(line).Append('\n');
            }
        }

        public override string ToString()
        {
            lock (_text)
            {
                return _text.ToString().TrimEnd() + (_truncated ? "\n…" : string.Empty);
            }
        }
    }
}
