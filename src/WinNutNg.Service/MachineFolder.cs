using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;

namespace WinNutNg.Service;

/// <summary>
/// Keeps <c>%ProgramData%\WinNUT-ng</c> readable and writable by Administrators and SYSTEM only. It holds the UPS
/// password, encrypted for the machine, so no other account may read it, and the settings decide when this computer
/// shuts down, so no other account may change them. Without the service, an installer import may let users read it, as
/// the settings each new user starts from.
/// </summary>
public static class MachineFolder
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>Creates the folder, or locks down an existing one. Returns a note to log when something was set aside.</summary>
    public static string? Secure(string path, bool readableByUsers = false)
    {
        string? note = null;
        var folder = new DirectoryInfo(path);
        if (folder.Exists && !IsTrusted(folder))
        {
            // Users may create folders in ProgramData. One made before the service could have been seeded with settings
            // or links by someone else; don't use anything in it.
            var aside = $"{path}.untrusted-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
            folder.MoveTo(aside);
            note = $"{path} was not owned by Administrators or SYSTEM and was moved to {aside}.";
            folder = new DirectoryInfo(path);
        }

        var security = Locked(readableByUsers);
        if (!folder.Exists)
        {
            folder.Create(security);
        }
        else
        {
            folder.SetAccessControl(security);
        }

        return note;
    }

    private static DirectorySecurity Locked(bool readableByUsers)
    {
        var security = new DirectorySecurity();
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { System, Administrators })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        if (readableByUsers)
        {
            security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        return security;
    }

    private static bool IsTrusted(DirectoryInfo folder)
    {
        var owner = folder.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        return owner is not null && (owner.Equals(System) || owner.Equals(Administrators));
    }
}
