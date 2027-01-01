using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using GpuValet.Contracts;
using GpuValet.Core.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

[TestClass]
public class WakeTests
{
    internal sealed class FakeEvents : IPowerEvents
    {
        public Action<PowerEvent>? Seen;
        public bool Refuses, StopFails;
        public int Starts, Stops;
        public Action? OnStop;
        public bool IsRunning { get; set; }
        public void Start(Action<PowerEvent> seen)
        {
            Starts++;
            if (Refuses) throw new System.ComponentModel.Win32Exception(5);
            (Seen, IsRunning) = (seen, true);
        }
        public void Flush() { }
        public void Stop()
        {
            Stops++;
            if (StopFails) throw new System.ComponentModel.Win32Exception(5);
            OnStop?.Invoke();
            IsRunning = false;
        }
    }

    internal sealed class MemoryFile : IWakeFile
    {
        public WakeReport? Saved;
        public int Saves;
        public WakeReport? Load() => Saved;
        public void Save(WakeReport report) => (Saved, Saves) = (report, Saves + 1);
    }

    /// <summary>A laptop as Windows' events describe it. Time passes in steps of a second, with a tick every 5.</summary>
    private sealed class Laptop : ILog
    {
        public const int Own = 900;
        private static readonly Dictionary<ulong, string> Places = new() { [1] = "ntoskrnl.exe+0x10", [2] = "pci.sys+0x20", [3] = "HDAudBus.sys+0x30", [4] = "?", [5] = "program" };
        public readonly FakeEvents Events = new();
        public readonly MemoryFile File;
        public readonly WakeTracker Tracker;
        public readonly List<string> Lines = new();
        public DateTime Now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        public Laptop(MemoryFile? file = null, GpuMode? mode = GpuMode.Normal, bool slotSleeps = true, bool tracking = true)
        {
            File = file ?? new();
            Tracker = new WakeTracker(Events, File, this, () => Now, pid => pid == 50 ? "Photos" : pid == 60 ? "WmiPrvSE" : pid == 61 ? "WUDFHost" : null, Own,
                stack => stack.Select(at => Places[at]).ToList());
            Tracker.SetCard(new[] { new CardDevice(CardPart.Audio, @"PCI\AUDIO", "AUDIO"), new CardDevice(CardPart.Gpu, @"PCI\GPU", "GPU"), new CardDevice(CardPart.Slot, @"PCI\SLOT", "SLOT") });
            Tracker.SetMode(mode);
            if (tracking && !Tracker.Tracking) Tracker.StartTracking();
            Tracker.Tick();
            if (tracking)
            {
                TellDevices(slotSleeps);
                Pass(20);
            }
        }
        public void TellDevices(bool slotSleeps = true)
        {
            Tell(PowerEventKind.Device, 1, 3, name: "GPU");
            Tell(PowerEventKind.Device, 2, slotSleeps ? 3 : 0, name: "SLOT");
            Tell(PowerEventKind.Device, 3, 0, name: "OTHER");
            Tell(PowerEventKind.Device, 4, 3, name: "AUDIO");
        }
        public void Write(string text) => Lines.Add(text);
        public void Tell(PowerEventKind kind, ulong device = 0, int state = 0, int pid = 0, string name = "", int parent = 0) =>
            Events.Seen!(new PowerEvent(kind, Now) { Device = device, State = state, Pid = pid, Name = name, ParentPid = parent });
        public void Need(ulong device, int pid = 4, params ulong[] stack) =>
            Events.Seen!(new PowerEvent(PowerEventKind.Need, Now) { Device = device, State = 1, Pid = pid, Stack = stack });
        public void Pass(double seconds)
        {
            for (var i = 0; i < seconds; i++) { Now = Now.AddSeconds(1); if (i % 5 == 0) Tracker.Tick(); }
        }
        /// <summary>As on a Blade 16: the slot, then the GPU for a moment, and 10 seconds later the slot goes off.</summary>
        public void Wake(int? askedBy = null)
        {
            if (askedBy != null) Tell(PowerEventKind.Ask, pid: askedBy.Value);
            Tell(PowerEventKind.Need, 2, 1);
            Now = Now.AddSeconds(0.3);
            Tell(PowerEventKind.Power, 2, 0);
            Now = Now.AddSeconds(2);
            Tell(PowerEventKind.Power, 1, 0);
            Now = Now.AddSeconds(1);
            Tell(PowerEventKind.Power, 1, 3);
            Now = Now.AddSeconds(10.2);
            Tell(PowerEventKind.Power, 2, 3);
        }
        public WakeReport Read() { Pass(10); return Tracker.Read(); }
    }

