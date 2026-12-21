using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RdpMonitor.Shared;

/// <summary>
/// Restricts one of our own data files (agent API key, server TLS key, event queue, database) to SYSTEM,
/// Administrators and the account the program runs as. C:\ProgramData is readable by every local user by default,
/// and the folder is shared with other tools, so only OUR files are locked - never the folder itself.
/// </summary>
public static class FileProtection
{
    /// <summary>Best effort: returns false (and never throws) if the permissions could not be changed.</summary>
    public static bool Restrict(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return false;
        try
        {
            return RestrictWindows(path);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Locks a folder that holds only OUR data (e.g. the server database): new files created inside inherit the restriction,
    /// which matters for files SQLite re-creates all the time (-wal, -shm). Best effort, never throws.
    /// </summary>
    public static bool RestrictDirectory(string path)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(path)) return false;
        try
        {
            return RestrictDirectoryWindows(path);
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool RestrictDirectoryWindows(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        void Allow(SecurityIdentifier? sid)
        {
            if (sid is not null)
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        Allow(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        Allow(WindowsIdentity.GetCurrent().User);

        new DirectoryInfo(path).SetAccessControl(security);
        TakeOwnership(path, isDirectory: true);
        return true;
    }

    /// <summary>
    /// True when the file or folder belongs to SYSTEM, Administrators or the account running this program. Anything
    /// else was made by another (e.g. ordinary) user, maybe in advance to read or plant our data (audit finding 4).
    /// </summary>
    public static bool HasTrustedOwner(string path, out string owner)
    {
        owner = "";
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            var sid = OwnerSid(path);
            if (sid is null) return true;
            try { owner = sid.Translate(typeof(NTAccount)).Value; } catch { owner = sid.Value; }
            return sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
                || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                || (WindowsIdentity.GetCurrent().User is { } me && sid.Equals(me))
                || IsLocalAdministrator(owner);
        }
        catch
        {
            return true; // cannot tell: do not destroy data on a guess
        }
    }

    /// <summary>
    /// True when the account is a member of the local Administrators group (also through a domain group), e.g. an
    /// administrator who once started the program by hand. Uses NetUserGetLocalGroups; false if it cannot tell.
    /// </summary>
    public static bool IsLocalAdministrator(string account)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(account)) return false;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            const int LG_INCLUDE_INDIRECT = 1;
            var rc = NetUserGetLocalGroups(null, account, 0, LG_INCLUDE_INDIRECT, out buffer, -1, out var read, out _);
            if (rc != 0 || buffer == IntPtr.Zero) return false;
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            for (var i = 0; i < read; i++)
            {
                var namePtr = System.Runtime.InteropServices.Marshal.ReadIntPtr(buffer, i * IntPtr.Size);
                var group = System.Runtime.InteropServices.Marshal.PtrToStringUni(namePtr);
                if (group is null) continue;
                try
                {
                    if (new NTAccount(group).Translate(typeof(SecurityIdentifier)).Equals(adminsSid)) return true;
                }
                catch { /* unknown name */ }
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero) NetApiBufferFree(buffer);
        }
    }

    [System.Runtime.InteropServices.DllImport("netapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int NetUserGetLocalGroups(string? servername, string username, int level, int flags,
        out IntPtr bufptr, int prefmaxlen, out int entriesread, out int totalentries);

    [System.Runtime.InteropServices.DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier? OwnerSid(string path) =>
        (Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))
            : new FileInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))) as SecurityIdentifier;

    /// <summary>
    /// Makes Administrators the owner. The owner of a file can always give itself access again, so locking a file that
    /// another user created is not enough without this. Best effort.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void TakeOwnership(string path, bool isDirectory)
    {
        try
        {
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            if (isDirectory)
            {
                var ds = new DirectorySecurity();
                ds.SetOwner(admins);
                new DirectoryInfo(path).SetAccessControl(ds);
            }
            else
            {
                var fs = new FileSecurity();
                fs.SetOwner(admins);
                new FileInfo(path).SetAccessControl(fs);
            }
        }
        catch
        {
            // not allowed (e.g. not elevated): the ACL is still restricted
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool RestrictWindows(string path)
    {
        var security = new System.Security.AccessControl.FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false); // stop inheriting from the folder

        void Allow(SecurityIdentifier? sid)
        {
            if (sid is not null)
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        Allow(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        Allow(WindowsIdentity.GetCurrent().User); // the account running the program, so it never locks itself out

        new FileInfo(path).SetAccessControl(security);
        TakeOwnership(path, isDirectory: false);
        return true;
    }

    /// <summary>
    /// Our data folder C:\ProgramData\RdpMonitor (agent identity and queue, server certificate and database):
    /// created or locked to SYSTEM and Administrators, owned by Administrators, so an ordinary user can neither read
    /// our files nor create files there in advance (audit finding 4). The program folders are not touched.
    /// </summary>
    public static string PrepareDataFolder()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RdpMonitor");
        Directory.CreateDirectory(dir);
        RestrictDirectory(dir);
        return dir;
    }
}
