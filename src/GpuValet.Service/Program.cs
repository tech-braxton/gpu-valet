using System;
using System.ServiceProcess;

namespace GpuValet.Service;

internal static class Program
{
    /// <summary>Only Windows starts this. Run by hand it does nothing.</summary>
    private static int Main()
    {
        if (Environment.UserInteractive)
        {
            Console.Error.WriteLine("This is the GPU Valet service. Windows starts it. Use valetctl.exe instead.");
            return 1;
        }
#if MACHINE_TEST
        if (!Core.MachineTest.Guard.Allowed) return 1;
#endif
        ServiceBase.Run(new ValetService());
        return 0;
    }
}
