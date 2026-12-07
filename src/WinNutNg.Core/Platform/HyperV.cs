using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using WinNutNg.Core.Settings;

namespace WinNutNg.Core.Platform;

/// <summary>A Hyper-V guest: its id (a GUID) and the name Hyper-V Manager shows.</summary>
public sealed record VirtualMachine(string Id, string Name);

/// <summary>This computer's Hyper-V, as far as stopping guests goes. <see cref="WmiHyperV"/> is the real one.</summary>
public interface IHyperVHost
{
    IReadOnlyList<VirtualMachine> Running();

    /// <summary>Asks Hyper-V to save or shut down the guest; returns at once, before it is done. Throws if refused.</summary>
    /// <returns>The action taken: <see cref="VirtualMachineAction.Save"/> for a guest that can't be shut down.</returns>
    VirtualMachineAction RequestStop(VirtualMachine vm, VirtualMachineAction action);

    /// <summary>Whether the guest is off or saved (or gone).</summary>
    bool IsStopped(VirtualMachine vm);
}

/// <summary>What became of the guests: stopped in time, still running when the time was up, or refused.</summary>
public sealed record VirtualMachineReport(IReadOnlyList<string> Stopped, IReadOnlyList<string> Unfinished, IReadOnlyList<string> Failed);

/// <summary>Saves or shuts down the guests the settings name, and waits for them up to the time limit.</summary>
public static partial class VirtualMachineStopper
{
    /// <summary>The guests the settings ask for, among those running.</summary>
    public static IReadOnlyList<VirtualMachine> Chosen(IReadOnlyList<VirtualMachine> running, VirtualMachineSettings settings)
    {
        ArgumentNullException.ThrowIfNull(running);
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Names.Count == 0
            ? running
            : [.. running.Where(vm => settings.Names.Contains(vm.Name, StringComparer.OrdinalIgnoreCase))];
    }

    public static async Task<VirtualMachineReport> StopAsync(IHyperVHost host, VirtualMachineSettings settings, ILogger log,
        TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(log);
        time ??= TimeProvider.System;
        var deadline = time.GetUtcNow() + TimeSpan.FromSeconds(settings.TimeLimitSeconds);
        var failed = new List<string>();
        var waiting = new List<VirtualMachine>();
        IReadOnlyList<VirtualMachine> chosen;
        try
        {
            chosen = await Task.Run(() => Chosen(host.Running(), settings), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsHyperVProblem(ex))
        {
            LogListFailed(log, ex);
            return new([], [], ["(the list of guests)"]);
        }

        foreach (var vm in chosen)
        {
            try
            {
                var done = await Task.Run(() => host.RequestStop(vm, settings.Action), cancellationToken).ConfigureAwait(false);
                LogStopping(log, vm.Name, done);
                waiting.Add(vm);
            }
            catch (Exception ex) when (IsHyperVProblem(ex))
            {
                LogStopFailed(log, ex, vm.Name);
                failed.Add(vm.Name);
            }
        }

        var stopped = new List<string>();
        while (waiting.Count > 0)
        {
            foreach (var vm in waiting.ToList())
            {
                bool off;
                try
                {
                    off = await Task.Run(() => host.IsStopped(vm), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsHyperVProblem(ex))
                {
                    LogStopFailed(log, ex, vm.Name);
                    failed.Add(vm.Name);
                    waiting.Remove(vm);
                    continue;
                }

                if (off)
                {
                    LogStopped(log, vm.Name);
                    stopped.Add(vm.Name);
                    waiting.Remove(vm);
                }
            }

            if (waiting.Count == 0 || time.GetUtcNow() >= deadline)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), time, cancellationToken).ConfigureAwait(false);
        }

        if (waiting.Count > 0)
        {
            LogTimeUp(log, settings.TimeLimitSeconds, string.Join(", ", waiting.Select(v => v.Name)));
        }

        return new(stopped, [.. waiting.Select(v => v.Name)], failed);
    }

    private static bool IsHyperVProblem(Exception ex) =>
        ex is ManagementException or COMException or UnauthorizedAccessException or InvalidOperationException or InvalidCastException
            or FormatException;

    [LoggerMessage(LogLevel.Warning, "Hyper-V: couldn't list the guests")]
    private static partial void LogListFailed(ILogger logger, Exception ex);

    [LoggerMessage(LogLevel.Warning, "Hyper-V: asked to {Action} the guest {Name}")]
    private static partial void LogStopping(ILogger logger, string name, VirtualMachineAction action);

