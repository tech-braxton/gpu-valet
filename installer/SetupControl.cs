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
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = App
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
            if (service.Status == ServiceControllerStatus.Stopped) service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
        }
    }

    static int Prepare(bool removing, bool keepLog)
    {
        bool installed = Installed();
        if (!Directory.Exists(App)) return removing || installed ? 1 : 0;
        Verify(new DirectoryInfo(App));
        string cli = Path.Combine(App, "valetctl.exe");
        if (!File.Exists(cli)) return removing || installed ? 1 : 0;
        if (Run(Path.Combine(App, "GpuValet.exe"), "--exit") != 0) return 2;
        int result = Run(cli, "recover");
        if (result != 0) return result == 4 ? 4 : 1;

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
                        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                    }
                }
                // Close the race with another client starting Park before SCM stopped us.
                result = Run(cli, "recover");
                if (result != 0) return result == 4 ? 4 : 1;
            }
            foreach (string path in Directory.GetFiles(App, "*", SearchOption.AllDirectories))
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

    static int Main(string[] args)
    {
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
                        for (int i = 0; i < 100 && !Directory.Exists(Data); i++) Thread.Sleep(100);
                        Verify(new DirectoryInfo(Data));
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
