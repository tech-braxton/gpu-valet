using System;
using System.Linq;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

/// <summary>The safety rules of SPEC.md, section 6. The number in a name is the number of the rule.</summary>
[TestClass]
public class RuleTests
{
    // ---------------------------------------------------------------- order

    [TestMethod]
    public void Rule01_StateIsSavedAndRecoveryArmedBeforeTheFirstChange()
    {
        var w = new FakeWindows();
        w.Service().Must(Command.Park, ServiceState.Parked);
        Assert.AreEqual("state Parking", w.Events[0]);

        w = new FakeWindows { Armed = false };
        w.Service().Must(Command.Park, ServiceState.Normal);
        Assert.AreEqual("", string.Join(",", w.Events), "nothing may change without recovery");
        w.IsClean();
    }

    /// <summary>It would count as lost as soon as it is read, and with it the way back.</summary>
    [TestMethod]
    public void Rule01_NothingChangesIfTheStateCouldNotBeReadBack()
    {
        var w = new FakeWindows();
        var audio = w.Devs[FakeWindows.Audio];
        audio.Service = audio.Running = audio.OwnService = "not a service name";
        Assert.AreEqual(Outcome.Failed, w.Service().Must(Command.Park, ServiceState.Normal).LastOutcome);
        Assert.AreEqual("", string.Join(",", w.Events));
        w.IsClean();
    }

    [TestMethod]
    public void Rule01_NothingChangesIfTheStateCannotBeSaved()
    {
        var w = new FakeWindows { StateWriteFails = true };
        var s = w.Service().Must(Command.Park, ServiceState.Normal);
        Assert.AreEqual(Outcome.Failed, s.LastOutcome);
        Assert.AreEqual("", string.Join(",", w.Events));
        w.IsClean();
    }

    [TestMethod]
    public void Rule02_TheGpuIsAwakeRightBeforeEachSwap()
    {
        var w = new FakeWindows();
        w.AddDevice(FakeWindows.Usb, "0C03", "NVIDIA USB-C controller", "usbxhci.inf", "USBXHCI");
        w.Service().Must(Command.Park, ServiceState.Parked);
        var swaps = w.Events.Where(e => e.StartsWith("park ")).ToList();
        Assert.AreEqual("park 0403 gpu D0,park 0C03 gpu D0,park 0300 gpu D0", string.Join(",", swaps));
        // The first one is from before anything is changed.
        Assert.AreEqual("wake,wake,install,wake,install,wake,install", string.Join(",", w.Order), "each swap has its own, right before it");
    }

    /// <summary>nvidia-smi takes longer than the GPU stays on: it was seen on, but by now it sleeps again.</summary>
    [TestMethod]
    public void Rule02_HavingBeenAwakeIsNotEnough()
    {
        var w = new FakeWindows { SmiSeconds = 2 };
        w.Service().Must(Command.Park, ServiceState.Normal);
        Assert.AreEqual("", string.Join(",", w.Events), "no swap while the GPU sleeps");
    }

    [TestMethod]
    public void Rule02_AGpuThatDoesNotWakeIsNotSwapped()
    {
        var w = new FakeWindows { NoWake = true };
        var s = w.Service().Must(Command.Park, ServiceState.Normal);
        Assert.AreEqual(Refusal.RestartNeeded, s.LastRefusal);
        Assert.AreEqual("", string.Join(",", w.Events));
        w = new FakeWindows { SmiHangs = true };
        Assert.AreEqual(Refusal.RestartNeeded, w.Service().Must(Command.Park, ServiceState.Normal).LastRefusal);
        w.IsClean();
    }

    [TestMethod]
    public void Rule03_ParkingSwapsTheGpuLastAndBringingBackDoesItFirst()
    {
        var w = new FakeWindows();
        var v = w.Service();
        v.Must(Command.Park, ServiceState.Parked);
        Assert.IsTrue(w.Events.At("park 0403") < w.Events.At("park 0300"));
        w.Events.Clear();
        v.Must(Command.BringBack, ServiceState.Normal);
        Assert.IsTrue(w.Events.At("restore 0300") < w.Events.At("restore 0403"));
        w.IsClean();
    }

    [TestMethod]
    public void Rule04_OurPowerSettingIsGoneBeforeTheOriginalDriverStarts()
    {
        var w = Helpers.Parked();
        Assert.IsTrue(w.Devs[FakeWindows.Gpu].D3cold.Count > 0, "the test needs a setting");
        w.Service().Must(Command.BringBack, ServiceState.Normal);
        w.Events.At("restore 0300");
        Assert.IsFalse(w.Events.Any(e => e.Contains("WITH OUR POWER SETTING")), string.Join(",", w.Events));
    }

    [TestMethod]
    public void Rule04_ItIsNotCalledRestoredWhileOurPowerSettingIsLeft()
    {
        var w = Helpers.Parked();
        w.PowerSettingStays = true;
        Assert.AreEqual(ExitCodes.Failed, Recovery.Run(w.World(), w));
        Assert.IsFalse(w.IsParked, "the GPU comes back all the same");
        Assert.IsNotNull(w.StateText);
        w.PowerSettingStays = false;
        Assert.AreEqual(ExitCodes.Done, Recovery.Run(w.World(), w));
        w.IsClean();
    }

    [TestMethod]
    public void Rule04_ASettingThatWasThereBeforeStays()
    {
        var w = new FakeWindows();
        var own = DeviceIds.ParametersKey(FakeWindows.Gpu) + @"\Own";
        w.Devs[FakeWindows.Gpu].D3cold.Add(own);
        var v = w.Service();
        v.Must(Command.Park, ServiceState.Parked);
        v.Must(Command.BringBack, ServiceState.Normal);
        Assert.AreEqual(own, string.Join(",", w.Devs[FakeWindows.Gpu].D3cold));
    }

    /// <summary>Our INF turns the deepest sleep on. A laptop on which it had been turned off may not wake up from it.</summary>
    [TestMethod]
    public void Rule04_ASettingThatWasOffIsOffAgain()
    {
        var w = new FakeWindows();
        var gpu = w.Devs[FakeWindows.Gpu];
        var key = FakeWindows.D3coldKey(FakeWindows.Gpu);
        gpu.D3cold.Add(key);
        gpu.D3coldOff.Add(key);
        var v = w.Service();
        v.Must(Command.Park, ServiceState.Parked);
        Assert.AreEqual(0, gpu.D3coldOff.Count, "the test needs an INF that turns it on");
        v.Must(Command.BringBack, ServiceState.Normal);
        CollectionAssert.AreEqual(new[] { key }, gpu.D3coldOff.ToArray());
        w.Devs[FakeWindows.Gpu].D3cold.Clear();
        w.IsClean();
    }

