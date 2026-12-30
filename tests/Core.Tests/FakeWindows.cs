using System;
using System.Collections.Generic;
using System.Linq;
using GpuValet.Contracts;

#pragma warning disable CS0649 // set by some tests only
namespace GpuValet.Core.Tests;

/// <summary>The power went out, or the service was killed: nothing after this moment happens.</summary>
internal sealed class PowerCut : Exception { }

/// <summary>
/// A pretend laptop: devices, driver store, certificate stores, saved files, battery and clock. It behaves like Windows as
/// far as the engine can see, and can stop the world at every single step. Nothing here touches the real PC.
/// </summary>
internal sealed class FakeWindows : IDevices, IDrivers, IPc, IClock, IStateFile, ITrialFile, IPauseFile, IDriverPackage, ITrust, ILog, IPoints, IEngineLock
{
    public const string Gpu = @"PCI\VEN_10DE&DEV_28E0&SUBSYS_11111043&REV_A1\4&1A2B3C4D&0&0008", Audio = @"PCI\VEN_10DE&DEV_22BE&SUBSYS_11111043&REV_A1\4&1A2B3C4D&0&0108",
        Usb = @"PCI\VEN_10DE&DEV_1AD8&SUBSYS_11111043&REV_A1\4&1A2B3C4D&0&0208", Slot = @"PCI\VEN_8086&DEV_A74D&SUBSYS_11111043&REV_01\3&11583659&0&08";
    public const string NvInf = "oem7.inf", AudioInf = "hdaudbus.inf", OurInf = "oem42.inf", ThumbA = "00112233445566778899AABBCCDDEEFF00112233";

    public sealed class Dev
    {
        public string Id = "", Class = "", Name = "", Inf = "", Service = "", Running = "", Parent = Slot, Version = "32.0.15.7000";
        public string OwnInf = "", OwnService = "";
        public bool Present = true, Works = true, NeedsRestart;
        public double Since;
        /// <summary>Windows changes the configuration, but the old driver goes on until the PC restarts.</summary>
        public bool CannotRestart;
        public List<string> D3cold = new();
        /// <summary>Somebody turned the deepest sleep off there.</summary>
        public HashSet<string> D3coldOff = new();
        public string HardwareId => Id.Substring(0, Id.LastIndexOf('\\'));
    }

    // ---------------------------------------------------------------- the laptop
    public readonly Dictionary<string, Dev> Devs = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Store = new(StringComparer.OrdinalIgnoreCase) { NvInf, AudioInf, "usbxhci.inf" };
    public readonly List<TrustEntry> Trusted = new();
    public string? StateText, TrialText;
    public PauseInfo? PauseNote;
    public bool KeyLeft;
    public double Now = 1000;
    public int Boot = 1;
    public bool Crashed;

    // ---------------------------------------------------------------- what goes wrong
    public bool Armed = true, Laptop = true, WindowsOk = true, Sac, BladeEco, TaskManager, RestartWanted, FilesOk = true, OnCharger, HasBattery = true, SlotDead, SlotUnknown,
        NoWake, SmiHangs, GpuBusyAwake, LockTaken, StateWriteFails, WmiFails, TrustStays, PowerSettingStays, SmiFails;
    public string? StuckIn;
    public int Percent = 70;
    public string Bios = "1.0";
    public double NormalWatts = 6, ParkedWatts = 5, ReportEvery = 15, SmiSeconds = 0.3;
    public Action? OnBattery;
    public SigningRoute TheRoute = SigningRoute.LocalCertificate;
    public List<GpuUser> Users = new();
    public List<string> Screens = new();
    public Func<string, CallResult?>? OnCall;       // may answer a driver call instead of the laptop
    public uint IdleAnswer;
    public Action<FakeWindows>? OnSleep;
    public string? FailAt;

    // ---------------------------------------------------------------- what the tests look at
    public readonly List<string> Events = new(), Lines = new(), Seen = new();
    /// <summary>Waking the GPU and driver calls, in order.</summary>
    public readonly List<string> Order = new();
    public int SmiRuns;
    public bool LockForever;
    public bool Awake;

    // ---------------------------------------------------------------- stopping the world
    public int Steps, CutAt = int.MaxValue;
    public bool Dead;
    /// <summary>Every change, and every look at the clock, is a moment at which the power can go out.</summary>
    private void Step(string what)
    {
        if (Dead) throw new PowerCut();
        Steps++;
        if (Steps > CutAt) { Dead = true; Events.Add("CUT at " + what); throw new PowerCut(); }
    }
    private void Alive() { if (Dead) throw new PowerCut(); }

