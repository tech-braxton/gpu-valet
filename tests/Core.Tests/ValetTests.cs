using System;
using System.Collections.Generic;
using System.Linq;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

/// <summary>What the service allows when, and what it notices by itself.</summary>
[TestClass]
public class ValetTests
{
    /// <summary>The table in contracts/README.md.</summary>
    [TestMethod]
    public void WhichCommandWorksWhen()
    {
        void Table(ServiceState state, Func<FakeWindows> make, params (Command, Refusal)[] answers)
        {
            foreach (var (command, want) in answers)
            {
                var v = make().Service();
                Assert.AreEqual(state, v.GetStatus().State);
                Assert.AreEqual(want, v.Do(command), $"{command} in {state}");
            }
        }
        Table(ServiceState.Normal, () => new FakeWindows(), (Command.StartTrial, Refusal.None), (Command.Park, Refusal.None), (Command.PauseForUpdate, Refusal.None),
            (Command.BringBack, Refusal.NothingToDo), (Command.CancelTrial, Refusal.NothingToDo));
        Table(ServiceState.Parked, Helpers.Parked, (Command.BringBack, Refusal.None), (Command.PauseForUpdate, Refusal.None), (Command.Park, Refusal.NothingToDo),
            (Command.CancelTrial, Refusal.NothingToDo), (Command.StartTrial, Refusal.NotReady));
        Table(ServiceState.Replaced, Replaced, (Command.BringBack, Refusal.None), (Command.PauseForUpdate, Refusal.None), (Command.Park, Refusal.None), (Command.StartTrial, Refusal.NotReady));
        Table(ServiceState.NeedsAttention, () => { var w = Helpers.Parked(); w.StateText = "{\"format\":9}"; return w; },
            (Command.BringBack, Refusal.None), (Command.Park, Refusal.NotReady), (Command.StartTrial, Refusal.NotReady), (Command.PauseForUpdate, Refusal.NotReady));
        // RestartNeeded: Rule08. Trial: CancellingAtAnyTimeBringsTheGpuBack. Parking and BringingBack: the next test.
    }

    [TestMethod]
    public void OneOperationAtATime()
    {
        foreach (var command in new[] { Command.Park, Command.BringBack })
        {
            var w = command == Command.Park ? new FakeWindows() : Helpers.Parked();
            Valet? v = null;
            var asked = 0;
            v = w.Service();
            w.OnCall = c =>
            {
                Assert.AreEqual(command == Command.Park ? ServiceState.Parking : ServiceState.BringingBack, v.GetStatus().State);
                foreach (var other in new[] { Command.Park, Command.BringBack, Command.StartTrial, Command.PauseForUpdate }) Assert.AreEqual(Refusal.Busy, v.Do(other));
                foreach (var read in new[] { Command.GetStatus, Command.GetReadiness, Command.GetDiagnostics }) Assert.AreEqual(Refusal.None, v.Do(read), read.ToString());
                Assert.AreEqual(Refusal.Busy, v.Do(Command.GetGpuUsers), "it cannot be known now, and must not be made up");
                asked++;
                return null;
            };
            Assert.AreEqual(Refusal.None, v.Do(command));
            Assert.IsTrue(asked > 0);
            Assert.AreEqual(Outcome.Succeeded, v.GetStatus().LastOutcome);
        }
    }

    [TestMethod]
    public void AnOldConsentIsRefused()
    {
        var w = new FakeWindows();
        Assert.AreEqual(Refusal.ConsentNeeded, w.Service().Handle(new Request(1, Command.StartTrial, Consent.Version - 1)).Refusal);
        Assert.AreEqual(0, w.Events.Count);
    }

    [TestMethod]
    public void ABuildWithoutADriverRefusesToSwitch()
    {
        Assert.AreEqual(SigningRoute.Test, Signing.Pins.OfThisBuild.Route, "tests must not run with a real driver");
        var w = new FakeWindows { TheRoute = SigningRoute.Test };
        var v = w.Service();
        Assert.AreEqual(Refusal.SignatureProblem, v.Do(Command.Park));
        Assert.AreEqual(Refusal.SignatureProblem, v.Do(Command.StartTrial));
        Assert.AreEqual(0, w.Events.Count);
        w = new FakeWindows { FilesOk = false };
        Assert.AreEqual(Refusal.SignatureProblem, w.Service().Must(Command.Park, ServiceState.Normal).LastRefusal);
        Assert.AreEqual(0, w.Events.Count, "altered files are noticed before anything changes");
    }