    [TestMethod]
    public void Rule05_OurPackageIsRemovedWhenTheGpuIsNotParked()
    {
        var w = Helpers.Parked();
        w.Service().Must(Command.BringBack, ServiceState.Normal);
        Assert.IsFalse(w.Store.Contains(FakeWindows.OurInf));

        // Also after parking that failed half-way, and by force if Windows refuses at first.
        w = new FakeWindows { SlotDead = true, OnCall = c => c == "remove package" ? new CallResult(CallOutcome.Failed, 5) : null };
        w.Service().Must(Command.Park, ServiceState.Normal);
        CollectionAssert.Contains(w.Seen, "remove by force");
        w.IsClean();
    }

    // ---------------------------------------------------------------- truth

    [TestMethod]
    public void Rule06_TheDriverThatReallyRunsCounts()
    {
        // Bringing back: configured again, but Windows could not restart the device.
        var w = Helpers.Parked();
        w.Devs[FakeWindows.Audio].CannotRestart = true;
        var s = w.Service().Must(Command.BringBack, ServiceState.RestartNeeded);
        Assert.AreEqual(Outcome.Failed, s.LastOutcome);
        Assert.IsNotNull(w.StateText);
        w.Restart(newWindows: true);
        Assert.AreEqual(ServiceState.Normal, w.Service().GetStatus().State);
        w.IsClean();

        // Parked: the same INF, but another driver running on it.
        w = Helpers.Parked();
        var v = w.Service();
        w.Devs[FakeWindows.Gpu].Running = "nvlddmkm";
        v.Poll();
        Assert.AreEqual(ServiceState.Replaced, v.GetStatus().State);
    }

    /// <summary>Not our driver, and not the one that is configured either.</summary>
    [TestMethod]
    [DataRow("BasicDisplay")]
    [DataRow("")]
    public void Rule06_BackMeansThatTheConfiguredDriverRuns(string running)
    {
        var w = Helpers.Parked();
        var gpu = w.Devs[FakeWindows.Gpu];
        (gpu.CannotRestart, gpu.Running) = (true, running);
        w.Service().Must(Command.BringBack, ServiceState.RestartNeeded);
        Assert.AreEqual("nvlddmkm", gpu.Service, "configured it is");
        Assert.IsNotNull(w.StateText);
        w.Restart(newWindows: true);
        Assert.AreEqual(ServiceState.Normal, w.Service().GetStatus().State);
        w.IsClean();
    }

    [TestMethod]
    public void Rule07_ADeviceThatDidNotTakeOurPackageEndsInBringBack()
    {
        var w = new FakeWindows();
        w.OnCall = c => c == "install" ? new CallResult(CallOutcome.Done) : null;      // says it worked, but nothing changed
        var s = w.Service().Must(Command.Park, ServiceState.Normal);
        Assert.AreEqual(Outcome.Failed, s.LastOutcome);
        Assert.AreEqual(1, w.Seen.Count(c => c == "install"), "it stops at that device");
        w.IsClean();
    }

    /// <summary>Configured for our package, but the old driver goes on: Windows could not restart the device.</summary>
    [TestMethod]
    public void Rule06_AlsoWhileParkingItIsWhatRunsThatCounts()
    {
        var w = new FakeWindows();
        w.OnCall = c =>
        {
            if (c != "install") return null;
            w.Store.Add(FakeWindows.OurInf);
            (w.Devs[FakeWindows.Audio].Inf, w.Devs[FakeWindows.Audio].Service) = (FakeWindows.OurInf, "WUDFRd");
            return new CallResult(CallOutcome.Done);
        };
        Assert.AreEqual(Outcome.Failed, w.Service().Must(Command.Park, ServiceState.Normal).LastOutcome);
        Assert.AreEqual(1, w.Seen.Count(c => c == "install"), "it stops at that device");
        w.IsClean();
    }

    [TestMethod]
    public void Rule08_AStuckStepIsNotTriedAgain()
    {
        foreach (var call in new[] { "install", "reuse", "remove package", "rescan" })
        {
            var w = call == "install" ? new FakeWindows() : Helpers.Parked();
            if (call == "rescan") w.OnCall = c => c == "reuse" || c == "remove package" ? new CallResult(CallOutcome.Done) : c == call ? new CallResult(CallOutcome.Stuck) : null;
            else w.OnCall = c => c == call ? new CallResult(CallOutcome.Stuck) : null;
            var v = w.Service();
            var s = v.Must(call == "install" ? Command.Park : Command.BringBack, ServiceState.RestartNeeded);
            Assert.AreEqual(Outcome.RestartNeeded, s.LastOutcome, call);
            Assert.AreEqual(call, w.Seen.Last(), "nothing may follow a stuck call");
            Assert.AreEqual(0, w.Trusted.Count, call);
            Assert.IsTrue(w.LockForever, "nobody else may touch the GPU either");
            foreach (var c in new[] { Command.Park, Command.BringBack, Command.StartTrial, Command.PauseForUpdate }) Assert.AreEqual(Refusal.RestartNeeded, v.Do(c));

            // The service is restarted, but Windows is not: still nothing.
            w.LockForever = false;
            w.Restart(newWindows: false);
            w.Seen.Clear();
            Assert.AreEqual(ServiceState.RestartNeeded, w.Service().GetStatus().State, call);
            Assert.AreEqual(0, w.Seen.Count, call);

            // After a real restart it is tried again.
            w.OnCall = null;
            w.Restart(newWindows: true);
            Assert.AreEqual(ServiceState.Normal, w.Service().GetStatus().State, call);
            w.IsClean(call);
        }
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("{ broken")]
    public void Rule08_AlsoWithoutTheSavedState(string? text)
    {
        var w = Helpers.Parked();
        w.StateText = text;
        w.OnCall = c => c == "remove package" ? new CallResult(CallOutcome.Stuck) : null;
        for (var again = 0; again < 2; again++) Assert.AreEqual(ExitCodes.RestartNeeded, Recovery.Run(w.World(), w));
        Assert.AreEqual(ServiceState.RestartNeeded, w.Service().GetStatus().State);
        Assert.AreEqual(1, w.Seen.Count(c => c == "remove package"), "it is not tried again in this start of Windows");

        w.OnCall = null;
        w.Restart(newWindows: true);
        Assert.AreEqual(ServiceState.Normal, w.Service().GetStatus().State);
        Assert.IsFalse(w.IsParked);
    }

    [TestMethod]
    public void Rule08_AShutdownWithFastStartupDoesNotCountAsARestart()
    {
        var w = Helpers.Parked();
        w.OnCall = c => c == "reuse" ? new CallResult(CallOutcome.Stuck) : null;
        var v = w.Service();
        v.Must(Command.BringBack, ServiceState.RestartNeeded);
        w.Seen.Clear();
        w.Now += 8 * 3600;      // the kernel, and with it the boot ID, stays the same. The service hears of a resume
        v.Resumed();
        Assert.AreEqual(ServiceState.RestartNeeded, v.GetStatus().State);
        Assert.AreEqual(Refusal.RestartNeeded, v.Do(Command.BringBack));
        Assert.AreEqual(0, w.Seen.Count);
        // valetctl recover works on the same state, and holds back as well.
        Assert.ThrowsException<StuckException>(() => new Engine(w.World()).BringBack(ServiceState.BringingBack, new Progress()));
        Assert.AreEqual(0, w.Seen.Count);
    }