    [TestMethod]
    public void CountsAWakeOnceAndNamesTheProgram()
    {
        var l = new Laptop();
        l.Wake(50);
        l.Pass(60);
        l.Tell(PowerEventKind.ProcessStart, pid: 51, name: @"\Device\HarddiskVolume3\Users\somebody\Game.exe");
        l.Wake(51);
        l.Tell(PowerEventKind.Power, 3, 3);      // another device
        l.Tell(PowerEventKind.Power, 3, 0);
        var r = l.Read();
        Assert.IsTrue(r.Watching);
        Assert.AreEqual((2, 0), (r.Normal.Count, r.Parked.Count));
        CollectionAssert.AreEqual(new[] { "Game", "Photos" }, r.Log.Select(e => e.Name).ToList(), "the newest first, and no folder");
        Assert.IsTrue(r.Log.All(e => e is { Cause: WakeCause.Program, Mode: GpuMode.Normal, Seconds: 13.5 }));
        Assert.AreEqual(27, r.Normal.SecondsAwake, 1);
        Assert.AreEqual((l.Now - r.Since).TotalSeconds, r.Normal.SecondsWatched, WakeTracker.Late + 2);
        Assert.AreEqual(0, r.Parked.SecondsWatched);
    }

    [TestMethod]
    public void TheTwoStatesAreKeptApart()
    {
        var l = new Laptop();
        l.Wake(50);
        l.Pass(100);
        l.Tracker.SetMode(null);
        l.Wake(50);      // for the switch
        l.Pass(60);
        l.Tracker.SetMode(GpuMode.Parked);
        l.Pass(100);
        l.Wake();
        l.Pass(200);
        var r = l.Read();
        Assert.AreEqual((1, 1), (r.Normal.Count, r.Parked.Count));
        Assert.AreEqual(2, r.Log.Count, "a switch is neither state");
        Assert.AreEqual((GpuMode.Parked, WakeCause.Unknown, (string?)null), (r.Log[0].Mode, r.Log[0].Cause, r.Log[0].Name));
        Assert.AreEqual(133, r.Normal.SecondsWatched, 4);
        Assert.AreEqual(315, r.Parked.SecondsWatched, 10);
    }

    /// <summary>Windows hands its events over late. One from before the switch belongs to the state before it.</summary>
    [TestMethod]
    public void AnEventThatComesLateCountsForItsOwnTime()
    {
        var l = new Laptop();
        var then = l.Now;
        l.Now = l.Now.AddSeconds(4);
        l.Tracker.SetMode(GpuMode.Parked);
        l.Tracker.Tick();
        l.Events.Seen!(new PowerEvent(PowerEventKind.Ask, then) { Pid = 50 });
        l.Events.Seen!(new PowerEvent(PowerEventKind.Power, then.AddSeconds(0.1)) { Device = 2, State = 0 });
        l.Events.Seen!(new PowerEvent(PowerEventKind.Power, then.AddSeconds(3)) { Device = 2, State = 3 });
        var r = l.Read();
        Assert.AreEqual((1, 0), (r.Normal.Count, r.Parked.Count));
    }

    [TestMethod]
    public void EveryCauseIsRecognized()
    {
        WakeEntry After(Action<Laptop> what, GpuMode mode = GpuMode.Normal)
        {
            var l = new Laptop(mode: mode);
            l.Pass(100);
            what(l);
            return l.Read().Log[0];
        }
        void Is(WakeCause cause, string? name, WakeEntry e) => Assert.AreEqual((cause, name), (e.Cause, e.Name));

        Is(WakeCause.Windows, null, After(l => l.Wake(4)));
        Is(WakeCause.Unknown, null, After(l => l.Wake()));
        Is(WakeCause.Unknown, null, After(l => l.Wake(77)));      // it ended, and nobody knows what it was
        Is(WakeCause.GpuValet, null, After(l => { l.Tell(PowerEventKind.ProcessStart, pid: 70, name: "nvidia-smi.exe", parent: Laptop.Own); l.Wake(70); }));
        Is(WakeCause.Program, "nvidia-smi", After(l => { l.Tell(PowerEventKind.ProcessStart, pid: 70, name: "nvidia-smi.exe", parent: 1); l.Wake(70); }));
        // Windows Management, for a program, for us, and for somebody from long ago
        Is(WakeCause.WindowsManagement, "Photos", After(l => { l.Tell(PowerEventKind.Management, pid: 50); l.Wake(60); }));
        Is(WakeCause.GpuValet, null, After(l => { l.Tell(PowerEventKind.Management, pid: Laptop.Own); l.Wake(60); }));
        Is(WakeCause.Program, "WmiPrvSE", After(l => { l.Tell(PowerEventKind.Management, pid: 50); l.Pass(10); l.Wake(60); }));
        Is(WakeCause.PcWokeUp, null, After(l => { l.Tracker.PcSleeps(); l.Now = l.Now.AddHours(1); l.Tracker.PcWokeUp(); l.Now = l.Now.AddSeconds(1); l.Wake(); }));
        // A hint only
        Is(WakeCause.Unknown, "Setup", After(l => { l.Tell(PowerEventKind.ProcessStart, pid: 71, name: "Setup.exe"); l.Wake(); }, GpuMode.Parked));
        Is(WakeCause.Unknown, null, After(l => { l.Tell(PowerEventKind.ProcessStart, pid: 71, name: "Setup.exe"); l.Pass(5); l.Wake(); }, GpuMode.Parked));
    }

