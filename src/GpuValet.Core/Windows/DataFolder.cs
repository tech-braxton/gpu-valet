using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using GpuValet.Contracts;
using Microsoft.Win32.SafeHandles;

namespace GpuValet.Core.Windows;

/// <summary>
/// %ProgramData%\GpuValet. Ordinary users can make folders in ProgramData, so somebody else may have been here first, and may
/// have left links to other places. This runs as SYSTEM, so nothing outside may be deleted or get another owner or other
/// permissions through such a link.
///
/// Therefore each item is opened itself, never what it links to. What it is gets decided on that handle, and it is deleted,
/// moved or changed through the same handle. What belongs to somebody else is never entered.
/// </summary>
internal sealed class DataFolder
{
    // SYSTEM and administrators everything, users read. P: nothing from ProgramData, which lets users add files.
    private const string Everything = "(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)";
    private const string Inherited = "D:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;0x1200a9;;;BU)";
    /// <summary>For the state files. Whoever may read a file can hold it open, and so keep us from reading, replacing or deleting it.</summary>
    public const string OnlyForUs = "D:P(A;;FA;;;SY)(A;;FA;;;BA)";
    private static readonly string[] Private = { "state.json", "stuck.json", "trial.json", "pause.json", "wakes.json", EngineLock.FileName };
    // Write, append, write attributes, delete a child, delete, change permissions or owner, and the generic forms.
    private const int AnyWrite = 0x2 | 0x4 | 0x10 | 0x40 | 0x100 | 0x10000 | 0x40000 | 0x80000 | 0x10000000 | 0x40000000;
    private static readonly string[] Trusted =
        { "S-1-5-18", "S-1-5-32-544", "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464" };      // SYSTEM, Administrators, TrustedInstaller

    private readonly string _path, _owner, _more;
    private readonly Func<string, SecurityIdentifier, bool> _isOurs;
    private readonly List<string> _notes = new(), _failed = new();

    /// <summary>For tests, which have no administrator rights: another owner, and a say in what counts as ours.</summary>
    internal DataFolder(string path, string owner, string moreRules, Func<string, SecurityIdentifier, bool> isOurs) => (_path, _owner, _more, _isOurs) = (path, owner, moreRules, isOurs);
    public DataFolder(string path) : this(path, "BA", "", (_, who) => IsTrusted(who)) { }

    /// <summary>SYSTEM, administrators or Windows itself.</summary>
    public static bool IsTrusted(SecurityIdentifier who) => Trusted.Contains(who.Value);

