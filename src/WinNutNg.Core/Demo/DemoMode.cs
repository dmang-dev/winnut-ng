using System.Text.Json;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Demo;

/// <summary>
/// Demo mode (<c>--demo</c>): WinNUT-ng watches <see cref="DemoUps"/>, served by <see cref="DemoServer"/>, so it can be
/// tried, and the countdown seen, without a NUT server. It keeps its settings, logs and history in a folder of its own
/// that starts empty each time, and never carries out a power action.
/// </summary>
public static class DemoMode
{
    public const string Switch = "--demo";

    /// <summary>Where a demo keeps its data: under %TEMP%, apart from the real settings.</summary>
    public static string DataDirectory => Path.Combine(Path.GetTempPath(), "WinNUT-ng-demo");

    /// <summary>
    /// Points the data folders (<see cref="AppPaths"/>) at <see cref="DataDirectory"/>, so nothing the demo does reaches
    /// the real settings, and returns the real settings' language and theme, so the demo looks like the app the user knows.
    /// </summary>
    public static (string Language, AppTheme Theme) Enter()
    {
        var real = ReadQuietly(new SettingsStore().FilePath);
        Environment.SetEnvironmentVariable(AppPaths.HomeOverrideVariable, DataDirectory);
        return (real?.General.Language ?? string.Empty, real?.General.Theme ?? AppTheme.System);
    }

    /// <summary>Empties the demo's folder, so each demo starts as a new user would. Files still in use are left.</summary>
    public static void Clear()
    {
        if (!Directory.Exists(DataDirectory))
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(DataDirectory))
        {
            try
            {
                if (Directory.Exists(entry))
                {
                    Directory.Delete(entry, recursive: true);
                }
                else
                {
                    File.Delete(entry);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use: harmless, the demo overwrites its settings anyway.
            }
        }
    }

    /// <summary>
    /// The demo's settings: the simulated UPS, the default shutdown limits and countdown, test mode on, and nothing that
    /// reaches outside (no update check, no start with Windows).
    /// </summary>
    public static AppSettings CreateSettings(int port, string language = "", AppTheme theme = AppTheme.System)
    {
        var settings = new AppSettings();
        settings.Ups.Add(new UpsProfile
        {
            DisplayName = "Demo UPS",
            Host = "127.0.0.1",
            Port = port,
            UpsName = DemoUps.Name,
            PollIntervalSeconds = 1,
        });
        settings.Power.TestMode = true;
        settings.General.Language = language;
        settings.General.Theme = theme;
        settings.General.StartWithWindows = false;
        settings.General.StartMinimized = false;
        settings.Updates.CheckOnStartup = false;
        return settings.Normalize();
    }

    // Unlike SettingsStore.Load, never sets a damaged file aside: the demo leaves the real settings exactly as they are.
    private static AppSettings? ReadQuietly(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), SettingsStore.JsonOptions) : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
