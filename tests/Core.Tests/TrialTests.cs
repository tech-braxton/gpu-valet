using System;
using System.Linq;
using System.Threading;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

[TestClass]
public class TrialTests
{
    private static Reading R(double watts, bool? slot = true, double noise = 1, double? share = null) =>
        new() { Watts = watts, SlotSlept = slot, Noise = noise, SlotShare = share ?? (slot == true ? 1 : 0) };

    /// <summary>Each line of the table in SPEC.md, section 6, on both sides of each limit.</summary>
    [TestMethod]
    public void VerdictTable()
    {
        void Is(TrialVerdict want, string why, Reading normal, Reading parked) => Assert.AreEqual(want, Verdicts.Of(normal, parked), why);
        const TrialVerdict works = TrialVerdict.Works, no = TrialVerdict.DoesNotWork, unclear = TrialVerdict.Unclear;

        // Any: slot never slept
        Is(no, "the slot stayed awake", R(6), R(27, slot: false));
        Is(no, "low, but the slot stayed awake", R(6), R(6, slot: false));
        // Any: slot slept less than 90% of the time
        Is(unclear, "89.9%", R(6), R(6, share: 0.899));
        Is(works, "exactly 90%", R(6), R(6, share: 0.9));
        Is(unclear, "Windows does not say", R(6), R(6, slot: null));
        // Normal driver slept, slot at least 90%: extra at most 1.5 W, noise at most 3 W
        Is(works, "extra exactly 1.5", R(6), R(7.5));
        Is(unclear, "extra 1.6", R(6), R(7.6));
        Is(works, "noise exactly 3", R(6, noise: 3), R(6));
        Is(unclear, "noise 3.1", R(6), R(6, noise: 3.1));
        Is(works, "uses less", R(6), R(4));
        Is(works, "measured on a Blade 16", R(4.5), R(4.2, noise: 0.9));
        // extra above 6 W and above 2 x noise
        Is(unclear, "extra exactly 6", R(6), R(12));
        Is(no, "extra 6.25", R(6), R(12.25));
        Is(unclear, "extra exactly 2 x noise", R(6, noise: 4), R(14));
        Is(no, "extra just above 2 x noise", R(6, noise: 4), R(14.25));
        Is(no, "still the first kind with the normal slot at exactly 90%", R(6, share: 0.9), R(20));
        // Normal driver did not sleep like that: saved at least 5 W and above 2 x noise
        Is(works, "saved exactly 5", R(25, slot: false), R(20));
        Is(unclear, "saved 4.75", R(25, slot: false), R(20.25));
        Is(unclear, "saved exactly 2 x noise", R(25, slot: false, noise: 5), R(15));
        Is(works, "saved just above 2 x noise", R(25, slot: false, noise: 5), R(14.75));
        Is(works, "the GPU slept, but its slot only 89%", R(20, share: 0.89), R(8));
        // saved below 2 W, noise at most 2 W
        Is(no, "saved 1.75, noise exactly 2", R(25, slot: false, noise: 2), R(23.25));
        Is(unclear, "saved exactly 2", R(25, slot: false), R(23));
        Is(unclear, "saved nothing, noise 2.1", R(25, slot: false, noise: 2.1), R(25));
        Is(no, "uses more", R(25, slot: false), R(30));
        // Anything else
        Is(unclear, "saved 3", R(12, slot: false), R(9));
    }

    private static Status Trial(FakeWindows w, ServiceState end = ServiceState.Normal)
    {
        (w.TrialText, w.Saved) = (null, null);
        var s = w.Service().Must(Command.StartTrial, end);
        Assert.AreEqual(OperationKind.Trial, s.LastOperation);
        Assert.IsFalse(w.Awake, "the PC may sleep again");
        return s;
    }

    [TestMethod]
    public void TrialThatWorks()
    {
        var w = new FakeWindows();
        var s = Trial(w);
        Assert.AreEqual((Outcome.Succeeded, TrialVerdict.Works, true), (s.LastOutcome, s.Verdict, s.TrialPassed));
        Assert.AreEqual(6, s.TrialNormalWatts!.Value, 0.5);
        Assert.AreEqual(5, s.TrialParkedWatts!.Value, 0.5);
        Assert.IsTrue(w.Now - 1000 < 540, $"took {w.Now - 1000} s");
        w.IsClean();
        w.Service().Must(Command.Park, ServiceState.Parked);
    }

