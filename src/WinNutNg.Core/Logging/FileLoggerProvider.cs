using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace WinNutNg.Core.Logging;

/// <summary>Writes one log file per day and deletes files older than the retention period.</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly Lock _sync = new();
    private readonly string _directory;
    private readonly Func<LogLevel> _minimumLevel;
    private readonly string _prefix;
    private StreamWriter? _writer;
    private DateOnly _currentDay;

    /// <param name="prefix">Start of the file name; a process that runs beside the app (the elevated settings window)
    /// passes its own, so the two don't write into one file.</param>
    public FileLoggerProvider(string directory, Func<LogLevel> minimumLevel, int retainDays, string prefix = "winnut-ng")
    {
        _directory = directory;
        _minimumLevel = minimumLevel;
        _prefix = prefix;
        Directory.CreateDirectory(directory);
        Prune(retainDays);
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    private void Write(LogLevel level, string category, string message, Exception? exception)
    {
        var now = DateTime.Now;
        var line = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(" [").Append(Abbreviate(level)).Append("] ")
            .Append(category.AsSpan(category.LastIndexOf('.') + 1))
            .Append(": ")
            .Append(message);
        if (exception is not null)
        {
            line.AppendLine().Append(exception);
        }

        lock (_sync)
        {
            var today = DateOnly.FromDateTime(now);
            if (_writer is null || today != _currentDay)
            {
                _writer?.Dispose();
                var path = Path.Combine(_directory, $"{_prefix}-{now:yyyyMMdd}.log");
                _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8)
                {
                    AutoFlush = true,
                };
                _currentDay = today;
            }

            // Another process may have appended since our last line; FileMode.Append only seeks once, at open.
            _writer.BaseStream.Seek(0, SeekOrigin.End);
            _writer.WriteLine(line);
        }
    }

    private void Prune(int retainDays)
    {
        var cutoff = DateTime.Now.AddDays(-Math.Max(1, retainDays));
        foreach (var file in Directory.EnumerateFiles(_directory, $"{_prefix}-*.log"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
            catch (IOException)
            {
                // In use or gone; try again next start.
            }
        }
    }

    private static string Abbreviate(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "???",
    };

    public void Dispose()
    {
        lock (_sync)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= owner._minimumLevel();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                owner.Write(logLevel, category, formatter(state, exception), exception);
            }
        }
    }
}
