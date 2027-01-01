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
    public void TheEventLogSaysHowWindowsWasStarted()
    {
        var (id, time) = WindowsPc.NewestStart();
        Assert.IsTrue(id is 12 or 41, $"{id}");
        Assert.IsTrue(time < DateTime.Now.AddDays(1));

        var now = new DateTime(2026, 12, 28, 12, 0, 0);
        DateTime Ago(double seconds) => now.AddSeconds(-seconds);
        Assert.IsNull(WindowsPc.WasCrash(null, null, now, 60), "the log is not there yet");
        Assert.AreEqual(true, WindowsPc.WasCrash(41, Ago(10), now, 20));
        Assert.IsNull(WindowsPc.WasCrash(12, Ago(20), now, 20), "event 41 may still come");
        Assert.AreEqual(false, WindowsPc.WasCrash(12, Ago(60), now, 60));
        Assert.IsNull(WindowsPc.WasCrash(12, Ago(90000), now, 60), "that was the start before this one");
        Assert.AreEqual(false, WindowsPc.WasCrash(12, Ago(100000), now, 90000), "the clock was set since");
    }

    [TestMethod]
    public void AFileThatSomebodyHoldsDoesNotStopTheSearchForOurPackages()
    {
        var path = Path.GetTempFileName();
        try
        {
            string? InStore(string name) => $@"C:\Windows\System32\DriverStore\FileRepository\{name}_amd64_0123456789abcdef\{name}";
            File.WriteAllText(path, $"[Version]\r\nCatalogFile = {Names.DriverCatalog}\r\n");
            Assert.IsTrue(WindowsDrivers.IsOurs(path, _ => throw new AssertFailedException("it can be read"), _log));
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.IsTrue(WindowsDrivers.IsOurs(path, _ => InStore("gpuvaletpark.inf"), _log));
                Assert.IsFalse(WindowsDrivers.IsOurs(path, _ => InStore("other.inf"), _log));
                Assert.IsFalse(WindowsDrivers.IsOurs(path, _ => null, _log));
            }
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void AnyoneCanMakeAFolderThatLooksLikeBladeEcos()
    {
        var folder = Path.Combine(Path.GetTempPath(), "GpuValetTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Assert.IsFalse(WindowsPc.IsBladeEcoState(folder, _ => true), "no file");
            File.WriteAllText(Path.Combine(folder, "state.json"), "{}");
            Assert.IsTrue(WindowsPc.IsBladeEcoState(folder, _ => true));
            Assert.IsFalse(WindowsPc.IsBladeEcoState(folder, _ => false), "an ordinary user owns it");
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void AProgramThatHangsIsEnded()
    {
        var ping = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Native.System32("ping.exe"), "-n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
        var id = ping.Id;
        var left = new WindowsPc.Leftover();
        left.End(ping);
        Assert.IsFalse(left.IsThere);
        Assert.ThrowsException<ArgumentException>(() => System.Diagnostics.Process.GetProcessById(id));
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


    /// <summary>Without administrator rights, Windows hides the addresses. That may not lead to a wrong name.</summary>
    [TestMethod]
    public void AnUnknownPlaceInWindowsGetsNoName()
    {
        CollectionAssert.AreEqual(new[] { "?", "program" }, KernelModules.Describe(new[] { 0xffff800000000001, 0x7ff600001000ul }).ToList());
    }

    /// <summary>Needs administrator rights, and would take the place of an installed service. So only on GitHub, whose machines have both.</summary>
    [TestMethod]
    public void HearsWindowsPowerEvents()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") Assert.Inconclusive("Runs on GitHub only");
        var seen = new System.Collections.Concurrent.ConcurrentQueue<PowerEvent>();
        var trace = new PowerTrace();
        for (var round = 0; round < 2; round++)      // it can be started again
        {
            trace.Start(seen.Enqueue);
            Assert.IsTrue(trace.IsRunning);
            Assert.IsTrue(trace.HasStacks);
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Native.System32("hostname.exe")) { UseShellExecute = false, CreateNoWindow = true })!;
            p.WaitForExit();
            using var me = System.Diagnostics.Process.GetCurrentProcess();
            bool Heard() => seen.Any(e => e.Kind == PowerEventKind.ProcessStart && e.Pid == p.Id && e.ParentPid == me.Id && WakeTracker.Clean(e.Name).Equals("hostname", StringComparison.OrdinalIgnoreCase));
            for (var i = 0; i < 40 && !Heard(); i++) { trace.Flush(); System.Threading.Thread.Sleep(250); }
            Assert.IsTrue(Heard(), string.Join(", ", seen.GroupBy(e => e.Kind).Select(g => $"{g.Key} {g.Count()}")));
            Assert.IsTrue(seen.Any(e => e.Kind == PowerEventKind.Device && e.Name != ""), "the devices that are there already");
            trace.Stop();
            Assert.IsFalse(trace.IsRunning);
        }
    }
}
