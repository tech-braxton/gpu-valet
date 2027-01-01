using System;
using System.Linq;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

[TestClass]
public class TrialTests
{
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
        Assert.AreEqual((true, 3, 0), (s.TrialTurnedOff, s.TrialAsked, s.TrialWoke));
        Assert.IsTrue(w.Now - 1000 < 180, $"took {w.Now - 1000} s");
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
        Ends(TrialVerdict.DoesNotWork, new FakeWindows { SlotDead = true });
        Ends(TrialVerdict.Unclear, new FakeWindows { SlotUnknown = true });
        Ends(TrialVerdict.DoesNotWork, new FakeWindows { CallsWakeParked = true });
        Ends(TrialVerdict.Works, new FakeWindows { GpuBusyAwake = true });      // whatever NVIDIA's driver does
        Ends(TrialVerdict.Works, new FakeWindows { OnCharger = true, Percent = 5 });
        Ends(TrialVerdict.Works, new FakeWindows { HasBattery = false });
    }

    /// <summary>It turned off once, and then something keeps it on for good.</summary>
    [TestMethod]
    public void AParkedGpuThatGetsStuckOnDoesNotPass()
    {
        foreach (var after in new[] { 3.0, 30 })      // while it is watched, and while it is called
        {
            var w = new FakeWindows();
            double off = -1;
            w.OnSleep = x =>
            {
                if (!x.IsParked) { off = -1; return; }
                if (off < 0 && x.PowerState(FakeWindows.Gpu) == 3) off = x.Now;
                if (off >= 0 && x.Now > off + after) x.Devs[FakeWindows.Gpu].Since = x.Now;
            };
            var s = Trial(w);
            Assert.AreEqual((Outcome.Succeeded, TrialVerdict.DoesNotWork), (s.LastOutcome, s.Verdict), string.Join("\n", w.Lines));
            w.IsClean();
        }
    }

    /// <summary>From a Blade 16. After each wake-up the parked driver turns the GPU on once more, so one disturbance is two.</summary>
    [TestMethod]
    public void AParkedGpuThatWakesByItselfGetsAnAnswer()
    {
        void Woken(int every, TrialVerdict want)
        {
            var w = new FakeWindows();
            w.OnSleep = x => { if (x.IsParked && (int)x.Now % every is 0 or 17) x.Devs[FakeWindows.Gpu].Since = x.Now; };
            var s = Trial(w);
            var log = string.Join("\n", w.Lines);
            Assert.AreEqual((Outcome.Succeeded, want), (s.LastOutcome, s.Verdict), log);
            Assert.IsTrue(w.Now - 1000 < 300, $"took {w.Now - 1000} s");
            w.IsClean();
        }
        Woken(90, TrialVerdict.Works);
        Woken(20, TrialVerdict.Unclear);
    }

    /// <summary>Something else woke it at the same moment as the first call. The next ones tell the two apart.</summary>
    [TestMethod]
    public void OneWakeDuringACallIsNotAnAnswer()
    {
        var w = new FakeWindows();
        var calls = 0;
        w.OnSleep = x =>
        {
            var now = x.IsParked ? x.Order.Skip(x.Order.LastIndexOf("install")).Count(o => o == "wake") : 0;
            if (now > calls && now == 1) x.Devs[FakeWindows.Gpu].Since = x.Now;
            calls = now;
        };
        var s = Trial(w);
        Assert.AreEqual((TrialVerdict.Works, 4, 1), (s.Verdict, s.TrialAsked, s.TrialWoke), string.Join("\n", w.Lines));
    }

    /// <summary>The call has to be one that works: the same one turned the GPU on before it was parked.</summary>
    [TestMethod]
    public void TheParkedGpuGetsTheCallThatWokeItBefore()
    {
        var w = new FakeWindows();
        Trial(w);
        Assert.AreEqual("wake", w.Order.First());
        Assert.AreEqual(3, w.Order.Skip(w.Order.LastIndexOf("install")).Count(o => o == "wake"));
    }

    /// <summary>The firmware turns the GPU on when the PC wakes up. That says nothing about parking.</summary>
    [TestMethod]
    public void TheCheckStartsAgainAfterSleep()
    {
        var w = new FakeWindows();
        var slept = 0;
        double parked = -1;
        w.OnSleep = x =>
        {
            if (!x.IsParked) return;
            if (parked < 0) parked = x.Now;
            if (slept == 0 && x.Now > parked + 15 || slept == 1 && x.Now > parked + 5050) { slept++; x.Now += 5000; x.Devs[FakeWindows.Gpu].Since = x.Now; }
        };
        var s = Trial(w);
        Assert.AreEqual(2, slept);
        Assert.AreEqual((Outcome.Succeeded, TrialVerdict.Works, 0), (s.LastOutcome, s.Verdict, s.TrialWoke), string.Join("\n", w.Lines));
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
        Stops(Refusal.NotReady, new FakeWindows { TaskManager = true }, changed: false);
        Stops(Refusal.NotReady, new FakeWindows { Now = 200 }, changed: false);
        Stops(Refusal.RestartNeeded, new FakeWindows { NoWake = true }, changed: false);
        Stops(Refusal.SignatureProblem, new FakeWindows { OnCall = c => c == "install" ? new CallResult(CallOutcome.Failed, 0xE000022F) : null });
        Stops(Refusal.Failed, new FakeWindows { IdleAnswer = 0xC0000010 });
        // Something puts the normal driver back during the trial.
        double since = -1;
        Stops(Refusal.Failed, new FakeWindows { OnSleep = x => { if (!x.IsParked) return; if (since < 0) since = x.Now; if (x.Now - since > 15) x.Devs[FakeWindows.Audio].Running = "HDAudBus"; } });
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
                Assert.IsNull(s.TrialAsked ?? s.TrialWoke, why);
            }
        }
        // It passed before. Then one fails, one is cancelled, and one is cut off, before and after the first change.
        var w = new FakeWindows { TaskManager = true };
        var v = w.Service();
        Assert.AreEqual((TrialVerdict.Works, 3), (v.GetStatus().Verdict, v.GetStatus().TrialAsked!.Value));
        v.Must(Command.StartTrial, ServiceState.Normal);
        NoAnswer(w, v, "failed");

        w = new FakeWindows();
        v = w.Service();
        w.OnSleep = x => { if (x.Now > 1010) v.Do(Command.CancelTrial); };
        v.Must(Command.StartTrial, ServiceState.Normal);
        NoAnswer(w, v, "cancelled");
        w.OnSleep = null;

        foreach (var parked in new[] { false, true })
        {
            w = new FakeWindows();
            v = w.Service();
            w.OnSleep = x => { if (x.IsParked == parked && x.Now > (parked ? 1010 : 1000)) x.CutAt = 0; };
            try { v.Do(Command.StartTrial); } catch (PowerCut) { }
            Assert.IsTrue(w.Dead);
            w.OnSleep = null;
            w.Restart(newWindows: true, crashed: true);
            NoAnswer(w, w.Service(), "cut off");
            w.IsClean();
        }

        // The next one that gets to an answer counts again, and still allows parking.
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
        for (var at = 1000.1; ; at += 1.5)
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
            if (!asked) { Assert.IsTrue(at > 1030, $"the trial ended after {at - 1000} s"); break; }
            Assert.AreEqual(Outcome.Cancelled, s.LastOutcome, $"cancelled at {at}");
        }
    }
}
