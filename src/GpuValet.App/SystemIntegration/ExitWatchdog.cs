using System;
using System.Threading;

namespace GpuValet.App.SystemIntegration;

/// <summary>
/// Ends the app if it cannot end by itself, because a dialog blocks its window. Setup waits for that. Cleaning up may need the
/// blocked window as well, so nobody waits long for it.
/// </summary>
internal static class ExitWatchdog
{
    public static void Start(Func<bool> hasExited, Action cleanUp, Action exit, int afterMs = 1500, int cleanUpMs = 300)
    {
        InBackground("GpuValet.ExitWatchdog", () =>
        {
            Thread.Sleep(afterMs);
            if (hasExited()) return;
            InBackground("GpuValet.ExitCleanUp", () => { try { cleanUp(); } catch { } }).Join(cleanUpMs);
            exit();
        });
    }

    private static Thread InBackground(string name, Action work)
    {
        var thread = new Thread(() => work()) { IsBackground = true, Name = name };
        thread.Start();
        return thread;
    }
}
