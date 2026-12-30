using System;
using System.IO;
using System.Linq;
using GpuValet.Core.Windows;
using GpuValet.Contracts;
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
        // A name that no PC has. A real one could be ours where GPU Valet is installed, and would then really be removed.
        const string nowhere = "oem99999.inf";
        Assert.IsFalse(File.Exists(Path.Combine(Native.InfFolder, nowhere)));
        Assert.AreEqual(CallOutcome.Done, drivers.RemovePackage(nowhere, true).Outcome, "not ours, so nothing is done");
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
        using (var service = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Names.ServiceName))
            Assert.AreEqual(service != null, pc.RecoveryArmed(), "armed if GPU Valet is installed on this PC, as setup lets it start with Windows");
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
        var hide = new WindowsReport(Path.GetTempPath(), _log).Private();
        CollectionAssert.Contains(hide.ToList(), Environment.MachineName);
        var clean = new Scrubber(hide).Clean($@"C:\Users\{Environment.UserName}\x on {Environment.MachineName}");
        Assert.IsFalse(clean.Contains(Environment.MachineName) || clean.Contains(Environment.UserName));
    }

}
