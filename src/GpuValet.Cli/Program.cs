using System;
using System.Security.Principal;
using System.Text;
using GpuValet.Contracts;
using GpuValet.Core;
using GpuValet.Core.Windows;

namespace GpuValet.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch (System.IO.IOException) { }
#if MACHINE_TEST
        // Before it talks to any service: that could be a real one.
        if (!Core.MachineTest.Guard.Allowed)
        {
            Console.Error.WriteLine("This is a test build. It runs on test machines only.");
            return ExitCodes.Failed;
        }
#endif
        return new App(
            connect: () => PipeClient.ConnectToServiceAsync(3000),
            recover: RecoverHere,
            isElevated: IsElevated,
            canAsk: !Console.IsInputRedirected && Environment.UserInteractive,
            Console.In, Console.Out, Console.Error).Run(args);
    }

    private static bool IsElevated()
    {
        using var me = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Without the service. Needs nothing but this program and the two libraries beside it.</summary>
    private static int RecoverHere()
    {
        var folder = new DataFolder(DataFolder.Default).Secure();
        foreach (var note in folder.Notes) Console.Error.WriteLine(note);
        var log = RealWorld.LogIn(folder);
        using var locks = new EngineLock(log, folder.CanUse(EngineLock.FileName) ? folder.Path : null);
        return Recovery.Run(RealWorld.Create(folder, log), locks);
    }
}