    [TestMethod]
    public void Rule08_ACallThatNeverReturnsIsLeftAlone()
    {
        using var never = new System.Threading.ManualResetEventSlim();
        Assert.AreEqual(CallOutcome.Stuck, Windows.WindowsDrivers.InTime(() => { never.Wait(); return new CallResult(CallOutcome.Done); }, 50).Outcome);
        never.Set();
        Assert.AreEqual(CallOutcome.Done, Windows.WindowsDrivers.InTime(() => new CallResult(CallOutcome.Done), 5000).Outcome);
        Assert.AreEqual(180, Limits.StuckSeconds);
    }

    [TestMethod]
    public void Rule09_AfterSleepAWaitStartsAgain()
    {
        // The PC sleeps for an hour, 40 seconds into the wait for the power-off. The firmware wakes the GPU, which needs 30 more seconds.
        var w = new FakeWindows { SlotDead = true };
        double parkedAt = -1, slept = -1;
        w.OnSleep = x =>
        {
            if (!x.IsParked) return;
            if (parkedAt < 0) parkedAt = x.Now;
            if (slept < 0 && x.Now - parkedAt > 40) { x.Now += 3600; slept = x.Now; }
            if (slept > 0 && x.Now - slept > 30) x.SlotDead = false;
        };
        w.Service().Must(Command.Park, ServiceState.Parked);
        Assert.IsTrue(slept > 0);
    }

    [TestMethod]
    public void Rule09_AWaitForTheGpuToWakeStartsAgainAfterThePcSlept()
    {
        var w = new FakeWindows();
        double slept = -1;
        w.OnSleep = x =>
        {
            if (slept < 0 && x.Order.Count == 1) { x.SmiHangs = true; x.Now += 1000; slept = x.Now; }      // while nvidia-smi is at work
            if (slept > 0 && x.Now - slept > 1) x.SmiHangs = false;
        };
        w.Service().Must(Command.Park, ServiceState.Parked);
        Assert.IsTrue(slept > 0);
    }

    /// <summary>The first driver started within the 5 minutes in which it keeps its device on, and the wait began after them.</summary>
    [TestMethod]
    public void Rule10_ASwapThatBeganJustAfterAStartCountsAsOne()
    {
        var w = new FakeWindows { Now = 300, SlotDead = true };
        w.OnCall = c => { if (c == "install") w.Now += 20; return null; };
        var v = w.Service();
        v.Must(Command.Park, ServiceState.Parked);
        Assert.IsTrue(w.Now > Limits.JustStartedSeconds);
        Assert.AreEqual(ParkedDetail.TurningOff, v.GetStatus().Parked);
    }

    [TestMethod]
    public void Rule10_JustAfterAStartAGpuThatStaysOnIsNoFailure()
    {
        var w = new FakeWindows { Now = 60 };
        var v = w.Service();
        v.Must(Command.Park, ServiceState.Parked);
        Assert.AreEqual(ParkedDetail.TurningOff, v.GetStatus().Parked);
        Assert.IsTrue(w.Now < 330);
        w.Now = 449;
        w.SlotDead = true;
        v.Poll();
        Assert.AreEqual(ParkedDetail.TurningOff, v.GetStatus().Parked);
        w.Now = 460;
        v.Poll();
        Assert.AreEqual(ParkedDetail.Unknown, v.GetStatus().Parked, "after that it has to be off");
        w.SlotDead = false;
        v.Poll();
        Assert.AreEqual(ParkedDetail.Off, v.GetStatus().Parked);
        Assert.AreEqual(1, w.Lines.Count(l => l.Contains("the parked GPU and its slot asleep")), "the log says when");

        // Later the same thing is a failure.
        w = new FakeWindows { Now = 331, SlotDead = true };
        Assert.AreEqual(Outcome.Failed, w.Service().Must(Command.Park, ServiceState.Normal).LastOutcome);
        w.IsClean();
    }

    // ---------------------------------------------------------------- recovery

    [TestMethod]
    public void Rule11_ItDoesNotStayParkedWithoutAWayBack()
    {
        // The service was switched off, or NVIDIA's package was removed, while parking was under way.
        foreach (var lose in new Action<FakeWindows>[] { x => x.Armed = false, x => x.Store.Remove(FakeWindows.AudioInf) })
        {
            var w = new FakeWindows();
            w.OnSleep = x => { if (x.IsParked) lose(x); };
            var v = w.Service();
            Assert.AreEqual(Refusal.None, v.Do(Command.Park));
            Assert.AreNotEqual(ServiceState.Parked, v.GetStatus().State);
            Assert.AreNotEqual("WUDFRd", w.Devs[FakeWindows.Gpu].Running);
        }
    }

    [TestMethod]
    public void Rule09_AWaitStartsAgainAfterThePcSlept()
    {
        var w = new FakeWindows();
        var slept = false;
        w.OnSleep = x => { if (!slept) { slept = true; x.Now += 1000; } };
        var ready = w.Now + 1000 + 20;
        Assert.IsTrue(Wait.Until(w, 30, () => w.Now >= ready), "20 s after waking up is within 30 s");
        Assert.IsFalse(Wait.Until(w, 30, () => false));
    }

    /// <summary>Also one that nobody thought of, when one device is swapped already.</summary>
    [TestMethod]
    [DataRow(Command.Park)]
    [DataRow(Command.StartTrial)]
    public void Rule12_AnUnexpectedErrorEndsInBringBackAsWell(Command command)
    {
        var w = new FakeWindows();
        var installs = 0;
        w.OnCall = c => c == "install" && ++installs == 2 ? throw new InvalidOperationException("a driver call failed") : null;
        Assert.AreEqual(Outcome.Failed, w.Service().Must(command, ServiceState.Normal).LastOutcome);
        Assert.AreEqual(2, installs);
        w.IsClean();
    }

    [TestMethod]
    public void Rule12_EveryFailureWhileParkingEndsInBringBack()
    {
        foreach (var point in new[] { Points.StateSaved, Points.KeyMade, Points.TrustAdded, Points.FirstSwapped, Points.AllSwapped, Points.TrustRemoved, Points.Parked })
        {
            var w = new FakeWindows { FailAt = point };
            var s = w.Service().Must(Command.Park, ServiceState.Normal);
            Assert.AreEqual(Outcome.Failed, s.LastOutcome, point);
            Assert.AreEqual(OperationKind.Park, s.LastOperation, point);
            w.IsClean(point);
        }
        foreach (var (answer, why) in new[]
        {
            (new CallResult(CallOutcome.Failed, 0xE0000242), Refusal.SignatureProblem), (new CallResult(CallOutcome.Failed, 5), Refusal.Failed),
            (new CallResult(CallOutcome.Restart), Refusal.GpuInUse),
        })
        {
            var w = new FakeWindows { OnCall = c => c == "install" ? answer : null };
            Assert.AreEqual(why, w.Service().Must(Command.Park, ServiceState.Normal).LastRefusal);
            w.IsClean(why.ToString());
        }
        foreach (var refuse in new Action<FakeWindows>[] { x => x.IdleAnswer = 0xC0000001, x => x.SlotDead = true, x => x.SlotUnknown = true })
        {
            var w = new FakeWindows();
            refuse(w);
            Assert.AreEqual(Outcome.Failed, w.Service().Must(Command.Park, ServiceState.Normal).LastOutcome);
            w.IsClean();
        }
    }