    public FakeWindows()
    {
        AddDevice(Gpu, "0300", "NVIDIA GeForce Test Laptop GPU", NvInf, "nvlddmkm");
        AddDevice(Audio, "0403", "High Definition Audio Controller", AudioInf, "HDAudBus");
        Bootstrap();
    }

    public Dev AddDevice(string id, string cls, string name, string inf, string service, string parent = Slot)
    {
        var d = new Dev { Id = id, Class = cls, Name = name, Inf = inf, Service = service, Running = service, OwnInf = inf, OwnService = service, Parent = parent };
        Devs[id] = d;
        return d;
    }
    private void Bootstrap() { Saved = Passed(); TrialText = Saved.Verdict + "|" + Saved.HardwareId + "|" + Bios; }
    public TrialResult Passed() => new() { HardwareId = Devs[Gpu].HardwareId, Bios = Bios, Verdict = TrialVerdict.Works, NormalWatts = 6, ParkedWatts = 5, GpuName = Devs[Gpu].Name };

    public World World() => new(this, this, this, this, this, this, this, this, this, this, this);

    public bool IsParked => Devs[Gpu].Running == "WUDFRd";
    /// <summary>As if nothing had ever happened.</summary>
    public string Leftovers()
    {
        var bad = new List<string>();
        foreach (var d in Devs.Values)
        {
            if (d.Inf != d.OwnInf || d.Service != d.OwnService || d.Running != d.OwnService) bad.Add($"{d.Name}: {d.Inf}/{d.Service}/{d.Running}");
            if (d.D3cold.Count > 0) bad.Add($"{d.Name}: power setting");
            if (!d.Present) bad.Add($"{d.Name}: gone");
        }
        if (Store.Contains(OurInf)) bad.Add("our package");
        if (Trusted.Count > 0) bad.Add("a certificate");
        if (KeyLeft) bad.Add("the key");
        if (StateText != null) bad.Add("the saved state");
        return string.Join("; ", bad);
    }

    /// <summary>The PC starts again, or only the service does.</summary>
    public void Restart(bool newWindows, bool crashed = false)
    {
        (Dead, CutAt, Steps) = (false, int.MaxValue, 0);
        LockTaken = false;
        if (!newWindows) return;
        (Boot, Now, Crashed) = (Boot + 1, 20, crashed);
        // At a start Windows uses what is configured.
        foreach (var d in Devs.Values) (d.Running, d.NeedsRestart, d.Works, d.CannotRestart, d.Present) = (d.Service, false, true, false, true);
    }