    [TestMethod]
    public void TrialResults()
    {
        void Ends(TrialVerdict verdict, FakeWindows w)
        {
            var s = Trial(w);
            Assert.AreEqual((Outcome.Succeeded, verdict, verdict == TrialVerdict.Works), (s.LastOutcome, s.Verdict, s.TrialPassed), string.Join("\n", w.Lines));
            Assert.AreEqual(verdict, w.Saved!.Verdict);
            w.IsClean();
        }
        Ends(TrialVerdict.DoesNotWork, new FakeWindows { SlotDead = true, ParkedWatts = 27 });
        Ends(TrialVerdict.DoesNotWork, new FakeWindows { ParkedWatts = 25 });
        Ends(TrialVerdict.Unclear, new FakeWindows { ParkedWatts = 10 });
        Ends(TrialVerdict.Unclear, new FakeWindows { SlotUnknown = true });
        Ends(TrialVerdict.Works, new FakeWindows { GpuBusyAwake = true, NormalWatts = 25, ParkedWatts = 7 });
        Ends(TrialVerdict.DoesNotWork, new FakeWindows { GpuBusyAwake = true, NormalWatts = 25, ParkedWatts = 24.5 });
    }

    [TestMethod]
    public void SomethingThatKeepsWakingTheGpuIsMeasuredAsItIs()
    {
        var w = new FakeWindows { NormalWatts = 15, ParkedWatts = 6 };
        w.OnSleep = x => x.GpuBusyAwake = !x.IsParked && (int)x.Now % 20 == 0;
        var s = Trial(w);
        Assert.AreEqual(TrialVerdict.Works, s.Verdict);
        Assert.IsTrue(w.Lines.Any(l => l.StartsWith("Normal driver:") && l.Contains("the GPU woke up")));
    }

    /// <summary>A Blade 16: something woke the GPU now and then, yet it slept nearly all the time. Parking cannot save 5 W there.</summary>
    [TestMethod]
    public void AGpuThatWakesNowAndThenIsStillAFairComparison()
    {
        var w = new FakeWindows { NormalWatts = 4.5, ParkedWatts = 4.2 };
        w.OnSleep = x => x.GpuBusyAwake = !x.IsParked && (int)x.Now % 20 == 0;
        var s = Trial(w);
        Assert.IsTrue(w.Lines.Any(l => l.StartsWith("Normal driver:") && l.Contains("the GPU woke up")));
        Assert.AreEqual((TrialVerdict.Works, true), (s.Verdict, s.TrialPassed), string.Join("\n", w.Lines));
    }

    /// <summary>Also from a Blade 16. After each wake-up the parked driver turns the GPU on once more, so one disturbance is two.</summary>
    [TestMethod]
    public void AParkedGpuThatIsWokenGetsAnAnswer()
    {
        void Woken(int every, TrialVerdict want)
        {
            var w = new FakeWindows { NormalWatts = 3.8, ParkedWatts = 4.2 };
            w.OnSleep = x => { if (x.IsParked && (int)x.Now % every is 0 or 17) x.Devs[FakeWindows.Gpu].Since = x.Now; };
            var s = Trial(w);
            var log = string.Join("\n", w.Lines);
            Assert.AreEqual((Outcome.Succeeded, want), (s.LastOutcome, s.Verdict), log);
            Assert.IsTrue(w.Lines.Any(l => l.StartsWith("Parked:") && l.Contains("the GPU woke up")), log);
            Assert.IsTrue(w.Now - 1000 < 540, $"took {w.Now - 1000} s");
            w.IsClean();
        }
        Woken(90, TrialVerdict.Works);
        Woken(20, TrialVerdict.Unclear);
    }

    /// <summary>Some batteries give a new value only once a minute.</summary>
    [TestMethod]
    public void ABatteryThatReportsSeldomIsEnough()
    {
        foreach (var every in new[] { 20, 64, 90 })
            for (var start = 1000; start < 1000 + every; start += 7)      // the trial can begin anywhere between two reports
            {
                var w = new FakeWindows { Now = start, NormalWatts = 4.5, ParkedWatts = 4.2, ReportEvery = every };
                var s = Trial(w);
                Assert.AreEqual((Outcome.Succeeded, TrialVerdict.Works), (s.LastOutcome, s.Verdict), $"every {every} s, start {start}\n" + string.Join("\n", w.Lines));
                Assert.IsTrue(w.Now - start < (every > 64 ? 660 : 540), $"every {every} s took {w.Now - start} s");
            }
    }