    [TestMethod]
    public void Rule13_BringBackCanRunAnyTimeAndTwice()
    {
        var w = new FakeWindows();
        var engine = new Engine(w.World());
        Assert.AreEqual(BackResult.Nothing, engine.BringBack(ServiceState.BringingBack, new Progress()));
        w.IsClean();
        w = Helpers.Parked();
        engine = new Engine(w.World());
        Assert.AreEqual(BackResult.Restored, engine.BringBack(ServiceState.BringingBack, new Progress()));
        Assert.AreEqual(BackResult.Nothing, engine.BringBack(ServiceState.BringingBack, new Progress()));
        w.IsClean();
        Assert.AreEqual(Refusal.NothingToDo, w.Service().Do(Command.BringBack));
    }

    [TestMethod]
    public void Rule13_BringBackWorksWithTheSavedStateLost()
    {
        foreach (var text in new[] { null, "", "{", "{\"format\":1}", "{\"format\":2,\"new\":true}" })
        {
            var w = Helpers.Parked();
            w.StateText = text;
            w.Trusted.Add(new TrustEntry("Root", FakeWindows.ThumbA));
            Assert.AreEqual(BackResult.Restored, new Engine(w.World()).BringBack(ServiceState.BringingBack, new Progress()), text);
            Assert.AreEqual("", w.Leftovers().Replace("power setting", ""), text);      // without the state, all settings are taken for ours
        }
    }

    /// <summary>An audio function that the firmware hides, or that an update gave another driver, does not hold up everything for good.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Rule13_AFunctionThatSomebodyElseChangedDoesNotKeepTheGpuFromBeingBack(bool hidden)
    {
        var w = Helpers.Parked();
        var audio = w.Devs[FakeWindows.Audio];
        w.OnCall = c => c == "rescan" ? new CallResult(CallOutcome.Done) : null;
        if (hidden) audio.Present = false;
        else
        {
            w.Store.Add("oem50.inf");
            (audio.OwnInf, audio.OwnService, audio.Inf, audio.Service, audio.Running) = ("oem50.inf", "NewNvAudio", "oem50.inf", "NewNvAudio", "NewNvAudio");
        }
        w.Service().Must(Command.BringBack, ServiceState.Normal);
        Assert.IsNull(w.StateText);
        Assert.IsFalse(w.IsParked || w.Seen.Contains("remove device"));
        Assert.AreEqual(ExitCodes.Done, Recovery.Run(w.World(), w), "upgrade and uninstall can go on");
    }

    [TestMethod]
    public void Rule13_AChangedFunctionStillHasToWork()
    {
        var w = Helpers.Parked();
        w.Store.Add("oem50.inf");
        var audio = w.Devs[FakeWindows.Audio];
        (audio.Inf, audio.Service, audio.Running, audio.Works) = ("oem50.inf", "NewNvAudio", "NewNvAudio", false);
        w.Service().Must(Command.BringBack, ServiceState.RestartNeeded);
        Assert.IsNotNull(w.StateText);
    }

    /// <summary>A device that our own try removed, and that Windows does not find again, is not "hidden by the firmware".</summary>
    [TestMethod]
    public void Rule14_ADeviceThatWeRemovedIsNotGivenUpInTheSameStart()
    {
        var w = Helpers.Parked();
        w.Devs[FakeWindows.Audio].Works = false;
        w.OnCall = c => c == "rescan" ? new CallResult(CallOutcome.Done) : null;
        for (var again = 0; again < 2; again++) Assert.AreEqual(ExitCodes.Failed, Recovery.Run(w.World(), w));
        Assert.IsFalse(w.Devs[FakeWindows.Audio].Present);
        Assert.IsNotNull(w.StateText);
    }

    [TestMethod]
    [DataRow(SigningRoute.LocalCertificate)]
    [DataRow(SigningRoute.PublicCertificate)]
    public void Rule14_ACertificateThatCannotBeRemovedIsNotForgotten(SigningRoute route)
    {
        var w = new FakeWindows { TheRoute = route, TrustStays = true };
        w.Service().Must(Command.Park, ServiceState.RestartNeeded);
        Assert.IsFalse(w.IsParked);
        Assert.IsTrue(w.State().Trust.Count > 0);
        Assert.AreEqual(ExitCodes.Failed, Recovery.Run(w.World(), w));

        w.TrustStays = false;
        Assert.AreEqual(ExitCodes.Done, Recovery.Run(w.World(), w));
        w.IsClean();
    }

    [TestMethod]
    public void Rule13_ANewerSavedStateIsLeftAloneUntilTheUserAsks()
    {
        var w = Helpers.Parked();
        w.StateText = "{\"format\":2}";
        var v = w.Service();
        Assert.AreEqual(ServiceState.NeedsAttention, v.GetStatus().State);
        Assert.IsTrue(w.IsParked);
        Assert.AreEqual("{\"format\":2}", w.StateText);
        v.Must(Command.BringBack, ServiceState.Normal);
        w.IsClean();
    }

    [TestMethod]
    public void Rule14_TheSavedStateStaysUntilEveryDeviceIsBack()
    {
        var w = Helpers.Parked();
        w.Devs[FakeWindows.Audio].Works = false;
        var v = w.Service();
        v.Must(Command.BringBack, ServiceState.RestartNeeded);
        Assert.AreEqual(Phase.BringingBack, w.State().Phase);
        Assert.IsFalse(w.IsParked, "the GPU itself is back");

        // A restart did not help, and the state still stays. Then somebody can try by hand.
        w.Restart(newWindows: true);
        w.Devs[FakeWindows.Audio].Works = false;
        v = w.Service();
        Assert.AreEqual(ServiceState.NeedsAttention, v.GetStatus().State);
        w.State();
        w.Devs[FakeWindows.Audio].Works = true;
        v.Must(Command.BringBack, ServiceState.Normal);
        w.IsClean();
    }

