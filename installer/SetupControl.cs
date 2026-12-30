// Elevated installer helper. All paths and commands are fixed here.
using System;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;

internal static class SetupControl
{
    const string Name = "GpuValet";
    static readonly string App = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GPU Valet");
    static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Name);
    static readonly string Sc = Path.Combine(Environment.SystemDirectory, "sc.exe");

    static int Run(string path, string args)
    {
        using (var process = Process.Start(new ProcessStartInfo(path, args) {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(path)
        }))
        {
            process.WaitForExit();
            return process.ExitCode;
        }
    }

    static void Configure(string args)
    {
        if (Run(Sc, args) != 0) throw new InvalidOperationException(args);
    }

    static bool Trusted(SecurityIdentifier sid)
    {
        return sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
            sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller
    }

    // Do not follow links or clean an untrusted pre-existing tree.
    static void Verify(FileSystemInfo item)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException(item.FullName);
        var dir = item as DirectoryInfo;
        FileSystemSecurity acl = dir == null ? (FileSystemSecurity)((FileInfo)item).GetAccessControl() : dir.GetAccessControl();
        if (!Trusted((SecurityIdentifier)acl.GetOwner(typeof(SecurityIdentifier))))
            throw new UnauthorizedAccessException(item.FullName);
        const FileSystemRights writes = FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership | (FileSystemRights)0x50000000; // generic write/all
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                (rule.FileSystemRights & writes) != 0 && !Trusted((SecurityIdentifier)rule.IdentityReference))
                throw new UnauthorizedAccessException(item.FullName);
        if (dir != null) foreach (var child in dir.EnumerateFileSystemInfos()) Verify(child);
    }

    static bool Installed()
    {
        foreach (var service in ServiceController.GetServices())
            using (service) if (service.ServiceName.Equals(Name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static void Start()
    {
        using (var service = new ServiceController(Name))
        {
            // It may still be stopping, if it had to bring the GPU back first. Until it has stopped it cannot be started.
            if (service.Status == ServiceControllerStatus.StopPending) service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(5));
            service.Refresh();
            if (service.Status == ServiceControllerStatus.Stopped) service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
        }
    }

    static void VerifyDataWhenReady()
    {
        // SCM can report Running before the service finishes securing ProgramData.
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 15000)
        {
            try { Verify(new DirectoryInfo(Data)); return; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Thread.Sleep(150);
        }
        Verify(new DirectoryInfo(Data)); // propagate the last failure
    }

    static int Recover(bool removing)
    {
        string cli = Path.Combine(App, "valetctl.exe");
        int result = -1;
        if (File.Exists(cli))
        {
            try { result = Run(cli, "recover"); }
            catch (System.ComponentModel.Win32Exception) { } // Windows could not launch it
            // Do not retry documented refusals, especially RestartNeeded (4) and Busy (6).
            // A CLR startup failure can also surface as an HRESULT.
            if (result == 0 || result == 4 || result == 6) return result;
            if (result > 1 || (removing && result == 1)) return 1;
        }
        if (removing) return 5; // the uninstaller has no embedded recovery payload

        string temp = AppDomain.CurrentDomain.BaseDirectory;
        string fallback = Path.Combine(temp, "valetctl.exe");
        if (fallback.Equals(cli, StringComparison.OrdinalIgnoreCase)) return 1;
        Verify(new DirectoryInfo(temp));
        result = Run(fallback, "recover");
        return result == 0 || result == 4 || result == 6 ? result : 1;
    }

    static int Prepare(bool removing, bool keepLog)
    {
        bool installed = Installed();
        if (!removing && !installed && !Directory.Exists(App) && !Directory.Exists(Data)) return 0;
        if (Directory.Exists(App)) Verify(new DirectoryInfo(App));
        string gui = Path.Combine(App, "GpuValet.exe");
        // 1: the app is still open. Anything else means that the file is damaged, which must not keep anybody from repairing or
        // removing it. Files that are in use are found below in any case.
        if (File.Exists(gui))
            try { if (Run(gui, "--exit") == 1) return 2; }
            catch (System.ComponentModel.Win32Exception) { } // Windows could not launch it
        int result = Recover(removing);
        if (result != 0) return result;

        bool stopped = false, committed = false;
        try
        {
            if (installed)
            {
                using (var service = new ServiceController(Name))
                {
                    if (service.Status != ServiceControllerStatus.Stopped)
                    {
                        if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
                        stopped = true;
                        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(2)); // time to bring the GPU back
                    }
                }
                // Close the race with another client starting Park before SCM stopped us.
                result = Recover(removing);
                if (result != 0) return result;
            }
            string[] files = Directory.Exists(App) ? Directory.GetFiles(App, "*", SearchOption.AllDirectories) : new string[0];
            foreach (string path in files)
            {
                if (path.Equals(typeof(SetupControl).Assembly.Location, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(path).StartsWith("unins", StringComparison.OrdinalIgnoreCase)) continue;
                try { using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {} }
                catch (IOException) { return 2; }
            }
            if (removing)
            {
                if (Directory.Exists(Data))
                {
                    Verify(new DirectoryInfo(Data));
                    foreach (var child in new DirectoryInfo(Data).EnumerateFileSystemInfos())
                    {
                        var dir = child as DirectoryInfo;
                        if (dir != null) dir.Delete(true);
                        else if (!keepLog || !child.Name.Equals("service.log", StringComparison.OrdinalIgnoreCase)) child.Delete();
                    }
                    if (!keepLog || !File.Exists(Path.Combine(Data, "service.log"))) Directory.Delete(Data);
                }
                if (installed) Configure("delete GpuValet");
            }
            committed = true;
            return 0;
        }
        finally { if (!committed && stopped) Start(); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern uint SetErrorMode(uint mode);

    static int Main(string[] args)
    {
        // SEM_FAILCRITICALERRORS. Starting a damaged program otherwise shows an error box and waits for a click, before it
        // fails. In a silent setup nobody can click. Child processes inherit this.
        SetErrorMode(1);
        try
        {
            if (args.Length != 1 || !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            switch (args[0])
            {
                case "upgrade": return Prepare(false, false);
                case "remove": return Prepare(true, false);
                case "keep-log": return Prepare(true, true);
                case "resume": if (Installed()) Start(); return 0;
                case "install":
                    Verify(new DirectoryInfo(App));
                    bool create = !Installed();
                    try
                    {
                        Configure((create ? "create" : "config") +
                            " GpuValet start= auto obj= LocalSystem DisplayName= \"GPU Valet\" binPath= \"\\\"" +
                            Path.Combine(App, "GpuValetService.exe") + "\\\"\"");
                        Configure("failure GpuValet reset= 86400 actions= restart/5000");
                        Configure("failureflag GpuValet 1");
                        Start();
                        VerifyDataWhenReady();
                        return 0;
                    }
                    catch
                    {
                        if (create) { Run(Sc, "stop GpuValet"); Run(Sc, "delete GpuValet"); }
                        throw;
                    }
                default: return 1;
            }
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}