    [TestMethod]
    public void FiveSecondsLieBetweenTwoOperations()
    {
        var w = new FakeWindows();
        var v = w.Service();
        v.Must(Command.Park, ServiceState.Parked);
        var parked = w.Now;
        double started = 0;
        w.OnCall = _ => { if (started == 0) started = w.Now; return null; };
        v.Must(Command.BringBack, ServiceState.Normal);
        Assert.IsTrue(started - parked >= 5, $"{started - parked} s");
    }

    private static FakeWindows Replaced()
    {
        var w = Helpers.Parked();
        NvidiaInstalls(w);
        return w;
    }

    private static void NvidiaInstalls(FakeWindows w)
    {
        w.Store.Add("oem50.inf");
        var gpu = w.Devs[FakeWindows.Gpu];
        (gpu.Inf, gpu.Service, gpu.Running, gpu.Version, gpu.OwnInf) = ("oem50.inf", "nvlddmkm", "nvlddmkm", "32.0.15.8000", "oem50.inf");
        gpu.D3cold.Clear();
    }

    [TestMethod]
    public void AReplacedDriverIsNoticedAndCanBeParkedAgain()
    {
        var w = Helpers.Parked();
        var v = w.Service();
        NvidiaInstalls(w);
        v.Poll();
        Assert.AreEqual(ServiceState.Replaced, v.GetStatus().State);
        v.Must(Command.Park, ServiceState.Parked);
        Assert.AreEqual("oem50.inf", w.State().Devices.Last().Inf, "the new driver is the one to go back to");
        v.Must(Command.BringBack, ServiceState.Normal);
        w.IsClean();

        w = Replaced();
        w.Service().Must(Command.BringBack, ServiceState.Normal);
        Assert.IsFalse(w.Store.Contains(FakeWindows.OurInf));
        Assert.AreEqual("HDAudBus", w.Devs[FakeWindows.Audio].Running);
    }

    [TestMethod]
    public void PauseReportsAnUpdateOnceItHasSettled()
    {
        var w = Helpers.Parked();
        var v = w.Service();
        var s = v.Must(Command.PauseForUpdate, ServiceState.Normal);
        Assert.IsTrue(s.PausedForUpdate);
        Assert.IsFalse(w.IsParked);
        Assert.AreEqual(Refusal.NothingToDo, v.Do(Command.PauseForUpdate));

        bool Finished(double after) { w.Now += after; v.Poll(); return v.GetStatus().UpdateFinished; }
        Assert.IsFalse(Finished(3600), "nothing has changed yet");
        w.Devs[FakeWindows.Gpu].Works = false;
        Assert.IsFalse(Finished(60));
        w.Devs[FakeWindows.Gpu].Works = true;
        NvidiaInstalls(w);
        Assert.IsFalse(Finished(1));
        w.Devs[FakeWindows.Gpu].Version = "32.0.15.8001";      // the installer is not done yet
        Assert.IsFalse(Finished(50));
        Assert.IsFalse(Finished(50));
        (w.Devs[FakeWindows.Gpu].NeedsRestart, w.Devs[FakeWindows.Gpu].Running) = (true, "OldDriver");
        Assert.IsFalse(Finished(60));

        // The installer asked for a restart.
        w.Restart(newWindows: true);
        v = w.Service();
        Assert.IsTrue(v.GetStatus().PausedForUpdate);
        Assert.IsFalse(Finished(30));
        Assert.IsTrue(Finished(61));
        Assert.IsFalse(w.IsParked, "it never parks by itself");
        w.Now = 1000;
        s = v.Must(Command.Park, ServiceState.Parked);
        Assert.IsFalse(s.PausedForUpdate || s.UpdateFinished);
    }