    /// <summary>Rule 5 as well: Windows would prefer it for the audio device.</summary>
    [TestMethod]
    public void Rule14_ItIsNotRestoredWhileOurPackageIsStillInstalled()
    {
        var w = new FakeWindows();
        w.Devs.Remove(FakeWindows.Audio);      // so that the GPU itself is back without the package being removed
        w.Service().Must(Command.Park, ServiceState.Parked);
        w.OnCall = c => c.StartsWith("remove ") ? new CallResult(CallOutcome.Failed, 5) : null;
        w.Service().Must(Command.BringBack, ServiceState.RestartNeeded);
        Assert.IsFalse(w.IsParked);
        Assert.IsNotNull(w.StateText);
        w.OnCall = null;
        w.Restart(newWindows: true);
        Assert.AreEqual(ServiceState.Normal, w.Service().GetStatus().State);
        w.IsClean();
    }

    /// <summary>Saved state lost, and Windows cannot restart the GPU's driver. The second try finds nothing of ours any more.</summary>
    [TestMethod]
    [DataRow("{ broken")]
    [DataRow(null)]
    public void Rule14_ASecondTryDoesNotCallTheGpuBackWhileTheParkedDriverRuns(string? text)
    {
        var w = Helpers.Parked();
        w.StateText = text;
        w.Devs[FakeWindows.Gpu].CannotRestart = true;
        Assert.AreEqual(ExitCodes.Failed, Recovery.Run(w.World(), w));
        Assert.IsFalse(w.Store.Contains(FakeWindows.OurInf));
        for (var again = 0; again < 2; again++)
        {
            Assert.AreEqual(ExitCodes.RestartNeeded, Recovery.Run(w.World(), w));
            Assert.IsTrue(w.IsParked);
            Assert.AreEqual(text ?? SavedState.LostNote, w.StateText);
        }
        Assert.AreEqual(ServiceState.RestartNeeded, w.Service().GetStatus().State, "the service says so too");

        w.Restart(newWindows: true);
        Assert.AreEqual(ServiceState.Normal, w.Service().GetStatus().State);
        Assert.AreEqual(ExitCodes.Done, Recovery.Run(w.World(), w));
        Assert.IsNull(w.StateText);
        Assert.IsFalse(w.IsParked);
    }

    [TestMethod]
    [DataRow("{ broken")]
    [DataRow(null)]
    public void Rule14_WithTheSavedStateLostTheNvidiaDriverHasToRunBeforeItIsForgotten(string? text)
    {
        var w = Helpers.Parked();
        w.StateText = text;
        w.Store.Remove(FakeWindows.NvInf);
        Assert.AreEqual(ExitCodes.Failed, Recovery.Run(w.World(), w));
        Assert.AreEqual(ExitCodes.Failed, Recovery.Run(w.World(), w), "still the basic driver");
        Assert.IsNotNull(w.StateText);

        // A restart does not help either, and says so instead of asking for the next one.
        w.Restart(newWindows: true);
        var v = w.Service();
        Assert.AreEqual(ServiceState.NeedsAttention, v.GetStatus().State);
        // Once the user has installed the driver, there is a way out.
        var gpu = w.Devs[FakeWindows.Gpu];
        w.Store.Add(FakeWindows.NvInf);
        (gpu.Inf, gpu.Service, gpu.Running) = (FakeWindows.NvInf, "nvlddmkm", "nvlddmkm");
        v.Must(Command.BringBack, ServiceState.Normal);
        Assert.IsNull(w.StateText);
    }

    /// <summary>No saved state at all, and the first try is cut anywhere. Whatever it got done, the next one must not call the GPU back.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Rule14_ARecoveryWithoutAStateFileThatWasCutIsNotForgotten(bool driverGone)
    {
        var cuts = 0;
        for (var cut = 0; ; cut++)
        {
            var w = Helpers.Parked();
            w.StateText = null;
            if (driverGone) w.Store.Remove(FakeWindows.NvInf);
            (w.Steps, w.CutAt) = (0, cut);
            Recovery.Run(w.World(), w);
            if (!w.Dead) break;
            if (w.Events.Last() == "CUT at wait" && cut % 25 != 0) continue;      // hundreds of equal looks at the clock
            cuts++;
            w.Restart(newWindows: true);
            var code = Recovery.Run(w.World(), w);
            var back = w.Devs[FakeWindows.Gpu].Running == "nvlddmkm";
            Assert.AreEqual(!driverGone, back, $"cut {cut}");
            Assert.AreEqual(back ? ExitCodes.Done : ExitCodes.Failed, code, $"cut {cut}");
            Assert.AreEqual(back, w.StateText == null, $"cut {cut}");
        }
        Assert.IsTrue(cuts > 10, $"{cuts} cuts");
    }

    /// <summary>The first try already sees it: our package is still there, but the GPU no longer uses it.</summary>
    [TestMethod]
    public void Rule14_WithoutAStateFileOurPackageAloneDoesNotMeanTheGpuIsBack()
    {
        var w = Helpers.Parked();
        w.StateText = null;
        w.Store.Remove(FakeWindows.NvInf);
        var gpu = w.Devs[FakeWindows.Gpu];
        (gpu.Inf, gpu.Service, gpu.Running) = ("display.inf", "BasicDisplay", "BasicDisplay");
        Assert.AreEqual(ExitCodes.Failed, Recovery.Run(w.World(), w));
        Assert.AreEqual(SavedState.LostNote, w.StateText);
    }

    /// <summary>A GPU that is not there is not back, unless BladeEco has it off.</summary>
    [TestMethod]
    public void Rule14_WithTheSavedStateLostAMissingGpuIsNotBack()
    {
        var w = new FakeWindows { StateText = SavedState.LostNote };
        w.Devs.Remove(FakeWindows.Gpu);
        Assert.AreEqual(ExitCodes.Failed, Recovery.Run(w.World(), w));
        Assert.IsNotNull(w.StateText);
        w.BladeEco = true;
        Assert.AreEqual(ExitCodes.Done, Recovery.Run(w.World(), w));
        Assert.IsNull(w.StateText);
    }

    [TestMethod]
    public void Rule14_AFullDiskDoesNotStopARecoveryWithoutAStateFile()
    {
        var w = Helpers.Parked();
        (w.StateText, w.StateWriteFails) = (null, true);
        Assert.AreEqual(ExitCodes.Done, Recovery.Run(w.World(), w));
        Assert.IsFalse(w.IsParked);
    }

    /// <summary>A PC that never parked, and whose GPU has no NVIDIA driver, is not our business.</summary>
    [TestMethod]
    public void Rule14_NothingIsNotedIfNothingWasParked()
    {
        var w = new FakeWindows();
        var gpu = w.Devs[FakeWindows.Gpu];
        (gpu.Inf, gpu.Service, gpu.Running) = ("display.inf", "BasicDisplay", "BasicDisplay");
        Assert.AreEqual(ExitCodes.Done, Recovery.Run(w.World(), w));
        Assert.AreEqual(ServiceState.Normal, w.Service().GetStatus().State);
        Assert.IsNull(w.StateText);
    }

