using System;
using System.IO;
using System.Linq;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

/// <summary>contracts/saved-state.md, on real files in a temporary folder.</summary>
[TestClass]
public class FileTests
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "GpuValetTest-" + Guid.NewGuid().ToString("N"));
    private readonly ListLog _log = new();
    [TestInitialize] public void Make() => Directory.CreateDirectory(_folder);
    [TestCleanup] public void Remove() => Directory.Delete(_folder, true);

    private static SavedState Example() => new()
    {
        Phase = Phase.Parked, KeepParked = true, BootId = "01dc77f3", Stuck = true, Since = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc),
        Devices = new[]
        {
            new ParkDevice { Id = FakeWindows.Audio, HardwareId = @"PCI\VEN_10DE&DEV_22BE&SUBSYS_11111043&REV_A1", Kind = DeviceKind.Audio, Inf = "hdaudbus.inf", Service = "HDAudBus" },
            new ParkDevice { Id = FakeWindows.Gpu, HardwareId = @"PCI\VEN_10DE&DEV_28E0&SUBSYS_11111043&REV_A1", Kind = DeviceKind.Gpu, Inf = "oem7.inf", Service = "nvlddmkm",
                D3cold = new[] { DeviceIds.ParametersKey(FakeWindows.Gpu), DeviceIds.ParametersKey(FakeWindows.Gpu) + @"\x" }, D3coldOff = new[] { DeviceIds.ParametersKey(FakeWindows.Gpu) + @"\x" } },
        },
        Trust = { new TrustEntry("Root", FakeWindows.ThumbA) },
    };

    [TestMethod]
    public void StateSurvivesTheDisk()
    {
        var file = new StateFile(_folder, _log);
        Assert.AreEqual(StateKind.None, file.Load().Kind);
        file.Save(Example());
        var got = file.Load();
        Assert.AreEqual(StateKind.Good, got.Kind);
        Assert.AreEqual(Example().ToJson(), got.State!.ToJson());
        got.State.Phase = Phase.BringingBack;
        file.Save(got.State);      // over the old one
        Assert.AreEqual(Phase.BringingBack, file.Load().State!.Phase);
        Assert.AreEqual("state.json", string.Join(",", Directory.GetFiles(_folder).Select(Path.GetFileName)), "nothing temporary is left");
        file.Delete();
        file.Delete();
        Assert.AreEqual(StateKind.None, file.Load().Kind);
        var json = Example().ToJson();
        foreach (var name in new[] { "format", "phase", "keepParked", "bootId", "stuck", "since", "devices", "id", "hardwareId", "kind", "inf", "service", "d3cold", "d3coldOff", "trust", "store", "thumbprint" })
            StringAssert.Contains(json, $"\"{name}\":");
    }

    /// <summary>
    /// Many readers and writers at once. A reader gets the old or the new content, never "none" or "lost": none would mean that
    /// nothing is parked. Half of the readers behave like another process: they do not take turns with our writers.
    /// </summary>
    [TestMethod]
    [DataRow("state")]
    [DataRow("trial")]
    [DataRow("pause")]
    public void ReadersSeeTheOldOrTheNewContent(string which)
    {
        var state = new StateFile(_folder, _log);
        var trial = new TrialFile(_folder, _log);
        var pause = new PauseFile(_folder, _log);
        void Save(int n)
        {
            if (which == "state") { var s = Example(); s.BootId = "n" + n; state.Save(s); }
            else if (which == "trial") trial.Save(new TrialResult { HardwareId = "n" + n, Bios = "1", Verdict = TrialVerdict.Works });
            else pause.Save(new PauseInfo { Inf = "oem7.inf", Version = "n" + n, Time = DateTime.UtcNow });
        }
        string? Load() => which == "state" ? state.Load().State?.BootId : which == "trial" ? trial.Load()?.HardwareId : pause.Load()?.Version;

        Save(0);
        var path = Path.Combine(_folder, which + ".json");
        var stop = false;
        int reads = 0;
        var bad = new System.Collections.Concurrent.ConcurrentBag<string>();
        void Reader(bool asAnotherProcess)
        {
            while (!System.Threading.Volatile.Read(ref stop))
            {
                var got = asAnotherProcess ? SafeFile.Read(path, takeTurns: false) : Load();
                if (got == null || got.Length == 0) bad.Add("nothing" + (asAnotherProcess ? ", from outside" : ""));
                else if (asAnotherProcess) try { JsonObject.Parse(got); } catch (InvalidDataException) { bad.Add("half: " + got); }
                System.Threading.Interlocked.Increment(ref reads);
                System.Threading.Thread.Sleep(1);
            }
        }
        var readers = Enumerable.Range(0, 6).Select(n => new System.Threading.Thread(() => Reader(n % 2 == 1))).ToList();
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        var writers = Enumerable.Range(0, 3).Select(n => new System.Threading.Thread(() =>
        {
            try { for (var i = 0; i < 40; i++) Save(n * 1000 + i); }
            catch (Exception e) { failures.Add(e.Message); }
        })).ToList();
        readers.ForEach(r => r.Start());
        writers.ForEach(t => t.Start());
        writers.ForEach(t => t.Join());
        System.Threading.Volatile.Write(ref stop, true);
        readers.ForEach(r => r.Join());
        Assert.AreEqual("", string.Join("\n", failures.Concat(bad.Take(5)).Concat(_log.Lines.Take(3))), $"{bad.Count} of {reads} reads");
        Assert.IsTrue(reads > 100, $"{reads} reads");
    }

    /// <summary>One wrong value, and no part of the file is used.</summary>
    [TestMethod]
    public void AlteredStateCountsAsLost()
    {
        var file = new StateFile(_folder, _log);
        var good = Example().ToJson().Replace("\\u0026", "&");      // the same to a reader, and easier to alter
        StateKind Kind(string text) { File.WriteAllText(Path.Combine(_folder, "state.json"), text); return file.Load().Kind; }
        Assert.AreEqual(StateKind.Good, Kind(good));
        foreach (var (from, to) in new[]
        {
            ("\"format\":1", "\"format\":0"), ("\"format\":1", "\"format\":\"1\""), ("\"Parked\"", "\"parked\""), ("\"Parked\"", "\"1\""), ("\"keepParked\":true", "\"keepParked\":1"),
            ("\"stuck\":true", "\"stuck\":\"no\""), ("2026-12-28T", "28-12-2026T"), ("\"01dc77f3\"", "\"\""),
            ("VEN_10DE", "VEN_8086"), (@"PCI\\VEN_10DE", @"USB\\VEN_10DE"), ("&0&0008", @"&0&0008\\..\\x"), ("&0&0008", "&0&0008 /force"), ("&0&0008", "&0&0008\\\""),
            ("oem7.inf", @"C:\\evil.inf"), ("oem7.inf", @"..\\evil.inf"), ("oem7.inf", "evil.exe"), ("oem7.inf", ""), ("oem7.inf", "oem7.inf /force"), ("oem7.inf", "oem7.inf\\n"),
            ("nvlddmkm", @"..\\x"), (@"Device Parameters\\x", @"Device Parameters\\..\\..\\x"), ("Device Parameters", "LogConf"), ("CurrentControlSet", "Setup"),
            ("\"Root\"", "\"My\""), (FakeWindows.ThumbA, "zz"), ("\"kind\":\"Gpu\"", "\"kind\":\"Audio\""), ("\"devices\":[", "\"devices\":[1,"), ("\"devices\":", "\"other\":"),
        })
        {
            Assert.IsTrue(good.Contains(from), from);
            Assert.AreEqual(StateKind.Lost, Kind(good.Replace(from, to)), $"{from} -> {to}");
        }
        foreach (var text in new[] { "", " ", "null", "[]", "{}", good.Substring(0, good.Length / 2), new string('\0', 500), new string(' ', 300_000) }) Assert.AreEqual(StateKind.Lost, Kind(text));
        Assert.AreEqual(StateKind.Newer, Kind("{\"format\":2,\"devices\":\"changed\"}"));
        File.WriteAllBytes(Path.Combine(_folder, "state.json"), new byte[] { 0xFF, 0xFE, 0x80 });
        Assert.AreEqual(StateKind.Lost, file.Load().Kind);
    }

    [TestMethod]
    public void TheNoteThatTheStateWasLostSurvivesTheDisk()
    {
        new StateFile(_folder, _log).NoteLost();
        var file = new StateFile(_folder, _log);
        Assert.AreEqual(StateKind.Lost, file.Load().Kind);
        Assert.IsFalse(file.Load().InUse);
        file.Delete();
        Assert.AreEqual(StateKind.None, file.Load().Kind);
    }

    [TestMethod]
    public void TheNoteAboutAStuckStepSurvivesTheDisk()
    {
        var file = new StateFile(_folder, _log);
        Assert.IsFalse(file.IsStuckIn("a"));
        file.NoteStuck("a");
        Assert.IsTrue(new StateFile(_folder, _log).IsStuckIn("a"));
        Assert.IsFalse(file.IsStuckIn("b"), "only good for that start of Windows");
        Assert.AreEqual(StateKind.None, file.Load().Kind);
        File.WriteAllText(Path.Combine(_folder, "stuck.json"), "{");
        Assert.IsFalse(file.IsStuckIn("a"));
        file.Delete();
        Assert.AreEqual(0, Directory.GetFiles(_folder).Length);
    }

    [TestMethod]
    public void KeysHaveToBelongToTheirDevice()
    {
        Assert.IsTrue(DeviceIds.IsKeyOf(FakeWindows.Gpu, DeviceIds.ParametersKey(FakeWindows.Gpu)));
        Assert.IsFalse(DeviceIds.IsKeyOf(FakeWindows.Gpu, DeviceIds.ParametersKey(FakeWindows.Audio)));
        Assert.IsFalse(DeviceIds.IsKeyOf(FakeWindows.Gpu, DeviceIds.ParametersKey(FakeWindows.Gpu) + "X"));
        Assert.IsFalse(DeviceIds.IsKeyOf(FakeWindows.Gpu, @"HKEY_LOCAL_MACHINE\SOFTWARE"));
    }

    [TestMethod]
    public void TrialAndPauseSurviveTheDisk()
    {
        var trial = new TrialFile(_folder, _log);
        Assert.IsNull(trial.Load());
        trial.Save(new TrialResult { HardwareId = "HW", Bios = "B \"1\"", GpuName = "G", Verdict = TrialVerdict.Works, TurnedOff = true, Asked = 4, Woke = 1, Time = DateTime.UtcNow });
        var t = trial.Load()!;
        Assert.AreEqual(("HW", "B \"1\"", "G", TrialVerdict.Works, (bool?)true, (int?)4, (int?)1), (t.HardwareId, t.Bios, t.GpuName, t.Verdict, t.TurnedOff, t.Asked, t.Woke));
        Assert.IsTrue(t.Passed("hw", "B \"1\""));
        Assert.IsFalse(t.Passed("HW", "2") || t.Passed("H", "B \"1\"") || new TrialResult { Verdict = TrialVerdict.Works }.Passed("", ""));
        // Up to version 0.1.2, the trial measured power. That trial still counts.
        File.WriteAllText(Path.Combine(_folder, "trial.json"), "{\"format\":1,\"hardwareId\":\"HW\",\"bios\":\"1\",\"verdict\":\"Works\",\"normalWatts\":6.25,\"parkedWatts\":5.1,\"time\":\"2026-12-30T10:00:00.0000000Z\"}");
        Assert.IsTrue(trial.Load()!.Passed("HW", "1"));
        Assert.AreEqual((null, null, null), (trial.Load()!.TurnedOff, trial.Load()!.Asked, trial.Load()!.Woke));
        File.WriteAllText(Path.Combine(_folder, "trial.json"), "{");
        Assert.IsNull(trial.Load());

        var pause = new PauseFile(_folder, _log);
        Assert.IsNull(pause.Load());
        pause.Save(new PauseInfo { Inf = "oem7.inf", Version = "1.2", Time = DateTime.UtcNow });
        Assert.AreEqual("1.2", pause.Load()!.Version);
        pause.Delete();
        Assert.IsNull(pause.Load());
    }

    /// <summary>A damaged file can hold anything, and must read as lost. An error of another kind would stop the recovery.</summary>
    [TestMethod]
    public void AnEscapeThatIsNoneCountsAsLost()
    {
        File.WriteAllText(Path.Combine(_folder, "state.json"), "{\"format\":1,\"phase\":\"\\uZZZZ\"}");
        Assert.AreEqual(StateKind.Lost, new StateFile(_folder, _log).Load().Kind);
    }

    /// <summary>A program that shows the log keeps it from being replaced. The switch of the GPU must not wait for that, and nothing is lost.</summary>
    [TestMethod]
    public void ALogThatSomebodyHasOpenHoldsNobodyUp()
    {
        var path = Path.Combine(_folder, "service.log");
        File.WriteAllLines(path, Enumerable.Repeat(new string('x', 100), 6000));
        var log = new Windows.FileLog(_folder);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 5; i++) log.Write("line " + i);
            Assert.IsTrue(clock.ElapsedMilliseconds < 2000, $"{clock.ElapsedMilliseconds} ms");
        }
        CollectionAssert.AreEqual(new[] { "line 0", "line 1", "line 2", "line 3", "line 4" }, Windows.FileLog.Tail(_folder, 5).Select(l => l.Substring(l.IndexOf("line"))).ToArray());
    }

    [TestMethod]
    public void TheLogStaysSmallAndOnOneLinePerEntry()
    {
        var log = new Windows.FileLog(_folder);
        log.Write("first\r\nsecond");
        Assert.AreEqual(1, Windows.FileLog.Tail(_folder, 10).Length);
        File.WriteAllLines(Path.Combine(_folder, "service.log"), Enumerable.Repeat(new string('x', 100), 6000));
        log.Write("newest");
        var info = new FileInfo(Path.Combine(_folder, "service.log"));
        Assert.IsTrue(info.Length < 400_000);
        StringAssert.EndsWith(Windows.FileLog.Tail(_folder, 1).Single(), "newest");
        new Windows.FileLog(Path.Combine(_folder, "missing")).Write("does not throw");
    }
}
