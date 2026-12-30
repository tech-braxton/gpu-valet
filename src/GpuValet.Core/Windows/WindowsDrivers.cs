using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using GpuValet.Contracts;
using Microsoft.Win32;

namespace GpuValet.Core.Windows;

/// <summary>Everything here changes the PC, except the first few questions. Every ID and name is checked once more.</summary>
internal sealed class WindowsDrivers : IDrivers
{
    private static readonly Regex OurCatalog = new(@"^\s*CatalogFile\s*=\s*" + Regex.Escape(Names.DriverCatalog) + @"\s*(;.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private readonly ILog _log;
    private readonly object _gate = new();
    private DateTime _infsSeen;
    private IReadOnlyList<string> _ours = Array.Empty<string>();

    public WindowsDrivers(ILog log) => _log = log;

    // ---------------------------------------------------------------- questions

    /// <summary>Reads the INF files, as the text of pnputil is translated. Only again after the folder has changed.</summary>
    public IReadOnlyList<string> OurPackages()
    {
        lock (_gate)
        {
            var changed = Directory.GetLastWriteTimeUtc(Native.InfFolder);
            // A change within the last moments may be followed by another one with the same time.
            if (changed == _infsSeen && DateTime.UtcNow - changed > TimeSpan.FromSeconds(5)) return _ours;
            _ours = Directory.EnumerateFiles(Native.InfFolder, "oem*.inf").Where(path => IsOurs(path, StorePath, _log)).Select(Path.GetFileName).Where(DeviceIds.IsPublishedInf).ToList();
            _infsSeen = changed;
            return _ours;
        }
    }

    /// <summary>
    /// Any program may have one of these files open without sharing it. That must not stop a recovery, so then the name in the
    /// driver store decides: it starts with the name that the INF had when it was added.
    /// </summary>
    internal static bool IsOurs(string path, Func<string, string?> storePath, ILog log)
    {
        for (var attempt = 0; ; attempt++)
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var r = new StreamReader(f, true);
                var text = r.ReadToEnd();
                return text.IndexOf(Names.DriverCatalog, StringComparison.OrdinalIgnoreCase) >= 0 && OurCatalog.IsMatch(text);      // quick look first
            }
            catch (FileNotFoundException) { return false; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt < 5) { Thread.Sleep(50); continue; }
                var ours = string.Equals(Path.GetFileName(storePath(Path.GetFileName(path)) ?? ""), Names.DriverInf, StringComparison.OrdinalIgnoreCase);
                log.Write($"{Path.GetFileName(path)} is in use. By its name in the driver store it is {(ours ? "" : "not ")}ours");
                return ours;
            }
    }

    public bool IsStored(string inf) => DeviceIds.IsInf(inf) && File.Exists(Path.Combine(Native.InfFolder, inf)) && StorePath(inf) is { } path && File.Exists(path);

    /// <summary>Where the driver store keeps the package of an INF: Windows wants an installation to start from there.</summary>
    private static string? StorePath(string inf)
    {
        var path = new StringBuilder(1024);
        return Native.SetupGetInfDriverStoreLocationW(Path.Combine(Native.InfFolder, inf), IntPtr.Zero, null, path, path.Capacity, IntPtr.Zero) ? path.ToString() : null;
    }

    // ---------------------------------------------------------------- drivers

    public CallResult Install(string hardwareId, string infPath)
    {
        if (!DeviceIds.IsHardwareId(hardwareId) || !Path.IsPathRooted(infPath)) throw new ArgumentException("not a device of ours");
        return InTime("install", () =>
            // INSTALLFLAG_FORCE | INSTALLFLAG_NONINTERACTIVE: a prompt becomes an error.
            Native.UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hardwareId, infPath, 5, out var restart)
                ? new CallResult(restart ? CallOutcome.Restart : CallOutcome.Done) : Failed());
    }

    public CallResult InstallStored(string hardwareId, string inf) =>
        DeviceIds.IsInf(inf) && StorePath(inf) is { } stored ? Install(hardwareId, stored) : new CallResult(CallOutcome.Failed, 2);

    /// <summary>
    /// The same steps as Windows' own installer, but without DIF_INSTALLDEVICEFILES: for NVIDIA's package Windows compares
    /// every file with the copy already in place, which takes 25 seconds and then copies nothing. Parking never touches them.
    /// </summary>
    public CallResult Reuse(string id, string inf)
    {
        if (!DeviceIds.IsInstanceId(id) || !DeviceIds.IsInf(inf)) throw new ArgumentException("not a device of ours");
        return InTime("reuse", () => ReuseNow(id, inf));
    }

    private static CallResult ReuseNow(string id, string inf)
    {
        if (StorePath(inf) is not { } stored) return new CallResult(CallOutcome.Failed, 2);      // file not found
        if (stored.Length >= 260) return new CallResult(CallOutcome.Failed, 206);                // does not fit in InstallParams
        var set = Native.SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (set == new IntPtr(-1)) return Failed();
        try
        {
            var d = new Native.DevInfo();
            var p = new Native.InstallParams();
            if (!Native.SetupDiOpenDeviceInfoW(set, id, IntPtr.Zero, 0, d) || !Native.SetupDiGetDeviceInstallParamsW(set, d, p)) return Failed();
            p.Flags |= 0x10000 | 0x800000 | 0x1000000;      // DI_ENUMSINGLEINF, DI_QUIETINSTALL, DI_NOFILECOPY
            p.FlagsEx |= 0x800;                             // DI_FLAGSEX_ALLOWEXCLUDEDDRVS
            p.Path = stored;
            if (!Native.SetupDiSetDeviceInstallParamsW(set, d, p) || !Native.SetupDiBuildDriverInfoList(set, d, 2) ||      // SPDIT_COMPATDRIVER
                !Native.SetupDiCallClassInstaller(0x17, set, d)) return Failed();                                          // DIF_SELECTBESTCOMPATDRV
            // DIF_ALLOW_INSTALL, DIF_REGISTER_COINSTALLERS, DIF_INSTALLINTERFACES, DIF_INSTALLDEVICE
            foreach (var step in new uint[] { 0x18, 0x22, 0x20, 0x02 })
            {
                if (Native.SetupDiCallClassInstaller(step, set, d)) continue;
                var error = Failed();
                if (step != 0x18 || error.Code != 0xE000020E) return error;      // ERROR_DI_DO_DEFAULT: nobody objects
            }
            var restart = Native.SetupDiGetDeviceInstallParamsW(set, d, p) && (p.Flags & 0x180) != 0;      // DI_NEEDRESTART, DI_NEEDREBOOT
            return new CallResult(restart ? CallOutcome.Restart : CallOutcome.Done);
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }
    }

    public CallResult RemovePackage(string inf, bool force)
    {
        if (!OurPackages().Contains(inf, StringComparer.OrdinalIgnoreCase)) return new CallResult(CallOutcome.Done);      // never anybody else's
        return PnpUtil($"/delete-driver {inf} /uninstall" + (force ? " /force" : ""));
    }

    public CallResult RemoveDevice(string id)
    {
        if (!DeviceIds.IsInstanceId(id)) throw new ArgumentException("not a device of ours");
        return PnpUtil($"/remove-device \"{id}\"");
    }

    public CallResult Rescan() => PnpUtil("/scan-devices");

    // ---------------------------------------------------------------- the power setting of our INF

    public IReadOnlyList<string> D3coldKeys(string id)
    {
        if (!DeviceIds.IsInstanceId(id)) return Array.Empty<string>();
        var found = new List<string>();
        using var root = Registry.LocalMachine.OpenSubKey(BelowMachine(DeviceIds.ParametersKey(id)));
        if (root != null) Search(root, found, 0);
        return found;
    }

    private static void Search(RegistryKey key, List<string> found, int depth)
    {
        if (key.GetValueNames().Contains("D3ColdSupported", StringComparer.OrdinalIgnoreCase)) found.Add(key.Name);
        if (depth >= 8) return;
        foreach (var name in key.GetSubKeyNames())
            try
            {
                using var sub = key.OpenSubKey(name);
                if (sub != null) Search(sub, found, depth + 1);
            }
            catch (System.Security.SecurityException) { }
    }

    public void RemoveD3cold(string key)
    {
        if (!DeviceIds.IsSettingsKey(key)) throw new ArgumentException("not a key of a device");
        using var k = Registry.LocalMachine.OpenSubKey(BelowMachine(key), writable: true);
        k?.DeleteValue("D3ColdSupported", throwOnMissingValue: false);
    }

    public bool IsD3coldOff(string key)
    {
        if (!DeviceIds.IsSettingsKey(key)) throw new ArgumentException("not a key of a device");
        using var k = Registry.LocalMachine.OpenSubKey(BelowMachine(key));
        return k?.GetValue("D3ColdSupported") is 0;
    }

    public void TurnD3coldOff(string key)
    {
        if (!DeviceIds.IsSettingsKey(key)) throw new ArgumentException("not a key of a device");
        using var k = Registry.LocalMachine.OpenSubKey(BelowMachine(key), writable: true);
        k?.SetValue("D3ColdSupported", 0, RegistryValueKind.DWord);
    }

    private static string BelowMachine(string fullKey) => fullKey.Substring(fullKey.IndexOf('\\') + 1);

    // ---------------------------------------------------------------- time limits

    private static CallResult Failed()
    {
        var error = unchecked((uint)Marshal.GetLastWin32Error());
        return new CallResult(CallOutcome.Failed, error == 0 ? 31 : error);
    }

    /// <summary>A call into Windows cannot be cancelled. If the firmware never answers, its thread is left alone.</summary>
    internal static CallResult InTime(Func<CallResult> call, int milliseconds)
    {
        var result = new CallResult(CallOutcome.Stuck);
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { result = call(); }
            catch (Exception e) { error = e; }
        }) { IsBackground = true, Name = "Driver call" };
        t.Start();
        if (!t.Join(milliseconds)) return new CallResult(CallOutcome.Stuck);
        return error == null ? result : throw new InvalidOperationException("a driver call failed", error);
    }

    private CallResult InTime(string what, Func<CallResult> call)
    {
        var clock = Stopwatch.StartNew();
        var result = InTime(call, Limits.StuckSeconds * 1000);
        _log.Write($"Windows, {what}: {result} after {clock.Elapsed.TotalSeconds:0.0} s");
        return result;
    }

    private CallResult PnpUtil(string arguments)
    {
        var clock = Stopwatch.StartNew();
        using var p = Process.Start(new ProcessStartInfo(Native.System32("pnputil.exe"), arguments)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = Environment.SystemDirectory })!;
        var text = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(Limits.StuckSeconds * 1000)) return new CallResult(CallOutcome.Stuck);
        var code = unchecked((uint)p.ExitCode);
        var result = new CallResult(code is 3010 or 1641 ? CallOutcome.Restart : code == 0 ? CallOutcome.Done : CallOutcome.Failed, code);
        _log.Write($"Windows, pnputil {arguments.Split(' ')[0]}: {result} after {clock.Elapsed.TotalSeconds:0.0} s");
        if (result.Outcome == CallOutcome.Failed && text.Wait(2000)) _log.Write(text.Result.Trim());
        return result;
    }
}
