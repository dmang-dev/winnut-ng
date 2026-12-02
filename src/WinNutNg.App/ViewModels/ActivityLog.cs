using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace WinNutNg.App.ViewModels;

public sealed record ActivityEntry(DateTimeOffset Time, string Source, string Message, Severity Severity)
{
    public string TimeText => Time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
}

/// <summary>The user-facing event history shown on the dashboard. UI thread only.</summary>
public sealed partial class ActivityLog(ILogger logger)
{
    private const int Capacity = 200;

    public ObservableCollection<ActivityEntry> Entries { get; } = [];

    public void Add(string source, string message, Severity severity = Severity.Neutral)
    {
        Entries.Insert(0, new ActivityEntry(DateTimeOffset.Now, source, message, severity));
        while (Entries.Count > Capacity)
        {
            Entries.RemoveAt(Entries.Count - 1);
        }

        var level = severity switch
        {
            Severity.Critical => LogLevel.Warning,
            Severity.Caution => LogLevel.Warning,
            _ => LogLevel.Information,
        };
        LogEntry(logger, level, source, message);
    }

    [LoggerMessage("{Source}: {Message}")]
    private static partial void LogEntry(ILogger logger, LogLevel level, string source, string message);
}
