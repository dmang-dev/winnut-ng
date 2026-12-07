using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using WinNutNg.Core.Updates;

namespace WinNutNg.App.Services;

/// <summary>The parts of updating that touch this computer: how WinNUT-ng is installed, and running the new version.</summary>
internal static partial class Updater
{
    /// <summary>The MSI's UpgradeCode (installer/Package.wxs). It stays the same for every version.</summary>
    private const string UpgradeCode = "{6B0F3C2E-4D1A-4E7B-9A55-2C8F1D7E3B90}";

    /// <summary>Passed to the new portable exe: wait for this process to end before starting.</summary>
    public const string WaitForArgument = "--wait-for";

    private static readonly Lazy<InstallKind> DetectedKind = new(Detect);

    public static InstallKind Kind => DetectedKind.Value;

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, UpdatePackage.ExeName);

    /// <summary>Where downloads go; a new download replaces what is there.</summary>
    public static string DownloadFolder => Path.Combine(Path.GetTempPath(), "WinNUT-ng-update");

    private static InstallKind Detect()
    {
        // The MSI has no folder choice, so an installed MSI means the app is in Program Files\WinNUT-ng.
        var msiExe = IsMsiInstalled()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinNUT-ng", UpdatePackage.ExeName)
            : null;
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var chocolatey = Environment.GetEnvironmentVariable("ChocolateyInstall") is { Length: > 0 } c ? c : Path.Combine(programData, "chocolatey");
        string?[] scoop =
        [
            Environment.GetEnvironmentVariable("SCOOP") is { Length: > 0 } s ? s : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop"),
            Environment.GetEnvironmentVariable("SCOOP_GLOBAL") is { Length: > 0 } g ? g : Path.Combine(programData, "scoop"),
        ];
        return UpdatePackage.Detect(ExePath, msiExe, Directory.Exists(Path.Combine(chocolatey, "lib", "winnut-ng")), scoop);
    }

    private static bool IsMsiInstalled()
    {
        var product = new char[39];
        return MsiEnumRelatedProducts(UpgradeCode, 0, 0, product) == 0;
    }

    /// <summary>
    /// Runs the new MSI with a progress bar. Windows asks for permission; Restart Manager closes this app for the
    /// upgrade and starts it again afterwards (see App's RegisterApplicationRestart). The MSI keeps the service if it
    /// was installed.
    /// </summary>
    /// <remarks>
    /// The installer asks for permission part way through, half a minute or more after it starts. By then its window
    /// may not be allowed to come to the front, and Windows then only flashes the prompt on the taskbar, where it can
    /// go unseen until the install is given up. This app, in front since Update now was clicked, lets the installer
    /// take the foreground. The installer elevates itself rather than being started elevated, so that Restart Manager
    /// starts this app again as the user, not as an administrator.
    /// </remarks>
    public static Process StartMsi(string msiPath, string logPath)
    {
        var installer = Process.Start(new ProcessStartInfo("msiexec.exe")
        {
            ArgumentList = { "/i", msiPath, "/passive", "/norestart", "/l*v", logPath },
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("msiexec didn't start.");
        _ = AllowSetForegroundWindow(installer.Id);
        return installer;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);

    /// <summary>
    /// Puts the new portable exe in place of this one. Windows lets a running exe be renamed, so this one moves aside
    /// to WinNUT-ng.exe.old, which the new version deletes when it starts. Throws if the folder can't be written to.
    /// </summary>
    public static void ReplacePortableExe(string newExe)
    {
        var exe = ExePath;
        var old = exe + ".old";
        File.Delete(old);
        File.Move(exe, old);
        try
        {
            File.Copy(newExe, exe);
        }
        catch
        {
            File.Move(old, exe);
            throw;
        }
    }

    /// <summary>Starts the replaced exe with the arguments this one had, once this process has ended.</summary>
    public static void StartReplacement()
    {
        var info = new ProcessStartInfo(ExePath) { UseShellExecute = false };
        var args = Environment.GetCommandLineArgs().Skip(1).ToList();
        var wait = args.FindIndex(a => a.Equals(WaitForArgument, StringComparison.OrdinalIgnoreCase));
        if (wait >= 0)
        {
            args.RemoveRange(wait, Math.Min(2, args.Count - wait));
        }

        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        info.ArgumentList.Add(WaitForArgument);
        info.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Process.Start(info)?.Dispose();
    }

    /// <summary>After a portable update: waits for the old version to exit, and removes its file.</summary>
    public static void FinishPortableUpdate(string[] args)
    {
        var index = Array.FindIndex(args, a => a.Equals(WaitForArgument, StringComparison.OrdinalIgnoreCase));
        if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out var pid))
        {
            try
            {
                using var old = Process.GetProcessById(pid);
                old.WaitForExit(TimeSpan.FromSeconds(30));
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
        }

        try
        {
            File.Delete(ExePath + ".old");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still in use, or a folder we can't write to: try again next time.
        }
    }

    /// <summary>Removes what the last update downloaded and unpacked. A file still in use stays until next time.</summary>
    public static void DeleteDownloads()
    {
        try
        {
            if (Directory.Exists(DownloadFolder))
            {
                Directory.Delete(DownloadFolder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Try again next time.
        }
    }

    [LibraryImport("msi.dll", EntryPoint = "MsiEnumRelatedProductsW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiEnumRelatedProducts(string upgradeCode, uint reserved, uint index, [Out] char[] productCode);
}
