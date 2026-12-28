using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using GpuValet.Contracts;
using GpuValet.Core.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

/// <summary>The real access to Windows, as far as it only reads. Nothing here changes the PC, starts nvidia-smi or shows what it found.</summary>
[TestClass]
public class RealWindowsTests
{
    private readonly ListLog _log = new();

    [TestMethod]
    public void ReadsDevices()
    {
        var devices = new WindowsDevices();
        foreach (var id in devices.Monitors().Concat(devices.NvidiaDevices()))
        {
            var d = devices.Read(id)!;
            Assert.AreEqual(id, d.Id, true);
            Assert.AreNotEqual("", d.Parent);
            Assert.IsNotNull(devices.Read(d.Parent));
        }
        // Every PC has this one, and it always runs.
        var root = devices.Read(@"HTREE\ROOT\0")!;
        Assert.AreEqual(DeviceHealth.Ok, root.Health);
        Assert.IsNull(devices.Read(@"ROOT\NOT\THERE"));
        Assert.AreEqual(-1, devices.PowerState(@"ROOT\NOT\THERE"));
        Assert.IsNull(devices.Read(""));
    }

    [TestMethod]
    public void ReadsTheDriverStore()
    {
        var drivers = new WindowsDrivers(_log);
        Assert.IsTrue(drivers.IsStored("umbus.inf"), "a package of Windows itself");
        Assert.IsFalse(drivers.IsStored("oem99999.inf"));
        Assert.IsFalse(drivers.IsStored(@"..\INF\umbus.inf"));
        Assert.AreEqual(0, drivers.OurPackages().Count);
        Assert.AreEqual(0, drivers.D3coldKeys("not a device").Count);
    }

    [TestMethod]
    public void NothingButOurOwnDevicesCanBeChanged()
    {
        // All of these stop at the check of their arguments.
        var drivers = new WindowsDrivers(_log);
        Assert.ThrowsException<ArgumentException>(() => drivers.Install(@"PCI\VEN_8086&DEV_1234", @"C:\x.inf"));
        Assert.ThrowsException<ArgumentException>(() => drivers.Install(@"PCI\VEN_10DE&DEV_1234", "x.inf"));
        Assert.ThrowsException<ArgumentException>(() => drivers.Reuse(@"PCI\VEN_10DE&DEV_1234\1", @"C:\x.inf"));
        Assert.ThrowsException<ArgumentException>(() => drivers.RemoveDevice("PCI\\VEN_10DE&DEV_1234\\1\" /force"));
        Assert.ThrowsException<ArgumentException>(() => drivers.RemoveD3cold(@"HKEY_LOCAL_MACHINE\SOFTWARE\x"));
        Assert.AreEqual(CallOutcome.Done, drivers.RemovePackage("oem0.inf", true).Outcome, "not ours, so nothing is done");
    }

    [TestMethod]
    public void TheBootIdIsThatOfThisWindowsStart()
    {
        var one = new WindowsPc(_log).BootId;
        Assert.AreEqual(one, new WindowsPc(_log).BootId);
        Assert.AreEqual(16, one.Length);
        var started = DateTime.FromFileTimeUtc(Convert.ToInt64(one, 16));
        Assert.IsTrue(started < DateTime.UtcNow.AddDays(1) && started.Year >= 2020, "it is the time at which the process System was made");
    }

    [TestMethod]
    public void ReadsThePc()
    {
        var pc = new WindowsPc(_log);
        pc.IsLaptop();
        pc.SmartAppControlOn();
        pc.TaskManagerRunning();
        pc.RestartPending();
        pc.BladeEcoActive();
        pc.Battery();
        Assert.IsTrue(pc.IsSupportedWindows());
        Assert.AreNotEqual("", pc.BiosVersion());
        Assert.IsFalse(pc.RecoveryArmed(), "the service is not installed where tests run");
        var clock = new WindowsClock();
        var before = clock.Seconds;
        clock.Sleep(0.05);
        Assert.IsTrue(clock.Seconds >= before);
        Assert.AreEqual("", string.Join("\n", _log.Lines));
    }

