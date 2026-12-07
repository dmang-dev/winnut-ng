using System.Runtime.InteropServices;
using WinNutNg.Core.Integrations;
using WinNutNg.Core.Remote;

namespace WinNutNg.App.Services;

/// <summary>
/// <c>WinNUT-ng.exe --status [--json]</c>: prints each UPS's state and this computer's from the running service, or else
/// from the app running in this session, without opening a window. The exit code says how things stand, for scripts:
/// 0 on mains, 1 on battery, 2 low battery or a shutdown under way, 3 no connection to a UPS, 4 WinNUT-ng not running.
/// </summary>
internal static partial class CommandLineStatus
{
    public const string Switch = "--status";

    public static int Run(string[] args)
    {
        _ = AttachConsole(AttachParentProcess);
        try
        {
            var json = StatusPipe.ReadAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            if (json is null)
            {
                Console.Error.WriteLine("WinNUT-ng isn't running: neither the service nor the app in this session answered.");
                return StatusReport.NotRunning;
            }

            var asJson = args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
            Console.Out.Write(asJson ? json + Environment.NewLine : StatusReport.Text(json));
            return StatusReport.ExitCode(json);
        }
        catch (System.Text.Json.JsonException ex)
        {
            Console.Error.WriteLine($"WinNUT-ng's answer couldn't be read: {ex.Message}");
            return StatusReport.NotRunning;
        }
        finally
        {
            Console.Out.Flush();
        }
    }

    private const int AttachParentProcess = -1;

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int processId);
}
