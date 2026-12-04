using Microsoft.Win32;
using WinNutNg.Core.Remote;
using WinNutNg.Service;

namespace WinNutNg.App.Services;

/// <summary>Whether this app is a client of the WinNUT-ng service, or monitors on its own (tray mode).</summary>
internal static class ServiceMode
{
    /// <summary>A pipe name set for testing, served by <c>--service-console</c> in a normal session.</summary>
    public static bool IsPipeOverridden => Environment.GetEnvironmentVariable(ServiceProtocol.PipeNameVariable) is { Length: > 0 };

    /// <summary>
    /// The service is installed (running or not). Then the service does the monitoring, so this app must not shut the
    /// computer down a second time.
    /// </summary>
    public static bool IsInstalled
    {
        get
        {
#if DEBUG
            // Development on a computer that has the service installed: run in tray mode anyway.
            if (Environment.GetEnvironmentVariable("WINNUTNG_TRAY") == "1")
            {
                return false;
            }
#endif

            if (IsPipeOverridden)
            {
                return true;
            }

            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceHost.ServiceName);
            return key is not null;
        }
    }
}
