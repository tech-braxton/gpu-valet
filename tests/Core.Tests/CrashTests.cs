using System;
using System.Collections.Generic;
using System.Linq;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

/// <summary>
/// Stops the engine at every single step: before and after each change, in the middle of an installation, and at every look at
/// the clock. Then starts it again, and looks at what became of the GPU.
/// </summary>
[TestClass]
public class CrashTests
{
    private enum Then { TheServiceRestarts, WindowsRestartsAfterACrash, WindowsRestartsNormally }
    private static readonly Then[] AllThens = (Then[])Enum.GetValues(typeof(Then));

    private static FakeWindows New(SigningRoute route) => new() { TheRoute = route };

    /// <summary>Runs a command up to a step. False if it ended before that.</summary>
    private static bool RunUntil(FakeWindows w, Command command, int step)
    {
        var v = w.Service();
        w.Events.Clear();
        (w.Steps, w.CutAt) = (0, step);
        try { v.Do(command); } catch (PowerCut) { }
        return w.Dead;
    }

    private static void StartAgain(FakeWindows w, Then then) =>
        w.Restart(newWindows: then != Then.TheServiceRestarts, crashed: then == Then.WindowsRestartsAfterACrash);

    private static void Check(FakeWindows w, Then then, string about)
    {
        var wasParked = w.StateText != null && w.Load().State is { Phase: Phase.Parked, KeepParked: true };
        var v = w.Service();
        var s = v.GetStatus();
        about += $", then {then}: {w.Events.FirstOrDefault(e => e.StartsWith("CUT"))}";
        if (wasParked && then != Then.WindowsRestartsAfterACrash)
        {
            Assert.AreEqual(ServiceState.Parked, s.State, about);
            Assert.IsTrue(w.Devs.Values.All(d => d.Running == "WUDFRd" && d.Inf == FakeWindows.OurInf), about);
            Assert.AreEqual(0, w.Trusted.Count, about);
            Assert.IsFalse(w.KeyLeft, about);
            v.Must(Command.BringBack, ServiceState.Normal);
        }
        else Assert.AreEqual(ServiceState.Normal, s.State, about + "\n" + string.Join("\n", w.Lines));
        w.IsClean(about);
    }

    private static int Sweep(Func<FakeWindows> make, Command command, Then then)
    {
        for (var step = 0; ; step++)
        {
            var w = make();
            if (!RunUntil(w, command, step)) return step;
            StartAgain(w, then);
            Check(w, then, $"{command} cut after step {step}");
        }
    }

    [TestMethod]
    [DataRow(SigningRoute.LocalCertificate)]
    [DataRow(SigningRoute.PublicCertificate)]
    public void ParkCutAfterEachStep(SigningRoute route)
    {
        foreach (var then in AllThens) Assert.IsTrue(Sweep(() => New(route), Command.Park, then) > 40);
    }

    [TestMethod]
    [DataRow(SigningRoute.LocalCertificate)]
    [DataRow(SigningRoute.PublicCertificate)]
    public void BringBackCutAfterEachStep(SigningRoute route)
    {
        FakeWindows Parked()
        {
            var w = New(route);
            w.Service().Must(Command.Park, ServiceState.Parked);
            w.Now += 60;
            return w;
        }
        foreach (var then in AllThens) Assert.IsTrue(Sweep(Parked, Command.BringBack, then) > 10);
    }

    [TestMethod]
    public void BringBackTheSlowWayCutAfterEachStep()
    {
        FakeWindows Parked()
        {
            var w = Helpers.Parked();
            w.Now += 60;
            w.OnCall = c => c == "reuse" || c == "remove package" ? new CallResult(CallOutcome.Failed, 5) : null;
            return w;
        }
        foreach (var then in AllThens) Assert.IsTrue(Sweep(Parked, Command.BringBack, then) > 10);
    }