    /// <summary>Somebody still uses the laptop at first. That makes the reading uneven, so it waits for a calmer stretch.</summary>
    [TestMethod]
    public void AnUnevenReadingWaitsForACalmerStretch()
    {
        var w = new FakeWindows { NormalWatts = 14, ParkedWatts = 4.2, ReportEvery = 64 };
        w.OnSleep = x => x.NormalWatts = x.Now < 1100 ? 14 : 4.5;
        var s = Trial(w);
        Assert.AreEqual((Outcome.Succeeded, TrialVerdict.Works), (s.LastOutcome, s.Verdict), string.Join("\n", w.Lines));
        Assert.AreEqual(4.5, s.TrialNormalWatts!.Value, 1, "a stretch with halves up to 2 W apart may hold a little of the busy time, but not most of it");

        // Power use that keeps rising never gets calm. It ends in time, and the reading says how uneven it was.
        w = new FakeWindows { ReportEvery = 64 };
        w.OnSleep = x => x.NormalWatts = 4 + (x.Now - 1000) * 0.08;
        var r = new Measurement(w.World()).Run("test", Card.Find(w)!, true, CancellationToken.None);
        Assert.IsTrue(r.Noise > 3, $"{r.Noise} W: too much to pass");
        Assert.IsTrue(w.Now - 1000 < 340, $"took {w.Now - 1000} s");
    }

    /// <summary>It falls asleep only after the trial stopped waiting for that. The time before must not count as its sleep.</summary>
    [TestMethod]
    public void AGpuThatFallsAsleepLateIsMeasuredAsleep()
    {
        var w = new FakeWindows { NormalWatts = 6, ParkedWatts = 5, GpuBusyAwake = true };
        w.OnSleep = x => x.GpuBusyAwake = !x.IsParked && x.Now < 1090;
        var s = Trial(w);
        Assert.AreEqual((Outcome.Succeeded, TrialVerdict.Works), (s.LastOutcome, s.Verdict), string.Join("\n", w.Lines));
    }

    /// <summary>SPEC.md: without a quiet stretch it is the one in which the slot slept most, and not the calmest one.</summary>
    [TestMethod]
    public void AnEvenStretchWithoutSleepDoesNotBeatAnUnevenOneWithSleep()
    {
        var w = new FakeWindows();
        w.OnSleep = x =>
        {
            x.GpuBusyAwake = x.Now < 1140 || (int)x.Now % 20 < 3;
            x.NormalWatts = x.Now < 1140 ? 6 : (int)(x.Now / 60) % 2 == 0 ? 14 : 4;
        };
        var r = new Measurement(w.World()).Run("test", Card.Find(w)!, true, CancellationToken.None);
        Assert.IsTrue(r.SlotShare > 0.4, $"{r.SlotShare:P0}");
    }

    [TestMethod]
    public void TrialThatStopsEarlyGivesNoAnswer()
    {
        void Stops(Refusal why, FakeWindows w, bool changed = true)
        {
            var s = Trial(w);
            Assert.AreEqual((Outcome.Failed, why, TrialVerdict.NoAnswer, false), (s.LastOutcome, s.LastRefusal, s.Verdict, s.TrialPassed));
            Assert.AreEqual((TrialVerdict.NoAnswer, false), (w.Service().GetStatus().Verdict == TrialVerdict.None ? TrialVerdict.NoAnswer : w.Service().GetStatus().Verdict, w.Service().GetStatus().TrialPassed));
            if (!changed) Assert.AreEqual(0, w.Events.Count);
            w.IsClean();
        }
        Stops(Refusal.NotReady, new FakeWindows { OnSleep = x => x.OnCharger = x.IsParked });
        Stops(Refusal.NotReady, new FakeWindows { OnSleep = x => x.OnCharger = x.Now > 1030 }, changed: false);
        Stops(Refusal.NotReady, new FakeWindows { OnCharger = true }, changed: false);
        Stops(Refusal.NotReady, new FakeWindows { Now = 200 }, changed: false);
        Stops(Refusal.RestartNeeded, new FakeWindows { NoWake = true }, changed: false);
        Stops(Refusal.SignatureProblem, new FakeWindows { OnCall = c => c == "install" ? new CallResult(CallOutcome.Failed, 0xE000022F) : null });
        Stops(Refusal.Failed, new FakeWindows { IdleAnswer = 0xC0000010 });
        // Something puts the normal driver back during the measurement.
        double since = -1;
        Stops(Refusal.Failed, new FakeWindows { OnSleep = x => { if (!x.IsParked) return; if (since < 0) since = x.Now; if (x.Now - since > 60) x.Devs[FakeWindows.Audio].Running = "HDAudBus"; } });
    }