    [TestMethod]
    public void AFlagLeftByThePauseDoesNotHideAFinishedUpdate()
    {
        var w = Helpers.Parked();
        w.OnCall = c => { if (c == "reuse") w.Devs[FakeWindows.Gpu].NeedsRestart = true; return null; };
        var v = w.Service();
        v.Must(Command.PauseForUpdate, ServiceState.Normal);
        NvidiaInstalls(w);
        v.Poll();
        w.Now += 61;
        v.Poll();
        Assert.IsTrue(w.Devs[FakeWindows.Gpu].NeedsRestart, "Windows still asks for it");
        Assert.IsTrue(v.GetStatus().UpdateFinished);
        v.Must(Command.Park, ServiceState.Parked);
    }

    [TestMethod]
    public void APauseIsForgottenAfterAWeek()
    {
        var w = new FakeWindows();
        var v = w.Service();
        v.Must(Command.PauseForUpdate, ServiceState.Normal);
        w.Now += 7 * 86400 - 100;
        v.Poll();
        Assert.IsTrue(v.GetStatus().PausedForUpdate);
        w.Now += 200;
        v.Poll();
        Assert.IsFalse(v.GetStatus().PausedForUpdate);
    }

    [TestMethod]
    public void SeesWhatRecoverDidOutsideTheService()
    {
        var w = Helpers.Parked();
        w.FailAt = Points.RestoreStarted;
        var v = w.Service();
        v.Must(Command.BringBack, ServiceState.RestartNeeded);
        w.FailAt = null;
        Assert.AreEqual(0, Recovery.Run(w.World(), w));
        Assert.AreEqual(ServiceState.Normal, Status.From(v.Handle(new Request(1, Command.GetStatus)).Data!).State);
        w.IsClean();
    }

    [TestMethod]
    public void FinishesWhatAnotherProgramLeftHalfWay()
    {
        var w = Helpers.Parked();
        var v = w.Service();
        w.CutAt = w.Steps + 4;
        try { Recovery.Run(w.World(), w); } catch (PowerCut) { }      // the window of valetctl was closed
        w.Dead = false;
        w.CutAt = int.MaxValue;
        Assert.AreEqual(Phase.BringingBack, w.State().Phase);
        w.LockTaken = true;
        v.Poll();
        Assert.IsNotNull(w.StateText, "not while it is still at work");
        w.LockTaken = false;
        v.Poll();
        Assert.AreEqual(ServiceState.Normal, v.GetStatus().State);
        w.IsClean();
    }

    /// <summary>valetctl recover is at work, and the user selects Bring back as well.</summary>
    [TestMethod]
    public void ABringBackThatNeverGotTheLockDoesNotAskForARestart()
    {
        var w = Helpers.Parked();
        var v = w.Service();
        w.StateText = w.StateText!.Replace("\"Parked\"", "\"BringingBack\"");
        w.LockTaken = true;
        v.Must(Command.BringBack, ServiceState.BringingBack);
        Assert.AreEqual(Refusal.Busy, v.GetStatus().LastRefusal);
        w.LockTaken = false;      // its window was closed half-way
        v.Poll();
        Assert.AreEqual(ServiceState.Normal, v.GetStatus().State);
        w.IsClean();
    }

    [TestMethod]
    public void ACommandGoesByWhatIsTrueNow()
    {
        var w = Helpers.Parked();
        var v = w.Service();
        Assert.AreEqual(0, Recovery.Run(w.World(), w));
        v.Must(Command.Park, ServiceState.Parked);      // nobody has asked for the status in between
    }

    [TestMethod]
    public void WithoutAUsableStateNobodySaysThatNothingIsInTheWay()
    {
        var w = Helpers.Parked();
        w.StateText = "{\"format\":9}";
        Assert.AreEqual(Refusal.Failed, w.Service().Do(Command.GetReadiness));
        w = Helpers.Parked();
        w.StateText = "broken";
        w.FailAt = Points.RestoreStarted;
        var v = w.Service();
        Assert.AreEqual(ServiceState.RestartNeeded, v.GetStatus().State);
        Assert.AreEqual(Refusal.RestartNeeded, v.Do(Command.GetReadiness));
    }