    [TestMethod]
    public void TrialCutAfterEachStep()
    {
        // Watching the parked GPU is hundreds of equal looks at the clock, so only every fifth of those is a case.
        foreach (var then in AllThens)
        {
            var dry = New(SigningRoute.LocalCertificate);
            RunUntil(dry, Command.StartTrial, int.MaxValue);
            var total = dry.Steps;
            Assert.IsTrue(total > 200);
            for (var step = 0; step < total; step++)
            {
                var w = New(SigningRoute.LocalCertificate);
                Assert.IsTrue(RunUntil(w, Command.StartTrial, step));
                if (step % 5 != 0 && w.Events.Last() == "CUT at wait") continue;
                StartAgain(w, then);
                Assert.IsFalse(w.StateText != null && w.State().KeepParked, "a trial never stays parked");
                Check(w, then, $"trial cut after step {step}");
            }
        }
    }

    [TestMethod]
    public void RecoveryItselfCutAfterEachStep()
    {
        // The power goes out while parking, and then again at each step of the recovery.
        var parking = new List<int>();
        for (var step = 0; ; step++)
        {
            var w = New(SigningRoute.LocalCertificate);
            if (!RunUntil(w, Command.Park, step)) break;
            if (w.Events.Last() != "CUT at wait") parking.Add(step);
        }
        var cases = 0;
        foreach (var first in parking)
            for (var second = 0; ; second++)
            {
                var w = New(SigningRoute.LocalCertificate);
                RunUntil(w, Command.Park, first);
                StartAgain(w, Then.WindowsRestartsAfterACrash);
                w.CutAt = second;
                try { w.Service(); } catch (PowerCut) { }
                if (!w.Dead) break;
                StartAgain(w, Then.WindowsRestartsAfterACrash);
                Check(w, Then.WindowsRestartsAfterACrash, $"park cut after step {first}, recovery after step {second}");
                cases++;
            }
        Assert.IsTrue(cases > 200, $"{cases} cases");
    }

    /// <summary>The other permitted end: Windows is stuck, or wants a restart. Correct means: it says so, and a restart helps.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void EachDriverCallStuckOrWantingARestart(bool stuck)
    {
        var outcome = stuck ? CallOutcome.Stuck : CallOutcome.Restart;
        foreach (var command in new[] { Command.Park, Command.BringBack })
            for (var n = 1; ; n++)
            {
                var w = command == Command.Park ? new FakeWindows() : Helpers.Parked();
                var calls = 0;
                w.OnCall = _ => ++calls == n ? new CallResult(outcome) : null;
                var v = w.Service();
                Assert.AreEqual(Refusal.None, v.Do(command));
                if (calls < n) break;
                var about = $"{command}, call {n} ({w.Seen.Last()}) {outcome}";
                var s = v.GetStatus();
                if (outcome == CallOutcome.Stuck)
                {
                    Assert.AreEqual(ServiceState.RestartNeeded, s.State, about);
                    Assert.AreEqual(n, calls, about + ": nothing may follow");
                }
                else Assert.IsTrue(s.State is ServiceState.RestartNeeded or ServiceState.Normal, about + ": " + s.State);
                Assert.AreEqual(0, w.Trusted.Count, about);
                (w.OnCall, w.LockForever) = (null, false);
                w.Restart(newWindows: true);
                Assert.AreEqual(ServiceState.Normal, w.Service().GetStatus().State, about);
                w.IsClean(about);
            }
    }

    [TestMethod]
    public void TheServiceSaysWhatWasCutShort()
    {
        foreach (var (command, kind) in new[] { (Command.Park, OperationKind.Park), (Command.StartTrial, OperationKind.Trial) })
        {
            var w = new FakeWindows();
            var v = w.Service();
            w.Events.Clear();
            w.OnSleep = x => { if (x.IsParked) x.CutAt = 0; };
            try { v.Do(command); } catch (PowerCut) { }
            w.OnSleep = null;
            w.Restart(newWindows: false);
            var s = w.Service().GetStatus();
            Assert.AreEqual(kind, s.LastOperation);
            Assert.AreEqual(Outcome.Interrupted, s.LastOutcome);
        }
    }
}
