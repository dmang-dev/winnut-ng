using System.Text.Json;
using NutSharp;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Shutdown;

namespace WinNutNg.Core.Remote;

/// <summary>
/// The named-pipe protocol between the WinNUT-ng service and the apps in each user session: one JSON object per line,
/// UTF-8. The client sends requests (<see cref="Envelope.Id"/> and <see cref="Envelope.Op"/>); the server answers with
/// the same id, and pushes events (an <see cref="Envelope.Op"/> without an id) to every client.
/// </summary>
public static class ServiceProtocol
{
    /// <summary>Overrides the pipe name, so tests and a console run don't clash with an installed service.</summary>
    public const string PipeNameVariable = "WINNUTNG_PIPE";

    public const string DefaultPipeName = "WinNUT-ng";

    /// <summary>Bump when a change would confuse the other side; the client refuses a server it doesn't understand.</summary>
    public const int Version = 5;

    /// <summary>Stands in for a stored password in settings sent to a client; the password itself never leaves the service.</summary>
    public const string StoredPasswordMarker = "(stored)";

    /// <summary>
    /// Stands in for a stored secret the service itself can't decrypt, for example in settings copied from another
    /// computer. The app asks for it again; saved back unchanged, the service keeps what it has.
    /// </summary>
    public const string UnreadableSecretMarker = "(unreadable)";

    /// <summary>Whether a value from the service is a marker rather than an encrypted secret.</summary>
    public static bool IsMarker(string? value) => value is StoredPasswordMarker or UnreadableSecretMarker;

    /// <summary>Service side: the marker to send an app in place of a stored secret, or null if there is none.</summary>
    public static string? MaskSecret(string? protectedValue) =>
        string.IsNullOrEmpty(protectedValue) ? null
        : SecretProtector.IsUnreadable(protectedValue) ? UnreadableSecretMarker
        : StoredPasswordMarker;

    /// <summary>The longest line either side accepts. Settings with many UPSes stay far below this.</summary>
    public const int MaxLineLength = 1024 * 1024;

    public static string PipeName =>
        Environment.GetEnvironmentVariable(PipeNameVariable) is { Length: > 0 } name ? name : DefaultPipeName;

    internal static readonly JsonSerializerOptions Json = new(SettingsStore.JsonOptions) { WriteIndented = false };

    internal static class Ops
    {
        // Events, server to client.
        public const string Hello = "hello";
        public const string Ups = "ups";
        public const string Reconfigured = "reconfigured";
        public const string CountdownStarted = "countdownStarted";
        public const string CountdownChanged = "countdownChanged";
        public const string CountdownCancelled = "countdownCancelled";
        public const string PowerAction = "powerAction";
        public const string Event = "event";
        public const string Action = "action";
        public const string Updating = "updating";

        // Requests, client to server.
        public const string Start = "start";
        public const string Stop = "stop";
        public const string Reconnect = "reconnect";
        public const string Extend = "extend";
        public const string Cancel = "cancel";
        public const string ExecuteNow = "executeNow";
        public const string Descriptions = "descriptions";
        public const string History = "history";
        public const string Events = "events";
        public const string Samples = "samples";
        public const string Energy = "energy";
        public const string GetSettings = "getSettings";
        public const string SetSettings = "setSettings";
        public const string TestAction = "testAction";
        public const string ExportSecrets = "exportSecrets";
        public const string Commands = "commands";
        public const string Writable = "writable";
        public const string RunCommand = "runCommand";
        public const string SetVariable = "setVariable";
        public const string InstallUpdate = "installUpdate";
    }

    internal static class Errors
    {
        public const string Denied = "denied";
        public const string Failed = "failed";
        public const string Unknown = "unknown";
    }
}

internal sealed class Envelope
{
    public int? Id { get; set; }

    public string? Op { get; set; }

    public JsonElement? Data { get; set; }

    /// <summary>On a failed request: one of <see cref="ServiceProtocol.Errors"/>.</summary>
    public string? Error { get; set; }

    public string? Message { get; set; }

    public T? Read<T>() => Data is { } d ? d.Deserialize<T>(ServiceProtocol.Json) : default;

    public static string Serialize(int? id, string? op, object? data = null, string? error = null, string? message = null) =>
        JsonSerializer.Serialize(new Envelope
        {
            Id = id,
            Op = op,
            Data = data is null ? null : JsonSerializer.SerializeToElement(data, ServiceProtocol.Json),
            Error = error,
            Message = message,
        }, ServiceProtocol.Json);
}

/// <summary>The machine-wide part of the settings that the service owns.</summary>
public sealed class ServiceSettings
{
    public List<UpsProfile> Ups { get; set; } = [];

    public PowerSettings Power { get; set; } = new();

    public LoggingSettings Logging { get; set; } = new();

    public List<WinNutNg.Core.Actions.EventAction> Actions { get; set; } = [];

    /// <summary>Null from an app that doesn't know it, which leaves the service's as they are.</summary>
    public AutoUpdateSettings? AutoUpdate { get; set; }

    /// <summary>MQTT and Prometheus. Null from an app that doesn't know them, which leaves the service's as they are.</summary>
    public IntegrationSettings? Integrations { get; set; }
}

