using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Threading;
using GpuValet.Contracts;

namespace GpuValet.Core;

/// <summary>How an operation tells how far it is, and hears that it should stop.</summary>
internal sealed class Progress
{
    private readonly Action<ServiceState, OperationStep, int?> _report;
    public Progress(Action<ServiceState, OperationStep, int?>? report = null, CancellationToken cancel = default) => (_report, Cancel) = (report ?? ((_, _, _) => { }), cancel);
    public CancellationToken Cancel { get; }
    public void At(ServiceState state, OperationStep step, int? secondsLeft = null) => _report(state, step, secondsLeft);
    /// <summary>The same, but it cannot be stopped any more: for bringing the GPU back.</summary>
    public Progress Unstoppable() => new(_report);
}

internal enum BackResult
{
    /// <summary>Every device is confirmed back, and nothing of ours is left.</summary>
    Restored,
    /// <summary>Nothing was parked.</summary>
    Nothing,
    Restart,
    Failed,
}

internal enum PowerOff
{
    Off,
    /// <summary>Windows has just started: our driver keeps the GPU on for about 2 more minutes.</summary>
    Later,
    /// <summary>The GPU or its slot stayed on.</summary>
    StayedOn,
    /// <summary>The GPU sleeps, but Windows does not say anything about the slot.</summary>
    SlotUnknown,
    /// <summary>Windows did not accept our driver's power settings.</summary>
    SettingsRefused,
}

/// <summary>
/// Parks the GPU and brings it back. Every method runs from start to end on one thread, while the caller holds the engine
/// lock. After any method, also one that threw, the saved state on disk says what is left to do.
/// </summary>
internal sealed class Engine
{
    private readonly World _w;
    /// <summary>The last BringBack found nothing of ours any more, and yet no NVIDIA driver on the GPU. Without the saved state there is no start of Windows to compare with.</summary>
    private bool _restartIsNoHelp;
    /// <summary>When the last swap to the parked driver began.</summary>
    private double _swapBegan;
    public Engine(World world) => _w = world;

    // ---------------------------------------------------------------- park

    /// <summary>
    /// Swaps the drivers of the card for ours. The caller must call BringBack if this throws, except after a StuckException.
    /// </summary>
    public SavedState SwapToParked(Card card, bool keepParked, ServiceState shown, Progress progress)
    {
        // Rule 11: never park without a way back.
        if (!_w.Pc.RecoveryArmed()) throw new Refused(Refusal.Failed, "The service would not start by itself after a crash");
        foreach (var f in card.Functions)
            if (!_w.Drivers.IsStored(f.Inf)) throw new Refused(Refusal.NotReady, $"The driver package {f.Inf} is not stored on this PC, so it could not be put back");

        // Rule 1: on disk before the first change.
        var state = new SavedState
        {
            Phase = Phase.Parking, KeepParked = keepParked, BootId = _w.Pc.BootId, Since = _w.Clock.UtcNow, Devices = card.ToSave(_w.Drivers),
        };
        // Reading it back is strict. What would not pass there would be lost once the drivers are swapped.
        try { SavedState.FromJson(state.ToJson()); }
        catch (InvalidDataException e) { throw new Refused(Refusal.Failed, "This card could not be described in the saved state: " + e.Message); }
        _w.State.Save(state);
        _w.Points.Reached(Points.StateSaved);

        progress.At(shown, OperationStep.Preparing);
        var package = _w.Package.Prepare();
        try
        {
            Trust(state, package);
            _w.Points.Reached(Points.TrustAdded);
            _swapBegan = _w.Clock.Seconds;
            for (var i = 0; i < state.Devices.Count; i++)
            {
                progress.Cancel.ThrowIfCancellationRequested();
                // Both before waking, as the GPU sleeps again soon. The first is rule 19.
                ReadinessCheck.RefuseIfScreen(_w.Devices, card.Gpu.Id);
                progress.At(shown, OperationStep.SwappingDriver);
                WakeGpu(card.Gpu.Id, progress.Cancel);
                Swap(state, state.Devices[i], package);
                if (i == 0) _w.Points.Reached(Points.FirstSwapped);
            }
            _w.Points.Reached(Points.AllSwapped);
        }
        finally { RemoveTrust(state); }
        if (state.Trust.Count > 0) throw new Refused(Refusal.Failed, "A certificate of ours could not be removed again");
        _w.Points.Reached(Points.TrustRemoved);
        return state;
    }