    /// <summary>The verdict belongs to the last trial. Whether one ever passed is another question.</summary>
    [TestMethod]
    public void AnOlderResultIsNotShownAsThatOfTheLastTrial()
    {
        void NoAnswer(FakeWindows w, Valet v, string why)
        {
            foreach (var s in new[] { v.GetStatus(), w.Service().GetStatus() })      // also after the service was restarted
            {
                Assert.AreEqual((TrialVerdict.NoAnswer, true), (s.Verdict, s.TrialPassed), why);
                Assert.IsNull(s.TrialNormalWatts ?? s.TrialParkedWatts, why);
            }
        }
        // It passed before. Then one fails, one is cancelled, and one is cut off, before and after the first change.
        var w = new FakeWindows { OnCharger = true };
        var v = w.Service();
        Assert.AreEqual((TrialVerdict.Works, 6.0), (v.GetStatus().Verdict, v.GetStatus().TrialNormalWatts!.Value));
        v.Must(Command.StartTrial, ServiceState.Normal);
        NoAnswer(w, v, "failed");

        w = new FakeWindows();
        v = w.Service();
        w.OnSleep = x => { if (x.Now > 1050) v.Do(Command.CancelTrial); };
        v.Must(Command.StartTrial, ServiceState.Normal);
        NoAnswer(w, v, "cancelled");
        w.OnSleep = null;

        foreach (var parked in new[] { false, true })
        {
            w = new FakeWindows();
            v = w.Service();
            w.OnSleep = x => { if (x.IsParked == parked && x.Now > 1050) x.CutAt = 0; };
            try { v.Do(Command.StartTrial); } catch (PowerCut) { }
            Assert.IsTrue(w.Dead);
            w.OnSleep = null;
            w.Restart(newWindows: true, crashed: true);
            NoAnswer(w, w.Service(), "cut off");
            w.IsClean();
        }

        // The next one that measures counts again, and still allows parking.
        w.Now = 1000;
        v = w.Service();
        Assert.AreEqual(TrialVerdict.Works, v.Must(Command.StartTrial, ServiceState.Normal).Verdict);
        v.Must(Command.Park, ServiceState.Parked);
    }

    [TestMethod]
    public void TrialThatNeedsARestartStillCounts()
    {
        var w = new FakeWindows { OnCall = c => c == "remove package" ? new CallResult(CallOutcome.Restart, 3010) : null };
        w.OnSleep = x => { };
        var s = Trial(w, ServiceState.RestartNeeded);
        Assert.AreEqual((Outcome.RestartNeeded, TrialVerdict.Works), (s.LastOutcome, s.Verdict));
        w.OnCall = null;
        w.Restart(newWindows: true);
        s = w.Service().GetStatus();
        Assert.AreEqual((ServiceState.Normal, true), (s.State, s.TrialPassed));
        w.IsClean();
    }

    [TestMethod]
    public void CancellingAtAnyTimeBringsTheGpuBack()
    {
        for (var at = 1001.0; ; at += 7)
        {
            var w = new FakeWindows();
            Valet? v = null;
            var asked = false;
            w.OnSleep = x =>
            {
                if (asked || x.Now < at || v == null) return;
                asked = true;
                Assert.AreEqual(ServiceState.Trial, v.GetStatus().State);
                Assert.AreEqual(Refusal.Busy, v.Do(Command.Park));
                Assert.AreEqual(Refusal.None, v.Do(Command.CancelTrial));
            };
            v = w.Service();
            Assert.AreEqual(Refusal.None, v.Do(Command.StartTrial));
            var s = v.GetStatus();
            Assert.AreEqual(ServiceState.Normal, s.State);
            w.IsClean($"cancelled at {at}");
            if (!asked) { Assert.IsTrue(at > 1150, $"the trial ended after {at - 1000} s"); break; }
            Assert.AreEqual(Outcome.Cancelled, s.LastOutcome, $"cancelled at {at}");
        }
    }

    [TestMethod]
    public void AMeasurementStartsAgainAfterSleep()
    {
        var w = new FakeWindows();
        var slept = false;
        w.OnSleep = x => { if (!slept && x.Now > 1040) { slept = true; x.Now += 5000; } };
        var card = Card.Find(w)!;
        var r = new Measurement(w.World()).Run("test", card, true, CancellationToken.None);
        Assert.IsTrue(slept);
        Assert.AreEqual(6, r.Watts, 0.5, "the hours asleep do not count");
    }

    [TestMethod]
    public void AMeasurementGivesUp()
    {
        var w = new FakeWindows { NormalWatts = 0 };      // the battery never moves
        Assert.ThrowsException<Refused>(() => new Measurement(w.World()).Run("test", Card.Find(w)!, false, CancellationToken.None));
        Assert.IsTrue(w.Now - 1000 < 340);
    }
}
