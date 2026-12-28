using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using GpuValet.Contracts;

namespace GpuValet.Core.Windows;

/// <summary>
/// %ProgramData%\GpuValet. Ordinary users can make folders in ProgramData, so somebody else may have been here first. At each
/// start the owner and permissions are set, links are refused, and whatever an ordinary user put there is removed.
/// </summary>
internal static class DataFolder
{
    private static readonly SecurityIdentifier
        System = new(WellKnownSidType.LocalSystemSid, null), Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null),
        Users = new(WellKnownSidType.BuiltinUsersSid, null);

    public static string Default => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Names.DataFolder);

    public static void Secure(string path)
    {
        if (IsLink(path)) RemoveLink(path);
        var folder = new DirectoryInfo(path);
        // Not only its rules: whoever made it may still have it open, with the right to change them back.
        if (folder.Exists && !IsOurs(folder.GetAccessControl())) { DeleteTree(folder); folder.Refresh(); }
        if (!folder.Exists) folder.Create(Rules());      // with its permissions from the first moment
        folder.SetAccessControl(Rules());
        if (IsLink(path)) throw new IOException("the data folder is a link");
        RemoveForeign(folder);
    }

    private static DirectorySecurity Rules()
    {
        var rules = new DirectorySecurity();
        rules.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        rules.SetOwner(Administrators);
        void Allow(SecurityIdentifier who, FileSystemRights what) => rules.AddAccessRule(new FileSystemAccessRule(who, what,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Allow(System, FileSystemRights.FullControl);
        Allow(Administrators, FileSystemRights.FullControl);
        Allow(Users, FileSystemRights.ReadAndExecute);
        return rules;
    }

    /// <summary>By now nobody else can add anything. What is ours was made by SYSTEM or an administrator.</summary>
    private static void RemoveForeign(DirectoryInfo folder)
    {
        foreach (var item in folder.GetFileSystemInfos())
        {
            if (IsLink(item.FullName)) { RemoveLink(item.FullName); continue; }
            var security = item is DirectoryInfo d ? (FileSystemSecurity)d.GetAccessControl() : ((FileInfo)item).GetAccessControl();
            if (IsOurs(security))
            {
                if (item is DirectoryInfo sub) RemoveForeign(sub);
                // Drops rules of its own that a file may have brought along, such as one that lets users write.
                if (security.AreAccessRulesProtected || HasOwnRules(security)) Reset(item);
            }
            else if (item is DirectoryInfo sub) DeleteTree(sub);
            else item.Delete();
        }
    }

    private static bool IsOurs(FileSystemSecurity security) =>
        security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && (owner == System || owner == Administrators);
    private static bool HasOwnRules(FileSystemSecurity security) => security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)).Count > 0;

    private static void Reset(FileSystemInfo item)
    {
        if (item is DirectoryInfo d) d.SetAccessControl(Plain(new DirectorySecurity()));
        else ((FileInfo)item).SetAccessControl(Plain(new FileSecurity()));
    }
    private static T Plain<T>(T security) where T : FileSystemSecurity
    {
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        return security;
    }

    /// <summary>Without following links.</summary>
    public static void DeleteTree(DirectoryInfo folder)
    {
        foreach (var item in folder.GetFileSystemInfos())
        {
            if (IsLink(item.FullName)) RemoveLink(item.FullName);
            else if (item is DirectoryInfo sub) DeleteTree(sub);
            else { item.Attributes = FileAttributes.Normal; item.Delete(); }
        }
        folder.Delete();
    }

    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    /// <summary>Removes the link, not what it points to.</summary>
    private static void RemoveLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.Directory) != 0) Directory.Delete(path, recursive: false);
        else File.Delete(path);
    }
}
