using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using GpuValet.Contracts;
using Microsoft.Win32;

namespace GpuValet.Core.Windows;

internal sealed class WindowsClock : IClock
{
    /// <summary>Counts on during sleep, and changes to the time of day do not matter.</summary>
    public double Seconds => Native.GetTickCount64() / 1000.0;
    public DateTime UtcNow => DateTime.UtcNow;
    public void Sleep(double seconds) => System.Threading.Thread.Sleep((int)(seconds * 1000));
}

/// <summary>Reads what Windows knows about this PC. Only GpuUsers and WakeGpu do anything: they start nvidia-smi.</summary>
internal class WindowsPc : IPc
{
    /// <summary>Parts of Windows that can show up on the GPU. The same list as BladeEco's, which never closes them.</summary>
    private static readonly HashSet<string> PartOfWindows = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "dwm", "csrss", "winlogon", "wininit", "services", "lsass", "smss", "svchost", "fontdrvhost", "audiodg", "explorer",
    };
    private readonly ILog _log;
    private readonly Lazy<string> _bios = new(() => Wmi(@"root\cimv2", "SELECT SMBIOSBIOSVersion FROM Win32_BIOS", o => o["SMBIOSBIOSVersion"] as string).FirstOrDefault() ?? "", LazyThreadSafetyMode.PublicationOnly);
    // PublicationOnly: a failure is not remembered, so that it is asked again. WMI may only be starting.
    private readonly Lazy<bool> _laptop = new(ReadIsLaptop, LazyThreadSafetyMode.PublicationOnly);
    private readonly Lazy<string> _bootId = new(ReadBootId);

    public WindowsPc(ILog log) => _log = log;

    // ---------------------------------------------------------------- this start of Windows

    public virtual string BootId => _bootId.Value;

    /// <summary>
    /// When the process System was made, which Windows notes once for each start of its kernel. It stays the same if somebody
    /// sets the clock, and also through sleep, hibernate and a shutdown with Fast Startup: these keep the kernel, and with it
    /// a thread that is stuck.
    /// </summary>
    private static string ReadBootId()
    {
        const int processInformation = 5, lengthMismatch = unchecked((int)0xC0000004);
        for (var size = 1 << 20; size <= 1 << 26; size *= 2)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = Native.NtQuerySystemInformation(processInformation, buffer, size, out _);
                if (status == lengthMismatch) continue;
                if (status != 0) break;
                for (var at = 0; ;)
                {
                    // SYSTEM_PROCESS_INFORMATION, 64-bit: CreateTime at 32, UniqueProcessId at 80
                    if (Marshal.ReadInt64(buffer, at + 80) == 4) return Marshal.ReadInt64(buffer, at + 32).ToString("x16");
                    var next = Marshal.ReadInt32(buffer, at);
                    if (next == 0) break;
                    at += next;
                }
                break;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new Refused(Refusal.Failed, "Windows did not say when it was started");
    }

    /// <summary>
    /// Event 41 of Kernel-Power: Windows was not shut down properly before, because of a freeze or a held power button. It is
    /// written a few seconds after event 12 of Kernel-General, which every start has. If in doubt, the answer is yes.
    /// </summary>
    public virtual bool StartedAfterCrash()
    {
        const double giveUp = 120;
        while (true)
        {
            var up = Native.GetTickCount64() / 1000.0;
            try
            {
                var (id, time) = NewestStart();
                if (WasCrash(id, time, DateTime.Now, up) is { } answer) return answer;
            }
            catch (Exception e) when (e is EventLogException or UnauthorizedAccessException or InvalidOperationException) { _log.Write("The event log is not readable yet: " + e.Message); }
            if (up > giveUp)
            {
                _log.Write("The event log does not say how Windows was shut down, so assume the worst");
                return true;
            }
            System.Threading.Thread.Sleep(1000);
        }
    }

    /// <summary>The newer one of the two events. No ID if there is none.</summary>
    internal static (int? Id, DateTime? Time) NewestStart()
    {
        const string query = "*[System[(Provider[@Name='Microsoft-Windows-Kernel-General'] and EventID=12) or (Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41)]]";
        using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, query) { ReverseDirection = true });
        using var newest = reader.ReadEvent();
        return (newest?.Id, newest?.TimeCreated);
    }

    /// <summary>Null if it is too early to say.</summary>
    /// <param name="up">Seconds since Windows started.</param>
    internal static bool? WasCrash(int? newest, DateTime? time, DateTime now, double up)
    {
        const double settled = 45, aDay = 86400;
        if (newest == null) return null;
        if (newest == 41) return true;
        // The newest event 12 has to be of this start, and not of the last one.
        if (time != null && up >= settled && Math.Abs((now - time.Value).TotalSeconds - up) < 600) return false;
        return up > aDay ? false : null;      // so long ago that the clock may have been set since
    }

    /// <summary>
    /// The installer sets the service to start with Windows, and again after a failure. If somebody changed that, nothing would
    /// bring the GPU back after a crash.
    /// </summary>
    public bool RecoveryArmed()
    {
        const uint queryConfig = 1, failureActions = 2;
        const int size = 8192;      // the most that Windows ever needs
        var manager = Native.OpenSCManagerW(null, null, 1);
        if (manager == IntPtr.Zero) return false;
        try
        {
            var service = Native.OpenServiceW(manager, Names.ServiceName, queryConfig);
            if (service == IntPtr.Zero) return false;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                return Native.QueryServiceConfigW(service, buffer, size, out _) && ((Native.ServiceConfig)Marshal.PtrToStructure(buffer, typeof(Native.ServiceConfig))).StartType == 2
                    && Native.QueryServiceConfig2W(service, failureActions, buffer, size, out _) && StartsAgain((Native.FailureActions)Marshal.PtrToStructure(buffer, typeof(Native.FailureActions)));
            }
            finally { Marshal.FreeHGlobal(buffer); Native.CloseServiceHandle(service); }
        }
        finally { Native.CloseServiceHandle(manager); }
    }

    /// <summary>What Windows does after the first failure. Each action is a kind and a delay.</summary>
    private static bool StartsAgain(Native.FailureActions f) => f.Count > 0 && f.Actions != IntPtr.Zero && Marshal.ReadInt32(f.Actions) == 1;      // SC_ACTION_RESTART

    // ---------------------------------------------------------------- what kind of PC it is

    public virtual bool NeedsNvidiaDriver => true;
    public virtual bool IsLaptop() => _laptop.Value;
    /// <summary>Empty if Windows does not say. No trial counts then, and nothing else depends on it.</summary>
    public string BiosVersion()
    {
        try { return _bios.Value; }
        catch (Exception e)      // WMI has many
        {
            if (!_biosFailed) _log.Write($"The BIOS version cannot be read: {e.GetType().Name}: {e.Message}");
            _biosFailed = true;
            return "";
        }
    }
    private bool _biosFailed;

    /// <summary>By what the maker says it is. A battery is no proof: a desktop with a UPS has one too.</summary>
    private static bool ReadIsLaptop()
    {
        if (Wmi(@"root\cimv2", "SELECT PCSystemType FROM Win32_ComputerSystem", o => Convert.ToInt32(o["PCSystemType"])).Contains(2)) return true;
        return Wmi(@"root\cimv2", "SELECT ChassisTypes FROM Win32_SystemEnclosure", o => o["ChassisTypes"] as ushort[]).Any(types => types != null && types.Any(t => t is 8 or 9 or 10 or 14 or 30 or 31 or 32));
    }

    public virtual bool IsSupportedWindows() => Environment.Is64BitOperatingSystem && RuntimeInformation.OSArchitecture == Architecture.X64 &&
        int.TryParse(Machine(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber") as string, out var build) && build >= 22000;

    /// <summary>1 is on. 2, evaluation, blocks nothing.</summary>
    public virtual bool SmartAppControlOn() => Machine(@"SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState") is 1;

    public bool BladeEcoActive() => IsBladeEcoState(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BladeIGPUMode"), DataFolder.IsTrusted);

    /// <summary>
    /// Any user can make a folder of that name, and would keep everybody from parking. BladeEco makes administrators the owner
    /// of its own each time, before it writes the file.
    /// </summary>
    internal static bool IsBladeEcoState(string folder, Func<SecurityIdentifier, bool> trusted)
    {
        if (!File.Exists(Path.Combine(folder, "state.json"))) return false;
        try { return Directory.GetAccessControl(folder, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && trusted(owner); }
        catch (UnauthorizedAccessException) { return false; }      // BladeEco lets everybody look
        catch (SystemException) { return true; }                   // in doubt, leave the GPU to it
    }

    public virtual bool TaskManagerRunning()
    {
        var found = Process.GetProcessesByName("Taskmgr");
        foreach (var p in found) p.Dispose();
        return found.Length > 0;
    }

    public bool RestartPending() =>
        Exists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") ||
        Exists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");

    // ---------------------------------------------------------------- firmware

    public FirmwareHint Firmware(DeviceInfo gpu, DeviceInfo? slot)
    {
        try { return slot == null ? FirmwareHint.Unknown : FirmwareTables.Check(AcpiTables(), slot.LocationPaths, D3coldTurnedOff(slot.Id) || D3coldTurnedOff(gpu.Id)); }
        catch (Exception e) when (e is IOException or SecurityException or UnauthorizedAccessException)
        {
            _log.Write("The firmware tables cannot be read: " + e.Message);
            return FirmwareHint.Unknown;
        }
    }

    /// <summary>Windows keeps a copy of every table: ACPI\DSDT, SSDT, SSD1, SSD2 ... \maker\model\revision, value 00000000.</summary>
    internal static IReadOnlyList<byte[]> AcpiTables()
    {
        var tables = new List<byte[]>();
        using var root = Registry.LocalMachine.OpenSubKey(@"HARDWARE\ACPI");
        if (root == null) return tables;
        foreach (var name in root.GetSubKeyNames().Where(n => n == "DSDT" || n.StartsWith("SSD", StringComparison.Ordinal)))
            using (var key = root.OpenSubKey(name)) if (key != null) Collect(key, tables, 0);
        return tables;
    }

    private static void Collect(RegistryKey key, List<byte[]> tables, int depth)
    {
        foreach (var value in key.GetValueNames()) if (key.GetValue(value) is byte[] table) tables.Add(table);
        if (depth < 4) foreach (var name in key.GetSubKeyNames()) using (var sub = key.OpenSubKey(name)) if (sub != null) Collect(sub, tables, depth + 1);
    }

    /// <summary>Somebody, usually a driver, told Windows that this device must not lose its power.</summary>
    private static bool D3coldTurnedOff(string id) => DeviceIds.ParametersKey(id) is var key && Machine(key.Substring(key.IndexOf('\\') + 1), "D3ColdSupported") is 0;

    // ---------------------------------------------------------------- battery

    /// <summary>With two batteries, both together: they take turns.</summary>
    public virtual BatteryReading? Battery()
    {
        try
        {
            var all = Batteries.Read();
            if (all.Count == 0 || all.Any(b => b.Energy == null) || !Native.GetSystemPowerStatus(out var power) || power.BatteryPercent > 100) return null;
            var rate = all.Sum(b => b.Rate ?? 0);
            return new BatteryReading
            {
                OnCharger = all.Any(b => b.OnCharger), Energy = all.Sum(b => b.Energy!.Value), Percent = power.BatteryPercent,
                Watts = rate is > 0 and < 1_000_000 ? rate / 1000 : null,
            };
        }
        catch (Exception e) when (e is Win32Exception or IOException)
        {
            if (!_batteryFailed) _log.Write("The battery cannot be read: " + e.Message);      // once: this is asked every few seconds
            _batteryFailed = true;
            return null;
        }
    }
    private bool _batteryFailed;

    /// <summary>For the calling thread, so for as long as the operation runs. Whether the screen stays on is up to the app.</summary>
    public void KeepAwake(bool on) => Native.SetThreadExecutionState(on ? 0x80000001 : 0x80000000);      // ES_CONTINUOUS, ES_SYSTEM_REQUIRED

    // ---------------------------------------------------------------- nvidia-smi

    /// <summary>Installed by NVIDIA's driver. Only this path counts: ordinary users cannot write there.</summary>
    private static string NvidiaSmi => Native.System32("nvidia-smi.exe");

    private static Process? StartSmi(string arguments) => !File.Exists(NvidiaSmi) ? null : Process.Start(new ProcessStartInfo(NvidiaSmi, arguments)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Environment.SystemDirectory });

    private readonly Leftover _smiLeft = new();

    public virtual IGpuWaker WakeGpu()
    {
        if (_smiLeft.IsThere) throw new Refused(Refusal.RestartNeeded, "The NVIDIA driver still does not answer an earlier question");
        return new Waker(StartSmi("") ?? throw new Refused(Refusal.NotReady, "nvidia-smi.exe is missing, so the GPU cannot be woken"), _smiLeft);
    }

    internal sealed class Waker : IGpuWaker
    {
        private readonly Process _p;
        private readonly Leftover _left;
        public Waker(Process p, Leftover left)
        {
            (_p, _left) = (p, left);
            if (!p.StartInfo.RedirectStandardOutput) return;
            p.BeginOutputReadLine();      // a full pipe would stop it
            p.BeginErrorReadLine();
        }
        public bool HasExited => _p.HasExited;
        public void Dispose() => _left.End(_p);
    }

    /// <summary>
    /// Ends a program that is not needed any more. If a driver keeps it from ending, it is remembered, so that no more are
    /// started: they would only pile up.
    /// </summary>
    internal sealed class Leftover
    {
        private readonly object _gate = new();
        private Process? _p;

        public void End(Process p)
        {
            lock (_gate)
            {
                if (!HasEnded(p))
                {
                    try { p.Kill(); }
                    catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }      // it ends already
                    if (!p.WaitForExit(1000) && _p == null) { _p = p; return; }
                }
                p.Dispose();
            }
        }

        public bool IsThere
        {
            get
            {
                lock (_gate)
                {
                    if (_p == null) return false;
                    if (!HasEnded(_p)) return true;
                    _p.Dispose();
                    _p = null;
                    return false;
                }
            }
        }

        private static bool HasEnded(Process p) { try { return p.HasExited; } catch (Exception e) when (e is Win32Exception or InvalidOperationException) { return true; } }
    }

    private readonly object _smiGate = new();
    private double _smiAt = double.NegativeInfinity;
    private IReadOnlyList<GpuUser>? _smiUsers;
    private string _smiProblem = "";

    /// <summary>One nvidia-smi at a time, however many programs ask, and the same answer for 2 seconds.</summary>
    public virtual IReadOnlyList<GpuUser>? GpuUsers()
    {
        lock (_smiGate)
        {
            if (Native.GetTickCount64() / 1000.0 - _smiAt < 2) return _smiUsers;
            _smiUsers = AskGpuUsers();
            _smiAt = Native.GetTickCount64() / 1000.0;
            return _smiUsers;
        }
    }

    private IReadOnlyList<GpuUser>? AskGpuUsers()
    {
        if (_smiLeft.IsThere || StartSmi("") is not { } p) return null;
        try
        {
            var output = p.StandardOutput.ReadToEndAsync();
            p.BeginErrorReadLine();
            var ended = p.WaitForExit(15000);
            var problem = !ended ? "nvidia-smi did not end" : p.ExitCode != 0 ? $"nvidia-smi ended with code {p.ExitCode}" : "";
            if (problem != "" && problem != _smiProblem) _log.Write(problem);      // once: it is asked again and again
            _smiProblem = problem;
            if (problem != "" || !output.Wait(1000)) return null;
            return SmiTable.Processes(output.Result).Select(Describe).Where(u => u != null).Select(u => u!).ToList();
        }
        finally { _smiLeft.End(p); }
    }

    private static GpuUser? Describe(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return new GpuUser(pid, p.ProcessName, PartOfWindows.Contains(p.ProcessName));
        }
        catch (ArgumentException) { return null; }      // it has ended
        catch (InvalidOperationException) { return null; }
    }

    // ---------------------------------------------------------------- helpers

    internal static IEnumerable<T> Wmi<T>(string scope, string query, Func<ManagementBaseObject, T> read)
    {
        using var search = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(query), new EnumerationOptions { Timeout = TimeSpan.FromSeconds(20) });
        using var found = search.Get();
        var all = new List<T>();
        foreach (var o in found) using (o) all.Add(read(o));
        return all;
    }

    private static object? Machine(string key, string value)
    {
        using var k = Registry.LocalMachine.OpenSubKey(key);
        return k?.GetValue(value);
    }
    private static bool Exists(string key)
    {
        using var k = Registry.LocalMachine.OpenSubKey(key);
        return k != null;
    }
}

/// <summary>Reads the table of processes that nvidia-smi prints: | GPU  GI  CI  PID  Type  Process name  GPU Memory |</summary>
internal static class SmiTable
{
    private static readonly System.Text.RegularExpressions.Regex Row =
        new(@"^\|\s+\d+\s+\S+\s+\S+\s+(\d+)\s+(?:C\+G|C|G)\s", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static IReadOnlyList<int> Processes(string output)
    {
        var found = new List<int>();
        var inTable = false;
        foreach (var line in output.Split('\n'))
        {
            if (line.Contains("Processes:")) inTable = true;
            else if (inTable && Row.Match(line) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var pid) && !found.Contains(pid)) found.Add(pid);
        }
        return found;
    }
}
