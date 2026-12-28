using System;
using System.IO;
using System.Reflection;
using GpuValet.Core.Signing;

namespace GpuValet.Core.Windows;

/// <summary>Puts the real parts together, for the service and for valetctl recover.</summary>
internal static class RealWorld
{
    public static string Version => typeof(RealWorld).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";

    /// <summary>The data folder must be secured before this.</summary>
    public static World Create(string dataFolder, ILog log)
    {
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
        return new World(devices, new WindowsDrivers(log), pc, new WindowsClock(), new StateFile(dataFolder, log), new TrialFile(dataFolder, log),
            new PauseFile(dataFolder, log), package, new WindowsTrust(dataFolder), log, points)
        {
#if MACHINE_TEST
            Times = new TrialTimes { WaitForSleep = 3, Settle = 1, Sample = 5, Max = 60 },
#endif
        };
    }
}