    /// <summary>While parked no program asks for the GPU, so these are the ways to find out more.</summary>
    [TestMethod]
    public void AWakeWithoutAProgramTellsWhatIsKnown()
    {
        WakeEntry After(Action<Laptop> what, GpuMode mode = GpuMode.Parked)
        {
            var l = new Laptop(mode: mode);
            l.Pass(100);
            what(l);
            l.Wake();
            return l.Read().Log[0];
        }
        void Is(WakeCause cause, string? name, CardPart? first, WakeEntry e) => Assert.AreEqual((cause, name, first), (e.Cause, e.Name, e.First));

        // Which device was first
        Is(WakeCause.Unknown, null, CardPart.Audio, After(l => { l.Need(4); l.Now = l.Now.AddSeconds(0.1); }));
        Is(WakeCause.Unknown, null, CardPart.Slot, After(l => l.Need(3)));      // another device says nothing
        Is(WakeCause.Unknown, null, CardPart.Slot, After(l => { l.Need(4); l.Pass(5); }));      // too long ago

        // Who asked: the driver, but not the parts of Windows that pass everything on
        Is(WakeCause.Driver, "HDAudBus", CardPart.Audio, After(l => l.Need(4, 4, 1, 2, 3)));
        Is(WakeCause.Unknown, null, CardPart.Audio, After(l => l.Need(4, 4, 1, 2, 4, 5)));
        // A program that happened to run is a hint. The host of the parked driver is none.
        Is(WakeCause.Unknown, "Photos", CardPart.Audio, After(l => l.Need(4, 50, 1, 2)));
        Is(WakeCause.Unknown, null, CardPart.Audio, After(l => l.Need(4, 61, 1, 2)));
        Is(WakeCause.Unknown, null, CardPart.Audio, After(l => l.Need(4, 0)));

        // A look for new hardware, by ID or by the firmware's name, also if others are looked at in between
        Is(WakeCause.DeviceScan, null, CardPart.Slot, After(l => l.Tell(PowerEventKind.Scan, name: @"pci\slot")));
        Is(WakeCause.DeviceScan, null, CardPart.Slot, After(l => { l.Tell(PowerEventKind.Scan, name: "SLOT"); l.Tell(PowerEventKind.Scan, name: @"USB\X"); }));
        Is(WakeCause.Unknown, null, CardPart.Slot, After(l => l.Tell(PowerEventKind.Scan, name: @"USB\X")));
        Is(WakeCause.Unknown, null, CardPart.Slot, After(l => { l.Tell(PowerEventKind.Scan, name: "SLOT"); l.Pass(5); }));

        // What was seen stays readable, but only where it is needed
        var e = After(l => { l.Tell(PowerEventKind.Scan, name: @"USB\SECRET"); l.Need(4, 50, 1, 2); l.Now = l.Now.AddSeconds(0.25); });
        Assert.AreEqual("scan of another device 0.250 s before; first Audio 0.250 s before, in process 50 Photos; stack ntoskrnl.exe+0x10 < pci.sys+0x20", e.Details);
        StringAssert.Contains(After(_ => { }).Details, "in process 0 of Windows; no stack");
        Assert.IsNull(After(_ => { }, GpuMode.Normal).Details);
        Assert.IsNull(After(l => l.Need(4, 4, 3)).Details);
        Assert.IsTrue(After(l => l.Need(4, 4, Enumerable.Repeat(1ul, 200).ToArray())).Details!.Length <= 900);

        var many = new Laptop(mode: GpuMode.Parked);
        for (var i = 0; i < 40; i++) { many.Pass(100); many.Need(4, 4, Enumerable.Repeat(1ul, 200).ToArray()); many.Wake(); }
        var log = many.Read().Log;
        Assert.AreEqual((40, 20), (log.Count, log.TakeWhile(x => x.Details != null).Count()), "details do not push older wakes out");
        Assert.AreEqual(20, log.Count(x => x.Details != null));

        // And it survives a restart
        var file = new MemoryFile();
        var before = new Laptop(file, GpuMode.Parked);
        before.Pass(100);
        before.Wake();
        before.Tracker.Stop();
        var loaded = WakeReport.From(Fields.Parse(file.Saved!.ToFields().ToJson())).Log[0];
        Assert.AreEqual((before.Read().Log[0].Details, (CardPart?)CardPart.Slot), (loaded.Details, loaded.First));
    }

    [TestMethod]
    public void APlaceInWindowsGetsTheNameOfItsDriver()
    {
        const ulong kernel = 0xfffff80000000000;
        var bases = new[] { kernel, kernel + 0x1000, kernel + 0x5000 };
        string NameAt(ulong at) => at == bases[1] ? "pci.sys" : at == bases[2] ? "" : "ntoskrnl.exe";
        CollectionAssert.AreEqual(new[] { "pci.sys+0x0", "ntoskrnl.exe+0xfff", "pci.sys+0x3fff", "?", "?", "program" },
            KernelModules.Describe(new[] { kernel + 0x1000, kernel + 0xfff, kernel + 0x4fff, kernel + 0x9000, kernel - 1, 0x7ff600001234ul, kernel }, bases, NameAt).ToList());
        Assert.AreEqual(32, KernelModules.Describe(Enumerable.Repeat(kernel, 100).ToArray(), bases, NameAt).Count);
    }

