using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using GpuValet.Contracts;
using GpuValet.Core.Windows;

namespace GpuValet.Core.MachineTest;

// Only in the build with GpuValetMachineTest=true, see contracts/build-and-test.md, section 4. It replaces what a CI machine
// does not have: an NVIDIA card, a laptop around it, and firmware. Everything else is the real thing.

internal static class Guard
{
    /// <summary>The release job looks for this text.</summary>
    public const string Mark = "GPUVALET-MACHINE-TEST";

    /// <summary>This build swaps drivers of dummy devices without asking, so it must not run on anybody's PC.</summary>
    public static bool Allowed => Environment.GetEnvironmentVariable("GPUVALET_MACHINE_TEST", EnvironmentVariableTarget.Machine) == "1";

    public static string Folder(string dataFolder) => Path.Combine(dataFolder, "machine-test");
}

/// <summary>pause-at-, reached- and fail-at- files.</summary>
internal sealed class FilePoints : IPoints
{
    private readonly string _folder;
    private readonly ILog _log;
    public FilePoints(string dataFolder, ILog log) => (_folder, _log) = (Guard.Folder(dataFolder), log);

    public void Reached(string point)
    {
        _log.Write($"{Guard.Mark}: {point}");
        var pause = Path.Combine(_folder, "pause-at-" + point);
        if (File.Exists(pause))
        {
            File.WriteAllText(Path.Combine(_folder, "reached-" + point), "");
            var clock = Stopwatch.StartNew();
            while (File.Exists(pause) && clock.Elapsed.TotalSeconds < 120) System.Threading.Thread.Sleep(50);
        }
        if (File.Exists(Path.Combine(_folder, "fail-at-" + point))) throw new Refused(Refusal.Failed, "made to fail at " + point);
    }
}

/// <summary>The dummies count as the card, by their compatible IDs. How they sleep and which driver runs is real; only the slot is not.</summary>
internal sealed class TestDevices : WindowsDevices
{
    private const string Family = @"ROOT\GpuValetTest";
    private readonly string _folder;
    public TestDevices(string dataFolder) => _folder = Guard.Folder(dataFolder);

    public override IReadOnlyList<string> NvidiaDevices() => List("ROOT").Where(id => CompatibleIds(id).Any(c => c.StartsWith(Family, StringComparison.OrdinalIgnoreCase))).ToList();
    public override IReadOnlyList<string> Monitors() => Array.Empty<string>();

    /// <summary>The class is in the compatible IDs of a dummy, and in the hardware IDs of a real device.</summary>
    protected override IReadOnlyList<string> AllHardwareIds(string id, IReadOnlyList<string> hardwareIds) => hardwareIds.Concat(CompatibleIds(id)).ToList();

    public override int PowerState(string id) =>
        DeviceIds.IsInstanceId(id) ? base.PowerState(id) : File.Exists(Path.Combine(_folder, "slot-stays-awake")) ? 0 : 3;
}

internal sealed class TestPc : WindowsPc
{
    private const double OriginalWatts = 16, ParkedWatts = 6;
    private readonly string _folder;
    private readonly IDevices _devices;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _gate = new();
    private double _energy = 60000, _last;
    public TestPc(string dataFolder, IDevices devices, ILog log) : base(log) => (_folder, _devices) = (Guard.Folder(dataFolder), devices);

    private bool Has(string file) => File.Exists(Path.Combine(_folder, file));

    /// <summary>An unclean start is always a new one.</summary>
    public override string BootId => base.BootId + (Has("unclean-start") ? "-unclean" : "");
    public override bool StartedAfterCrash() => Has("unclean-start");
    public override bool IsLaptop() => true;
    public override bool IsSupportedWindows() => true;
    public override bool SmartAppControlOn() => false;
    public override bool NeedsNvidiaDriver => false;
    public override bool TaskManagerRunning() => false;

    /// <summary>
    /// A dummy never sleeps with its original driver, so the trial compares as on a laptop where something keeps the GPU awake:
    /// parking has to save clearly. A new report each time somebody asks.
    /// </summary>
    public override BatteryReading Battery()
    {
        var watts = _devices.NvidiaDevices().Select(_devices.Read).Any(d => d is { RunsParkedDriver: true }) ? ParkedWatts : OriginalWatts;
        lock (_gate)
        {
            var now = _clock.Elapsed.TotalSeconds;
            _energy -= watts * (now - _last) / 3.6;
            _last = now;
            return new() { OnCharger = false, Percent = 80, Energy = _energy, Watts = watts };
        }
    }
    public override IReadOnlyList<GpuUser> GpuUsers() => Array.Empty<GpuUser>();
    public override IGpuWaker WakeGpu() => new Waker();

    private new sealed class Waker : IGpuWaker
    {
        public bool HasExited => true;
        public void Dispose() { }
    }
}
