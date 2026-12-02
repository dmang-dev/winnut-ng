using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinNutNg.Core.Settings;

/// <summary>Loads and saves <see cref="AppSettings"/> as JSON, writing atomically so a crash cannot corrupt the file.</summary>
public sealed class SettingsStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public SettingsStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(AppPaths.RoamingDataDirectory, "settings.json");
    }

    public string FilePath { get; }

    public bool Exists => File.Exists(FilePath);

    /// <summary>Set when the last <see cref="Load"/> found an unreadable file; the bad file is kept next to it.</summary>
    public string? LoadError { get; private set; }

    public AppSettings Load()
    {
        LoadError = null;
        if (!File.Exists(FilePath))
        {
            return new AppSettings().Normalize();
        }

        try
        {
            var json = File.ReadAllText(FilePath);
            return (JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings()).Normalize();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            var backup = $"{FilePath}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(FilePath, backup, overwrite: true);
            LoadError = $"The settings file could not be read and was set aside as {Path.GetFileName(backup)}: {ex.Message}";
            return new AppSettings().Normalize();
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Normalize();
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);

        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temp, FilePath, overwrite: true);
    }

    /// <summary>A deep copy for editing, so cancelling a dialog leaves the live settings untouched.</summary>
    public static AppSettings Clone(AppSettings settings) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, JsonOptions), JsonOptions)!.Normalize();
}

public static class AppPaths
{
    public const string AppFolderName = "WinNUT-ng";

    /// <summary>When set, keeps settings and logs in this folder instead (portable use, testing).</summary>
    public const string HomeOverrideVariable = "WINNUTNG_HOME";

    private static string? HomeOverride =>
        Environment.GetEnvironmentVariable(HomeOverrideVariable) is { Length: > 0 } home ? Path.GetFullPath(home) : null;

    public static string RoamingDataDirectory =>
        HomeOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppFolderName);

    public static string LocalDataDirectory =>
        HomeOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolderName);

    public static string LogDirectory => Path.Combine(LocalDataDirectory, "logs");

    /// <summary>The service's settings and logs: <c>%ProgramData%\WinNUT-ng</c>, or <c>service</c> under the override.</summary>
    public static string MachineDataDirectory =>
        HomeOverride is { } home
            ? Path.Combine(home, "service")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppFolderName);

    /// <summary>True when <see cref="HomeOverrideVariable"/> redirects the data folders (portable use, testing).</summary>
    public static bool IsOverridden => HomeOverride is not null;
}
