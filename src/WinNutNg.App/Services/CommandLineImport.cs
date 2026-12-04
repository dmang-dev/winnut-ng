using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using WinNutNg.Core.Settings;
using WinNutNg.Service;

namespace WinNutNg.App.Services;

/// <summary>
/// <c>WinNUT-ng.exe --import file [--machine] [--passphrase-file file | --passphrase text]</c>: imports a settings
/// export without opening a window, for deployment. Without <c>--machine</c> it replaces this user's settings (tray
/// mode). With it, an administrator (or the installer, as SYSTEM) sets the machine's settings: the service's, or in tray
/// mode the ones each new user starts from. The passphrase can also come from <c>WINNUTNG_PASSPHRASE</c>. Messages go
/// to the console it was started from, in English like the logs; the exit code says how it went.
/// </summary>
internal static partial class CommandLineImport
{
    public const string Switch = "--import";

    public const string PassphraseVariable = "WINNUTNG_PASSPHRASE";

    public const int Imported = 0;
    public const int Failed = 1;
    public const int WrongPassphrase = 2;
    public const int NotHere = 3;
    public const int NeedsAdministrator = 4;

    public static bool IsRequested(string[] args) => args.Any(a => a.Equals(Switch, StringComparison.OrdinalIgnoreCase));

    public static int Run(string[] args)
    {
        _ = AttachConsole(AttachParentProcess);
        try
        {
            return Import(args);
        }
        finally
        {
            Console.Out.Flush();
        }
    }

    private static int Import(string[] args)
    {
        var file = Value(args, Switch);
        if (string.IsNullOrWhiteSpace(file))
        {
            return Fail(Failed, "Usage: WinNUT-ng.exe --import <settings file> [--machine] [--passphrase-file <file>]");
        }

        var machine = args.Any(a => a.Equals("--machine", StringComparison.OrdinalIgnoreCase));
        string json;
        string? passphrase;
        try
        {
            json = File.ReadAllText(file);
            passphrase = Passphrase(args);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Fail(Failed, $"Could not read the file. {ex.Message}");
        }

        AppSettings settings;
        bool secretsLeftOut;
        try
        {
            (settings, secretsLeftOut) = SettingsDeployment.Read(json, passphrase, machine);
        }
        catch (SettingsTransferException ex)
        {
            return Fail(ex.Error == SettingsTransferError.WrongPassphrase ? WrongPassphrase : Failed, $"{file}: {ex.Message}");
        }

        return machine ? ImportForMachine(file, settings, secretsLeftOut) : ImportForUser(file, settings, secretsLeftOut);
    }

    private static int ImportForUser(string file, AppSettings settings, bool secretsLeftOut)
    {
        if (ServiceMode.IsInstalled)
        {
            return Fail(NotHere, "The WinNUT-ng service is installed, so it holds the settings. Run this as an administrator with --machine.");
        }

        if (SingleInstance.IsRunning)
        {
            return Fail(NotHere, "WinNUT-ng is running. Close it (right-click its tray icon, Exit) and import again.");
        }

        var store = new SettingsStore();
        try
        {
            store.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(Failed, $"Could not write {store.FilePath}: {ex.Message}");
        }

        Done(file, settings, store.FilePath, secretsLeftOut);
        return Imported;
    }

    private static int ImportForMachine(string file, AppSettings settings, bool secretsLeftOut)
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                return Fail(NeedsAdministrator, "--machine needs an administrator: run it from an elevated prompt.");
            }
        }

        // With the service, only it and administrators may read the settings. Without, users read them once, as the
        // start of their own settings; their passwords are then readable by every account on this computer.
        var service = IsServiceRegistered();
        var path = SettingsDeployment.MachineSettingsPath;
        try
        {
            if (MachineFolder.Secure(Path.GetDirectoryName(path)!, readableByUsers: !service) is { } note)
            {
                Console.WriteLine(note);
            }

            new SettingsStore(path).Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Fail(Failed, $"Could not write {path}: {ex.Message}");
        }

        Done(file, settings, path, secretsLeftOut);
        if (service)
        {
            RestartService();
        }
        else
        {
            Console.WriteLine("Each user who hasn't used WinNUT-ng on this computer yet starts with these settings.");
        }

        return Imported;
    }

    /// <summary>A running service read its settings when it started: restart it so it uses the new ones.</summary>
    private static void RestartService()
    {
        try
        {
            using var service = new ServiceController(ServiceHost.ServiceName);
            if (service.Status != ServiceControllerStatus.Running)
            {
                return;
            }

            Console.WriteLine("Restarting the WinNUT-ng service.");
            service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            service.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.ServiceProcess.TimeoutException)
        {
            Console.Error.WriteLine($"The service couldn't be restarted ({ex.Message}). It uses the new settings once it starts again.");
        }
    }

    private static bool IsServiceRegistered()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceHost.ServiceName);
        return key is not null;
    }

    private static string? Passphrase(string[] args)
    {
        if (Value(args, "--passphrase-file") is { } passphraseFile)
        {
            return File.ReadLines(passphraseFile).FirstOrDefault()?.TrimEnd('\r', '\n');
        }

        if (Value(args, "--passphrase") is { Length: > 0 } passphrase)
        {
            return passphrase;
        }

        return Environment.GetEnvironmentVariable(PassphraseVariable) is { Length: > 0 } fromEnvironment ? fromEnvironment : null;
    }

    private static string? Value(string[] args, string name)
    {
        var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static void Done(string file, AppSettings settings, string path, bool secretsLeftOut)
    {
        Console.WriteLine($"Imported {file} into {path}: {settings.Ups.Count} UPS(es), {settings.Actions.Count} event action(s).");
        if (secretsLeftOut)
        {
            Console.WriteLine($"The file's passwords were left out: give its passphrase with --passphrase-file or {PassphraseVariable}.");
        }
    }

    private static int Fail(int code, string message)
    {
        Console.Error.WriteLine(message);
        return code;
    }

    private const int AttachParentProcess = -1;

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int processId);
}