    /// <summary>Seen on a real laptop: nvidia-smi fails at once while NVIDIA's driver is still starting, after every bring back.</summary>
    [TestMethod]
    public void RightAfterBringingBackTheDriverGetsTimeToAnswer()
    {
        foreach (var command in new[] { Command.GetReadiness, Command.GetGpuUsers, Command.Park })
        {
            var w = Helpers.Parked();
            var v = w.Service();
            v.Must(Command.BringBack, ServiceState.Normal);
            var back = w.Now;
            (w.GpuBusyAwake, w.SmiFails) = (true, true);
            w.OnSleep = f => { if (f.Now - back > 7) (f.SmiFails, f.GpuBusyAwake) = (false, command != Command.Park); };
            if (command == Command.Park) v.Must(command, ServiceState.Parked);
            else
            {
                var reply = v.Handle(new Request(1, command));
                Assert.AreEqual(Refusal.None, reply.Refusal, command.ToString());
                if (command == Command.GetReadiness) Assert.AreEqual(0, Readiness.From(reply.Data!).Items.Count);
                Assert.IsTrue(w.Now - back < 10, "it goes on as soon as there is an answer");
            }
        }
    }

    [TestMethod]
    public void ADriverThatNeverAnswersIsAskedForAWhileOnlyAndNotDuringASwitch()
    {
        var w = new FakeWindows { GpuBusyAwake = true, SmiFails = true };
        var (start, runs) = (w.Now, w.SmiRuns);
        Assert.IsNull(new GpuUserList(w.World()).Read(FakeWindows.Gpu));
        Assert.IsTrue(w.Now - start is > 5 and <= GpuUserList.AskFor, $"{w.Now - start} s");
        Assert.IsTrue(w.SmiRuns - runs is > 1 and <= 5, $"{w.SmiRuns - runs} times");

        // Something began to switch the GPU meanwhile: asking would wake it and spoil a trial.
        runs = w.SmiRuns;
        Assert.IsNull(new GpuUserList(w.World()).Read(FakeWindows.Gpu, () => false));
        Assert.AreEqual(1, w.SmiRuns - runs);
        var asked = 0;
        Assert.AreEqual(0, new ReadinessCheck(w.World()).Run(() => ++asked == 1).Items.Count(i => i.Code == ReadinessCode.GpuUsersUnknown), "nobody looked, so nothing is claimed");
    }

    /// <summary>One thread has read the status and is about to send it, when another one sees a change.</summary>
    [TestMethod]
    public void AnOlderStatusNeverFollowsANewerOne()
    {
        var w = new FakeWindows();
        var v = w.Service();
        var sent = new List<int>();
        System.Threading.Thread? other = null;
        v.StatusChanged += s =>
        {
            if (other == null)
            {
                other = new System.Threading.Thread(() => { w.Percent = 50; v.Poll(withBattery: true); });
                other.Start();
                other.Join(300);
            }
            lock (sent) sent.Add(s.Order!.Value);
        };
        v.Poll(withBattery: true);
        Assert.IsTrue(other!.Join(10000));
        Assert.AreEqual(2, sent.Count);
        Assert.IsTrue(sent[0] < sent[1], string.Join(", ", sent));
    }

    [TestMethod]
    public void ASlowBatteryHoldsNobodyUpAndIsReadOnce()
    {
        var w = Helpers.Parked();
        using var go = new System.Threading.ManualResetEventSlim();
        using var inside = new System.Threading.ManualResetEventSlim();
        var v = new Valet(w.World(), w, "test", _ => throw new NotSupportedException(), work => new System.Threading.Thread(() => work()).Start());
        v.Start();
        Assert.IsTrue(System.Threading.SpinWait.SpinUntil(() => v.GetStatus().Operation == OperationKind.None, 10000));
        w.OnCall = c => { if (c == "reuse") { inside.Set(); go.Wait(10000); } return null; };
        Assert.AreEqual(Refusal.None, v.Do(Command.BringBack));
        Assert.IsTrue(inside.Wait(10000));
        var (reads, free) = (0, false);
        w.OnBattery = () => { reads++; free = System.Threading.Tasks.Task.Run(() => v.GetStatus()).Wait(3000); };
        v.Poll(withBattery: true);
        w.OnBattery = null;
        go.Set();
        Assert.AreEqual((1, true), (reads, free));
        Assert.IsTrue(System.Threading.SpinWait.SpinUntil(() => v.GetStatus().Operation == OperationKind.None, 10000));
    }

