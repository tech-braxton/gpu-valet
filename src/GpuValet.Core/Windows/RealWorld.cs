using System;
using System.IO;
using System.Reflection;
using GpuValet.Core.Signing;

namespace GpuValet.Core.Windows;

/// <summary>Puts the real parts together, for the service and for valetctl recover.</summary>
internal static class RealWorld
{
    public static string Version => typeof(RealWorld).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";

    public static ILog LogIn(DataFolder folder)
    {
        ILog log = folder.CanUse("service.log") ? new FileLog(folder.Path) : new MemoryLog();
        foreach (var note in folder.Notes) log.Write(note);
        return log;
    }

    /// <summary>For the service only. `valetctl recover` has no use for it.</summary>
    public static WakeTracker Wakes(DataFolder folder, ILog log)
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        return new WakeTracker(new PowerTrace(), folder.CanUse("wakes.json") ? new WakeFile(folder.Path, log) : new NoWakeFile(), log, () => DateTime.UtcNow, NameOf, me.Id, KernelModules.Describe);

        static string? NameOf(int pid)
        {
            try { using var p = System.Diagnostics.Process.GetProcessById(pid); return p.ProcessName; }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return null; }      // it has ended
        }
    }

    /// <summary>
    /// The folder must be secured before this. A file in it that could not be made safe is not used: then the GPU is brought
    /// back without the saved state, and nothing is parked.
    /// </summary>
    public static World Create(DataFolder folder, ILog log)
    {
        var dataFolder = folder.Path;
        var none = new NoFiles();
        var installed = Path.Combine(Path.GetDirectoryName(typeof(RealWorld).Assembly.Location)!, "driver");
#if MACHINE_TEST
        IPoints points = new MachineTest.FilePoints(dataFolder, log);
        IDevices devices = new MachineTest.TestDevices(dataFolder);
        IPc pc = new MachineTest.TestPc(dataFolder, devices, log);
#else
        IPoints points = new NoPoints();
        IDevices devices = new WindowsDevices();
        IPc pc = new WindowsPc(log);
#endif
        var package = new DriverPackage(installed, dataFolder, Pins.OfThisBuild, new LocalSigner(), points, log);
        return new World(devices, new WindowsDrivers(log), pc, new WindowsClock(),
            folder.CanUse("state.json") ? new StateFile(dataFolder, log) : none, folder.CanUse("trial.json") ? new TrialFile(dataFolder, log) : none,
            folder.CanUse("pause.json") ? new PauseFile(dataFolder, log) : none, package, new WindowsTrust(folder.Problem == null ? dataFolder : null), log, points)
        {
            Problem = folder.Problem,
#if MACHINE_TEST
            Times = new TrialTimes { Quiet = 3, QuietWithin = 30, AfterAsking = 1 },
#endif
        };
    }
}
