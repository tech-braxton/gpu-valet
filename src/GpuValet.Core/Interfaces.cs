using System;
using System.Collections.Generic;
using GpuValet.Contracts;

namespace GpuValet.Core;

// Everything the engine knows about Windows and does to it goes through these, so that tests can replace all of it.

internal enum DeviceHealth { Ok, Error, Unknown }

/// <summary>What Windows says about one device. Reading it wakes nothing.</summary>
internal sealed class DeviceInfo
{
    public string Id = "";
    public string Name = "";
    public DeviceHealth Health = DeviceHealth.Unknown;
    /// <summary>No problem, but not started (yet).</summary>
    public bool Starting;
    /// <summary>
    /// Windows would like a restart for this device. It also says so when a related device refused to stop for a moment, and
    /// then keeps saying it although this one runs as it should. So look at what runs as well.
    /// </summary>
    public bool NeedsRestart;
    public IReadOnlyList<string> HardwareIds = Array.Empty<string>();
    public string Parent = "";
    public string Service = "";
    /// <summary>The configured driver package, as published on this PC: oemNN.inf.</summary>
    public string Inf = "";
    public string DriverVersion = "";
    /// <summary>Drivers that really run on the device, which can differ from the configured one.</summary>
    public IReadOnlyList<string> Stack = Array.Empty<string>();
    public IReadOnlyList<string> LocationPaths = Array.Empty<string>();
    /// <summary>Set by our driver: NTSTATUS of its power settings. Null with any other driver.</summary>
    public uint? IdleStatus;
    /// <summary>Set by our driver: extra off/on cycles done.</summary>
    public uint? Cycles;

    /// <summary>What really runs, not what is configured: the two differ if Windows could not restart the device.</summary>
    public bool RunsParkedDriver => Runs("WUDFRd");
    /// <summary>A driver in the stack has the name of its service. Some packages have none.</summary>
    public bool RunsConfiguredDriver => Service == "" || Runs(Service);
    /// <summary>The mark, and a reason for it: only a restart gets the right driver to run.</summary>
    public bool IsWrongUntilRestart => NeedsRestart && !RunsConfiguredDriver;