    [TestMethod]
    public void ReadsTheStackOfAnEvent()
    {
        var memory = System.Runtime.InteropServices.Marshal.AllocHGlobal(64);
        try
        {
            void Put(int at, byte[] bytes) => System.Runtime.InteropServices.Marshal.Copy(bytes, 0, IntPtr.Add(memory, at), bytes.Length);
            Put(0, Bytes((ushort)0, (ushort)1, (ushort)0, (ushort)8, 0ul));                                             // something else
            Put(16, Bytes((ushort)0, (ushort)6, (ushort)0, (ushort)24, (ulong)(memory.ToInt64() + 32)));
            Put(32, Bytes(99ul, 0xfffff80000000001, 0x7ff600000002ul, 77ul));
            CollectionAssert.AreEqual(new[] { 0xfffff80000000001, 0x7ff600000002ul }, PowerTrace.StackOf(2, memory));
            Assert.AreEqual(0, PowerTrace.StackOf(1, memory).Length);
            Assert.AreEqual(0, PowerTrace.StackOf(3, IntPtr.Zero).Length);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(memory); }
    }

    /// <summary>GpuValetPark.c turns the GPU on once more, about 17 seconds after it was on.</summary>
    [TestMethod]
    public void TheParkedDriversOwnWakeIsCountedAndNamed()
    {
        var l = new Laptop(mode: GpuMode.Parked);
        l.Pass(100);
        l.Wake();                     // 13.5 s
        l.Now = l.Now.AddSeconds(5);
        l.Wake();
        l.Now = l.Now.AddSeconds(5);
        l.Wake();                     // it does not do this again after its own, so this one is from somebody else
        CollectionAssert.AreEqual(new[] { WakeCause.Unknown, WakeCause.ParkedDriver, WakeCause.Unknown }, l.Read().Log.Select(e => e.Cause).ToList());
        Assert.AreEqual(3, l.Read().Parked.Count);

        // Right after parking, when the GPU was seen off and the operation has ended
        l = new Laptop();
        l.Tracker.SetMode(null);
        l.Pass(20);
        l.Tell(PowerEventKind.Gone, 1);
        l.Tell(PowerEventKind.Device, 9, 0, name: "GPU");
        l.Now = l.Now.AddSeconds(8);
        l.Tell(PowerEventKind.Power, 9, 3);
        l.Tracker.SetMode(GpuMode.Parked);
        l.Now = l.Now.AddSeconds(9);
        l.Tell(PowerEventKind.Power, 9, 0);
        l.Tell(PowerEventKind.Power, 9, 3);
        Assert.AreEqual(WakeCause.ParkedDriver, l.Read().Log.Single().Cause);
    }

    [TestMethod]
    public void WhatGpuValetWakesItselfIsShownButNotCounted()
    {
        var l = new Laptop();
        l.Wake(Laptop.Own);
        var r = l.Read();
        Assert.AreEqual((0, 0, 1), (r.Normal.Count, r.Reasons.Count, r.Log.Count));
        Assert.AreEqual(0, r.Normal.SecondsAwake, 0.5);
    }

    /// <summary>Some laptops never turn the slot off with NVIDIA's driver, and the parked driver may not tell Windows about the GPU.</summary>
    [TestMethod]
    public void OneOfTheTwoDevicesIsEnough()
    {
        var l = new Laptop(slotSleeps: false);
        l.Tell(PowerEventKind.Ask, pid: 50);
        l.Tell(PowerEventKind.Power, 1, 0);
        l.Pass(3);
        l.Tell(PowerEventKind.Power, 1, 3);
        Assert.AreEqual((1, (double?)3.0), (l.Read().Normal.Count, l.Read().Log[0].Seconds));

        l = new Laptop(mode: GpuMode.Parked);
        l.Tell(PowerEventKind.Gone, 1);
        l.Pass(60);
        l.Tell(PowerEventKind.Power, 2, 0);
        l.Pass(13);
        l.Tell(PowerEventKind.Power, 2, 3);
        Assert.AreEqual(1, l.Read().Parked.Count);

        l.Tell(PowerEventKind.Gone, 2);
        Assert.IsFalse(l.Read().Watching, "nobody can tell now");
    }

    [TestMethod]
    public void TimeAsleepAndAwayIsNotWatched()
    {
        var l = new Laptop();
        var before = l.Read().Normal.SecondsWatched;
        l.Tracker.PcSleeps();
        l.Tracker.SetMode(null);
        l.Tracker.SetMode(GpuMode.Normal);      // the service looks once more before the PC really sleeps
        l.Now = l.Now.AddHours(5);
        l.Tracker.PcWokeUp();
        Assert.AreEqual(before, l.Read().Normal.SecondsWatched, 20);

        // Without a word from Windows, by the silence
        l.Now = l.Now.AddHours(5);
        Assert.AreEqual(before, l.Read().Normal.SecondsWatched, 20 + WakeTracker.Alive);
    }

