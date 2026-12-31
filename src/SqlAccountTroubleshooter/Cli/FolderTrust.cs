using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SqlAccountTroubleshooter.Cli;

/// <summary>
/// Guards folders that an elevated or LocalSystem run writes to or deletes: a folder pre-created by a normal user
/// (or a link to somewhere else) must not be used, because the owner keeps WRITE_DAC and a link redirects writes.
/// </summary>
public static class FolderTrust
{
    public static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var id = WindowsIdentity.GetCurrent();
        return id.IsSystem || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Null when the folder is missing or trusted; otherwise the reason it must not be used.</summary>
    public static string? Problem(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path)) return null;
        var attrs = File.GetAttributes(path);
        if (attrs.HasFlag(FileAttributes.ReparsePoint)) return $"{path} is a link (reparse point)";
        // The owner rule protects elevated/LocalSystem runs; a normal user's own folder is owned by that user.
        return OperatingSystem.IsWindows() && IsElevated() ? OwnerProblem(path) : null;
    }

    [SupportedOSPlatform("windows")]
    private static string? OwnerProblem(string path)
    {
        var owner = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))
            : new FileInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        if (owner is SecurityIdentifier sid &&
            (sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
             || sid.Value.StartsWith("S-1-5-80-956008885-", StringComparison.Ordinal))) // NT SERVICE\TrustedInstaller
            return null;
        return $"{path} is owned by an account other than SYSTEM or Administrators";
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier Sid(WellKnownSidType t) => new(t, null);

    /// <summary>Owner Administrators; SYSTEM and Administrators full control only; not inherited from the parent.</summary>
    [SupportedOSPlatform("windows")]
    public static DirectorySecurity AdminOnly() => Secured(usersCanRead: false);

    /// <summary>Owner Administrators; SYSTEM and Administrators full control; Users read and execute (Program Files copy).</summary>
    [SupportedOSPlatform("windows")]
    public static DirectorySecurity AdminWriteUsersRead() => Secured(usersCanRead: true);

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity Secured(bool usersCanRead)
    {
        var sec = new DirectorySecurity();
        sec.SetOwner(Sid(WellKnownSidType.BuiltinAdministratorsSid));
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            sec.AddAccessRule(new FileSystemAccessRule(Sid(sid), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        if (usersCanRead)
            sec.AddAccessRule(new FileSystemAccessRule(Sid(WellKnownSidType.BuiltinUsersSid), FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        return sec;
    }

    /// <summary>
    /// Creates a folder with its security descriptor in one step, so it never exists with the creating admin as owner
    /// (on Windows 10/11 the default owner of an admin's new folder is the user, not Administrators).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void CreateSecured(string path, DirectorySecurity security) => new DirectoryInfo(path).Create(security);

    /// <summary>Sets the owner of a file to Administrators (a copied file is otherwise owned by the installing user).</summary>
    [SupportedOSPlatform("windows")]
    public static void SetOwnerAdministrators(string file)
    {
        var info = new FileInfo(file);
        var sec = info.GetAccessControl(AccessControlSections.Owner);
        sec.SetOwner(Sid(WellKnownSidType.BuiltinAdministratorsSid));
        info.SetAccessControl(sec);
    }

    /// <summary>
    /// Deletes a folder tree without following links: a link (junction, symlink) is removed itself, never its target.
    /// </summary>
    public static void DeleteTreeNoFollow(string dir)
    {
        var info = new DirectoryInfo(dir);
        if (!info.Exists) return;
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) { info.Delete(); return; }
        foreach (var entry in info.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo d && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)) DeleteTreeNoFollow(d.FullName);
            else if (entry is DirectoryInfo link) link.Delete();      // removes the link only
            else { entry.Attributes = FileAttributes.Normal; entry.Delete(); }
        }
        info.Delete();
    }
}