    [TestMethod]
    public void TheTablesOfThisFirmwareAreWellFormed()
    {
        var tables = WindowsPc.AcpiTables();
        if (tables.Count == 0) Assert.Inconclusive("This PC shows no ACPI tables");
        Assert.AreEqual(1, tables.Count(t => t[0] == 'D' && t[3] == 'T'));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        FirmwareTables.Check(tables, new[] { "ACPI(_SB_)#ACPI(PC00)#ACPI(RP11)" }, false);
        Assert.IsTrue(clock.ElapsedMilliseconds < 3000);
    }

    [TestMethod]
    public void TheReportOfThisPcHidesItsOwnNames()
    {
        var hide = new WindowsReport(Path.GetTempPath()).Private();
        CollectionAssert.Contains(hide.ToList(), Environment.MachineName);
        var clean = new Scrubber(hide).Clean($@"C:\Users\{Environment.UserName}\x on {Environment.MachineName}");
        Assert.IsFalse(clean.Contains(Environment.MachineName) || clean.Contains(Environment.UserName));
    }

    /// <summary>Needs administrator rights to set an owner, and makes files as another owner would, so in CI only.</summary>
    [TestMethod]
    public void TheDataFolderIsTakenFromWhoeverMadeIt()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") Assert.Inconclusive("Runs on a GitHub runner only");
        var path = Path.Combine(Path.GetTempPath(), "GpuValetTest-" + Guid.NewGuid().ToString("N"));
        var outside = path + "-outside";
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var me = identity.User!;
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            void Give(string file, SecurityIdentifier owner) { var s = File.GetAccessControl(file); s.SetOwner(owner); s.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.FullControl, AccessControlType.Allow)); File.SetAccessControl(file, s); }

            // Somebody else made the whole folder.
            Directory.CreateDirectory(path);
            var mine = new DirectorySecurity();
            mine.SetOwner(me);
            Directory.SetAccessControl(path, mine);
            File.WriteAllText(Path.Combine(path, "state.json"), "planted");
            DataFolder.Secure(path);
            Assert.AreEqual(0, Directory.GetFileSystemEntries(path).Length);

            // It is ours, with one file of ours and one that is not.
            File.WriteAllText(Path.Combine(path, "ours"), "x");
            Give(Path.Combine(path, "ours"), admins);
            File.WriteAllText(Path.Combine(path, "planted"), "x");
            Give(Path.Combine(path, "planted"), me);
            DataFolder.Secure(path);
            Assert.AreEqual("ours", string.Join(",", Directory.GetFileSystemEntries(path).Select(Path.GetFileName)));
            var rules = File.GetAccessControl(Path.Combine(path, "ours")).GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            Assert.IsFalse(rules.Any(r => r.IdentityReference.Value == "S-1-1-0"), "a rule that lets everybody in is dropped");
            var folder = Directory.GetAccessControl(path);
            Assert.IsTrue(folder.AreAccessRulesProtected);
            Assert.AreEqual(admins, folder.GetOwner(typeof(SecurityIdentifier)));
            var users = folder.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Single(r => r.IdentityReference.Value == "S-1-5-32-545");
            Assert.AreEqual(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, users.FileSystemRights);

            // A link in its place: the link goes, and what it points to stays as it is.
            Directory.Delete(path, true);
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "precious"), "x");
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Native.System32("cmd.exe"), $"/c mklink /J \"{path}\" \"{outside}\"") { UseShellExecute = false, CreateNoWindow = true })!) p.WaitForExit();
            Assert.IsTrue(File.Exists(Path.Combine(path, "precious")));
            DataFolder.Secure(path);
            Assert.AreEqual(0, Directory.GetFileSystemEntries(path).Length);
            Assert.IsTrue(File.Exists(Path.Combine(outside, "precious")));
            Assert.IsFalse(Directory.GetAccessControl(outside).AreAccessRulesProtected);
        }
        finally
        {
            if (Directory.Exists(path)) DataFolder.DeleteTree(new DirectoryInfo(path));
            if (Directory.Exists(outside)) Directory.Delete(outside, true);
        }
    }
}