    [TestMethod]
    public void TheCountSurvivesARestartAndCanStartAnew()
    {
        var file = new MemoryFile();
        var l = new Laptop(file);
        l.Wake(50);
        l.Pass(70);
        Assert.IsTrue(file.Saves > 0, "also if the PC crashes");
        l.Tracker.Stop();
        Assert.IsFalse(l.Events.IsRunning);
        l = new Laptop(file);
        l.Wake(50);
        var r = l.Read();
        Assert.AreEqual((2, 2, 2), (r.Normal.Count, r.Reasons.Single().Count, r.Log.Count));

        l.Tracker.Reset();
        r = l.Tracker.Read();
        Assert.AreEqual((0, 0, 0, l.Now), (r.Normal.Count, r.Reasons.Count, r.Log.Count, r.Since));
        Assert.AreEqual(0, file.Saved!.Normal.Count);
        l.Events.Seen!(new PowerEvent(PowerEventKind.Power, l.Now.AddSeconds(-2)) { Device = 2, State = 0 });
        Assert.AreEqual(0, l.Read().Normal.Count, "it was before the new start");
    }

    [TestMethod]
    public void WithoutWindowsEventsItSaysSoAndTriesAgain()
    {
        var l = new Laptop();
        var watched = l.Read().Normal.SecondsWatched;
        (l.Events.IsRunning, l.Events.Refuses) = (false, true);
        l.Pass(1000);
        Assert.IsFalse(l.Read().Watching);
        Assert.IsTrue(l.Events.Starts is > 2 and < 7, $"{l.Events.Starts}");
        Assert.AreEqual(watched, l.Read().Normal.SecondsWatched, WakeTracker.Alive + 10);
        Assert.AreEqual(1, l.Lines.Count(t => t.Contains("cannot be counted")), "it says so once");
    }

    [TestMethod]
    public void ALongLogFitsInOneMessageAndInTheFile()
    {
        var l = new Laptop();
        for (var i = 0; i < 400; i++)
        {
            l.Tell(PowerEventKind.ProcessStart, pid: 1000 + i, name: new string('\u4e2d', 50) + i + "\t\0\n");
            l.Wake(1000 + i);
            l.Pass(5);
        }
        var r = l.Read();
        Assert.AreEqual(400, r.Normal.Count);
        Assert.IsTrue(r.Log.Count is > 20 and < 300, $"{r.Log.Count}");
        Assert.IsTrue(Encoding.UTF8.GetByteCount(Reply.Accept(1, r.ToFields()).ToFields().ToJson()) < Frame.MaxBytes);
        Assert.IsFalse(r.Log[0].Name!.Any(char.IsControl));

        var folder = Path.Combine(Path.GetTempPath(), "gpuvalet-wakes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = new WakeFile(folder, l);
            Assert.IsNull(file.Load());
            file.Save(r);
            var back = file.Load()!;
            Assert.AreEqual((r.Log.Count, r.Normal.Count, r.Since), (back.Log.Count, back.Normal.Count, back.Since));
            File.WriteAllText(Path.Combine(folder, "wakes.json"), "{\"format\":1}");
            Assert.IsNull(file.Load());
        }
        finally { Directory.Delete(folder, true); }
    }

    /// <summary>Through the service: parking changes the state, and a switch in between counts for neither.</summary>
    [TestMethod]
    public void TheServiceTellsWhichStateItIs()
    {
        var w = new FakeWindows();
        var events = new FakeEvents();
        var tracker = new WakeTracker(events, new MemoryFile(), w, () => w.UtcNow, _ => "App", 1);
        w.OnSleep = _ => tracker.Tick();
        var v = w.Service(tracker);
        void Turn(int state) => events.Seen!(new PowerEvent(PowerEventKind.Power, w.UtcNow) { Device = 2, State = state });
        void Pass(int seconds) { for (var i = 0; i < seconds; i++) { w.Now++; tracker.Tick(); } }
        Assert.AreEqual(Refusal.None, v.Do(Command.TrackWakes));
        tracker.Tick();
        events.Seen!(new PowerEvent(PowerEventKind.Device, w.UtcNow) { Device = 2, State = 3, Name = "SLOT" });
        Pass(30); Turn(0); Pass(5); Turn(3);
        v.Must(Command.Park, ServiceState.Parked);
        Pass(60); Turn(0); Pass(5); Turn(3); Pass(30); Turn(0); Pass(5); Turn(3); Pass(10);
        var reply = v.Handle(new Request(1, Command.GetWakes));
        var r = WakeReport.From(reply.Data!);
        Assert.AreEqual((1, 2), (r.Normal.Count, r.Parked.Count));
        Assert.IsTrue(v.Handle(new Request(2, Command.ResetWakes)).Ok);
        Assert.AreEqual(0, WakeReport.From(v.Handle(new Request(3, Command.GetWakes)).Data!).Parked.Count);
        Assert.AreEqual(ServiceState.Parked, v.GetStatus().State);
        Assert.AreEqual(Refusal.Failed, w.Service().Do(Command.GetWakes), "a service that cannot count");
    }

