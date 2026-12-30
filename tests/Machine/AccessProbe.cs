using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

public static class AccessProbe
{
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool LogonUser(string name, string domain, string password, int type, int provider, out IntPtr token);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenSCManager(string machine, string db, int access);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenService(IntPtr manager, string name, int access);
    [DllImport("advapi32")] static extern bool CloseServiceHandle(IntPtr handle);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);

    public static void Check(string name, string password, string[] folders)
    {
        IntPtr token;
        if (!LogonUser(name, ".", password, 2, 0, out token)) throw new Win32Exception();
        try
        {
            using (WindowsIdentity.Impersonate(token))
            {
                foreach (string folder in folders)
                {
                    try
                    {
                        using (File.Create(Path.Combine(folder, "gv-write-test"))) {}
                        throw new Exception("Ordinary user wrote to " + folder);
                    }
                    catch (UnauthorizedAccessException) {}
                }
                const string service = @"SYSTEM\CurrentControlSet\Services\GpuValet";
                using (var key = Registry.LocalMachine.OpenSubKey(service)) if (key == null) throw new Exception("The service key is not there");
                // One by one: asking for several at once is refused as soon as one of them is.
                foreach (var right in new[] { RegistryRights.SetValue, RegistryRights.CreateSubKey, RegistryRights.CreateLink, RegistryRights.Delete, RegistryRights.ChangePermissions, RegistryRights.TakeOwnership })
                {
                    try
                    {
                        using (var key = Registry.LocalMachine.OpenSubKey(service, RegistryKeyPermissionCheck.Default, right))
                            if (key != null) throw new Exception("Service registry allows " + right);
                    }
                    catch (System.Security.SecurityException) {}
                    catch (UnauthorizedAccessException) {}
                }

                IntPtr manager = OpenSCManager(null, null, 1);
                if (manager == IntPtr.Zero) throw new Win32Exception();
                try
                {
                    foreach (int right in new[] { 2, 0x20, 0x10000, 0x40000, 0x80000 })
                    {
                        IntPtr handle = OpenService(manager, "GpuValet", right);
                        if (handle != IntPtr.Zero)
                        {
                            CloseServiceHandle(handle);
                            throw new Exception("Unsafe service permission " + right);
                        }
                        if (Marshal.GetLastWin32Error() != 5) throw new Win32Exception();
                    }
                }
                finally { CloseServiceHandle(manager); }
            }
        }
        finally { CloseHandle(token); }
    }
}