    [TestMethod]
    public void WaitsAtTheStartUntilAnotherProgramIsDone()
    {
        var w = Helpers.Parked();
        w.StateText = w.StateText!.Replace("\"Parked\"", "\"Parking\"");
        w.LockTaken = true;
        var v = w.Service();
        Assert.AreEqual(Refusal.Busy, v.Do(Command.Park));
        Assert.IsTrue(w.IsParked);
        w.LockTaken = false;
        v.Poll();
        Assert.AreEqual(ServiceState.Normal, v.GetStatus().State);
        w.IsClean();
    }

    [TestMethod]
    public void AfterAResumeTheGpuGetsTimeToTurnOff()
    {
        var w = Helpers.Parked();
        var v = w.Service();
        w.Now += 8 * 3600;
        w.SlotDead = true;
        v.Resumed();
        Assert.AreEqual((ServiceState.Parked, ParkedDetail.TurningOff), (v.GetStatus().State, v.GetStatus().Parked));
        w.SlotDead = false;
        v.Poll();
        Assert.AreEqual(ParkedDetail.Off, v.GetStatus().Parked);
        v.Poll();
        Assert.IsTrue(w.Lines.Last().Contains("the parked GPU and its slot asleep"), "the log says when, once");
        Assert.AreEqual(1, w.Lines.SkipWhile(l => l != "The PC woke up").Count(l => l.Contains("the parked GPU and its slot asleep")));
        w.SlotUnknown = true;
        w.Now += 100;
        v.Poll();
        Assert.AreEqual(ParkedDetail.Unknown, v.GetStatus().Parked, "never off unless Windows says so");
    }

    [TestMethod]
    public void StatusIsSentAfterEveryChangeOnly()
    {
        var w = new FakeWindows();
        var v = w.Service();
        var sent = new List<Status>();
        v.StatusChanged += sent.Add;
        v.Poll();
        v.Poll();
        Assert.AreEqual(0, sent.Count);
        v.Poll(withBattery: true);
        Assert.AreEqual((1, 6.0), (sent.Count, sent[0].Watts!.Value));
        v.Must(Command.Park, ServiceState.Parked);
        CollectionAssert.IsSubsetOf(new[] { OperationStep.Checking, OperationStep.WakingGpu, OperationStep.Preparing, OperationStep.SwappingDriver, OperationStep.WaitingForPowerOff },
            sent.Select(s => s.Step).ToList());
        Assert.IsTrue(sent.Where(s => s.Operation != OperationKind.None).All(s => s.SecondsLeft is >= 5 and <= 60));
        Assert.AreEqual(ParkedDetail.Off, sent.Last().Parked);
        Assert.AreEqual(sent[0].GpuName, sent.Last().GpuName, "not the name that the parked driver gives it");
    }

    [TestMethod]
    public void NoBatteryValuesWhileTheTrialMeasures()
    {
        var w = new FakeWindows();
        var v = w.Service();
        var sent = new List<Status>();
        v.StatusChanged += sent.Add;
        w.OnSleep = x => { x.Percent = 41 + (int)x.Now % 50; v.Poll(withBattery: true); };
        v.Must(Command.StartTrial, ServiceState.Normal);
        Assert.IsTrue(sent.Count(s => s.Operation == OperationKind.Trial) < 15, $"{sent.Count} messages");
        Assert.AreEqual(1, sent.Where(s => s.Operation == OperationKind.Trial).Select(s => s.BatteryPercent).Distinct().Count());
    }

    // ---------------------------------------------------------------- readiness, programs on the GPU

    private static string Ready(Action<FakeWindows> set)
    {
        var w = new FakeWindows();
        set(w);
        var r = Readiness.From(w.Service().Handle(new Request(1, Command.GetReadiness)).Data!);
        Assert.AreEqual(0, w.Events.Count, "the check changes nothing");
        return string.Join(",", r.Items.Select(i => $"{i.Code}:{i.Severity}"));
    }

