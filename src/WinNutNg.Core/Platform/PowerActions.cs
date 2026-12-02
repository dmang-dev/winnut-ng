using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinNutNg.Core.Platform;

public enum PowerAction
{
    Shutdown,
    Sleep,
    Hibernate,
}

/// <summary>Shuts down, sleeps or hibernates Windows.</summary>
public static partial class PowerActions
{
    public static void Execute(PowerAction action, bool forceCloseApplications)
    {
        switch (action)
        {
            case PowerAction.Shutdown:
                using (Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                    Arguments = forceCloseApplications ? "/s /f /t 0 /d u:6:12" : "/s /t 0 /d u:6:12",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }))
                {
                }

                break;
            case PowerAction.Sleep:
            case PowerAction.Hibernate:
                if (!SetSuspendState(action == PowerAction.Hibernate, forceCloseApplications, false))
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, null);
        }
    }

    [LibraryImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetSuspendState(
        [MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
        [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);
}