    public static string Default => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Names.DataFolder);

    public string Path => _path;
    /// <summary>What was found and done, for the log.</summary>
    public IReadOnlyList<string> Notes => _notes;
    /// <summary>Not null: something could not be cleaned. Then nothing may be parked.</summary>
    public string? Problem { get; private set; }
    /// <summary>False: do not use anything in there, and write nothing into it.</summary>
    public bool Usable { get; private set; }
    /// <summary>False if a file of this name may be somebody else's, or a link to another place.</summary>
    public bool CanUse(string file) => Usable && !_failed.Contains(file, StringComparer.OrdinalIgnoreCase) && !_failed.Contains(file + ".new", StringComparer.OrdinalIgnoreCase);

    /// <summary>Never throws because of what is in there. Afterwards look at Problem.</summary>
    public DataFolder Secure()
    {
        try
        {
            for (var attempt = 0; attempt < 5 && !Usable; attempt++)
            {
                using var root = Open(_path, out var error, evenIfInUse: true);
                if (root == null)
                {
                    if (error is not (2 or 3)) throw new Win32Exception(error);      // not found
                    Usable = Create();
                    if (Usable) return this;
                    continue;      // somebody was faster. Look again
                }
                if (IsLink(root)) { Remove(root); _notes.Add("The data folder was a link, which is removed"); continue; }
                if (!IsFolder(root)) { MoveAside(root); continue; }
                if (!IsOurs(root) || IsOpenToOthers(root)) { MoveAside(root); continue; }
                // Its permissions first, so that nobody can add anything. Then what is in it.
                SetRules(root, "D:PAI" + Everything + _more);
                Usable = true;
                Clean(_path);
            }
            if (!Usable) Problem = "somebody keeps putting something in place of the data folder";
            else if (_failed.Count > 0) Problem = "not everything in the data folder could be cleaned";
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException) { Problem = "the data folder cannot be made safe: " + e.Message; }
        if (Problem != null) _notes.Add("Parking is off: " + Problem);
        return this;
    }

    /// <summary>With its final permissions from the first moment. False if there is something with this name already.</summary>
    private bool Create()
    {
        var bytes = Binary($"O:{_owner}D:PAI{Everything}{_more}");
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var security = new Native.SecurityAttributes { Length = Marshal.SizeOf(typeof(Native.SecurityAttributes)), Descriptor = pinned.AddrOfPinnedObject() };
            if (Native.CreateDirectoryW(_path, ref security)) return true;
            var error = Marshal.GetLastWin32Error();
            return error == 183 ? false : throw new Win32Exception(error);      // already exists
        }
        finally { pinned.Free(); }
    }

    /// <summary>A folder that is known to be ours, and to which nobody else can add anything.</summary>
    private void Clean(string folder)
    {
        foreach (var path in Directory.GetFileSystemEntries(folder))
        {
            var name = System.IO.Path.GetFileName(path);
            try
            {
                using var item = Open(path, out var error, evenIfInUse: true);
                if (item == null) { if (error is 2 or 3) continue; throw new Win32Exception(error); }
                if (IsLink(item)) { Remove(item); _notes.Add($"Removed the link {name}"); }
                else if (IsFolder(item))
                {
                    // Not entered, as its owner may still change it while we look. It is out of the way as a whole.
                    if (!IsOurs(item) || IsOpenToOthers(item)) MoveAside(item);
                    else Clean(path);
                }
                // Its other name may be anywhere, and would get the same owner and permissions. Only this name goes.
                else if (LinksOf(item) > 1) { Remove(item); _notes.Add($"Removed {name}, which was linked from elsewhere"); }
                else if (!IsOurs(item)) { Remove(item); _notes.Add($"Removed {name}, which somebody else made"); }
                else
                {
                    var forUs = folder == _path && Private.Contains(name, StringComparer.OrdinalIgnoreCase);
                    if (IsOpenToOthers(item)) _notes.Add($"Took back the permissions of {name}");
                    else if (!forUs || !IsOpenToOthers(item, ~0)) continue;      // an earlier version let users read the state files
                    SetRules(item, forUs ? OnlyForUs + _more.Replace("OICI", "") : Inherited + _more.Replace("OICI", "ID"));
                }
            }
            catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException)
            {
                _failed.Add(name);
                _notes.Add($"{name} could not be cleaned: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Deletes a folder of our own, inside the data folder. Links in it are removed, and never followed.
    /// </summary>
    public static void DeleteOwn(string path)
    {
        using var folder = Open(path, out var error);
        if (folder == null) { if (error is 2 or 3) return; throw new IOException("could not open " + System.IO.Path.GetFileName(path), new Win32Exception(error)); }
        if (IsFolder(folder) && !IsLink(folder)) foreach (var child in Directory.GetFileSystemEntries(path)) DeleteOwn(child);
        Remove(folder);
    }

    // ---------------------------------------------------------------- one item, by its handle

    /// <summary>The item itself, also if it is a link. Null if it cannot be opened.</summary>
    /// <param name="evenIfInUse">
    /// Somebody who has it open may keep us from deleting it. That alone does not make a file of ours unsafe, so then open it to
    /// look and to set its permissions, which nobody can prevent. Deleting or moving it through that handle fails.
    /// </param>
    private static SafeFileHandle? Open(string path, out int error, bool evenIfInUse = false)
    {
        const uint shareAll = 7, openExisting = 3, inUse = 32, itself = 0x00200000, folders = 0x02000000;      // FILE_FLAG_OPEN_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS
        // Somebody may have denied us everything. As the folder above is ours, we may still delete it.
        const uint look = Native.ReadAttributes | Native.ReadControl | Native.WriteDac;
        error = 0;
        foreach (var access in new[] { Native.Delete | look, Native.Delete | Native.ReadAttributes, look })
        {
            if (access == look && !(evenIfInUse && error == inUse)) break;
            var handle = Native.CreateFileW(path, access, shareAll, IntPtr.Zero, openExisting, itself | folders, IntPtr.Zero);
            error = Marshal.GetLastWin32Error();
            if (!handle.IsInvalid) { error = 0; return handle; }
            handle.Dispose();
            if (error != 5 && error != inUse) break;
        }
        return null;
    }

    private static Native.FileInformation Information(SafeFileHandle item) => Native.GetFileInformationByHandle(item, out var i) ? i : throw new Win32Exception();
    private static bool IsLink(SafeFileHandle item) => (Information(item).Attributes & FileAttributes.ReparsePoint) != 0;
    private static bool IsFolder(SafeFileHandle item) => (Information(item).Attributes & FileAttributes.Directory) != 0;
    private static uint LinksOf(SafeFileHandle item) => Information(item).Links;

    /// <summary>Null if we are not even allowed to look, which nothing of ours would do.</summary>
    private static RawSecurityDescriptor? SecurityOf(SafeFileHandle item)
    {
        const uint ownerAndRules = 1 | 4;
        Native.GetKernelObjectSecurity(item, ownerAndRules, null, 0, out var size);
        var bytes = new byte[Math.Max(size, 1)];
        return size > 0 && Native.GetKernelObjectSecurity(item, ownerAndRules, bytes, size, out _) ? new RawSecurityDescriptor(bytes, 0) : null;
    }

    private bool IsOurs(SafeFileHandle item) => SecurityOf(item)?.Owner is { } owner && _isOurs(System.IO.Path.GetFileName(NameOf(item)), owner);

    /// <summary>May anybody but us change it, now or in what is made in it later?</summary>
    private bool IsOpenToOthers(SafeFileHandle item, int rights = AnyWrite)
    {
        var rules = SecurityOf(item)?.DiscretionaryAcl;
        if (rules == null) return true;      // no list means everybody
        var name = System.IO.Path.GetFileName(NameOf(item));
        return rules.Cast<GenericAce>().Any(a => a is not CommonAce c || c.AceQualifier == AceQualifier.AccessAllowed && (c.AccessMask & rights) != 0 && !_isOurs(name, c.SecurityIdentifier));
    }

    private static void SetRules(SafeFileHandle item, string rules)
    {
        const uint protectedRules = 0x80000000, ordinaryRules = 0x20000000;
        if (!Native.SetKernelObjectSecurity(item, 4 | (rules.StartsWith("D:P", StringComparison.Ordinal) ? protectedRules : ordinaryRules), Binary(rules))) throw new Win32Exception();
    }

    private static byte[] Binary(string sddl)
    {
        var d = new RawSecurityDescriptor(sddl);
        var bytes = new byte[d.BinaryLength];
        d.GetBinaryForm(bytes, 0);
        return bytes;
    }

    /// <summary>This one name. Not what a link points to, and not the other names of a file.</summary>
    private static void Remove(SafeFileHandle item)
    {
        // FileDispositionInfoEx: delete, at once, also if it is read-only.
        if (Native.SetFileInformationByHandle(item, 21, BitConverter.GetBytes(0x1 | 0x2 | 0x10), 4)) return;
        if (!Native.SetFileInformationByHandle(item, 4, BitConverter.GetBytes(1), 4)) throw new Win32Exception();      // FileDispositionInfo, for other file systems
    }

    /// <summary>Next to the data folder, as a whole and unopened. It belongs to somebody else, so it is not ours to delete.</summary>
    private void MoveAside(SafeFileHandle item)
    {
        var target = _path + ".not-ours-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        var name = Encoding.Unicode.GetBytes(target);
        var info = new byte[20 + name.Length + 2];                       // FILE_RENAME_INFO, 64-bit: length at 16, name at 20
        BitConverter.GetBytes(name.Length).CopyTo(info, 16);
        name.CopyTo(info, 20);
        if (!Native.SetFileInformationByHandle(item, 3, info, info.Length)) throw new Win32Exception();      // FileRenameInfo
        _notes.Add("Moved aside, as somebody else made it or could change it: " + System.IO.Path.GetFileName(target));
    }

    private static string NameOf(SafeFileHandle item)
    {
        var name = new StringBuilder(1024);
        return Native.GetFinalPathNameByHandleW(item, name, 1024, 0) is > 0 and < 1024 ? name.ToString() : "";
    }
}
