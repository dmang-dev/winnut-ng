using System.Security.AccessControl;
using System.Security.Principal;

namespace WinNutNg.Core.Actions;

/// <summary>
/// Whether a program is safe to run as SYSTEM: only Administrators, SYSTEM or TrustedInstaller may own it, change it,
/// or replace it. Otherwise any user who can write the file (or its folder) could have the service run their code as
/// SYSTEM.
/// </summary>
public static class TrustedFile
{
    private static readonly SecurityIdentifier[] Trusted =
    [
        new(WellKnownSidType.LocalSystemSid, null),
        new(WellKnownSidType.BuiltinAdministratorsSid, null),
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"), // NT SERVICE\TrustedInstaller
    ];

    // GENERIC_ALL and GENERIC_WRITE, which an ACE can hold unmapped.
    private const FileSystemRights Generic = (FileSystemRights)0x10000000 | (FileSystemRights)0x40000000;

    // Rights on the file or its own folder that let someone change what runs: write it, add a file next to it (a .bat
    // or .ps1 can call its neighbours), delete or rename it, or take it over.
    private const FileSystemRights Modify =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | Generic;

    // Rights on the folders further up that let someone swap the folder below for one of their own: rename or delete it,
    // or take the folder over. Creating new folders (as Users may in C:\) changes nothing that exists.
    private const FileSystemRights Replace =
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | (FileSystemRights)0x10000000;

    /// <summary>Null when the file is safe to run as SYSTEM, otherwise why not, naming the file or folder and the account.</summary>
    public static string? Check(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            return $"{path} doesn't exist.";
        }

        if (Problem(file.FullName, file.GetAccessControl(), Modify) is { } fileProblem)
        {
            return fileProblem;
        }

        var level = 0;
        for (var folder = file.Directory; folder is not null; folder = folder.Parent, level++)
        {
            if (Problem(folder.FullName, folder.GetAccessControl(), level == 0 ? Modify : Replace) is { } folderProblem)
            {
                return folderProblem;
            }
        }

        return null;
    }

    private static string? Problem(string path, FileSystemSecurity security, FileSystemRights dangerous)
    {
        if (security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && !IsTrusted(owner))
        {
            return $"{path} is owned by {Name(owner)}.";
        }

        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            // Rules that only pass down to what's inside don't apply to this file or folder itself.
            if (rule.AccessControlType != AccessControlType.Allow || rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly))
            {
                continue;
            }

            if ((rule.FileSystemRights & dangerous) != 0 && rule.IdentityReference is SecurityIdentifier sid && !IsTrusted(sid))
            {
                return $"{Name(sid)} can change {path}.";
            }
        }

        return null;
    }

    private static bool IsTrusted(SecurityIdentifier sid) => Trusted.Any(sid.Equals);

    private static string Name(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return sid.Value;
        }
    }
}