    /// <summary>BladeEco's parked driver runs in the same host as ours. It is none of our business.</summary>
    [TestMethod]
    [DataRow("{ broken")]
    [DataRow(null)]
    public void Rule20_AGpuThatAnotherProgramParkedIsNotTakenForOurs(string? text)
    {
        var w = new FakeWindows { StateText = text };
        var gpu = w.Devs[FakeWindows.Gpu];
        (gpu.Inf, gpu.Service, gpu.Running) = ("oem60.inf", "WUDFRd", "WUDFRd");
        Assert.AreEqual(ExitCodes.Done, Recovery.Run(w.World(), w));
        Assert.AreEqual(ServiceState.Normal, w.Service().GetStatus().State);
        Assert.AreEqual(0, w.Seen.Count, "no driver is touched");
    }

    /// <summary>The status asks for the BIOS version. That may fail right after a freeze, and must not stop what comes first.</summary>
    [TestMethod]
    public void Rule15_TheGpuComesBackAfterACrashAlsoIfWindowsCannotSayMuch()
    {
        var w = Helpers.Parked();
        w.Restart(newWindows: true, crashed: true);
        w.WmiFails = true;
        var v = new Valet(w.World(), w, "", _ => throw new NotSupportedException(), work => work());
        v.Start();
        Assert.IsFalse(w.IsParked);
        w.WmiFails = false;
        Assert.AreEqual((ServiceState.Normal, true), (v.GetStatus().State, v.GetStatus().TrialPassed));
        w.IsClean();
    }

    [TestMethod]
    public void Rule15_ACrashWhileParkedBringsTheGpuBackAndANormalStartDoesNot()
    {
        var w = Helpers.Parked();
        w.Restart(newWindows: true, crashed: false);
        Assert.AreEqual(ServiceState.Parked, w.Service().GetStatus().State);
        w.Restart(newWindows: false);      // only the service: event 41 of an earlier start does not matter
        w.Crashed = true;
        w.StateText = w.StateText!.Replace("boot1", "boot2");
        Assert.AreEqual(ServiceState.Parked, w.Service().GetStatus().State);
        w.Restart(newWindows: true, crashed: true);
        var s = w.Service().GetStatus();
        Assert.AreEqual(ServiceState.Normal, s.State);
        Assert.AreEqual(OperationKind.Recovery, s.LastOperation);
        w.IsClean();
    }

    [TestMethod]
    public void Rule16_RecoverWorksWithoutTheService()
    {
        var w = Helpers.Parked();
        w.Armed = false;      // the service is not even there
        Assert.AreEqual(0, Recovery.Run(w.World(), w));
        w.IsClean();
        Assert.AreEqual(0, Recovery.Run(w.World(), w), "a second time");

        w = Helpers.Parked();
        w.LockTaken = true;
        Assert.AreEqual(6, Recovery.Run(w.World(), w));
        w.LockTaken = false;
        w.OnCall = c => c == "reuse" ? new CallResult(CallOutcome.Stuck) : null;
        Assert.AreEqual(4, Recovery.Run(w.World(), w));
        w.LockForever = w.LockTaken = false;
        Assert.AreEqual(4, Recovery.Run(w.World(), w), "still the same Windows start");
        w.OnCall = null;
        w.Restart(newWindows: true);
        w.Devs[FakeWindows.Audio].Works = false;
        Assert.AreEqual(1, Recovery.Run(w.World(), w));
        w.Devs[FakeWindows.Audio].Works = true;
        Assert.AreEqual(0, Recovery.Run(w.World(), w));
        w.IsClean();
    }

    [TestMethod]
    public void Rule17_NoParkingWithoutTheOriginalPackage()
    {
        var w = new FakeWindows();
        w.Store.Remove(FakeWindows.NvInf);
        var s = w.Service().Must(Command.Park, ServiceState.Normal);
        Assert.AreEqual(Refusal.NotReady, s.LastRefusal);
        Assert.AreEqual(0, w.Events.Count);
    }

    [TestMethod]
    public void Rule17_ItIsStillReportedOnceBringingBackHasFailedBecauseOfIt()
    {
        var w = Helpers.Parked();
        var v = w.Service();
        w.Store.Remove(FakeWindows.NvInf);
        Assert.IsTrue(v.Must(Command.BringBack, ServiceState.RestartNeeded).OriginalDriverMissing);
        w.Store.Add(FakeWindows.NvInf);
        w.Restart(newWindows: true);
        w.Devs[FakeWindows.Gpu].Inf = FakeWindows.NvInf;
        w.Devs[FakeWindows.Gpu].Service = w.Devs[FakeWindows.Gpu].Running = "nvlddmkm";
        var s = w.Service().GetStatus();
        Assert.AreEqual((ServiceState.Normal, false), (s.State, s.OriginalDriverMissing));
    }

    [TestMethod]
    public void Rule17_APackageThatDisappearsWhileParkedIsReported()
    {
        var w = Helpers.Parked();
        var v = w.Service();
        Assert.IsFalse(v.GetStatus().OriginalDriverMissing);
        w.Store.Remove(FakeWindows.NvInf);
        w.Now += 60;
        v.Poll();
        Assert.IsFalse(v.GetStatus().OriginalDriverMissing, "looked at once an hour");
        w.Now += 3600;
        v.Poll();
        Assert.IsTrue(v.GetStatus().OriginalDriverMissing);
        Assert.IsTrue(w.Service().GetStatus().OriginalDriverMissing, "at the start of the service");

        w = Helpers.Parked();
        v = w.Service();
        w.Store.Remove(FakeWindows.NvInf);
        v.Resumed();
        Assert.IsTrue(v.GetStatus().OriginalDriverMissing, "after a resume");
        var ready = Readiness.From(v.Handle(new Request(1, Command.GetReadiness)).Data!);
        Assert.AreEqual("OriginalPackageMissing NVIDIA GPU", string.Join(",", ready.Items.Select(i => i.Code + " " + i.Subject)));
        Assert.AreEqual(0, w.SmiRuns - 3, "asking must not wake the parked GPU");      // 3 from parking

        // Windows then uses what it has, and the user is told.
        Assert.AreEqual(Refusal.None, v.Do(Command.BringBack));
        Assert.AreEqual(ServiceState.RestartNeeded, v.GetStatus().State);
        Assert.IsFalse(w.Store.Contains(FakeWindows.OurInf));
    }

    // ---------------------------------------------------------------- permission

    [TestMethod]
    public void Rule18_ParkNeedsATrialThatPassedHere()
    {
        foreach (var trial in new[] { null, "Unclear|HW|1.0", "DoesNotWork|HW|1.0", "Works|OTHER|1.0", "Works|HW|0.9" })
        {
            var w = new FakeWindows();
            w.TrialText = trial?.Replace("HW", w.Devs[FakeWindows.Gpu].HardwareId);
            var v = w.Service();
            Assert.IsFalse(v.GetStatus().TrialPassed);
            Assert.AreEqual(Refusal.TrialNeeded, v.Do(Command.Park), trial);
            // Also without the quick check at the door.
            Assert.AreEqual(Refusal.TrialNeeded, new Operations(w.World()).Park(new Progress()).Refusal);
            Assert.AreEqual(0, w.Events.Count, trial);
        }
    }

