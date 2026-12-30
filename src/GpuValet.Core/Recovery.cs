using System;
using GpuValet.Contracts;

namespace GpuValet.Core;

/// <summary>valetctl recover, the part that does not need the service.</summary>
internal static class Recovery
{
    /// <summary>
    /// Exit codes of contracts/build-and-test.md. 0: the original drivers are confirmed back, and no package or trusted
    /// certificate of ours is left.
    /// </summary>
    public static int Run(World world, IEngineLock engineLock)
    {
        using var held = engineLock.TryTake(20, toBringBack: true);
        if (held == null) return ExitCodes.Busy;
        world.Log.Write("Recover, by hand");
        try
        {
            var result = new Engine(world).BringBack(ServiceState.BringingBack, new Progress());
            world.Log.Write("Recover: " + result);
            return result switch { BackResult.Restored or BackResult.Nothing => IsClean(world) ? ExitCodes.Done : ExitCodes.Failed, BackResult.Restart => ExitCodes.RestartNeeded, _ => ExitCodes.Failed };
        }
        catch (StuckException e)
        {
            world.Log.Write("Recover: " + e.Message);
            return ExitCodes.RestartNeeded;
        }
        catch (Exception e)
        {
            world.Log.Write($"Recover failed: {e.GetType().Name}: {e.Message}");
            return ExitCodes.Failed;
        }
    }

    private static bool IsClean(World w) => w.State.Load().Kind == StateKind.None && w.Drivers.OurPackages().Count == 0 && w.Trust.FindOurs(stateLost: false).Count == 0;
}

/// <summary>Of valetctl.</summary>
internal static class ExitCodes
{
    public const int Done = 0, Failed = 1, WrongUse = 2, Refused = 3, RestartNeeded = 4, NoService = 5, Busy = 6, NeedsElevation = 7, DoesNotWork = 8;
}