    // ---------------------------------------------------------------- IDevices
    public IReadOnlyList<string> NvidiaDevices() { Alive(); return Devs.Values.Where(d => d.Present && d.Id.StartsWith(@"PCI\VEN_10DE")).Select(d => d.Id).ToList(); }
    public IReadOnlyList<string> Monitors() => Screens;
    public DeviceInfo? Read(string id)
    {
        Alive();
        if (id == Slot) return new DeviceInfo { Id = Slot, Name = "PCI Express Root Port", Health = DeviceHealth.Ok, HardwareIds = new[] { "x" }, Parent = "root" };
        if (Screens.Contains(id)) return new DeviceInfo { Id = id, Name = "Test monitor", Health = DeviceHealth.Ok, HardwareIds = new[] { "x" }, Parent = Gpu };
        if (!Devs.TryGetValue(id, out var d)) return null;
        var ours = d.Running == "WUDFRd";
        return new DeviceInfo
        {
            Id = d.Id, Name = d.Name, Health = !d.Present ? DeviceHealth.Unknown : d.Works ? DeviceHealth.Ok : DeviceHealth.Error, NeedsRestart = d.NeedsRestart,
            HardwareIds = new[] { d.HardwareId, @"PCI\VEN_10DE&CC_" + d.Class + "00", @"PCI\VEN_10DE&CC_" + d.Class }, Parent = d.Parent, Service = d.Service, Inf = d.Inf,
            DriverVersion = d.Version, Stack = d.Running == "" ? new[] { @"\Driver\pci" } : new[] { @"\Driver\" + d.Running, @"\Driver\pci" },
            IdleStatus = ours ? IdleAnswer : null, Cycles = ours ? 1u : null,
        };
    }
    public int PowerState(string id)
    {
        Alive();
        if (id == Slot) return SlotUnknown ? -1 : SlotDead ? 0 : Devs.Values.Where(d => d.Parent == Slot).All(Sleeps) ? 3 : 0;
        return Devs.TryGetValue(id, out var d) && d.Present ? Sleeps(d) ? 3 : 0 : -1;
    }
    private double _wokenUntil = -1;
    /// <summary>Both drivers let the GPU sleep 2 seconds after its last use, ours only once Windows has been on for a while.</summary>
    private bool Sleeps(Dev d) => d.Running == "WUDFRd" ? Now > Math.Max(d.Since + 2, 120) : Now > _wokenUntil && !GpuBusyAwake;

    // ---------------------------------------------------------------- IDrivers
    public IReadOnlyList<string> OurPackages() { Alive(); return Store.Contains(OurInf) ? new[] { OurInf } : Array.Empty<string>(); }
    public bool IsStored(string inf) { Alive(); return Store.Contains(inf); }

    public CallResult Install(string hardwareId, string infPath)
    {
        if (Answer("install") is { } a) return a;
        if (!infPath.EndsWith(Names.DriverInf)) throw new InvalidOperationException("not our package");
        if (TheRoute != SigningRoute.Test && Trusted.Count == 0) return new CallResult(CallOutcome.Failed, 0xE0000242);
        Step("package added");
        Store.Add(OurInf);
        foreach (var d in Devs.Values.Where(d => d.HardwareId == hardwareId).ToList())
        {
            Events.Add($"park {d.Class} gpu D{PowerState(Gpu)}");
            Step("power setting made");
            d.D3cold.Add(D3coldKey(d.Id));
            d.D3coldOff.Remove(D3coldKey(d.Id));
            Step("driver configured");
            (d.Inf, d.Service) = (OurInf, "WUDFRd");
            Step("driver started");
            (d.Running, d.Since) = ("WUDFRd", Now);
        }
        Step("install done");
        return new CallResult(CallOutcome.Done);
    }

    public CallResult Reuse(string id, string inf)
    {
        if (Answer("reuse") is { } a) return a;
        if (!Store.Contains(inf)) return new CallResult(CallOutcome.Failed, 2);
        Original(Devs[id], inf);
        return new CallResult(CallOutcome.Done);
    }
    public CallResult InstallStored(string hardwareId, string inf)
    {
        if (Answer("install stored") is { } a) return a;
        if (!Store.Contains(inf)) return new CallResult(CallOutcome.Failed, 2);
        foreach (var d in Devs.Values.Where(d => d.HardwareId == hardwareId)) Original(d, inf);
        return new CallResult(CallOutcome.Done);
    }
    private void Original(Dev d, string inf)
    {
        Events.Add($"restore {d.Class}{(d.D3cold.Count > 0 ? " WITH OUR POWER SETTING" : "")}");
        Step("original configured");
        (d.Inf, d.Service) = (inf, d.OwnService);
        Step("original started");
        if (!d.CannotRestart) d.Running = d.OwnService;
    }
    public CallResult RemovePackage(string inf, bool force)
    {
        if (Answer(force ? "remove by force" : "remove package") is { } a) return a;
        if (inf != OurInf) throw new InvalidOperationException("somebody else's package");
        foreach (var d in Devs.Values.Where(d => d.Inf == OurInf).ToList())
            if (Store.Contains(d.OwnInf)) Original(d, d.OwnInf);
            else { Step("no driver"); (d.Inf, d.Service, d.Running) = ("display.inf", "BasicDisplay", "BasicDisplay"); }
        Step("package removed");
        Store.Remove(OurInf);
        Events.Add("package removed");
        return new CallResult(CallOutcome.Done);
    }
    public CallResult RemoveDevice(string id)
    {
        if (Answer("remove device") is { } a) return a;
        Step("device removed");
        Events.Add("remove device");
        if (Devs[id].CannotRestart) return new CallResult(CallOutcome.Failed, 5);
        (Devs[id].Present, Devs[id].Running) = (false, "");
        return new CallResult(CallOutcome.Done);
    }
    public CallResult Rescan()
    {
        if (Answer("rescan") is { } a) return a;
        foreach (var d in Devs.Values.Where(d => !d.Present && d.Service != "").ToList())
        {
            Step("device found again");
            (d.Present, d.Running) = (true, d.Service);
        }
        return new CallResult(CallOutcome.Done);
    }
    private CallResult? Answer(string call) { Step("before " + call); Seen.Add(call); Order.Add(call); return OnCall?.Invoke(call); }
    public IReadOnlyList<string> D3coldKeys(string id) { Alive(); return Devs.TryGetValue(id, out var d) ? d.D3cold.Distinct().ToList() : new List<string>(); }
    public void RemoveD3cold(string key) { Step("power setting removed"); if (PowerSettingStays) throw new UnauthorizedAccessException("denied"); foreach (var d in Devs.Values) d.D3cold.RemoveAll(k => k == key); }

    /// <summary>Where Windows' own INF, which ours includes, puts the setting.</summary>
    public static string D3coldKey(string id) => DeviceIds.ParametersKey(id) + @"\e5b3b5ac-9725-4f78-963f-03dfb1d828c7";
    public bool IsD3coldOff(string key) { Alive(); return Devs.Values.Any(d => d.D3coldOff.Contains(key)); }
    public void TurnD3coldOff(string key) { Step("power setting turned off"); foreach (var d in Devs.Values.Where(d => d.D3cold.Contains(key))) d.D3coldOff.Add(key); }

    // ---------------------------------------------------------------- IPc
    public string BootId { get { Alive(); return "boot" + Boot; } }
    public bool StartedAfterCrash() { Alive(); return Crashed; }
    public bool RecoveryArmed() { Alive(); return Armed; }
    public bool IsLaptop() => Laptop;
    public bool IsSupportedWindows() => WindowsOk;
    public bool SmartAppControlOn() => Sac;
    public bool NeedsNvidiaDriver => true;
    public string BiosVersion() => WmiFails ? throw new InvalidOperationException("WMI does not answer") : Bios;
    public bool BladeEcoActive() => BladeEco;
    public bool TaskManagerRunning() => TaskManager;
    public bool RestartPending() => RestartWanted;
    public FirmwareHint Firmware(DeviceInfo gpu, DeviceInfo? slot) => FirmwareHint.LooksSupported;
    private double _used, _shown = 60000;
    public BatteryReading? Battery()
    {
        Alive();
        OnBattery?.Invoke();
        if (!HasBattery) return null;
        // As on a Blade 16: the energy comes in steps of 15.6 mWh (1 mAh).
        if (Math.Floor(Now / ReportEvery) != _reported) { _reported = Math.Floor(Now / ReportEvery); _shown = Math.Round((60000 - _used) / 15.6) * 15.6; }
        return new BatteryReading { OnCharger = OnCharger, Percent = Percent, Energy = _shown, Watts = 6.04 };
    }
    private double _reported = -1;
    public IReadOnlyList<GpuUser>? GpuUsers() { Alive(); SmiRuns++; _wokenUntil = Now + 1.5; return SmiFails ? null : Users; }
    public IGpuWaker WakeGpu() { Step("wake"); SmiRuns++; Order.Add("wake"); if (!NoWake && !IsParked) _wokenUntil = Now + 1.5; return new Smi(this); }
    private sealed class Smi : IGpuWaker
    {
        private readonly FakeWindows _w;
        private readonly double _start;
        public Smi(FakeWindows w) => (_w, _start) = (w, w.Now);
        public bool HasExited => !_w.SmiHangs && _w.Now - _start > _w.SmiSeconds;
        public void Dispose() { }
    }
    public void KeepAwake(bool on) => Awake = on;

    // ---------------------------------------------------------------- IClock
    double IClock.Seconds => Now;
    public DateTime UtcNow => new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Now);
    public void Sleep(double seconds)
    {
        Step("wait");
        Now += seconds;
        _used += seconds * (IsParked ? ParkedWatts : NormalWatts) / 3.6;
        OnSleep?.Invoke(this);
    }