    [TestMethod]
    public void Rule19_RefusesScreensOtherGpusAndSmartAppControl()
    {
        void Refuses(Refusal why, Action<FakeWindows> set)
        {
            var w = new FakeWindows();
            set(w);
            Assert.AreEqual(why, new Operations(w.World()).Park(new Progress()).Refusal);
            Assert.AreEqual(0, w.Events.Count, "nothing may change");
        }
        Refuses(Refusal.DisplayAttached, w => w.Screens.Add(@"DISPLAY\TEST\1"));
        Refuses(Refusal.NotReady, w => w.Devs.Clear());
        Refuses(Refusal.NotReady, w => w.AddDevice(@"PCI\VEN_10DE&DEV_2684&SUBSYS_1&REV_A1\9", "0300", "External", "oem7.inf", "nvlddmkm", "thunderbolt"));
        Refuses(Refusal.NotReady, w => w.Sac = true);
    }

    /// <summary>The trial measures for minutes before it changes anything. What was true at the check may not be true any more.</summary>
    [TestMethod]
    public void Rule19_AScreenOrAnotherDriverDuringTheTrialStopsItBeforeAnyChange()
    {
        void Stops(Refusal why, Action<FakeWindows> change)
        {
            var w = new FakeWindows();
            var start = w.Now;
            var done = false;
            w.OnSleep = x => { if (!done && x.Now > start + 50) { done = true; change(x); } };
            var s = w.Service().Must(Command.StartTrial, ServiceState.Normal);
            Assert.IsTrue(done);
            Assert.AreEqual((Outcome.Failed, why, TrialVerdict.NoAnswer), (s.LastOutcome, s.LastRefusal, s.Verdict));
            Assert.AreEqual(0, w.Events.Count, "nothing may change: " + string.Join(" > ", w.Events));
        }
        Stops(Refusal.DisplayAttached, w => w.Screens.Add(@"DISPLAY\TEST\1"));
        Stops(Refusal.NotReady, w => w.Devs[FakeWindows.Gpu].Inf = "oem8.inf");
        Stops(Refusal.NotReady, w => w.AddDevice(@"PCI\VEN_10DE&DEV_2684&SUBSYS_1&REV_A1\9", "0300", "External", "oem7.inf", "nvlddmkm", "thunderbolt"));
    }

    [TestMethod]
    public void Rule19_AScreenBetweenTwoSwapsBringsEverythingBack()
    {
        var w = new FakeWindows();
        var installed = 0;
        w.OnCall = call => { if (call == "install" && ++installed == 1) w.Screens.Add(@"DISPLAY\TEST\1"); return null; };
        var s = w.Service().Must(Command.Park, ServiceState.Normal);
        Assert.AreEqual((Outcome.Failed, Refusal.DisplayAttached), (s.LastOutcome, s.LastRefusal));
        Assert.AreEqual(1, installed, "the GPU itself was not swapped");
        w.IsClean();
    }

    [TestMethod]
    public void Rule20_RefusesWhileBladeEcoHasTheGpu()
    {
        var w = new FakeWindows { BladeEco = true };
        Assert.AreEqual(Refusal.OtherAppActive, w.Service().Must(Command.Park, ServiceState.Normal).LastRefusal);
        Assert.AreEqual(0, w.Events.Count);

        w = new FakeWindows();
        var v = w.Service();
        w.LockTaken = true;
        var s = v.Must(Command.Park, ServiceState.Normal);
        Assert.AreEqual(Refusal.Busy, s.LastRefusal);
        Assert.AreEqual(0, w.Events.Count);
    }

    /// <summary>Nobody can keep the GPU off with a lock, but nothing new is started without it.</summary>
    [TestMethod]
    public void Rule20_APlantedLockStopsParkingButNotTheWayBack()
    {
        var w = new FakeWindows { LockPlanted = true };
        Assert.AreEqual(Refusal.Busy, w.Service().Must(Command.Park, ServiceState.Normal).LastRefusal);
        Assert.AreEqual(0, w.Events.Count);

        w = Helpers.Parked();
        w.LockPlanted = true;
        w.Service().Must(Command.BringBack, ServiceState.Normal);
        w.IsClean();

        w = Helpers.Parked();
        w.LockPlanted = true;
        Assert.AreEqual(ExitCodes.Done, Recovery.Run(w.World(), w));

        w = Helpers.Parked();
        w.Restart(newWindows: true, crashed: true);
        w.LockPlanted = true;
        Assert.AreEqual(ServiceState.Normal, w.Service().GetStatus().State);
        w.IsClean();
    }

    [TestMethod]
    public void Rule20_TakesBothLocks()
    {
        CollectionAssert.AreEqual(new[] { @"Global\GpuValetEngineLock", @"Global\BladeEcoEngineLock" }, EngineLock.RealNames.ToArray());

        // Under other names, so that a real switch on this PC is not disturbed.
        var names = new[] { @"Local\GpuValetTest" + Guid.NewGuid(), @"Local\GpuValetTest" + Guid.NewGuid() };
        var others = names.Select(n => new System.Threading.Mutex(false, n)).ToList();
        var log = new ListLog();
        using var locks = new EngineLock(log, null, names);
        Assert.AreEqual(0, log.Lines.Count);
        bool Free(System.Threading.Mutex m) => System.Threading.Tasks.Task.Run(() => { var got = m.WaitOne(0); if (got) m.ReleaseMutex(); return got; }).Result;
        using (var held = locks.TryTake(5))
        {
            Assert.IsNotNull(held);
            foreach (var o in others) Assert.IsFalse(Free(o));
            Assert.IsNull(locks.TryTake(0));
        }
        foreach (var o in others) Assert.IsTrue(Free(o), "free again");

        // If only the second one is taken, the first is given back.
        others[1].WaitOne();
        Assert.IsNull(locks.TryTake(0.1));
        Assert.IsTrue(Free(others[0]));
        others[1].ReleaseMutex();

        // After a stuck call they stay taken.
        var forever = locks.TryTake(5)!;
        forever.KeepForever();
        forever.Dispose();
        foreach (var o in others) { Assert.IsFalse(Free(o)); o.Dispose(); }
    }
}