    [TestMethod]
    public void OffByDefaultAndStopsALeftoverSessionOnce()
    {
        var events = new FakeEvents();
        var file = new MemoryFile();
        var now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        var tracker = new WakeTracker(events, file, new ListLog(), () => now, _ => null, 1);
        Assert.IsFalse(tracker.Tracking);
        var r = tracker.Read();
        Assert.AreEqual((false, (DateTime?)null, false, 0, 0, 0), (r.Tracking, r.TrackingSince, r.Watching, events.Starts, events.Stops, file.Saves));

        tracker.Tick();
        Assert.AreEqual((0, 1, 0), (events.Starts, events.Stops, file.Saves), "leftover stopped once");
        for (var i = 0; i < 20; i++)
        {
            now = now.AddSeconds(30);
            tracker.SetMode(i % 2 == 0 ? GpuMode.Parked : GpuMode.Normal);
            tracker.Tick();
        }
        r = tracker.Read();
        Assert.AreEqual((false, false, 0, 1, 0), (r.Tracking, r.Watching, events.Starts, events.Stops, file.Saves));
        Assert.AreEqual((0.0, 0.0), (r.Normal.SecondsWatched, r.Parked.SecondsWatched));
    }

    [TestMethod]
    public void AFileFromZeroTwoZeroLoadsAsOffWithItsCounts()
    {
        var folder = Path.Combine(Path.GetTempPath(), "gpuvalet-wakes-020-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var since = new DateTime(2026, 12, 30, 8, 0, 0, DateTimeKind.Utc);
            var json = $"{{\"format\":1,\"watching\":true,\"since\":\"{since:o}\",\"normal\":{{\"count\":4,\"secondsWatched\":1200,\"secondsAwake\":60}},\"parked\":{{\"count\":1,\"secondsWatched\":600,\"secondsAwake\":12}},\"reasons\":[{{\"mode\":\"Normal\",\"cause\":\"Program\",\"name\":\"Photos\",\"count\":4}}],\"log\":[{{\"time\":\"{since.AddMinutes(1):o}\",\"mode\":\"Normal\",\"cause\":\"Program\",\"name\":\"Photos\",\"seconds\":15}}]}}";
            File.WriteAllText(Path.Combine(folder, "wakes.json"), json);

            var events = new FakeEvents();
            var log = new ListLog();
            var tracker = new WakeTracker(events, new WakeFile(folder, log), log, () => since.AddHours(2), _ => null, 1);
            Assert.IsFalse(tracker.Tracking);
            var r = tracker.Read();
            Assert.AreEqual((false, (DateTime?)null, false, since, 4, 1200.0, 1), (r.Tracking, r.TrackingSince, r.Watching, r.Since, r.Normal.Count, r.Normal.SecondsWatched, r.Parked.Count));
            Assert.AreEqual(((string?)"Photos", 1), (r.Reasons.Single().Name, r.Log.Count));
            tracker.Tick();
            Assert.AreEqual((0, 1), (events.Starts, events.Stops));
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void SwitchingOnOffAndOnAddsUpWithoutCountingTheGap()
    {
        var l = new Laptop(tracking: false);
        l.Pass(100);
        Assert.AreEqual((0, 1, 0), (l.Events.Starts, l.Events.Stops, l.File.Saves));

        var firstOn = l.Now;
        l.Tracker.StartTracking();
        Assert.AreEqual((true, (DateTime?)firstOn, 1, true, 1), (l.Tracker.Tracking, l.File.Saved!.TrackingSince, l.Events.Starts, l.Events.IsRunning, l.File.Saves));
        l.TellDevices();
        l.Pass(60);
        l.Wake(50);
        l.Pass(30);

        // An event handed over while Stop() drains the trace is still counted.
        var atWake = l.Now;
        l.Tell(PowerEventKind.Ask, pid: 50);
        l.Tell(PowerEventKind.Power, 2, 0);
        l.Now = l.Now.AddSeconds(4);
        l.Events.OnStop = () => l.Events.Seen!(new PowerEvent(PowerEventKind.Power, atWake.AddSeconds(3)) { Device = 2, State = 3 });
        l.Tracker.StopTracking();
        l.Events.OnStop = null;
        var afterOff = l.Tracker.Read();
        Assert.AreEqual((false, (DateTime?)null, false, false), (afterOff.Tracking, afterOff.TrackingSince, afterOff.Watching, l.Events.IsRunning));
        Assert.AreEqual((2, (double?)3.0), (afterOff.Normal.Count, afterOff.Log[0].Seconds), "the buffered end event was counted");
        var savesWhenOff = l.File.Saves;
        var watchedBeforeGap = afterOff.Normal.SecondsWatched;

        // While off: ticks, reads, mode changes, and late events change nothing and never start the trace.
        l.Pass(500);
        l.Tracker.SetMode(GpuMode.Parked);
        l.Tracker.SetMode(GpuMode.Normal);
        l.Events.Seen!(new PowerEvent(PowerEventKind.Power, l.Now) { Device = 2, State = 0 });
        var duringOff = l.Tracker.Read();
        Assert.AreEqual((1, savesWhenOff, 2, watchedBeforeGap), (l.Events.Starts, l.File.Saves, duringOff.Normal.Count, duringOff.Normal.SecondsWatched));

        var secondOn = l.Now;
        l.Tracker.StartTracking();
        Assert.AreEqual((true, (DateTime?)secondOn, 2, true), (l.Tracker.Tracking, l.File.Saved!.TrackingSince, l.Events.Starts, l.Events.IsRunning));
        l.TellDevices();
        l.Pass(60);
        l.Wake(50);
        l.Pass(30);
        var r = l.Read();
        Assert.AreEqual((true, (DateTime?)secondOn, 3), (r.Tracking, r.TrackingSince, r.Normal.Count));
        Assert.AreEqual(watchedBeforeGap + 106, r.Normal.SecondsWatched, WakeTracker.Late + 4, "the 500 s off gap is not watched");
    }

    [TestMethod]
    public void AnOpenWakeWhenSwitchedOffKeepsNullSeconds()
    {
        var l = new Laptop();
        l.Tell(PowerEventKind.Ask, pid: 50);
        l.Tell(PowerEventKind.Power, 2, 0);
        l.Pass(10);
        l.Tracker.StopTracking();
        var off = l.Tracker.Read();
        Assert.AreEqual((1, (double?)null), (off.Normal.Count, off.Log[0].Seconds));
        var awakeBefore = off.Normal.SecondsAwake;
        Assert.AreEqual(10, awakeBefore, 1);

        l.Pass(200);
        l.Tracker.StartTracking();
        l.Tell(PowerEventKind.Device, 1, 0, name: "GPU");
        l.Tell(PowerEventKind.Device, 2, 0, name: "SLOT");
        l.Pass(5);
        l.Tell(PowerEventKind.Power, 1, 3);
        l.Tell(PowerEventKind.Power, 2, 3);
        var r = l.Read();
        Assert.AreEqual((1, (double?)null), (r.Normal.Count, r.Log[0].Seconds), "old open wake stays open");
        Assert.AreEqual(awakeBefore + 5, r.Normal.SecondsAwake, 2, "time off did not become awake time");
    }

    [TestMethod]
    public void TheSwitchSurvivesARestartAndResetKeepsIt()
    {
        var file = new MemoryFile();
        var l = new Laptop(file);
        var turnedOn = l.Tracker.Read().TrackingSince;
        Assert.IsNotNull(turnedOn);
        l.Wake(50);
        l.Pass(20);
        l.Tracker.Stop();
        Assert.IsTrue(file.Saved!.Tracking);

        // New tracker on the same file: starts on and keeps TrackingSince.
        var events2 = new FakeEvents();
        var now = l.Now.AddSeconds(60);
        var t2 = new WakeTracker(events2, file, new ListLog(), () => now, _ => null, 1);
        Assert.IsTrue(t2.Tracking);
        Assert.AreEqual((true, turnedOn, 1), (t2.Read().Tracking, t2.Read().TrackingSince, t2.Read().Normal.Count));
        t2.Tick();
        Assert.AreEqual((1, 0), (events2.Starts, events2.Stops));

        // Reset keeps the switch and TrackingSince while on.
        now = now.AddSeconds(30);
        t2.Reset();
        var afterReset = t2.Read();
        Assert.AreEqual((true, turnedOn, now, 0, 0), (afterReset.Tracking, afterReset.TrackingSince, afterReset.Since, afterReset.Normal.Count, afterReset.Log.Count));
        Assert.AreEqual((true, turnedOn), (file.Saved!.Tracking, file.Saved.TrackingSince));

        // Switch off, restart, and Reset while off.
        t2.StopTracking();
        t2.Stop();
        var events3 = new FakeEvents();
        var t3 = new WakeTracker(events3, file, new ListLog(), () => now.AddSeconds(10), _ => null, 1);
        Assert.IsFalse(t3.Tracking);
        t3.Tick();
        Assert.AreEqual((0, 1), (events3.Starts, events3.Stops));
        t3.Reset();
        Assert.AreEqual((false, (DateTime?)null, 0), (t3.Read().Tracking, t3.Read().TrackingSince, events3.Starts));
        Assert.IsFalse(file.Saved!.Tracking);
    }

    [TestMethod]
    public void FailingStartOrStopDoesNotThrowAndRetries()
    {
        // Failing leftover stop at start: logs once, never throws out of Tick, retries until it succeeds.
        var events = new FakeEvents { StopFails = true };
        var file = new MemoryFile();
        var log = new ListLog();
        var now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        var tracker = new WakeTracker(events, file, log, () => now, _ => null, 1);
        tracker.Tick();
        tracker.Tick();
        Assert.AreEqual((2, 1), (events.Stops, log.Lines.Count(s => s.Contains("could not be stopped"))));
        events.StopFails = false;
        tracker.Tick();
        tracker.Tick();
        Assert.AreEqual(3, events.Stops, "stops retrying once clean");

        // Failing Start on switch-on: stays on, logs once, waits 300 s for Tick, but off/on tries right away.
        events.Refuses = true;
        tracker.StartTracking();
        Assert.AreEqual((true, false, true, 1), (tracker.Tracking, tracker.Read().Watching, file.Saved!.Tracking, events.Starts));
        Assert.AreEqual(1, log.Lines.Count(s => s.Contains("cannot be counted")));
        now = now.AddSeconds(50);
        tracker.Tick();
        Assert.AreEqual(1, events.Starts);
        now = now.AddSeconds(260);
        tracker.Tick();
        Assert.AreEqual((2, 1), (events.Starts, log.Lines.Count(s => s.Contains("cannot be counted"))));
        tracker.StopTracking();
        now = now.AddSeconds(5);
        tracker.StartTracking();
        Assert.AreEqual(3, events.Starts, "switching on skips the 300 s retry delay");

        // Failing Stop on switch-off: switch still turns off, saves, and Tick retries stopping while off.
        events.Refuses = false;
        tracker.StopTracking();
        tracker.StartTracking();
        Assert.IsTrue(events.IsRunning);
        events.StopFails = true;
        var stopsBefore = events.Stops;
        tracker.StopTracking();
        Assert.AreEqual((false, false, stopsBefore + 1), (tracker.Tracking, file.Saved!.Tracking, events.Stops));
        tracker.Tick();
        Assert.AreEqual(stopsBefore + 2, events.Stops);
        events.StopFails = false;
        tracker.Tick();
        tracker.Tick();
        Assert.AreEqual(stopsBefore + 3, events.Stops);
    }

    // ---------------------------------------------------------------- the layout of Windows' events

    private static byte[] Bytes(params object[] parts) => parts.SelectMany(p => p switch
    {
        ulong v => BitConverter.GetBytes(v), uint v => BitConverter.GetBytes(v), ushort v => BitConverter.GetBytes(v), byte v => new[] { v },
        byte[] v => v, string v => Encoding.Unicode.GetBytes(v), _ => throw new ArgumentException(p.GetType().Name),
    }).ToArray();

    [TestMethod]
    public void ReadsWindowsEvents()
    {
        var utc = DateTime.UtcNow;
        PowerEvent? Parse(Guid provider, int id, int version, byte[] data) => PowerTrace.Parse(provider, id, version, 7, utc, data);
        const string slot = @"\_SB.PC00.RP11";
        var device = Parse(PowerTrace.Power, 304, 1, Bytes(5ul, 0ul, (byte)3, 0u, (ushort)slot.Length, slot, 1u))!;
        Assert.AreEqual((PowerEventKind.Device, 5ul, 3, slot), (device.Kind, device.Device, device.State, device.Name));
        Assert.AreEqual((PowerEventKind.Need, 1), (Parse(PowerTrace.Power, 307, 0, Bytes(5ul, (byte)1))!.Kind, Parse(PowerTrace.Power, 307, 0, Bytes(5ul, (byte)1))!.State));
        Assert.AreEqual(PowerEventKind.Power, Parse(PowerTrace.Power, 308, 0, Bytes(5ul, (byte)0))!.Kind);
        Assert.AreEqual(PowerEventKind.Gone, Parse(PowerTrace.Power, 305, 0, Bytes(5ul))!.Kind);
        Assert.AreEqual(7, Parse(PowerTrace.Power, 307, 0, Bytes(5ul, (byte)1))!.Pid);
        var scan = Parse(PowerTrace.Hardware, 220, 0, Bytes((ushort)slot.Length, slot))!;
        Assert.AreEqual((PowerEventKind.Scan, slot), (scan.Kind, scan.Name));
        Assert.IsNull(Parse(PowerTrace.Hardware, 222, 0, Bytes((ushort)slot.Length, slot)), "the end of it");
        Assert.AreEqual(7, Parse(PowerTrace.Graphics, 237, 0, Bytes(9ul, 1u))!.Pid);
        Assert.IsNull(Parse(PowerTrace.Graphics, 237, 0, Bytes(9ul, 4u)), "it asks to turn off");

        foreach (var (version, start) in new[]
        {
            (0, Bytes(42u, 0ul, 8u, 1u)), (1, Bytes(42u, 0ul, 8u, 1u, 0u)), (2, Bytes(42u, 0ul, 8u, 1u, 0u)),
            (4, Bytes(42u, 1ul, 0ul, 8u, 2ul, 1u, 0u, 1u, 0u, new byte[] { 1, 2, 0, 0, 0, 0, 0, 16 }, 1u, 2u)),
        })
        {
            var p = Parse(PowerTrace.Processes, 1, version, Bytes(start, "app.exe\0", 1u))!;
            Assert.AreEqual((42, 8, "app.exe"), (p.Pid, p.ParentPid, p.Name), $"version {version}");
        }
        Assert.AreEqual(42, Parse(PowerTrace.Processes, 2, 2, Bytes(42u, 0ul))!.Pid);
        Assert.AreEqual(33, Parse(PowerTrace.Management, 11, 0, Bytes("{x}\0", 1u, 2u, "Start\0", "PC\0", "PC\0", "user\0", 33u, 0ul, "root\0"))!.Pid);

        // Whatever Windows sends one day, nothing may be read beyond its end.
        foreach (var (provider, id) in new[] { (PowerTrace.Power, 303), (PowerTrace.Power, 305), (PowerTrace.Power, 307), (PowerTrace.Power, 308), (PowerTrace.Graphics, 237), (PowerTrace.Processes, 1), (PowerTrace.Processes, 2), (PowerTrace.Management, 11), (PowerTrace.Hardware, 220) })
            foreach (var version in new[] { 0, 1, 2, 3, 4, 9 })
                for (var length = 0; length < 80; length++)
                    Parse(provider, id, version, Enumerable.Repeat((byte)255, length).ToArray());
    }
}
