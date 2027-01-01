using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GpuValet.Cli;
using GpuValet.Contracts;
using GpuValet.Core.Pipe;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

/// <summary>valetctl from its arguments to its exit code, over the real pipe, against the simulated laptop.</summary>
[TestClass]
public class CliTests
{
    private string _out = "", _err = "";

    private int Run(FakeWindows? w, string arguments, bool elevated = true, string? answer = null, Func<int>? recover = null, Action? before = null,
        Func<Valet, Request, Reply>? handle = null, TextReader? input = null)
    {
        var name = "GpuValet.Test." + Guid.NewGuid().ToString("N");
        PipeServer? server = null;
        if (w != null)
        {
            // Operations on a thread of their own, as in the service.
            var valet = new Valet(w.World(), w, "1.2.3", _ => new Diagnostics(new System.Collections.Generic.Dictionary<string, string> { ["Title"] = "Text" }.ToList()), work => new Thread(() => work()).Start());
            valet.Start();
            Assert.IsTrue(SpinWait.SpinUntil(() => valet.GetStatus().Operation == OperationKind.None, 10000));
            server = new PipeServer(name, r => handle == null ? valet.Handle(r) : handle(valet, r), w, new PipeLimits { PerProcess = 16 }, PipeTests.RulesForMe);
            valet.StatusChanged += server.Publish;
            server.Start();
            before?.Invoke();
        }
        using (server)
        using (var output = new StringWriter())
        using (var error = new StringWriter())
        {
            var code = new App(() => PipeClient.ConnectUncheckedAsync(name, 300), recover ?? (() => Recovery.Run(w!.World(), w)), () => elevated, answer != null || input != null,
                input ?? new StringReader(answer ?? ""), output, error).Run(arguments.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            (_out, _err) = (output.ToString(), error.ToString());
            if (arguments.Contains("--json"))
            {
                Assert.AreEqual(1, _out.Trim().Split('\n').Length, "one JSON object and nothing else");
                var f = Fields.Parse(_out);
                Assert.AreEqual(code, f.Int("exitCode"));
                Assert.AreEqual(code == 0, f.Bool("ok"));
                f.Enum<Refusal>("refusal");
                f.Enum<Outcome>("outcome");
            }
            return code;
        }
    }
    private Fields Json => Fields.Parse(_out);

    [TestMethod]
    public void WrongUse()
    {
        foreach (var bad in new[] { "", "format", "park back", "park --force", "park --accept 1", "trial --accept", "trial --accept x", "trial --accept -1", "status --no-wait", "--json", "PARK" })
            Assert.AreEqual(2, Run(null, bad), bad);
        StringAssert.Contains(_err, "valetctl recover");
    }

    [TestMethod]
    public void ReadsStatusAndReadiness()
    {
        var w = new FakeWindows();
        Assert.AreEqual(0, Run(w, "status"));
        StringAssert.Contains(_out, "not parked");
        Assert.AreEqual(0, Run(w, "status --json"));
        var s = Status.From(Json.OptionalObject("data")!);
        Assert.AreEqual((ServiceState.Normal, "1.2.3"), (s.State, s.ServiceVersion));
        w.TaskManager = true;
        Assert.AreEqual(0, Run(w, "check"));
        StringAssert.Contains(_out, "close Task Manager");
        Assert.AreEqual(0, Run(w, "--json check"));
        Assert.AreEqual(ReadinessCode.TaskManagerOpen, Readiness.From(Json.OptionalObject("data")!).Items.Single().Code);
        Assert.AreEqual(0, Run(w, "diagnostics"));
        StringAssert.Contains(_out, "== Title");
        Assert.AreEqual(0, Run(w, "diagnostics --json"));
        Assert.AreEqual("Text", Diagnostics.From(Json.OptionalObject("data")!).Sections.Single().Value);
    }

    [TestMethod]
    public void ParksAndBringsBack()
    {
        var w = new FakeWindows { OnCall = _ => { Thread.Sleep(400); return null; } };      // long enough to be seen on a busy PC
        Assert.AreEqual(0, Run(w, "park"));
        w.OnCall = null;
        Assert.IsTrue(w.IsParked);
        StringAssert.Contains(_out, "Windows reports it off");
        StringAssert.Contains(_err, "Switching the driver");
        Assert.AreEqual(0, Run(w, "park"), "nothing to do");
        w.Store.Remove(FakeWindows.NvInf);
        Assert.AreEqual(0, Run(w, "status"));
        StringAssert.Contains(_out, "no longer on this PC");
        w.Store.Add(FakeWindows.NvInf);
        Assert.AreEqual(0, Run(w, "back --json"));
        Assert.AreEqual("Succeeded", Json.Text("outcome"));
        Assert.AreEqual(ServiceState.Normal, Status.From(Json.OptionalObject("data")!).State);
        w.IsClean();
        Assert.AreEqual(0, Run(w, "pause"));
        Assert.IsNotNull(w.PauseNote);
    }

    [TestMethod]
    public void ExitCodesOfOperations()
    {
        FakeWindows With(Action<FakeWindows> set) { var w = new FakeWindows(); set(w); return w; }
        Assert.AreEqual(3, Run(With(w => w.TrialText = null), "park --json"));
        Assert.AreEqual("TrialNeeded", Json.Text("refusal"));
        Assert.AreEqual(3, Run(With(w => w.Screens.Add("x")), "park --json"));
        Assert.AreEqual(("DisplayAttached", "Failed"), (Json.Text("refusal"), Json.Text("outcome")));
        Assert.AreEqual(3, Run(With(w => w.FilesOk = false), $"trial --accept {Consent.Version} --json"));
        Assert.AreEqual("SignatureProblem", Json.Text("refusal"));
        Assert.AreEqual(1, Run(With(w => w.SlotDead = true), "park"));
        StringAssert.StartsWith(_err.Substring(_err.IndexOf("It did")), "It did not work.");      // and not only what the state is now
        Assert.AreEqual(4, Run(With(w => w.OnCall = c => c == "install" ? new CallResult(CallOutcome.Stuck) : null), "park --json"));
        Assert.AreEqual("RestartNeeded", Json.Text("refusal"));
        var taken = new FakeWindows();
        Assert.AreEqual(6, Run(taken, "park", before: () => taken.LockTaken = true));
        Assert.AreEqual(5, Run(null, "status --json"));
        Assert.AreEqual(5, Run(null, "park"));
    }

    /// <summary>Another client's Park ends right before our Bring back begins. That success is not ours.</summary>
    [TestMethod]
    public void WaitsForItsOwnOperation()
    {
        var w = new FakeWindows();
        using var parkMayEnd = new ManualResetEventSlim();
        using var backMayEnd = new ManualResetEventSlim();
        w.OnCall = c => { if (c == "install") parkMayEnd.Wait(10000); return null; };
        var backBegan = false;
        var code = Run(w, "back", handle: (valet, r) =>
        {
            if (r.Command == Command.Subscribe) Assert.AreEqual(Refusal.None, valet.Do(Command.Park));
            if (r.Command == Command.BringBack)
            {
                parkMayEnd.Set();
                Assert.IsTrue(SpinWait.SpinUntil(() => valet.GetStatus().Operation == OperationKind.None, 10000));
                w.OnCall = _ => { backMayEnd.Wait(10000); return new CallResult(CallOutcome.Failed, 5); };      // it does not work
                backBegan = true;
            }
            var reply = valet.Handle(r);
            if (backBegan && r.Command == Command.GetStatus) backMayEnd.Set();      // it was still running when the client looked
            return reply;
        });
        Assert.AreNotEqual(0, code, _out + _err);
        Assert.IsTrue(w.IsParked);
    }

    [TestMethod]
    public void ReadinessSaysThatATrialIsMissing()
    {
        Assert.AreEqual(0, Run(new FakeWindows { TrialText = null }, "check"));
        Assert.IsFalse(_out.Contains("Nothing blocks parking"), _out);
        StringAssert.Contains(_out, "a trial has to pass");
        Assert.AreEqual(0, Run(new FakeWindows(), "check"));
        StringAssert.Contains(_out, "Nothing blocks parking");
    }

    private sealed class SlowUser : StringReader
    {
        private readonly Action _meanwhile;
        public SlowUser(Action meanwhile) : base("AGREE") => _meanwhile = meanwhile;
        public override string? ReadLine() { _meanwhile(); return base.ReadLine(); }
    }

    /// <summary>A version that signs in another way was installed while the user read what the old one does.</summary>
    [TestMethod]
    public void AnAnswerCountsOnlyForTheNotesThatWereShown()
    {
        var w = new FakeWindows { TheRoute = SigningRoute.PublicCertificate };
        Assert.AreEqual(3, Run(w, "trial --json", input: new SlowUser(() => w.TheRoute = SigningRoute.LocalCertificate)));
        Assert.AreEqual("ConsentNeeded", Json.Text("refusal"));
        Assert.AreEqual(0, w.Events.Count);
    }

    [TestMethod]
    public void NoWaitReturnsAtOnce()
    {
        var w = new FakeWindows();
        using var go = new ManualResetEventSlim();
        w.OnCall = _ => { go.Wait(10000); return null; };
        Assert.AreEqual(0, Run(w, "park --no-wait --json"));
        Assert.AreEqual(ServiceState.Parking, Status.From(Json.OptionalObject("data")!).State);
        go.Set();
        Assert.IsTrue(SpinWait.SpinUntil(() => w.StateText?.Contains("\"Parked\"") == true, 10000));
    }

    /// <summary>
    /// A trial with an answer, then a second one whose client leaves at once. Trial, state and pause are real files, one
    /// service lives through all of it, and somebody keeps asking for the status.
    /// </summary>
    [TestMethod]
    public void ASecondTrialRunsAfterItsClientHasLeft()
    {
        var folder = Path.Combine(Path.GetTempPath(), "GpuValetTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var w = new FakeWindows { SlotDead = true };
            var world = new World(w, w, w, w, new StateFile(folder, w), new TrialFile(folder, w), new PauseFile(folder, w), w, w, w, w);
            var valet = new Valet(world, w, "", _ => throw new NotSupportedException(), work => new Thread(() => work()).Start());
            valet.Start();
            Assert.IsTrue(SpinWait.SpinUntil(() => valet.GetStatus().Operation == OperationKind.None, 10000));
            var name = "GpuValet.Test." + Guid.NewGuid().ToString("N");
            using var server = new PipeServer(name, valet.Handle, w, new PipeLimits { PerProcess = 16 }, PipeTests.RulesForMe);
            valet.StatusChanged += server.Publish;
            server.Start();
            int Cli(string arguments) => new App(() => PipeClient.ConnectUncheckedAsync(name, 3000), () => 1, () => true, false, TextReader.Null, TextWriter.Null, TextWriter.Null).Run(arguments.Split(' '));

            Assert.AreEqual(8, Cli($"trial --accept {Consent.Version} --json"));
            w.SlotDead = false;
            for (var round = 0; round < 10; round++)
            {
                w.Events.Clear();
                w.Now += 6;
                w.OnSleep = _ => Thread.Yield();
                Assert.AreEqual(0, Cli($"trial --no-wait --accept {Consent.Version} --json"));
                while (valet.GetStatus().Operation != OperationKind.None) Cli("status --json");
                Assert.IsTrue(w.Events.Contains("point " + Points.TrustAdded), $"round {round}\n" + string.Join("\n", w.Lines));
                Assert.AreEqual((Outcome.Succeeded, TrialVerdict.Works), (valet.GetStatus().LastOutcome, valet.GetStatus().Verdict), string.Join("\n", w.Lines));
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void TheTrialNeedsConsent()
    {
        var w = new FakeWindows();
        Assert.AreEqual(3, Run(w, "trial --json"));
        Assert.AreEqual("ConsentNeeded", Json.Text("refusal"));
        foreach (var p in Consent.Points(w.TheRoute)) StringAssert.Contains(_err, p);
        Assert.AreEqual(3, Run(w, "trial", answer: "yes"));
        Assert.AreEqual(3, Run(w, "trial --accept 999"));
        Assert.AreEqual(0, w.Events.Count);
        Assert.AreEqual(0, Run(w, "trial", answer: "AGREE"));
        StringAssert.Contains(_out, "parking works");
        StringAssert.Contains(_out, "Called directly 3 times, the parked GPU woke up 0 times.");
        Assert.AreEqual(8, Run(new FakeWindows { CallsWakeParked = true }, $"trial --accept {Consent.Version} --json"));
        Assert.AreEqual("DoesNotWork", Json.OptionalObject("data")!.Text("verdict"));
        Assert.AreEqual("Succeeded", Json.Text("outcome"));
    }

    [TestMethod]
    public void ReadsSwitchesAndResetsTheWakeCount()
    {
        // A service that cannot count refuses reads and switch commands.
        Assert.AreEqual(1, Run(new FakeWindows(), "wakes"), "a service that cannot count");
        Assert.AreEqual(1, Run(new FakeWindows(), "wakes --on"));
        Assert.AreEqual(1, Run(new FakeWindows(), "wakes --off"));
        Assert.AreEqual(1, Run(new FakeWindows(), "wakes --on --json"));
        Assert.AreEqual("Failed", Json.Text("refusal"));
        Assert.IsFalse(Json.Has("data"));

        // Wrong combinations of --on, --off, --reset and other commands.
        foreach (var bad in new[]
        {
            "status --on", "status --off", "status --reset",
            "park --on", "park --off", "park --reset",
            "--on", "--off", "--reset",
            "wakes --on --off", "wakes --off --on", "wakes --on --reset", "wakes --off --reset",
            "wakes --on --off --reset", "wakes --on --on", "wakes --off --off", "wakes --reset --reset",
            "wakes --no-wait", "wakes --accept 1",
        })
        {
            Assert.AreEqual(2, Run(null, bad), bad);
            StringAssert.Contains(_err, "wakes --on", bad);
        }
        Assert.AreEqual(2, Run(null, "wakes --on --off --json"));
        StringAssert.Contains(_err, "wakes --on");

        // --on, --off, --reset send the right command, print one line, and omit data in --json.
        var sent = new List<Command>();
        Reply HandleWakeCommands(Valet valet, Request r)
        {
            if (r.Command is Command.TrackWakes or Command.StopTrackingWakes or Command.ResetWakes)
            {
                sent.Add(r.Command);
                return Reply.Accept(r.Id);
            }
            return valet.Handle(r);
        }
        Assert.AreEqual(0, Run(new FakeWindows(), "wakes --on", handle: HandleWakeCommands));
        Assert.AreEqual(1, _out.Replace("\r", "").TrimEnd('\n').Split('\n').Length);
        StringAssert.Contains(_out, "on");
        Assert.AreEqual(0, Run(new FakeWindows(), "wakes --off", handle: HandleWakeCommands));
        Assert.AreEqual(1, _out.Replace("\r", "").TrimEnd('\n').Split('\n').Length);
        StringAssert.Contains(_out, "off");
        Assert.AreEqual(0, Run(new FakeWindows(), "wakes --reset", handle: HandleWakeCommands));
        Assert.AreEqual(1, _out.Replace("\r", "").TrimEnd('\n').Split('\n').Length);
        StringAssert.Contains(_out, "starts anew");
        Assert.AreEqual(0, Run(new FakeWindows(), "wakes --on --json", handle: HandleWakeCommands));
        Assert.IsFalse(Json.Has("data"));
        Assert.AreEqual(0, Run(new FakeWindows(), "wakes --off --json", handle: HandleWakeCommands));
        Assert.IsFalse(Json.Has("data"));
        Assert.AreEqual(0, Run(new FakeWindows(), "wakes --reset --json", handle: HandleWakeCommands));
        Assert.IsFalse(Json.Has("data"));
        CollectionAssert.AreEqual(
            new[] { Command.TrackWakes, Command.StopTrackingWakes, Command.ResetWakes, Command.TrackWakes, Command.StopTrackingWakes, Command.ResetWakes },
            sent);
    }

    [TestMethod]
    public void FormatsWakeOutputForEveryStateAndRateThreshold()
    {
        static Func<Valet, Request, Reply> Serving(WakeReport report) =>
            (valet, r) => r.Command == Command.GetWakes ? Reply.Accept(r.Id, report.ToFields()) : valet.Handle(r);
        string[] Lines() => _out.Replace("\r", "").TrimEnd('\n').Split('\n');

        var since = new DateTime(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc);
        var onSince = new DateTime(2026, 12, 28, 9, 30, 0, DateTimeKind.Utc);
        var onSinceLocal = onSince.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        // On and watching: Normal under 30 min (no rate), Parked over 30 min (with rate), no comparison or verdict.
        var active = new WakeReport
        {
            Tracking = true, TrackingSince = onSince, Watching = true, Since = since,
            Normal = new WakeTotals { Count = 4, SecondsWatched = 20 * 60, SecondsAwake = 60 },
            Parked = new WakeTotals { Count = 3, SecondsWatched = 90 * 60, SecondsAwake = 45 },
            Reasons = new[] { new WakeReason(GpuMode.Normal, WakeCause.Program, "PhotoEditor", 4) },
            Log = new[] { new WakeEntry(onSince.AddMinutes(5), GpuMode.Normal, WakeCause.Program, "PhotoEditor", 15) },
        };
        Assert.AreEqual(0, Run(new FakeWindows(), "wakes", handle: Serving(active)));
        var lines = Lines();
        StringAssert.Contains(lines[0], "on");
        StringAssert.Contains(lines[0], onSinceLocal);
        Assert.IsFalse(_out.Contains("Windows does not say"), _out);
        var normalLine = lines.Single(l => l.StartsWith("Normal:", StringComparison.Ordinal));
        StringAssert.Contains(normalLine, "4 wakes in 20 min");
        Assert.IsFalse(normalLine.Contains("per hour"), normalLine);
        var parkedLine = lines.Single(l => l.StartsWith("Parked:", StringComparison.Ordinal));
        StringAssert.Contains(parkedLine, "3 wakes in 1.5 h (2.0 per hour)");
        StringAssert.Contains(_out, "PhotoEditor");
        Assert.IsFalse(_out.Contains("less often") || _out.Contains("more often") || _out.Contains("no clear difference"), _out);

        // Exact 30-minute boundary: 29 min has no rate, 30 min has a rate.
        var boundary = new WakeReport
        {
            Tracking = true, TrackingSince = onSince, Watching = true, Since = since,
            Normal = new WakeTotals { Count = 2, SecondsWatched = 29 * 60, SecondsAwake = 30 },
            Parked = new WakeTotals { Count = 1, SecondsWatched = WakeTotals.MinSecondsForRate, SecondsAwake = 15 },
        };
        Assert.AreEqual(0, Run(new FakeWindows(), "wakes", handle: Serving(boundary)));
        lines = Lines();
        Assert.IsFalse(lines.Single(l => l.StartsWith("Normal:", StringComparison.Ordinal)).Contains("per hour"));
        StringAssert.Contains(lines.Single(l => l.StartsWith("Parked:", StringComparison.Ordinal)), "1 wake in 30 min (2.0 per hour)");

        // On, but not watching: tells that Windows is not reporting right now.
        var blind = new WakeReport { Tracking = true, TrackingSince = onSince, Watching = false, Since = since };
        Assert.AreEqual(0, Run(new FakeWindows(), "wakes", handle: Serving(blind)));
        lines = Lines();
        StringAssert.Contains(lines[0], "on");
        StringAssert.Contains(lines[0], onSinceLocal);
        StringAssert.Contains(_out, "Windows does not say");
        StringAssert.Contains(_out, "valetctl diagnostics");

        // Off, with earlier results: says it is off and how to switch it on, still shows earlier results, no not-watching warning.
        var off = new WakeReport
        {
            Tracking = false, TrackingSince = null, Watching = false, Since = since,
            Normal = new WakeTotals { Count = 5, SecondsWatched = 2 * 3600, SecondsAwake = 144 },
            Reasons = new[] { new WakeReason(GpuMode.Normal, WakeCause.Program, "PhotoEditor", 5) },
            Log = new[] { new WakeEntry(since.AddMinutes(10), GpuMode.Normal, WakeCause.Program, "PhotoEditor", 12) },
        };
        Assert.AreEqual(0, Run(new FakeWindows(), "wakes", handle: Serving(off)));
        lines = Lines();
        StringAssert.Contains(lines[0], "off");
        StringAssert.Contains(lines[0], "valetctl wakes --on");
        Assert.IsFalse(_out.Contains("Windows does not say"), _out);
        StringAssert.Contains(lines.Single(l => l.StartsWith("Normal:", StringComparison.Ordinal)), "5 wakes in 2.0 h (2.5 per hour)");
        StringAssert.Contains(_out, "PhotoEditor");
        StringAssert.Contains(_out, "Last wakes:");

        // --json returns the full WakeReport including the new fields.
        Assert.AreEqual(0, Run(new FakeWindows(), "wakes --json", handle: Serving(active)));
        var onData = WakeReport.From(Json.OptionalObject("data")!);
        Assert.IsTrue(onData.Tracking);
        Assert.AreEqual(onSince, onData.TrackingSince);
        Assert.IsTrue(onData.Watching);
        Assert.AreEqual((4, 3), (onData.Normal.Count, onData.Parked.Count));

        Assert.AreEqual(0, Run(new FakeWindows(), "wakes --json", handle: Serving(off)));
        var offData = WakeReport.From(Json.OptionalObject("data")!);
        Assert.IsFalse(offData.Tracking);
        Assert.IsNull(offData.TrackingSince);
        Assert.IsFalse(offData.Watching);
        Assert.AreEqual(5, offData.Normal.Count);
    }

    [TestMethod]
    public void Recover()
    {
        var w = Helpers.Parked();
        Assert.AreEqual(7, Run(w, "recover", elevated: false));
        Assert.IsTrue(w.IsParked);
        Assert.AreEqual(0, Run(w, "recover --json"));
        Assert.IsFalse(Json.Has("data"));
        w.IsClean();

        // Without the service
        w = Helpers.Parked();
        Assert.AreEqual(0, Run(null, "recover", recover: () => Recovery.Run(w.World(), w)));
        w.IsClean();

        // The service fails, and the work done here does not.
        w = Helpers.Parked();
        w.FailAt = Points.RestoreStarted;
        Assert.AreEqual(1, Run(w, "recover"));
        Assert.AreEqual(0, Run(w, "recover", recover: () => { w.FailAt = null; return Recovery.Run(w.World(), w); }));
        w.IsClean();

        // Windows is stuck: the service keeps the lock, and a restart is the answer.
        w = Helpers.Parked();
        w.OnCall = c => c == "reuse" ? new CallResult(CallOutcome.Stuck) : null;
        Assert.AreEqual(4, Run(w, "recover"));
    }

    [TestMethod]
    public void RecoverDuringATrialCancelsIt()
    {
        var w = new FakeWindows();
        var valet = new Valet(w.World(), w, "", _ => throw new NotSupportedException(), work => new Thread(() => work()).Start());
        w.OnSleep = _ => Thread.Sleep(2);      // slow enough to come in between
        valet.Start();
        Assert.IsTrue(SpinWait.SpinUntil(() => valet.GetStatus().Operation == OperationKind.None, 10000));
        var name = "GpuValet.Test." + Guid.NewGuid().ToString("N");
        using var server = new PipeServer(name, valet.Handle, w, new PipeLimits { PerProcess = 16 }, PipeTests.RulesForMe);
        valet.StatusChanged += server.Publish;
        server.Start();
        Assert.AreEqual(Refusal.None, valet.Do(Command.StartTrial));
        Assert.IsTrue(SpinWait.SpinUntil(() => w.IsParked, 20000));
        var code = new App(() => PipeClient.ConnectUncheckedAsync(name, 3000), () => Recovery.Run(w.World(), w), () => true, false, TextReader.Null, TextWriter.Null, TextWriter.Null).Run(new[] { "recover" });
        Assert.AreEqual(0, code);
        w.IsClean();
        Assert.AreEqual(Outcome.Cancelled, valet.GetStatus().LastOutcome);
    }

    [TestMethod]
    public void TheExitCodesAreInTheHelp()
    {
        var help = Regex.Matches(App.Help, @"^  (\d)  ", RegexOptions.Multiline).Cast<Match>().Select(m => int.Parse(m.Groups[1].Value)).ToList();
        CollectionAssert.AreEqual(new[] { ExitCodes.Done, ExitCodes.Failed, ExitCodes.WrongUse, ExitCodes.Refused, ExitCodes.RestartNeeded, ExitCodes.NoService, ExitCodes.Busy, ExitCodes.NeedsElevation, ExitCodes.DoesNotWork }, help);
    }
}
