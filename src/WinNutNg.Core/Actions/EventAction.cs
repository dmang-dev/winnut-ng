using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.Actions;

public enum EventActionType
{
    Program,
    Webhook,
    Email,
}

/// <summary>
/// Something to do when a UPS event happens: run a program, call a webhook or send an email. Part of the settings; in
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

    /// <summary>Wait this long first; 0 runs it at once.</summary>
    public int DelaySeconds { get; set; }

    /// <summary>Call off a waiting run if the event clears first (power back before the delay is up).</summary>
    public bool CancelIfCleared { get; set; } = true;

    /// <summary>Whether it runs while test mode is on. When off, the log says what would have run.</summary>
    public bool RunInTestMode { get; set; }

    public ProgramActionSettings Program { get; set; } = new();

    /// <summary>The default for <see cref="RunInTestMode"/>: a program changes this computer, a message only informs.</summary>
    public static bool DefaultRunInTestMode(EventActionType type) => type != EventActionType.Program;

    public string Title => string.IsNullOrWhiteSpace(Name) ? Type.ToString() : Name;

    internal void Normalize()
    {
        Name = (Name ?? string.Empty).Trim();
        Events = [.. (Events ?? []).Where(e => e != UpsEventKind.Test).Distinct()];
        Ups = [.. (Ups ?? []).Distinct()];
        DelaySeconds = Math.Clamp(DelaySeconds, 0, 86_400);
        Program ??= new();
        Program.Normalize();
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
public sealed record ActionNotice(Guid ActionId, string ActionName, UpsEventKind Event, string UpsTitle, ActionOutcome Outcome,
    string? Detail = null);
