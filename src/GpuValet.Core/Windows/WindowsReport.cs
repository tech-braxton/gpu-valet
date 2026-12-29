using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using GpuValet.Contracts;
using Microsoft.Win32;

namespace GpuValet.Core.Windows;

/// <summary>Reads what a diagnostics report shows, and what has to be kept out of it.</summary>
internal sealed class WindowsReport : IReportSource
{
    private readonly string _folder;
    private readonly ILog _log;
    public WindowsReport(string dataFolder, ILog log) => (_folder, _log) = (dataFolder, log);

    public IReadOnlyList<KeyValuePair<string, string>> Facts()
    {
        var facts = new List<KeyValuePair<string, string>>();
        void Add(string name, Func<string?> value) => facts.Add(new(name, Try(() => new[] { value() }).FirstOrDefault() ?? "unknown"));
        Add("Maker", () => First("SELECT Manufacturer FROM Win32_ComputerSystem", "Manufacturer"));
        Add("Model", () => First("SELECT Model FROM Win32_ComputerSystem", "Model"));
        Add("Processor", () => First("SELECT Name FROM Win32_Processor", "Name"));
        Add("Windows", () =>
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return $"{k?.GetValue("DisplayVersion")}, build {k?.GetValue("CurrentBuildNumber")}.{k?.GetValue("UBR")}, {k?.GetValue("EditionID")}";
        });
        return facts;
    }

    public IReadOnlyList<string> Private()
    {
        var all = new List<string?> { Environment.MachineName, Environment.UserName, Environment.UserDomainName };
        all.AddRange(Try(Profiles));
        all.AddRange(Try(() => Wmi("SELECT Name, FullName FROM Win32_UserAccount WHERE LocalAccount = TRUE", "Name", "FullName")));
        all.AddRange(Try(() => Wmi("SELECT Domain, DNSHostName, UserName, PrimaryOwnerName, Workgroup FROM Win32_ComputerSystem", "Domain", "DNSHostName", "UserName", "PrimaryOwnerName", "Workgroup")));
        all.AddRange(Try(() => Wmi("SELECT SerialNumber FROM Win32_BIOS", "SerialNumber")));
        all.AddRange(Try(() => Wmi("SELECT SerialNumber, SMBIOSAssetTag FROM Win32_SystemEnclosure", "SerialNumber", "SMBIOSAssetTag")));
        all.AddRange(Try(() => Wmi("SELECT SerialNumber FROM Win32_BaseBoard", "SerialNumber")));
        all.AddRange(Try(() => Wmi("SELECT IdentifyingNumber, UUID FROM Win32_ComputerSystemProduct", "IdentifyingNumber", "UUID")));
        all.AddRange(Try(() => Wmi("SELECT SerialNumber FROM Win32_DiskDrive", "SerialNumber")));
        all.AddRange(Try(() => NetworkInterface.GetAllNetworkInterfaces().Select(n => (string?)n.GetPhysicalAddress().ToString())));
        // user@domain and DOMAIN\user: the parts as well. Then without what stands for "nothing", and names that Windows itself has.
        var ordinary = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "WORKGROUP", "Administrator", "Guest", "DefaultAccount", "WDAGUtilityAccount", "SYSTEM", "User", "Users", "Public", "Default", "Default string", "None", "Unknown", "NT AUTHORITY", "To be filled by O.E.M.", "Not Specified", "GPU", "NVIDIA" };
        return all.SelectMany(v => (v ?? "").Split('\\').Concat(new[] { v ?? "" })).Select(v => v.Trim()).Where(v => v.Length > 0 && !ordinary.Contains(v) && v.Trim('0') != "")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<string> Log() => _log is MemoryLog m ? m.Lines : FileLog.Tail(_folder, 1500);

    /// <summary>The last sections of setupapi.dev.log that are about our package.</summary>
    public IReadOnlyList<string> SetupLog() => Try(() =>
    {
        using var f = new FileStream(Path.Combine(Native.InfFolder, "setupapi.dev.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        f.Seek(-Math.Min(f.Length, 1024 * 1024), SeekOrigin.End);
        using var r = new StreamReader(f, Encoding.Default);
        var sections = r.ReadToEnd().Replace("\r", "").Split(new[] { "\n>>>  [" }, StringSplitOptions.None);
        return sections.Where(s => s.IndexOf(Names.DriverName, StringComparison.OrdinalIgnoreCase) >= 0).Reverse().Take(3).Reverse()
            .SelectMany(s => s.Split('\n').Take(120)).Select(l => (string?)l.TrimEnd()).Where(l => l != "");
    }).Select(l => l!).ToList();

    private static IEnumerable<string?> Profiles()
    {
        using var list = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        foreach (var sid in list?.GetSubKeyNames() ?? Array.Empty<string>())
        {
            if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) && !sid.StartsWith("S-1-12-1-", StringComparison.Ordinal)) continue;
            yield return sid;
            using var k = list!.OpenSubKey(sid);
            if (k?.GetValue("ProfileImagePath") is string path) yield return Path.GetFileName(path);
        }
    }

    private static string? First(string query, string property) => Wmi(query, property).FirstOrDefault();
    private static IEnumerable<string?> Wmi(string query, params string[] properties) =>
        WindowsPc.Wmi(@"root\cimv2", query, o => properties.Select(p => o[p]?.ToString()).ToArray()).SelectMany(v => v).ToList();

    private static IReadOnlyList<string?> Try(Func<IEnumerable<string?>> read)
    {
        try { return read().ToList(); }
        catch (Exception e) when (e is System.Management.ManagementException or IOException or UnauthorizedAccessException or System.Security.SecurityException
            or System.Runtime.InteropServices.COMException or NetworkInformationException) { return Array.Empty<string?>(); }
    }
}