    private void Swap(SavedState state, ParkDevice device, ReadyPackage package)
    {
        _w.Log.Write($"Replacing the driver of {device.Kind} ({device.Inf})");
        var result = _w.Drivers.Install(device.HardwareId, Path.Combine(package.Folder, Names.DriverInf));
        if (result.Outcome == CallOutcome.Stuck) throw Stuck(state, "Installing the parked driver");
        if (result.Outcome == CallOutcome.Failed)
            throw new Refused(IsSignatureError(result.Code) ? Refusal.SignatureProblem : Refusal.Failed, $"Windows refused the parked driver for {device.Kind}: {result}");
        if (result.Outcome == CallOutcome.Restart) throw new Refused(Refusal.GpuInUse, $"Something still holds {device.Kind}: Windows wants a restart to swap its driver");
        // Rules 6 and 7: it took our package, and our driver is what really runs.
        if (!Wait.Until(_w.Clock, 30, () => _w.Devices.Read(device.Id) is { } now && IsOurs(now.Inf) && now.RunsParkedDriver))
            throw new Refused(Refusal.Failed, $"{device.Kind} did not take the parked driver");
    }

    /// <summary>Codes of setupapi.h that are about the catalog, its signature or the trust in it.</summary>
    internal static bool IsSignatureError(uint code) =>
        code is 0xE000022F or >= 0xE000023F and <= 0xE0000244 or 0xE000024B or >= 0x800B0100 and <= 0x800B0115 or 0x80096010;