/// <summary>The second lock: a file in the data folder.</summary>
[TestClass]
public class LockFileTests
{
    private readonly string _folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "GpuValetTest-" + Guid.NewGuid().ToString("N"));
    private readonly ListLog _log = new();
    [TestInitialize] public void Make() => System.IO.Directory.CreateDirectory(_folder);
    [TestCleanup] public void Remove() => System.IO.Directory.Delete(_folder, true);
    private static string[] Name() => new[] { @"Local\GpuValetTest" + Guid.NewGuid() };

    /// <summary>A lock that somebody made so that we may wait for it, but not look at it. It used to end the service.</summary>
    [TestMethod]
    public void ALockThatAUserMadeNeitherStopsNorJoinsTheTwo()
    {
        var names = Name();
        var rules = new System.Security.AccessControl.MutexSecurity();
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        rules.AddAccessRule(new System.Security.AccessControl.MutexAccessRule(me.User!, System.Security.AccessControl.MutexRights.Synchronize | System.Security.AccessControl.MutexRights.Modify, System.Security.AccessControl.AccessControlType.Allow));
        using var planted = new System.Threading.Mutex(false, names[0], out _, rules);
        using var service = new EngineLock(_log, _folder, names);
        using var recover = new EngineLock(_log, _folder, names);
        Assert.AreEqual(2, _log.Lines.Count(l => l.Contains("ordinary user")));
        using (var held = service.TryTake(1))
        {
            Assert.IsNotNull(held);
            Assert.IsNull(recover.TryTake(0.2), "the file still keeps them apart");
        }
        using (var held = recover.TryTake(1)) Assert.IsNotNull(held, "free again");
    }

    /// <summary>As an ordinary user would make BladeEco's lock: usable for all, but not made by Windows or an administrator.</summary>
    private static System.Threading.Mutex Plant(string name, System.Security.AccessControl.MutexRights rights = System.Security.AccessControl.MutexRights.Synchronize | System.Security.AccessControl.MutexRights.Modify)
    {
        var rules = new System.Security.AccessControl.MutexSecurity();
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        rules.AddAccessRule(new System.Security.AccessControl.MutexAccessRule(me.User!, rights, System.Security.AccessControl.AccessControlType.Allow));
        return new System.Threading.Mutex(false, name, out _, rules);
    }
    /// <summary>On a thread of its own, as a mutex belongs to one. Ends when told to.</summary>
    private static Action HoldElsewhere(System.Threading.Mutex mutex)
    {
        using var taken = new System.Threading.ManualResetEventSlim();
        var end = new System.Threading.ManualResetEventSlim();
        var thread = new System.Threading.Thread(() => { mutex.WaitOne(); taken.Set(); end.Wait(); mutex.ReleaseMutex(); });
        thread.Start();
        taken.Wait();
        return () => { end.Set(); thread.Join(); };
    }

    /// <summary>BladeEco uses its lock whoever made it. Ignoring it would let both switch the GPU at once.</summary>
    [TestMethod]
    public void BladeEcosLockCountsWhoeverMadeIt()
    {
        var names = new[] { Name()[0], Name()[0] };
        using var planted = Plant(names[1]);
        using var locks = new EngineLock(_log, _folder, names, patience: 0.6);
        using (var held = locks.TryTake(1))
        {
            Assert.IsNotNull(held, "nobody uses it");
            Assert.IsFalse(System.Threading.Tasks.Task.Run(() => planted.WaitOne(0)).Result, "BladeEco has to wait for us");
        }
        var letGo = HoldElsewhere(planted);
        Assert.IsNull(locks.TryTake(0.2), "BladeEco may be at work");
        Assert.IsNull(locks.TryTake(1), "nothing is parked, however long it takes");
        letGo();
        using (var held = locks.TryTake(1)) Assert.IsNotNull(held, "free again");

        letGo = HoldElsewhere(planted);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using (var held = locks.TryTake(0.1, toBringBack: true)) Assert.IsNotNull(held, "nobody can keep the GPU off");
        Assert.IsTrue(clock.Elapsed.TotalSeconds >= 0.55, $"waited only {clock.Elapsed.TotalSeconds:0.00} s");
        letGo();
        Assert.IsTrue(_log.Lines.Any(l => l.StartsWith("Bringing the GPU back without BladeEco's lock")));
    }

    /// <summary>The service only looks for a moment, while other commands wait. It still gets through in the end.</summary>
    [TestMethod]
    public void ShortLooksAddUp()
    {
        var names = new[] { Name()[0], Name()[0] };
        using var planted = Plant(names[1]);
        using var locks = new EngineLock(_log, _folder, names, patience: 0.5);
        var letGo = HoldElsewhere(planted);
        Assert.IsNull(locks.TryTake(0, toBringBack: true));
        System.Threading.Thread.Sleep(600);
        using (var held = locks.TryTake(0, toBringBack: true)) Assert.IsNotNull(held);
        letGo();
    }

    /// <summary>One that BladeEco or Windows itself could have made is never passed over, also not for bringing back.</summary>
    [TestMethod]
    public void AProperLockIsAlwaysWaitedFor()
    {
        var names = new[] { Name()[0], Name()[0] };
        using var bladeEco = new System.Threading.Mutex(false, names[1]);
        using var locks = new EngineLock(_log, _folder, names, patience: 0);
        var letGo = HoldElsewhere(bladeEco);
        Assert.IsNull(locks.TryTake(0.3, toBringBack: true));
        letGo();
        using var held = locks.TryTake(1);
        Assert.IsNotNull(held);
    }

    /// <summary>One that lets nobody in. When its maker is gone, we make a proper one.</summary>
    [TestMethod]
    public void ALockThatNobodyMayUseStopsParkingUntilItIsGone()
    {
        var names = new[] { Name()[0], Name()[0] };
        var planted = Plant(names[1], System.Security.AccessControl.MutexRights.ReadPermissions);
        using var locks = new EngineLock(_log, _folder, names, patience: 0.3);
        Assert.IsNull(locks.TryTake(0.2));
        using (var held = locks.TryTake(0.1, toBringBack: true)) Assert.IsNotNull(held);
        planted.Dispose();
        using (var held = locks.TryTake(0.2)) Assert.IsNotNull(held);
        Assert.AreEqual(1, _log.Lines.Count(l => l.Contains("ordinary user. ")), "said once");
    }

    [TestMethod]
    public void AfterAStuckCallTheFileStaysTaken()
    {
        using var one = new EngineLock(_log, _folder, Name());
        using var other = new EngineLock(_log, _folder, Name());
        var held = one.TryTake(1)!;
        held.KeepForever();
        held.Dispose();
        Assert.IsNull(other.TryTake(0));
        Release(held);
    }
    /// <summary>What the end of the process does, so that the folder can be deleted.</summary>
    private static void Release(IHeldLock held)
    {
        held.GetType().GetField("_forever", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(held, false);
        held.Dispose();
    }

    [TestMethod]
    public void AFileThatCannotBeMadeDoesNotStopRecovery()
    {
        using var locks = new EngineLock(_log, System.IO.Path.Combine(_folder, "missing"), Name());
        using var held = locks.TryTake(1);
        Assert.IsNotNull(held);
        Assert.IsTrue(_log.Lines.Any(l => l.StartsWith("The lock file")));
    }
}

internal sealed class ListLog : ILog
{
    public readonly System.Collections.Generic.List<string> Lines = new();
    public void Write(string text) { lock (Lines) Lines.Add(text); }
}