    [TestMethod]
    public void ReadinessFindsEverything()
    {
        Assert.AreEqual("", Ready(_ => { }));
        Assert.AreEqual("", Ready(w => { w.Devs[FakeWindows.Gpu].Class = "0302"; w.Devs.Remove(FakeWindows.Audio); }), "a GPU without a screen output, and without audio");
        Assert.AreEqual("", Ready(w => w.Devs[FakeWindows.Audio].Service = w.Devs[FakeWindows.Audio].Running = "NVHDA"));
        Assert.AreEqual("UsbControllerOnGpu:Notice", Ready(w => w.AddDevice(FakeWindows.Usb, "0C03", "USB", "usbxhci.inf", "USBXHCI")));
        Assert.AreEqual("UnsupportedWindows:BlocksParking", Ready(w => w.WindowsOk = false));
        Assert.AreEqual("NotLaptop:BlocksParking", Ready(w => w.Laptop = false));
        Assert.AreEqual("NoNvidiaGpu:BlocksParking", Ready(w => w.Devs.Clear()));
        Assert.AreEqual("SeveralNvidiaGpus:BlocksParking", Ready(w => w.AddDevice(@"PCI\VEN_10DE&DEV_2684&SUBSYS_1&REV_A1\9", "0300", "External", "oem7.inf", "nvlddmkm", "x")));
        Assert.AreEqual("NotNvidiaDriver:BlocksParking", Ready(w => w.Devs[FakeWindows.Gpu].Service = "BasicDisplay"));
        Assert.AreEqual("DeviceNotWorking:BlocksParking", Ready(w => w.Devs[FakeWindows.Audio].Works = false));
        Assert.AreEqual("RestartPending:Notice", Ready(w => w.Devs[FakeWindows.Audio].NeedsRestart = true), "it runs the driver it should");
        Assert.AreEqual("RestartPending:BlocksParking", Ready(w => (w.Devs[FakeWindows.Audio].NeedsRestart, w.Devs[FakeWindows.Audio].Running) = (true, "OldDriver")));
        Assert.AreEqual("OriginalPackageMissing:BlocksParking", Ready(w => w.Store.Remove(FakeWindows.NvInf)));
        Assert.AreEqual("SmartAppControlOn:BlocksParking", Ready(w => w.Sac = true));
        Assert.AreEqual("DisplayOnGpu:BlocksParking", Ready(w => w.Screens.Add(@"DISPLAY\X\1")));
        Assert.AreEqual("OtherAppActive:BlocksParking", Ready(w => w.BladeEco = true));
        Assert.AreEqual("DriverFilesChanged:BlocksParking", Ready(w => w.FilesOk = false));
        Assert.AreEqual("RestartPending:Notice", Ready(w => w.RestartWanted = true));
        Assert.AreEqual("JustStarted:BlocksTrial", Ready(w => w.Now = 329));
        Assert.AreEqual("", Ready(w => w.Now = 330));
        Assert.AreEqual("", Ready(w => (w.OnCharger, w.Percent) = (true, 5)), "the trial does not measure the battery");
        Assert.AreEqual("", Ready(w => w.HasBattery = false));
        Assert.AreEqual("TaskManagerOpen:BlocksTrial", Ready(w => w.TaskManager = true));
        Assert.AreEqual("TrialNeeded:Notice", Ready(w => w.TrialText = null));
        Assert.AreEqual("AppsUsingGpu:BlocksParking", Ready(w => { w.GpuBusyAwake = true; w.Users.Add(new GpuUser(9, "game", false)); w.Users.Add(new GpuUser(4, "dwm", true)); }));
        Assert.AreEqual("", Ready(w => { w.GpuBusyAwake = true; w.Users.Add(new GpuUser(4, "dwm", true)); }), "parts of Windows do not count");
        Assert.AreEqual("GpuUsersUnknown:BlocksParking", Ready(w => { w.GpuBusyAwake = true; w.SmiFails = true; }), "no answer is not the same as nobody");
        Assert.AreEqual("", Ready(w => w.SmiFails = true), "a sleeping GPU has no users");
    }

