using Microsoft.Extensions.Logging;
using WinNutNg.Core.Logging;

namespace WinNutNg.Core.Tests;

public sealed partial class FileLoggerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winnutng-logtest-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Two_writers_on_one_file_keep_every_line()
    {
        // Two processes logging to the same day's file, like the tray app and the elevated settings window used to.
        using (var first = new FileLoggerProvider(_dir, () => LogLevel.Information, 14))
        using (var second = new FileLoggerProvider(_dir, () => LogLevel.Information, 14))
        {
            var a = first.CreateLogger("A");
            var b = second.CreateLogger("B");
            for (var i = 0; i < 20; i++)
            {
                LogFirst(a, i);
                LogSecond(b, i);
            }
        }

        var lines = File.ReadAllLines(Directory.GetFiles(_dir).Single());
        Assert.Equal(40, lines.Length);
        Assert.All(lines, l => Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} \[INF\] [AB]: (first|second) \d+$", l));
    }

    [Fact]
    public void A_prefix_gets_its_own_file()
    {
        using (var app = new FileLoggerProvider(_dir, () => LogLevel.Information, 14))
        using (var settings = new FileLoggerProvider(_dir, () => LogLevel.Information, 14, "winnut-ng-settings"))
        {
            LogFirst(app.CreateLogger("App"), 0);
            LogSecond(settings.CreateLogger("Settings"), 0);
        }

        var names = Directory.GetFiles(_dir).Select(Path.GetFileName).Order().ToArray();
        Assert.Equal(2, names.Length);
        Assert.StartsWith("winnut-ng-2", names[0], StringComparison.Ordinal);
        Assert.StartsWith("winnut-ng-settings-", names[1], StringComparison.Ordinal);
    }

    [LoggerMessage(LogLevel.Information, "first {Index}")]
    private static partial void LogFirst(ILogger logger, int index);

    [LoggerMessage(LogLevel.Information, "second {Index}")]
    private static partial void LogSecond(ILogger logger, int index);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