    private bool IsOurs(string inf) => inf != "" && _w.Drivers.OurPackages().Contains(inf, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Rule 2: some firmware needs the swap to start from a GPU that is on. Once awake it sleeps again within 1 to 2 seconds,
    /// so look all the time while it is being woken, with a read that takes no time. Having been on earlier is not enough.
    /// </summary>
    public void WakeGpu(string gpuId, CancellationToken cancel = default)
    {
        const double perTry = 15, justNow = 0.5;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var waker = _w.Pc.WakeGpu();
            double start = _w.Clock.Seconds, before = start;
            double? exited = null, seenOn = null;
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                var now = _w.Clock.Seconds;
                if (now - before > perTry / 2) (start, exited, seenOn) = (now, null, null);      // rule 9
                before = now;
                if (_w.Devices.PowerState(gpuId) == 0) seenOn = now;
                if (waker.HasExited)
                {
                    if (now - seenOn < justNow) return;
                    exited ??= now;
                    if (now - exited > 1) break;
                }
                if (now - start >= perTry) break;
                _w.Clock.Sleep(0.02);
            }
            if (!waker.HasExited) throw new Refused(Refusal.RestartNeeded, "The NVIDIA driver did not answer");
        }
        throw new Refused(Refusal.RestartNeeded, "The GPU did not wake up");
    }

    /// <summary>Waits until Windows has put the whole card and its slot to sleep: only then can the slot lose its power.</summary>
    public PowerOff WaitForPowerOff(SavedState state, string slotId, CancellationToken cancel)
    {
        const double atMost = 45;
        foreach (var d in state.Devices)
        {
            var idle = _w.Devices.Read(d.Id)?.IdleStatus;
            if (idle == 0) continue;
            _w.Log.Write($"{d.Kind}: Windows did not accept the power settings ({(idle == null ? "no answer" : $"0x{idle:X8}")})");
            return PowerOff.SettingsRefused;
        }
        // Rule 10. It goes by when the driver started, which was before the last swaps.
        if (_swapBegan < Limits.JustStartedSeconds) return PowerOff.Later;

        double waited = 0, before = _w.Clock.Seconds;
        var asleep = false;
        while (waited < atMost)
        {
            cancel.ThrowIfCancellationRequested();
            _w.Clock.Sleep(0.25);
            var now = _w.Clock.Seconds;
            // Rule 9: the PC slept, and the firmware turns the GPU on when it wakes.
            waited = now - before > Limits.SleptSeconds ? 0 : waited + (now - before);
            before = now;
            asleep = state.Devices.All(d => _w.Devices.PowerState(d.Id) == 3);
            if (asleep && _w.Devices.PowerState(slotId) > 0) return PowerOff.Off;
        }
        return asleep && _w.Devices.PowerState(slotId) < 0 ? PowerOff.SlotUnknown : PowerOff.StayedOn;
    }

    /// <summary>From here on the GPU stays parked, also after a normal restart.</summary>
    public void ConfirmParked(SavedState state)
    {
        // Rule 11, once more: it took a while to get here.
        if (!_w.Pc.RecoveryArmed()) throw new Refused(Refusal.Failed, "The service would not start by itself after a crash");
        foreach (var d in state.Devices)
            if (!_w.Drivers.IsStored(d.Inf)) throw new Refused(Refusal.NotReady, $"The driver package {d.Inf} disappeared while parking");
        SetPhase(state, Phase.Parked);
        _w.Points.Reached(Points.Parked);
    }

    /// <summary>True if something, such as an NVIDIA update, put another driver on a parked device.</summary>
    public bool IsReplaced(SavedState state)
    {
        var ours = _w.Drivers.OurPackages();
        return state.Devices.Select(d => _w.Devices.Read(d.Id)).Any(now =>
            now != null && now.Health != DeviceHealth.Unknown && (!ours.Contains(now.Inf, StringComparer.OrdinalIgnoreCase) || !now.Starting && !now.RunsParkedDriver));
    }

    // ---------------------------------------------------------------- certificates

    private void Trust(SavedState state, ReadyPackage package)
    {
        foreach (var store in package.Stores)
        {
            var entry = new TrustEntry(store, package.Thumbprint);
            if (_w.Trust.Contains(entry)) continue;      // the user trusted it already, so it is not ours to remove
            state.Trust.Add(entry);
            _w.State.Save(state);                        // first the note, then the change
            _w.Trust.Add(store, package.Certificate);
        }
        // Route A does not have to wait: its root is not new. If Windows has yet to fetch it, the installation does that.
        if (!_w.Trust.WaitUntilTrusted(Path.Combine(package.Folder, Names.DriverCatalog), package.Stores.Contains("Root") ? 20 : 2))
            _w.Log.Write("Windows does not trust the driver's signature yet; trying anyway");
    }

    /// <summary>Safe at any time. Removes only what the saved state lists. What cannot be removed stays on that list.</summary>
    private void RemoveTrust(SavedState state)
    {
        if (state.Trust.Count == 0) return;
        var gone = state.Trust.ToList().Where(entry => Cleaned(() => _w.Trust.Remove(entry))).ToList();
        foreach (var entry in gone) state.Trust.Remove(entry);
        if (gone.Count > 0) _w.State.Save(state);
    }

    /// <summary>
    /// For the start of the service, and after bringing back: what an earlier crash may have left. False if something is still
    /// there. Bringing the GPU back matters more, but it is not called restored until this is true.
    /// </summary>
    public bool RemoveLeftoverTrust(LoadedState loaded)
    {
        // Each by itself, so that one that fails does not keep the others.
        var noted = loaded.State == null || Cleaned(() => RemoveTrust(loaded.State)) && loaded.State.Trust.Count == 0;
        IReadOnlyList<TrustEntry> others = Array.Empty<TrustEntry>();
        var found = Cleaned(() => others = _w.Trust.FindOurs(loaded.Kind == StateKind.Lost));
        foreach (var entry in others) found &= Cleaned(() => _w.Trust.Remove(entry));
        var key = Cleaned(_w.Package.RemoveLeftoverKey);
        return noted && found && key;
    }

    private bool Cleaned(Action remove)
    {
        try { remove(); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            _w.Log.Write("A certificate or key could not be removed: " + e.Message);
            return false;
        }
    }

    // ---------------------------------------------------------------- bring back

    /// <summary>
    /// Safe to run at any time and twice, also when nothing is parked or the saved state is lost. Throws a StuckException if
    /// Windows does not answer; then only a restart helps.
    /// </summary>
    public BackResult BringBack(ServiceState shown, Progress progress)
    {
        var loaded = _w.State.Load();
        var state = loaded.State;
        if (IsStuck(loaded)) throw new StuckException("An earlier step");
        progress.At(shown, OperationStep.RestoringDriver);
        var clean = RemoveLeftoverTrust(loaded);    // nothing below needs it

        var packages = _w.Drivers.OurPackages();
        _restartIsNoHelp = false;
        if (state == null && packages.Count == 0)
        {
            // An earlier try may have removed the package, and still not got the original driver to run.
            if (ParkedDriverLingers())
            {
                _w.Log.Write("The parked driver is removed, but it still runs until Windows restarts");
                NoteLost(loaded);
                return BackResult.Restart;
            }
            if (loaded.Kind == StateKind.None) return BackResult.Nothing;
            // Rule 14. There was a saved state, so something was parked.
            progress.At(shown, OperationStep.Confirming);
            if (!Wait.Until(_w.Clock, 120, GpuIsBackWithoutState))
            {
                _w.Log.Write("Nothing of ours is left, but the GPU does not run the NVIDIA driver");
                _restartIsNoHelp = true;
                return BackResult.Failed;
            }
            _w.State.Delete();
            return BackResult.Nothing;
        }
        NoteLost(loaded);       // once the package is gone, nothing else tells the next try that something was parked
        var firstTry = state != null && (state.Phase != Phase.BringingBack || state.BootId != _w.Pc.BootId);
        if (state != null && (state.Phase != Phase.BringingBack || state.Stuck))
        {
            state.Stuck = false;
            // If the disk is full, bringing the GPU back is still right. The old phase ends in a recovery as well, or stays parked.
            try { SetPhase(state, Phase.BringingBack); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _w.Log.Write("The saved state could not be written: " + e.Message); }
        }
        _w.Points.Reached(Points.RestoreStarted);
        var devices = state?.Devices ?? WithoutState(packages);
        // Audio and the like, not the GPU: what somebody else did to them while parked. Not after a try in this start of Windows,
        // as that may have removed a device itself.
        var changed = firstTry ? devices.Where(d => d.Kind != DeviceKind.Gpu && IsChangedByOthers(d, packages)).Select(d => d.Id).ToList() : new List<string>();
        bool Settled() => devices.All(d => IsBack(d) || changed.Contains(d.Id, StringComparer.OrdinalIgnoreCase) && IsAbsentOrWorks(d))
            && (state != null || GpuIsBackWithoutState());      // an earlier try may have taken our driver off the GPU already

        var restart = false;
        ResetD3cold(devices);                       // rule 4. If it fails, the GPU still has to come back; it is tried again below
        foreach (var gpu in devices.Where(d => d.Kind == DeviceKind.Gpu && d.Inf != ""))      // rule 3
            restart |= RestoreGpu(state, gpu, packages);
        _w.Points.Reached(Points.GpuRestored);

        // Rule 5. Removing the package also puts the original drivers back on everything that still uses ours.
        foreach (var inf in packages)
        {
            var r = Checked(state, "Removing the parked driver", _w.Drivers.RemovePackage(inf, force: false));
            if (r.Outcome == CallOutcome.Failed)
            {
                _w.Log.Write($"Removing {inf}: {r}. Trying by force");
                r = Checked(state, "Removing the parked driver", _w.Drivers.RemovePackage(inf, force: true));
            }
            restart |= r.Outcome == CallOutcome.Restart;
        }
        _w.Points.Reached(Points.PackageRemoved);

        progress.At(shown, OperationStep.Confirming);
        if (!AreBack(devices)) Checked(state, "Looking for devices", _w.Drivers.Rescan());
        if (changed.Count > 0) Wait.Until(_w.Clock, 20, () => AreBack(devices));      // it may turn up again, now that the GPU is on
        var back = Wait.Until(_w.Clock, 120, Settled);      // the NVIDIA driver took about a minute after a restart
        if (!back && !restart)
        {
            _w.Log.Write("Not back yet: removing the devices and letting Windows find them again");
            foreach (var d in devices.Where(d => _w.Devices.Read(d.Id) != null && !IsBack(d)))
                restart |= Checked(state, "Removing a device", _w.Drivers.RemoveDevice(d.Id)).Outcome == CallOutcome.Restart;
            Checked(state, "Looking for devices", _w.Drivers.Rescan());
            back = Wait.Until(_w.Clock, 120, Settled);
        }
        var powerReset = ResetD3cold(devices);
        foreach (var d in devices) LogDevice(d);

        if (!clean) clean = RemoveLeftoverTrust(loaded);
        var gone = clean && powerReset && _w.Drivers.OurPackages().Count == 0 && _w.Trust.FindOurs(loaded.Kind == StateKind.Lost).Count == 0;
        // Rule 14: whatever is not confirmed keeps the saved state, so that it is tried again at the next start.
        if (restart) return BackResult.Restart;
        if (!back || !gone) return BackResult.Failed;
        _w.Points.Reached(Points.Restored);
        _w.State.Delete();
        return BackResult.Restored;
    }

    /// <summary>The GPU first and in a faster way, as its driver is by far the biggest. What this leaves undone, removing our package does.</summary>
    private bool RestoreGpu(SavedState? state, ParkDevice gpu, IReadOnlyList<string> packages)
    {
        var now = _w.Devices.Read(gpu.Id);
        // Also if only its configuration has changed so far: a crash can fall in between.
        if (now == null || !packages.Contains(now.Inf, StringComparer.OrdinalIgnoreCase) && !now.RunsParkedDriver) return false;
        var r = Checked(state, "Starting the original driver", _w.Drivers.Reuse(gpu.Id, gpu.Inf));
        if (r.Outcome == CallOutcome.Done && Wait.Until(_w.Clock, 5, () => IsBack(gpu))) return false;
        _w.Log.Write($"The fast way did not work ({r}). Windows does it the slow way");
        if (!_w.Drivers.IsStored(gpu.Inf)) return false;
        return Checked(state, "Installing the original driver", _w.Drivers.InstallStored(gpu.HardwareId, gpu.Inf)).Outcome == CallOutcome.Restart;
    }

    /// <summary>Before the first change without a saved state. If it cannot be written, bringing the GPU back is still right.</summary>
    private void NoteLost(LoadedState loaded)
    {
        if (loaded.Kind != StateKind.None) return;
        try { _w.State.NoteLost(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _w.Log.Write("The saved state could not be written: " + e.Message); }
    }

    /// <summary>Saved state lost: the devices that use our package, and what a laptop normally uses there.</summary>
    private IReadOnlyList<ParkDevice> WithoutState(IReadOnlyList<string> packages)
    {
        _w.Log.Write("Going on without the saved state");
        return _w.Devices.NvidiaDevices().Select(_w.Devices.Read)
            .Where(d => d != null && packages.Contains(d.Inf, StringComparer.OrdinalIgnoreCase))
            .Select(d => new ParkDevice { Id = d!.Id, HardwareId = d.HardwareIds.FirstOrDefault() ?? "", Kind = Card.KindOf(d), Service = UsualService(Card.KindOf(d)) })
            .ToList();
    }

    /// <summary>GPU and audio. The parked driver is no one's usual one there. If it is what is configured without our package, it is another program's.</summary>
    private IEnumerable<DeviceInfo> NotParkedByOthers() => _w.Devices.NvidiaDevices().Select(_w.Devices.Read).Where(d => d != null && Card.KindOf(d) is DeviceKind.Gpu or DeviceKind.Audio)
        .Select(d => d!).Where(d => !string.Equals(d.Service, "WUDFRd", StringComparison.OrdinalIgnoreCase));

    /// <summary>Only good if our package is gone: the original driver is configured, and Windows could not restart the device to use it.</summary>
    private bool ParkedDriverLingers() => NotParkedByOthers().Any(d => d.RunsParkedDriver);

    /// <summary>No GPU at all is not "back", unless BladeEco has it off.</summary>
    private bool GpuIsBackWithoutState() =>
        (_w.Devices.NvidiaDevices().Select(_w.Devices.Read).Any(d => d != null && Card.KindOf(d) == DeviceKind.Gpu) || _w.Pc.BladeEcoActive())
        && NotParkedByOthers().Where(d => Card.KindOf(d) == DeviceKind.Gpu)
            .All(d => IsBack(new ParkDevice { Id = d.Id, Kind = DeviceKind.Gpu, Service = UsualService(DeviceKind.Gpu) }));

    private string UsualService(DeviceKind kind) => !_w.Pc.NeedsNvidiaDriver ? "" : kind switch { DeviceKind.Gpu => "nvlddmkm", _ => "" };

    private bool AreBack(IReadOnlyList<ParkDevice> devices) => devices.All(IsBack);

    /// <summary>Rule 6: goes by what really runs.</summary>
    private bool IsBack(ParkDevice d)
    {
        var now = _w.Devices.Read(d.Id);
        if (now == null || now.Health != DeviceHealth.Ok) return false;
        if (now.RunsParkedDriver || string.Equals(now.Service, "WUDFRd", StringComparison.OrdinalIgnoreCase)) return false;
        if (d.Service != "" && !string.Equals(now.Service, d.Service, StringComparison.OrdinalIgnoreCase)) return false;
        if (now.Service != "" && (now.Starting || !now.RunsConfiguredDriver)) return false;
        return now.Service != "" || d.Inf != "";      // some packages have no service. Without saved state, no driver at all is not "back"
    }

    /// <summary>Hidden by the firmware, or given another driver by an NVIDIA update. The one it had before does not come back then.</summary>
    private bool IsChangedByOthers(ParkDevice d, IReadOnlyList<string> packages)
    {
        var now = _w.Devices.Read(d.Id);
        return IsAbsent(now) || now!.Inf != "" && !packages.Contains(now.Inf, StringComparer.OrdinalIgnoreCase) && !now.RunsParkedDriver;
    }

    private static bool IsAbsent(DeviceInfo? now) => now == null || now.Health == DeviceHealth.Unknown;

    private bool IsAbsentOrWorks(ParkDevice d)
    {
        var now = _w.Devices.Read(d.Id);
        return IsAbsent(now) || IsBack(new ParkDevice { Id = d.Id, Kind = d.Kind, Inf = d.Inf, Service = "" });
    }

    /// <summary>
    /// False if a power setting of ours is still there. Our INF turns the deepest sleep on. Where it had been turned off, for
    /// example because this laptop does not wake up from it, it is turned off again.
    /// </summary>
    private bool ResetD3cold(IReadOnlyList<ParkDevice> devices)
    {
        var all = true;
        void Try(Action change)
        {
            try { change(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
            {
                _w.Log.Write("Could not put a power setting back: " + e.Message);
                all = false;
            }
        }
        foreach (var d in devices)
        {
            foreach (var key in _w.Drivers.D3coldKeys(d.Id).Where(k => !d.D3cold.Contains(k, StringComparer.OrdinalIgnoreCase))) Try(() => _w.Drivers.RemoveD3cold(key));
            foreach (var key in d.D3coldOff) Try(() => { if (!_w.Drivers.IsD3coldOff(key)) _w.Drivers.TurnD3coldOff(key); });
        }
        return all;
    }

    private void LogDevice(ParkDevice d)
    {
        var now = _w.Devices.Read(d.Id);
        _w.Log.Write($"{d.Kind}: driver {now?.Inf ?? "none"}, {(IsBack(d) ? "working" : "NOT working")}" +
            (d.Inf != "" && now != null && now.Inf != "" && !string.Equals(now.Inf, d.Inf, StringComparison.OrdinalIgnoreCase) ? $". It used {d.Inf} before" : ""));
    }

    // ---------------------------------------------------------------- shared

    /// <summary>What the saved state says after a start of the service, a resume, or work by somebody else.</summary>
    public StartAction Inspect()
    {
        var loaded = _w.State.Load();
        if (IsStuck(loaded)) return StartAction.Restart;
        switch (loaded.Kind)
        {
            case StateKind.None: return _w.Drivers.OurPackages().Count > 0 || ParkedDriverLingers() ? StartAction.BringBack : StartAction.Normal;
            case StateKind.Lost: return StartAction.BringBack;
            case StateKind.Newer: return StartAction.Attention;
        }
        var s = loaded.State!;
        var sameStart = s.BootId == _w.Pc.BootId;
        if (s.Phase != Phase.Parked || !s.KeepParked) return StartAction.BringBack;
        // Rule 15. Within one Windows start only the service was restarted, so Windows itself did not crash.
        if (sameStart || !_w.Pc.StartedAfterCrash()) return StartAction.StayParked;
        _w.Log.Write("Windows was not shut down properly while parked");
        return StartAction.BringBack;
    }

    /// <summary>After bringing back failed: would a restart help, or has that been tried?</summary>
    public ServiceState AfterFailure()
    {
        if (_restartIsNoHelp) return ServiceState.NeedsAttention;
        var s = _w.State.Load();
        return s.Kind == StateKind.Newer || s.State != null && s.State.BootId != _w.Pc.BootId ? ServiceState.NeedsAttention : ServiceState.RestartNeeded;
    }

    private void SetPhase(SavedState state, Phase phase)
    {
        if (state.Phase != phase) (state.Phase, state.BootId) = (phase, _w.Pc.BootId);
        _w.State.Save(state);
    }

    private CallResult Checked(SavedState? state, string what, CallResult result) => result.Outcome == CallOutcome.Stuck ? throw Stuck(state, what) : result;

    private StuckException Stuck(SavedState? state, string what)
    {
        // The note is only good for this Windows start.
        try
        {
            if (state == null) _w.State.NoteStuck(_w.Pc.BootId);
            else
            {
                (state.Stuck, state.BootId) = (true, _w.Pc.BootId);
                _w.State.Save(state);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _w.Log.Write("The saved state could not be written: " + e.Message); }
        return new StuckException(what);
    }

    /// <summary>Rule 8: a step ran out of time in this start of Windows. Then nothing may be tried again.</summary>
    public bool IsStuck(LoadedState loaded) =>
        loaded.State != null ? loaded.State.Stuck && loaded.State.BootId == _w.Pc.BootId : _w.State.IsStuckIn(_w.Pc.BootId);
}

internal enum StartAction { Normal, StayParked, BringBack, Restart, Attention }

internal static class Wait
{
    /// <summary>True as soon as the condition holds, false after so many seconds of a PC that was awake.</summary>
    public static bool Until(IClock clock, double seconds, Func<bool> condition)
    {
        double waited = 0, before = clock.Seconds;
        while (!condition())
        {
            if (waited >= seconds) return false;
            clock.Sleep(0.25);
            var now = clock.Seconds;
            waited = now - before > Limits.SleptSeconds ? 0 : waited + (now - before);      // rule 9
            before = now;
        }
        return true;
    }
}