/// <summary>
/// Settings to save, with the passwords that were typed in, in plain text, keyed by profile id, and the action secrets
/// (webhook URLs and the like) keyed by <see cref="WinNutNg.Core.Actions.ActionSecret.Key"/>.
/// </summary>
internal sealed record SetSettingsRequest(ServiceSettings Settings, Dictionary<Guid, string> Passwords,
    Dictionary<string, string>? Secrets = null);

/// <summary>An action to try with the Test event, with its secrets as in <see cref="SetSettingsRequest"/>.</summary>
internal sealed record TestActionRequest(WinNutNg.Core.Actions.EventAction Action, Dictionary<string, string>? Secrets);

/// <summary>
/// Secrets for a settings export, encrypted with <paramref name="Passphrase"/>: the service's own for the keys in
/// <paramref name="Stored"/> (see <see cref="Settings.SettingsTransfer"/>), and those typed in but not saved yet.
/// </summary>
internal sealed record ExportSecretsRequest(string Passphrase, List<string> Stored, Dictionary<string, string>? Typed);

internal sealed record ProfileRequest(Guid Id);

internal sealed record UpdatingDto(string Version);

/// <summary>An app asks the service to install <paramref name="Version"/>, a release it found newer than its own.</summary>
public sealed record InstallUpdateRequest(string Version);

internal sealed record DescriptionsRequest(Guid Id, List<string> Names);

internal sealed record HistoryRequest(DateTimeOffset? Since, DateTimeOffset? Until);

internal sealed record SamplesRequest(Guid Id, DateTimeOffset Since, DateTimeOffset Until, int MaxPoints);

internal sealed record EnergyRequest(DateOnly Since);

/// <summary>An instant command, or with <see cref="Variable"/> a change. Without a login, the service uses its own (administrators only).</summary>
internal sealed record ControlRequest(Guid Id, string? Command, string? Variable, string? Value, WinNutNg.Core.Control.ControlLogin? Login);

internal sealed record CancellationDto(PendingShutdown Pending, ShutdownCancelReason Reason);

internal sealed record HelloDto(int ProtocolVersion, string ServiceVersion, bool IsAdministrator, EngineStateDto State);

internal sealed record EngineStateDto(List<UpsInfoDto> Upses, PowerSettings Power, PendingShutdown? Pending)
{
    public static EngineStateDto Of(IUpsEngine engine) =>
        new([.. engine.Upses.Select(UpsInfoDto.Of)], engine.Power, engine.Pending);
}

internal sealed record SnapshotDto(
    string UpsName,
    DateTimeOffset Timestamp,
    Dictionary<string, string> Variables,
    bool IsStale,
    DateTimeOffset? OnBatterySince,
    bool ForcedShutdownAtStart,
    PowerOverrides? Overrides = null,
    UpsStatusCodes IgnoredFlags = UpsStatusCodes.None)
{
    public static SnapshotDto Of(UpsSnapshot s) =>
        new(s.UpsName, s.Timestamp, new Dictionary<string, string>(s.Variables, StringComparer.Ordinal), s.IsStale,
            s.OnBatterySince, s.ForcedShutdownAtStart, s.Overrides, s.IgnoredFlags);

    /// <summary>Everything else in a snapshot is derived from the variables and overrides, so rebuilding it gives the same values.</summary>
    public UpsSnapshot ToSnapshot() =>
        UpsSnapshot.FromVariables(UpsName, Variables, Timestamp, Overrides).Ignoring(IgnoredFlags) with
        {
            IsStale = IsStale,
            OnBatterySince = OnBatterySince,
            ForcedShutdownAtStart = ForcedShutdownAtStart,
        };
}

internal sealed record UpsEventDto(
    UpsEventKind Kind,
    Guid ProfileId,
    string UpsTitle,
    DateTimeOffset Time,
    SnapshotDto? Snapshot,
    string? Detail,
    bool Cleared)
{
    public static UpsEventDto Of(UpsEvent e) =>
        new(e.Kind, e.ProfileId, e.UpsTitle, e.Time, e.Snapshot is { } s ? SnapshotDto.Of(s) : null, e.Detail, e.Cleared);

    public UpsEvent ToEvent() => new(Kind, ProfileId, UpsTitle, Time, Snapshot?.ToSnapshot(), Detail, Cleared);
}

internal sealed record UpsInfoDto(
    UpsProfile Profile,
    MonitorState State,
    SnapshotDto? Snapshot,
    string? LastError,
    string? ServerVersionShort,
    bool IsEncrypted,
    bool IsLoggedIn)
{
    public static UpsInfoDto Of(UpsInfo i)
    {
        var profile = i.Profile.Clone();
        profile.ProtectedPassword = null;
        return new(profile, i.State, i.Snapshot is { } s ? SnapshotDto.Of(s) : null, i.LastError, i.ServerVersionShort,
            i.IsEncrypted, i.IsLoggedIn);
    }

    public UpsInfo ToInfo() => new(Profile, State, Snapshot?.ToSnapshot(), LastError, ServerVersionShort, IsEncrypted, IsLoggedIn);
}

/// <summary>The service refused or failed a request.</summary>
public sealed class ServiceRequestException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    public bool IsDenied => Code == ServiceProtocol.Errors.Denied;

    /// <summary>The service doesn't know or can't do this request, an older version, say.</summary>
    public bool IsUnsupported => Code == ServiceProtocol.Errors.Unknown;
}