    // ---------------------------------------------------------------- files
    public LoadedState Load()
    {
        Alive();
        if (StateText == null) return new LoadedState(StateKind.None);
        try { return SavedState.FromJson(StateText) is { } s ? new LoadedState(StateKind.Good, s) : new LoadedState(StateKind.Newer); }
        catch (System.IO.InvalidDataException) { return new LoadedState(StateKind.Lost); }
    }
    public void Save(SavedState s)
    {
        Step("state written");
        if (StateWriteFails) throw new System.IO.IOException("the disk is full");
        StateText = s.ToJson();
        Events.Add($"state {s.Phase}{(s.Stuck ? " stuck" : "")}{(s.Trust.Count > 0 ? " trust" : "")}");
    }
    void IStateFile.Delete() { Step("state deleted"); (StateText, StuckIn) = (null, null); Events.Add("state deleted"); }
    public void NoteLost()
    {
        Step("lost noted");
        if (StateWriteFails) throw new System.IO.IOException("the disk is full");
        StateText = SavedState.LostNote;
        Events.Add("lost noted");
    }
    public void NoteStuck(string bootId) { Step("stuck noted"); StuckIn = bootId; }
    public bool IsStuckIn(string bootId) { Alive(); return StuckIn == bootId; }
    TrialResult? ITrialFile.Load()
    {
        if (TrialText?.Split('|') is not { Length: >= 3 } t) return null;
        return new TrialResult { Verdict = (TrialVerdict)Enum.Parse(typeof(TrialVerdict), t[0]), HardwareId = t[1], Bios = t[2], NoAnswerSince = t.Length > 3, GpuName = Saved?.GpuName ?? "", NormalWatts = Saved?.NormalWatts, ParkedWatts = Saved?.ParkedWatts };
    }
    public TrialResult? Saved;
    void ITrialFile.Save(TrialResult r) { Step("trial written"); Saved = r; TrialText = r.Verdict + "|" + r.HardwareId + "|" + r.Bios + (r.NoAnswerSince ? "|since" : ""); }
    PauseInfo? IPauseFile.Load() => PauseNote;
    void IPauseFile.Save(PauseInfo p) => PauseNote = p;
    void IPauseFile.Delete() => PauseNote = null;