    [TestMethod]
    public void NoAnswerAboutTheGpusUsersIsNotNobody()
    {
        var w = new FakeWindows { GpuBusyAwake = true, SmiFails = true };
        var v = w.Service();
        Assert.AreEqual(Refusal.Failed, v.Do(Command.GetGpuUsers));
        Assert.AreEqual(Refusal.NotReady, v.Must(Command.Park, ServiceState.Normal).LastRefusal);
        Assert.AreEqual(0, w.Events.Count);

        // Something replaced the parked driver: the GPU is awake and in use, whatever the saved state says.
        w = Helpers.Parked();
        v = w.Service();
        (w.GpuBusyAwake, w.Devs[FakeWindows.Gpu].Running) = (true, "nvlddmkm");
        w.Users.Add(new GpuUser(9, "game", false));
        v.Poll();
        Assert.AreEqual(ServiceState.Replaced, v.GetStatus().State);
        var users = GpuUsers.From(v.Handle(new Request(1, Command.GetGpuUsers)).Data!);
        Assert.AreEqual((false, "game"), (users.GpuAsleep, users.Users.Single().Name));

        // While something runs, nobody looks.
        w = new FakeWindows();
        v = w.Service();
        var during = Refusal.None;
        w.OnSleep = _ => { if (during == Refusal.None) during = v.Do(Command.GetGpuUsers); };
        v.Must(Command.StartTrial, ServiceState.Normal);
        Assert.AreEqual(Refusal.Busy, during);
    }

    /// <summary>Seen on the CI machine: a related device refused to stop, so Windows asks for a restart from then on.</summary>
    [TestMethod]
    public void AFlagThatStaysAfterBringingBackDoesNotBlockTheNextPark()
    {
        var w = Helpers.Parked();
        w.OnCall = c => { if (c == "reuse") w.Devs[FakeWindows.Gpu].NeedsRestart = true; return null; };
        var v = w.Service();
        v.Must(Command.BringBack, ServiceState.Normal);
        Assert.IsTrue(w.Devs[FakeWindows.Gpu].NeedsRestart);
        v.Must(Command.Park, ServiceState.Parked);
    }

    [TestMethod]
    public void AProgramOnTheGpuBlocksParkingAndTheTrial()
    {
        foreach (var command in new[] { Command.Park, Command.StartTrial })
        {
            var w = new FakeWindows { GpuBusyAwake = true };
            w.Users.Add(new GpuUser(9, "game", false));
            Assert.AreEqual(Refusal.GpuInUse, w.Service().Must(command, ServiceState.Normal).LastRefusal);
            Assert.AreEqual(0, w.Events.Count);
        }
    }

    [TestMethod]
    public void ASleepingGpuIsNotWokenToAskWhoUsesIt()
    {
        var w = new FakeWindows();
        w.Users.Add(new GpuUser(9, "game", false));
        var users = GpuUsers.From(w.Service().Handle(new Request(1, Command.GetGpuUsers)).Data!);
        Assert.AreEqual((true, 0, 0), (users.GpuAsleep, users.Users.Count, w.SmiRuns));
        w.GpuBusyAwake = true;
        users = GpuUsers.From(w.Service().Handle(new Request(1, Command.GetGpuUsers)).Data!);
        Assert.AreEqual((false, "game", 9), (users.GpuAsleep, users.Users.Single().Name, users.Users.Single().ProcessId));
    }

    [TestMethod]
    public void AHalfDescribedDeviceIsAnErrorAndNotLeftOut()
    {
        var w = new FakeWindows();
        w.Devs[FakeWindows.Audio].Parent = "";
        Assert.ThrowsException<Refused>(() => Card.Find(w));
        Assert.AreEqual(Refusal.Failed, w.Service().Do(Command.GetReadiness));
    }

    [TestMethod]
    public void ParksTheWholeCardAndNothingElse()
    {
        var w = new FakeWindows();
        w.AddDevice(FakeWindows.Usb, "0C03", "USB", "usbxhci.inf", "USBXHCI");
        w.AddDevice(@"PCI\VEN_10DE&DEV_1111&SUBSYS_1&REV_A1\8", "0403", "Other card", FakeWindows.AudioInf, "HDAudBus", "other slot");
        w.Service().Must(Command.Park, ServiceState.Parked);
        Assert.AreEqual("Audio,Usb,Gpu", string.Join(",", w.State().Devices.Select(d => d.Kind)));
        Assert.AreEqual("HDAudBus", w.Devs[@"PCI\VEN_10DE&DEV_1111&SUBSYS_1&REV_A1\8"].Running);
    }