    private bool Runs(string service)
    {
        foreach (var driver in Stack)
            if (driver.EndsWith(@"\" + service, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

internal interface IDevices
{
    /// <summary>Present NVIDIA devices, by the hardware and not by the driver: a parked GPU is no display adapter any more.</summary>
    IReadOnlyList<string> NvidiaDevices();
    /// <summary>Present monitors.</summary>
    IReadOnlyList<string> Monitors();
    /// <summary>Null if Windows has never seen it. One that is not there now has health Unknown.</summary>
    DeviceInfo? Read(string id);
    /// <summary>0..3 for D0..D3, -1 if unknown.</summary>
    int PowerState(string id);
    /// <summary>As Windows calls it in its power events: what the firmware calls it, or else its ID.</summary>
    string TraceName(string id);
}

internal enum CallOutcome
{
    Done,
    /// <summary>Done, or as good as, once Windows has restarted.</summary>
    Restart,
    Failed,
    /// <summary>No answer within the time limit. Its thread is left alone; nothing may be tried again before a restart.</summary>
    Stuck,
}

internal readonly struct CallResult
{
    public CallResult(CallOutcome outcome, uint code = 0) => (Outcome, Code) = (outcome, code);
    public CallOutcome Outcome { get; }
    public uint Code { get; }
    public override string ToString() => $"{Outcome}, 0x{Code:X8}";
}

/// <summary>Changes drivers. No call takes longer than <see cref="Limits.StuckSeconds"/>.</summary>
internal interface IDrivers
{
    /// <summary>Published names (oemNN.inf) of our package.</summary>
    IReadOnlyList<string> OurPackages();
    /// <summary>True if the package can still be put back: its INF is there and so is its folder in the driver store.</summary>
    bool IsStored(string inf);
    CallResult Install(string hardwareId, string infPath);
    /// <summary>Gives a device back a driver that is still on this PC, without comparing and copying its files.</summary>
    CallResult Reuse(string id, string inf);
    /// <summary>The slow way to do the same: a complete installation from the driver store.</summary>
    CallResult InstallStored(string hardwareId, string inf);
    /// <summary>Removes the package from every device that uses it, and then from this PC.</summary>
    CallResult RemovePackage(string inf, bool force);
    CallResult RemoveDevice(string id);
    CallResult Rescan();
    /// <summary>Registry keys below the device's own key that hold D3ColdSupported.</summary>
    IReadOnlyList<string> D3coldKeys(string id);
    void RemoveD3cold(string key);
    /// <summary>True if D3ColdSupported is 0 there: somebody does not want this device to lose its power.</summary>
    bool IsD3coldOff(string key);
    /// <summary>Sets it to 0. Does nothing if the key itself is gone.</summary>
    void TurnD3coldOff(string key);
}

internal sealed class BatteryReading
{
    public bool OnCharger;
    public int Percent;
    /// <summary>Momentary, for the display only.</summary>
    public double? Watts;
}

internal interface IGpuWaker : IDisposable
{
    bool HasExited { get; }
}

internal interface IPc
{
    /// <summary>The same for as long as this Windows kernel runs, so also across sleep, hibernate and Fast Startup.</summary>
    string BootId { get; }
    /// <summary>True if Windows was not shut down properly before this start. Also true if that cannot be found out.</summary>
    bool StartedAfterCrash();
    /// <summary>True if the service will start by itself with Windows and after a failure.</summary>
    bool RecoveryArmed();

    bool IsLaptop();
    bool IsSupportedWindows();
    bool SmartAppControlOn();
    /// <summary>False only in tests with dummy devices.</summary>
    bool NeedsNvidiaDriver { get; }
    string BiosVersion();
    bool BladeEcoActive();
    bool TaskManagerRunning();
    bool RestartPending();
    FirmwareHint Firmware(DeviceInfo gpu, DeviceInfo? slot);

    BatteryReading? Battery();
    /// <summary>Programs on the GPU. Asks the NVIDIA driver, which wakes the GPU. Null if it does not answer.</summary>
    IReadOnlyList<GpuUser>? GpuUsers();
    /// <summary>Uses the NVIDIA driver, which wakes the GPU.</summary>
    IGpuWaker WakeGpu();
    void KeepAwake(bool on);
}

internal interface IClock
{
    /// <summary>Seconds since Windows started, sleep included. Never goes back.</summary>
    double Seconds { get; }
    DateTime UtcNow { get; }
    void Sleep(double seconds);
}

internal interface ILog
{
    void Write(string text);
}

/// <summary>Marks how far a switch has come. Does nothing, except in tests, which stop or fail there.</summary>
internal interface IPoints
{
    void Reached(string point);
}

internal sealed class NoPoints : IPoints
{
    public void Reached(string point) { }
}

/// <summary>Names from contracts/build-and-test.md, section 4.</summary>
internal static class Points
{
    public const string StateSaved = "state-saved", KeyMade = "key-made", TrustAdded = "trust-added", FirstSwapped = "first-swapped",
        AllSwapped = "all-swapped", TrustRemoved = "trust-removed", Parked = "parked", RestoreStarted = "restore-started",
        GpuRestored = "gpu-restored", PackageRemoved = "package-removed", Restored = "restored";
}

internal sealed class TrustEntry
{
    public TrustEntry(string store, string thumbprint) => (Store, Thumbprint) = (store, thumbprint);
    /// <summary>A store of the PC: Root or TrustedPublisher.</summary>
    public string Store { get; }
    public string Thumbprint { get; }
}

internal interface ITrust
{
    bool Contains(TrustEntry entry);
    void Add(string store, byte[] certificate);
    /// <summary>Not there is fine.</summary>
    void Remove(TrustEntry entry);
    /// <summary>
    /// What the saved state does not list, but can only be ours: a certificate made on this PC. If the saved state was lost,
    /// also the publisher of the package in our own folder. Otherwise that one stays, as the user may have trusted it before.
    /// </summary>
    IReadOnlyList<TrustEntry> FindOurs(bool stateLost);
    /// <summary>Waits until Windows accepts the catalog's signature: it can take a moment to trust a new root.</summary>
    bool WaitUntilTrusted(string catalogPath, double seconds);
}

/// <summary>Our driver package, checked and ready to install.</summary>
internal sealed class ReadyPackage
{
    public ReadyPackage(string folder, byte[] certificate, string thumbprint, IReadOnlyList<string> stores) =>
        (Folder, Certificate, Thumbprint, Stores) = (folder, certificate, thumbprint, stores);
    public string Folder { get; }
    public byte[] Certificate { get; }
    public string Thumbprint { get; }
    /// <summary>Where the certificate has to be during a swap.</summary>
    public IReadOnlyList<string> Stores { get; }
}

internal interface IDriverPackage
{
    SigningRoute Route { get; }
    /// <summary>Do the installed files have the hashes this version was built with? Changes nothing.</summary>
    bool FilesMatch();
    /// <summary>Copies the files to our own folder, checks them there and, for route B, signs them. Throws a Refused.</summary>
    ReadyPackage Prepare();
    /// <summary>Destroys a signing key that was left behind by a crash.</summary>
    void RemoveLeftoverKey();
}

internal static class Limits
{
    /// <summary>A step that takes longer is stuck.</summary>
    public const int StuckSeconds = 180;
    /// <summary>For this long after a start, our driver keeps the GPU on for longer.</summary>
    public const double JustStartedSeconds = 330;
    /// <summary>A gap in the clock that is longer than this means that the PC slept.</summary>
    public const double SleptSeconds = 15;
}

/// <summary>An operation cannot go on. The reason is for the user, the text for the log.</summary>
internal sealed class Refused : Exception
{
    public Refused(Refusal reason, string message) : base(message) => Reason = reason;
    public Refusal Reason { get; }
}

/// <summary>A Windows call did not come back in time.</summary>
internal sealed class StuckException : Exception
{
    public StuckException(string what) : base(what + " did not finish in time") { }
}

/// <summary>Everything the engine works with.</summary>
internal sealed class World
{
    public World(IDevices devices, IDrivers drivers, IPc pc, IClock clock, IStateFile state, ITrialFile trial, IPauseFile pause,
        IDriverPackage package, ITrust trust, ILog log, IPoints points) =>
        (Devices, Drivers, Pc, Clock, State, Trial, Pause, Package, Trust, Log, Points) =
        (devices, drivers, pc, clock, state, trial, pause, package, trust, log, points);

    public IDevices Devices { get; }
    public IDrivers Drivers { get; }
    public IPc Pc { get; }
    public IClock Clock { get; }
    public IStateFile State { get; }
    public ITrialFile Trial { get; }
    public IPauseFile Pause { get; }
    public IDriverPackage Package { get; }
    public ITrust Trust { get; }
    public ILog Log { get; }
    public IPoints Points { get; }
    public TrialTimes Times { get; set; } = new();
    /// <summary>Not null: our data folder is not safe, so nothing may be parked. Bringing back still works.</summary>
    public string? Problem { get; set; }
}