    // ---------------------------------------------------------------- signing and trust
    public SigningRoute Route => TheRoute;
    public bool FilesMatch() => FilesOk;
    public ReadyPackage Prepare()
    {
        Step("package copied");
        if (!FilesOk) throw new Refused(Refusal.SignatureProblem, "altered");
        KeyLeft = true;
        Step("key made");
        Reached(Points.KeyMade);
        KeyLeft = false;
        Step("package signed");
        Events.Add("signed");
        return new ReadyPackage(@"C:\package", new byte[] { 1 }, ThumbA, TheRoute == SigningRoute.PublicCertificate ? new[] { "TrustedPublisher" } : new[] { "Root", "TrustedPublisher" });
    }
    public void RemoveLeftoverKey() { Alive(); KeyLeft = false; }
    public bool Contains(TrustEntry e) { Alive(); return Trusted.Any(t => t.Store == e.Store && t.Thumbprint == e.Thumbprint); }
    public void Add(string store, byte[] certificate) { Step("certificate trusted"); Trusted.Add(new TrustEntry(store, ThumbA)); Events.Add("trust " + store); Step("certificate trusted, after"); }
    public void Remove(TrustEntry e) { Step("certificate removed"); if (TrustStays) throw new System.Security.Cryptography.CryptographicException("denied"); if (Trusted.RemoveAll(t => t.Store == e.Store && t.Thumbprint == e.Thumbprint) > 0) Events.Add("untrust " + e.Store); }
    public IReadOnlyList<TrustEntry> FindOurs(bool stateLost) { Alive(); return TheRoute == SigningRoute.LocalCertificate || stateLost ? Trusted.ToList() : new List<TrustEntry>(); }
    public bool WaitUntilTrusted(string catalog, double seconds) => true;

    // ---------------------------------------------------------------- the rest
    public void Write(string text) { Lines.Add(text); }
    public void Reached(string point)
    {
        Step("point " + point);
        Events.Add("point " + point);
        if (FailAt == point) throw new Refused(Refusal.Failed, "made to fail at " + point);
    }
    /// <summary>An ordinary user made BladeEco's lock and holds it.</summary>
    public bool LockPlanted;
    public IHeldLock? TryTake(double seconds, bool toBringBack) { Alive(); return LockTaken || LockPlanted && !toBringBack ? null : new Held(this); }
    private sealed class Held : IHeldLock
    {
        private readonly FakeWindows _w;
        public Held(FakeWindows w) { _w = w; w.LockTaken = true; }
        public void KeepForever() => _w.LockForever = true;
        public void Dispose() { if (!_w.LockForever) _w.LockTaken = false; }
    }

    /// <summary>The service, with its operations on the calling thread: a command returns when its operation has ended.</summary>
    public Valet Service()
    {
        var valet = new Valet(World(), this, "0.0.0-test", _ => new Diagnostics(Array.Empty<KeyValuePair<string, string>>()), work => work());
        valet.Start();
        return valet;
    }
}