    [TestMethod]
    public void WakeTrackingCommandsWorkInEveryStateAndAnnounceStatus()
    {
        // Without a wake tracker, both commands are refused and TracksWakes stays false.
        var without = new FakeWindows().Service();
        Assert.IsFalse(without.GetStatus().TracksWakes);
        Assert.AreEqual(Refusal.Failed, without.Do(Command.TrackWakes));
        Assert.AreEqual(Refusal.Failed, without.Do(Command.StopTrackingWakes));

        Valet WithTracker(FakeWindows fake, out WakeTests.FakeEvents trace)
        {
            trace = new WakeTests.FakeEvents();
            return fake.Service(new WakeTracker(trace, new WakeTests.MemoryFile(), fake, () => fake.UtcNow, _ => null, 1));
        }

        // Normal: toggle on and off, harmless when repeated, announces each change to subscribers.
        var w = new FakeWindows();
        var v = WithTracker(w, out var events);
        var sent = new List<Status>();
        v.StatusChanged += sent.Add;
        Assert.IsFalse(v.GetStatus().TracksWakes);
        Assert.AreEqual(Refusal.None, v.Do(Command.TrackWakes));
        Assert.IsTrue(v.GetStatus().TracksWakes);
        Assert.IsTrue(events.IsRunning);
        Assert.AreEqual((1, true), (sent.Count, sent[0].TracksWakes));
        Assert.AreEqual(Refusal.None, v.Do(Command.TrackWakes));
        Assert.AreEqual(1, sent.Count, "already on");
        Assert.AreEqual(Refusal.None, v.Do(Command.StopTrackingWakes));
        Assert.IsFalse(v.GetStatus().TracksWakes);
        Assert.IsFalse(events.IsRunning);
        Assert.AreEqual((2, false), (sent.Count, sent[1].TracksWakes));
        Assert.AreEqual(Refusal.None, v.Do(Command.StopTrackingWakes));
        Assert.AreEqual(2, sent.Count, "already off");

        // Works in Parked, Replaced, NeedsAttention, and RestartNeeded.
        foreach (var (state, make) in new (ServiceState, Func<FakeWindows>)[]
        {
            (ServiceState.Parked, Helpers.Parked),
            (ServiceState.Replaced, Replaced),
            (ServiceState.NeedsAttention, () => { var f = Helpers.Parked(); f.StateText = "{\"format\":9}"; return f; }),
            (ServiceState.RestartNeeded, () => { var f = Helpers.Parked(); f.StateText = "broken"; f.FailAt = Points.RestoreStarted; return f; }),
        })
        {
            var svc = WithTracker(make(), out _);
            Assert.AreEqual(state, svc.GetStatus().State);
            Assert.AreEqual(Refusal.None, svc.Do(Command.TrackWakes));
            Assert.IsTrue(svc.GetStatus().TracksWakes);
            Assert.AreEqual(Refusal.None, svc.Do(Command.StopTrackingWakes));
            Assert.IsFalse(svc.GetStatus().TracksWakes);
        }

        // Also works while an operation is running.
        w = new FakeWindows();
        var during = WithTracker(w, out _);
        var toggled = false;
        w.OnCall = _ =>
        {
            if (toggled) return null;
            toggled = true;
            Assert.AreEqual(ServiceState.Parking, during.GetStatus().State);
            Assert.AreEqual(Refusal.None, during.Do(Command.TrackWakes));
            Assert.IsTrue(during.GetStatus().TracksWakes);
            Assert.AreEqual(Refusal.None, during.Do(Command.StopTrackingWakes));
            Assert.IsFalse(during.GetStatus().TracksWakes);
            return null;
        };
        during.Must(Command.Park, ServiceState.Parked);
        Assert.IsTrue(toggled);
    }
}