    [LoggerMessage(LogLevel.Information, "Hyper-V: the guest {Name} is stopped")]
    private static partial void LogStopped(ILogger logger, string name);

    [LoggerMessage(LogLevel.Warning, "Hyper-V: couldn't stop the guest {Name}")]
    private static partial void LogStopFailed(ILogger logger, Exception ex, string name);

    [LoggerMessage(LogLevel.Warning, "Hyper-V: after {Seconds} s these guests are still running and are left to Hyper-V's own stop action: {Names}")]
    private static partial void LogTimeUp(ILogger logger, int seconds, string names);
}

/// <summary>Hyper-V through WMI (<c>root\virtualization\v2</c>). Needs an administrator, so the service.</summary>
public sealed class WmiHyperV : IHyperVHost
{
    private const string Scope = @"root\virtualization\v2";

    // Msvm_ComputerSystem.EnabledState and RequestStateChange values.
    private const ushort StateRunning = 2;
    private const ushort StateOff = 3;
    private const ushort StateSaved = 6;

    /// <summary>The real thing, or null where Hyper-V isn't installed or can't be reached.</summary>
    public static WmiHyperV? IfAvailable()
    {
        try
        {
            new ManagementScope(Scope).Connect();
            return new WmiHyperV();
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public IReadOnlyList<VirtualMachine> Running()
    {
        using var searcher = new ManagementObjectSearcher(Scope,
            string.Create(CultureInfo.InvariantCulture,
                $"SELECT Name, ElementName FROM Msvm_ComputerSystem WHERE Caption = 'Virtual Machine' AND EnabledState = {StateRunning}"));
        using var found = searcher.Get();
        return [.. found.Cast<ManagementObject>().Select(vm =>
        {
            using (vm)
            {
                return new VirtualMachine((string)vm["Name"], (string)vm["ElementName"]);
            }
        })];
    }

    public VirtualMachineAction RequestStop(VirtualMachine vm, VirtualMachineAction action)
    {
        ArgumentNullException.ThrowIfNull(vm);
        if (action == VirtualMachineAction.ShutDown)
        {
            using var shutdown = Find("Msvm_ShutdownComponent", "SystemName", vm.Id);
            if (shutdown is not null)
            {
                using var input = shutdown.GetMethodParameters("InitiateShutdown");
                input["Force"] = true;
                input["Reason"] = "WinNUT-ng: power failure";
                using var output = shutdown.InvokeMethod("InitiateShutdown", input, null);
                Check(output, vm, "shut down");
                return VirtualMachineAction.ShutDown;
            }

            // No integration services: the guest can't be asked to shut down, so it is saved.
        }

        using var system = Find("Msvm_ComputerSystem", "Name", vm.Id)
            ?? throw new InvalidOperationException($"The guest {vm.Name} wasn't found.");
        using var change = system.GetMethodParameters("RequestStateChange");
        change["RequestedState"] = StateSaved;
        using var result = system.InvokeMethod("RequestStateChange", change, null);
        Check(result, vm, "save");
        return VirtualMachineAction.Save;
    }

    public bool IsStopped(VirtualMachine vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        using var system = Find("Msvm_ComputerSystem", "Name", vm.Id);
        return system is null || Convert.ToUInt16(system["EnabledState"], CultureInfo.InvariantCulture) is StateOff or StateSaved;
    }

    private static ManagementObject? Find(string className, string key, string id)
    {
        // The id is a GUID, checked, so it can go into the query as it is.
        if (!Guid.TryParse(id, out var guid))
        {
            throw new FormatException($"\"{id}\" isn't a guest id.");
        }

        using var searcher = new ManagementObjectSearcher(Scope,
            string.Create(CultureInfo.InvariantCulture, $"SELECT * FROM {className} WHERE {key} = '{guid.ToString("D").ToUpperInvariant()}'"));
        using var found = searcher.Get();
        return found.Cast<ManagementObject>().FirstOrDefault();
    }

    /// <summary>0 is done, 4096 is "started as a job", which <see cref="IsStopped"/> then follows.</summary>
    private static void Check(ManagementBaseObject output, VirtualMachine vm, string what)
    {
        var code = Convert.ToUInt32(output["ReturnValue"], CultureInfo.InvariantCulture);
        if (code is not (0 or 4096))
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Hyper-V refused to {what} {vm.Name} (code {code})."));
        }
    }
}
