using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using GpuValet.App.Copy;
using GpuValet.App.Protocol;
using GpuValet.App.SystemIntegration;
using GpuValet.App.ViewModels;
using GpuValet.App.Views;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.App.Tests;

[TestClass]
public class BehaviorAndSafetyTests
{
    private static (MainViewModel Vm, StubServiceClient Client, StubScreenAwakeController Awake, StubProcessCloser Closer, StubExternalLauncher Launcher) CreateVm()
    {
        var client = new StubServiceClient();
        var awake = new StubScreenAwakeController();
        var closer = new StubProcessCloser();
        var launcher = new StubExternalLauncher();
        var vm = new MainViewModel(client, awake, closer, launcher, dispatch: a => a());
        return (vm, client, awake, closer, launcher);
    }

    [TestMethod]
    public void MessageBoxHelperDoesNotPassHiddenOrNullOwnerToOwnerOverload()
    {
        Assert.IsFalse(DialogHelper.CanUseAsOwner(null), "Null window must never be passed as a MessageBox owner.");

        StaRunner.Run(() =>
        {
            var (vm, _, _, _, _) = CreateVm();
            using var _ = vm;
            var hiddenWindow = new MainWindow(vm, hasTrayIcon: true);
            try
            {
                // Window started in --tray is never shown, so passing it as owner would crash or fail.
                Assert.IsFalse(DialogHelper.CanUseAsOwner(hiddenWindow), "Hidden/unshown window must use ownerless MessageBox overload.");
            }
            finally
            {
                hiddenWindow.CloseWithoutQuestions();
            }
        });
    }

    [TestMethod]
    public void DismissedAlertDoesNotReappearOnBatteryTicksAndOldFailureIsNotShownAtStartup()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;

        var oldFinished = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);
        // Initial status on connect has an old failed operation: must NOT pop up an alert banner at startup.
        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            LastOperation = OperationKind.Park,
            LastOutcome = Outcome.Failed,
            LastRefusal = Refusal.Failed,
            LastFinished = oldFinished,
            OnCharger = false,
            Watts = 14.0,
            ServiceVersion = "0.1.0-test",
        });

        Assert.IsFalse(vm.HasAlertBanner, "An old failure from before connecting must not be shown at startup.");

        // Now a NEW failure happens while connected -> alert banner must appear once.
        var newFinished = new DateTime(2026, 12, 28, 18, 0, 0, DateTimeKind.Utc);
        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            LastOperation = OperationKind.Park,
            LastOutcome = Outcome.Failed,
            LastRefusal = Refusal.GpuInUse,
            LastFinished = newFinished,
            OnCharger = false,
            Watts = 14.2,
            ServiceVersion = "0.1.0-test",
        });

        Assert.IsTrue(vm.HasAlertBanner, "A new failure while connected should show the alert banner.");

        // User dismisses the alert.
        vm.DismissAlertCommand.Execute(null);
        Assert.IsFalse(vm.HasAlertBanner);

        // Subsequent 5-second battery ticks carrying the same LastFinished must NOT re-show the dismissed banner.
        for (var i = 0; i < 3; i++)
        {
            client.EmitStatus(new Status
            {
                State = ServiceState.Normal,
                TrialPassed = true,
                LastOperation = OperationKind.Park,
                LastOutcome = Outcome.Failed,
                LastRefusal = Refusal.GpuInUse,
                LastFinished = newFinished,
                OnCharger = false,
                Watts = 14.0 + i * 0.2,
                ServiceVersion = "0.1.0-test",
            });
            Assert.IsFalse(vm.HasAlertBanner, $"Dismissed alert reappeared on battery tick {i + 1}.");
        }
    }

    [TestMethod]
    public void ReconnectShowsOperationInterruptedDuringOutageOnceAndHidesOlderOutcome()
    {
        var nowUtc = new DateTime(2026, 12, 28, 19, 0, 0, DateTimeKind.Utc);
        var client = new StubServiceClient();
        using var vm = new MainViewModel(
            client,
            new StubScreenAwakeController(),
            new StubProcessCloser(),
            new StubExternalLauncher(),
            dispatch: a => a(),
            utcNow: () => nowUtc);

        // Initial startup: even if the app sees Disconnected before its first connection, an existing failure stays hidden.
        client.EmitConnectionState(ServiceConnectionState.Disconnected);
        nowUtc = nowUtc.AddSeconds(2);
        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            LastOperation = OperationKind.Park,
            LastOutcome = Outcome.Interrupted,
            LastFinished = nowUtc,
            ServiceVersion = "0.1.0-test",
        });
        Assert.IsFalse(vm.HasAlertBanner, "Initial connection at startup must not show a previous failure.");

        // Lose connection while open, then reconnect with an OLD failure from before the disconnect -> stays hidden.
        var oldFinished = nowUtc.AddMinutes(-10);
        nowUtc = nowUtc.AddSeconds(30);
        client.EmitConnectionState(ServiceConnectionState.Disconnected);
        nowUtc = nowUtc.AddSeconds(4);
        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            LastOperation = OperationKind.Park,
            LastOutcome = Outcome.Failed,
            LastFinished = oldFinished,
            ServiceVersion = "0.1.0-test",
        });
        Assert.IsFalse(vm.HasAlertBanner, "An outcome finished before the connection was lost must stay hidden.");

        // A switch is running when the service restarts. Connection drops at disconnectTime, then retries emit
        // Disconnected again later; the earliest disconnect timestamp must be kept so LastFinished >= disconnectTime shows once.
        nowUtc = nowUtc.AddSeconds(10);
        client.EmitStatus(new Status
        {
            State = ServiceState.Parking,
            Operation = OperationKind.Park,
            Step = OperationStep.SwappingDriver,
            TrialPassed = true,
            ServiceVersion = "0.1.0-test",
        });

        nowUtc = nowUtc.AddSeconds(5);
        var disconnectTime = nowUtc;
        client.EmitConnectionState(ServiceConnectionState.Disconnected);

        nowUtc = disconnectTime.AddSeconds(5);
        client.EmitConnectionState(ServiceConnectionState.Disconnected);

        var interruptedAt = disconnectTime.AddSeconds(3);
        nowUtc = disconnectTime.AddSeconds(6);
        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            LastOperation = OperationKind.Park,
            LastOutcome = Outcome.Interrupted,
            LastFinished = interruptedAt,
            ServiceVersion = "0.1.0-test",
        });

        Assert.IsTrue(vm.HasAlertBanner, "A switch cut short while the app was open must be shown once after reconnect.");
        StringAssert.Contains(vm.AlertBanner!.Title.ToLowerInvariant(), "interrupted");

        // Dismiss and confirm neither later status ticks nor another reconnect re-show the same interrupted result.
        vm.DismissAlertCommand.Execute(null);
        Assert.IsFalse(vm.HasAlertBanner);

        nowUtc = nowUtc.AddSeconds(5);
        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            LastOperation = OperationKind.Park,
            LastOutcome = Outcome.Interrupted,
            LastFinished = interruptedAt,
            OnCharger = false,
            Watts = 14.1,
            ServiceVersion = "0.1.0-test",
        });
        Assert.IsFalse(vm.HasAlertBanner, "Dismissed interrupted banner must not reappear on later ticks.");

        nowUtc = nowUtc.AddSeconds(30);
        client.EmitConnectionState(ServiceConnectionState.Disconnected);
        nowUtc = nowUtc.AddSeconds(3);
        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            LastOperation = OperationKind.Park,
            LastOutcome = Outcome.Interrupted,
            LastFinished = interruptedAt,
            ServiceVersion = "0.1.0-test",
        });
        Assert.IsFalse(vm.HasAlertBanner, "An already-seen interrupted result must not reappear on a later reconnect.");
    }

    [TestMethod]
    public void ReadinessRefreshesWhenReturningToNormalOrTrialPassesAndHidesWhileParked()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;

        client.NextReadiness = new Readiness(FirmwareHint.LooksSupported, new[]
        {
            new ReadinessItem(ReadinessCode.TrialNeeded, Severity.BlocksParking),
        });

        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = false,
            ServiceVersion = "0.1.0-test",
        });

        Assert.AreEqual(1, client.SentCommands.Count(c => c.Command == Command.GetReadiness));
        Assert.IsTrue(vm.HasBlockers);

        // Trial runs -> blockers cleared while not Normal.
        client.EmitStatus(new Status
        {
            State = ServiceState.Trial,
            Operation = OperationKind.Trial,
            Step = OperationStep.WatchingSleep,
            TrialPassed = false,
            ServiceVersion = "0.1.0-test",
        });
        Assert.IsFalse(vm.HasBlockers);

        // Trial finishes -> returns to Normal with TrialPassed = true -> readiness reloads automatically and clears TrialNeeded.
        client.NextReadiness = new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>());
        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            Verdict = TrialVerdict.Works,
            LastOperation = OperationKind.Trial,
            LastOutcome = Outcome.Succeeded,
            ServiceVersion = "0.1.0-test",
        });

        Assert.AreEqual(2, client.SentCommands.Count(c => c.Command == Command.GetReadiness), "Readiness must reload when returning to Normal with TrialPassed=true.");
        Assert.IsFalse(vm.HasBlockers);

        // Suppose a blocker appears in Normal, then GPU parks -> blockers must hide while Parked.
        client.NextReadiness = new Readiness(FirmwareHint.LooksSupported, new[]
        {
            new ReadinessItem(ReadinessCode.UsbControllerOnGpu, Severity.Notice),
        });
        vm.ApplyReadiness(client.NextReadiness);
        Assert.IsTrue(vm.HasBlockers);

        client.EmitStatus(new Status
        {
            State = ServiceState.Parked,
            Parked = ParkedDetail.Off,
            TrialPassed = true,
            ServiceVersion = "0.1.0-test",
        });
        Assert.IsFalse(vm.HasBlockers, "What is in the way must not stay visible while parked.");

        // Returning from Parked to Normal triggers a fresh readiness check.
        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            ServiceVersion = "0.1.0-test",
        });
        Assert.AreEqual(3, client.SentCommands.Count(c => c.Command == Command.GetReadiness), "Readiness must reload on change back to Normal.");
    }

    [TestMethod]
    public void MissingDriverAndRestartNeededAreShownOnceAndMissingDriverWorksInReplaced()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;

        // First status -> Normal, then transition to RestartNeeded with LastOutcome = RestartNeeded.
        client.EmitStatus(new Status { State = ServiceState.Normal, TrialPassed = true, ServiceVersion = "0.1.0" });
        client.EmitStatus(new Status
        {
            State = ServiceState.RestartNeeded,
            LastOperation = OperationKind.Park,
            LastOutcome = Outcome.RestartNeeded,
            LastRefusal = Refusal.RestartNeeded,
            LastFinished = new DateTime(2026, 12, 28, 19, 0, 0, DateTimeKind.Utc),
            TrialPassed = true,
            ServiceVersion = "0.1.0",
        });

        Assert.IsFalse(vm.HasAlertBanner, "RestartNeeded is already shown in the main status card and must not also duplicate as an alert banner.");
        StringAssert.Contains(vm.StatusSentence, "Restart Windows");

        // Missing original driver in Replaced state surfaces in the main status card once.
        client.EmitStatus(new Status
        {
            State = ServiceState.Replaced,
            OriginalDriverMissing = true,
            TrialPassed = true,
            ServiceVersion = "0.1.0",
        });
        StringAssert.Contains(vm.StatusSentence.ToLowerInvariant(), "missing");
        StringAssert.Contains(vm.StatusDetail.ToLowerInvariant(), "not be enough");
        Assert.AreEqual("Driver missing", vm.StatusBadgeLabel);
    }

    private static readonly Status NormalStatus = new() { State = ServiceState.Normal, TrialPassed = true, ServiceVersion = "0.1.0-test" };
    private static Readiness Says(params ReadinessItem[] items) => new(FirmwareHint.LooksSupported, items);

    [TestMethod]
    public void WhatIsInTheWayGoesAwayByItselfOnceItIsOver()
    {
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var client = new StubServiceClient { NextReadiness = Says(new ReadinessItem(ReadinessCode.GpuUsersUnknown, Severity.BlocksParking)) };
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a(), utcNow: () => now);
        int Asked() => client.SentCommands.Count(c => c.Command == Command.GetReadiness);
        void Look(bool userCameBack = false) => vm.LookAgainAsync(userCameBack).GetAwaiter().GetResult();
        client.EmitStatus(NormalStatus);
        Assert.IsTrue(vm.HasBlockers);

        now = now.AddSeconds(3);
        Look(userCameBack: true);
        Assert.AreEqual(1, Asked(), "not more often than every 10 seconds");

        // The same answer again: the list is not built anew under the focus or a screen reader.
        var shown = vm.Blockers[0];
        now = now.AddSeconds(10);
        Look();
        Assert.AreEqual(2, Asked());
        Assert.AreSame(shown, vm.Blockers[0]);

        // No answer: what is shown stays, and there is no alert, as nobody asked.
        foreach (var answer in new Func<CommandReply>[] { () => new CommandReply(Refusal.Busy), () => throw new TimeoutException() })
        {
            client.Responder = (_, _) => answer();
            now = now.AddSeconds(10);
            Look();
            Assert.IsTrue(vm.HasBlockers);
            Assert.IsFalse(vm.HasAlertBanner);
        }
        client.Responder = null;

        client.NextReadiness = Says();
        now = now.AddSeconds(10);
        Look();
        Assert.IsFalse(vm.HasBlockers);

        // Nothing is in the way: only asked when the user comes back to the window.
        var asked = Asked();
        client.NextReadiness = Says(new ReadinessItem(ReadinessCode.TaskManagerOpen, Severity.BlocksTrial));
        now = now.AddSeconds(60);
        Look();
        Assert.AreEqual(asked, Asked());
        Look(userCameBack: true);
        Assert.IsTrue(vm.HasBlockers);

        // Never while the GPU is switched or measured.
        asked = Asked();
        now = now.AddSeconds(60);
        client.EmitStatus(new Status { State = ServiceState.Trial, Operation = OperationKind.Trial, Step = OperationStep.WatchingSleep, TrialPassed = true, ServiceVersion = "0.1.0-test" });
        Look(userCameBack: true);
        Assert.AreEqual(asked, Asked());
    }

    [TestMethod]
    public void AnOldAnswerAboutWhatIsInTheWayDoesNotReplaceANewerOne()
    {
        var client = new StubServiceClient { ReadinessWaits = new() };
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
        client.EmitStatus(NormalStatus);
        client.EmitStatus(new Status { State = ServiceState.Parked, Parked = ParkedDetail.Off, TrialPassed = true, ServiceVersion = "0.1.0-test" });
        client.EmitStatus(NormalStatus);
        Assert.AreEqual(2, client.ReadinessWaits.Count);
        client.ReadinessWaits[1].SetResult((Refusal.None, Says()));
        client.ReadinessWaits[0].SetResult((Refusal.None, Says(new ReadinessItem(ReadinessCode.GpuUsersUnknown, Severity.BlocksParking))));
        Assert.IsFalse(vm.HasBlockers);
    }

    [TestMethod]
    public void ParkedStateHidesAppsUsingGpuAndCheckReadiness()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;

        client.EmitStatus(new Status { State = ServiceState.Normal, TrialPassed = true, ServiceVersion = "0.1.0" });
        Assert.IsTrue(vm.ShowGpuUsersAndReadinessActions);
        Assert.IsTrue(vm.CanCheckReadiness);
        Assert.IsTrue(vm.OpenGpuUsersCommand.CanExecute(null));

        vm.ActivePage = AppPage.GpuUsers;
        client.EmitStatus(new Status { State = ServiceState.Parked, Parked = ParkedDetail.Off, TrialPassed = true, ServiceVersion = "0.1.0" });

        Assert.IsFalse(vm.ShowGpuUsersAndReadinessActions, "Apps using GPU and Check readiness must be hidden while parked.");
        Assert.IsFalse(vm.CanCheckReadiness);
        Assert.IsFalse(vm.OpenGpuUsersCommand.CanExecute(null));
        Assert.AreEqual(AppPage.Overview, vm.ActivePage, "Entering Parked state should leave the GpuUsers page.");
    }

    [TestMethod]
    public async Task ParkCannotStartWithoutPassedTrial()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;

        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = false,
            ServiceVersion = "0.1.0-test",
            Signing = SigningRoute.LocalCertificate,
        });

        Assert.IsFalse(vm.CanPark);
        Assert.IsFalse(vm.ParkCommand.CanExecute(null));
        Assert.AreEqual("Set up the trial", vm.PrimaryActionLabel);

        await vm.ParkAsync();
        Assert.IsFalse(client.SentCommands.Any(c => c.Command == Command.Park), "Park must never be sent without a passed trial.");
    }

    [TestMethod]
    public async Task TrialCannotStartWithoutConsentAndSendsCurrentVersionWithConsent()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;

        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = false,
            ServiceVersion = "0.1.0-test",
            Signing = SigningRoute.LocalCertificate,
        });

        await vm.OpenTrialAsync();
        Assert.AreEqual(TrialStage.Readiness, vm.Trial.Stage);
        Assert.IsTrue(vm.Trial.CanProceedToConsent);

        vm.Trial.GoToConsent();
        Assert.AreEqual(TrialStage.Consent, vm.Trial.Stage);
        Assert.IsFalse(vm.Trial.ConsentAccepted);
        Assert.IsFalse(vm.Trial.CanStartTrial);
        Assert.IsFalse(vm.Trial.StartTrialCommand.CanExecute(null));

        await vm.Trial.StartTrialAsync();
        Assert.IsFalse(client.SentCommands.Any(c => c.Command == Command.StartTrial), "StartTrial must not be sent without consent.");

        CollectionAssert.AreEqual(Consent.Points(SigningRoute.LocalCertificate).ToList(), vm.Trial.ConsentPoints.ToList());

        vm.Trial.ConsentAccepted = true;
        Assert.IsTrue(vm.Trial.CanStartTrial);
        await vm.Trial.StartTrialAsync();

        var sent = client.SentCommands.Single(c => c.Command == Command.StartTrial);
        Assert.AreEqual(Consent.Version, sent.Consent);
    }

    [TestMethod]
    public void CheckingTheParkedGpuStopsAnimationsKeepsScreenOnAndPausesPowerAveraging()
    {
        var (vm, client, awake, _, _) = CreateVm();
        using var _ = vm;

        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = false,
            OnCharger = false,
            Watts = 14.0,
            ServiceVersion = "0.1.0-test",
            Signing = SigningRoute.PublicCertificate,
        });
        Assert.IsFalse(awake.IsKeepingScreenOn);
        Assert.IsTrue(vm.AreAnimationsAllowed);
        Assert.AreEqual("14.0 W", vm.BatteryNowText);

        client.EmitStatus(new Status
        {
            State = ServiceState.Trial,
            Operation = OperationKind.Trial,
            Step = OperationStep.WatchingSleep,
            SecondsLeft = 300,
            OnCharger = false,
            Watts = 22.5,
            ServiceVersion = "0.1.0-test",
            Signing = SigningRoute.PublicCertificate,
        });

        Assert.IsTrue(vm.IsTrialActive);
        Assert.IsTrue(vm.IsCheckingParkedGpu);
        Assert.IsFalse(vm.AreAnimationsAllowed);
        Assert.IsTrue(awake.IsKeepingScreenOn);
        Assert.AreEqual(("Paused", "Paused"), (vm.BatteryNowText, vm.BatteryAverageText), "not an old value as if it were new");

        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            Verdict = TrialVerdict.Works,
            TrialTurnedOff = true,
            TrialAsked = 3,
            TrialWoke = 0,
            LastOperation = OperationKind.Trial,
            LastOutcome = Outcome.Succeeded,
            OnCharger = false,
            Watts = 14.2,
            ServiceVersion = "0.1.0-test",
            Signing = SigningRoute.PublicCertificate,
        });

        Assert.IsFalse(vm.IsTrialActive);
        Assert.IsFalse(vm.IsCheckingParkedGpu);
        Assert.IsTrue(vm.AreAnimationsAllowed);
        Assert.IsFalse(awake.IsKeepingScreenOn);
        Assert.AreEqual(TrialStage.Result, vm.Trial.Stage);
    }

    [TestMethod]
    public async Task GpuUsersStartsUncheckedBlocksSystemAndOtherSessionAndWarnsBeforeForceClose()
    {
        var (vm, client, _, closer, _) = CreateVm();
        using var _ = vm;

        closer.Inspector = (pid, name, sys) =>
        {
            if (sys || pid == 2002)
            {
                // pid 2002 simulates a process from another user/session.
                return new ProcessTarget(pid, name, null, null, canCloseInCurrentSession: false);
            }
            return new ProcessTarget(pid, name, name, new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc), canCloseInCurrentSession: true);
        };

        client.NextGpuUsers = new GpuUsers(false, new[]
        {
            new GpuUser(1001, "EditorApp", false),
            new GpuUser(1002, "StubbornApp", false),
            new GpuUser(2002, "OtherUserApp", false),
            new GpuUser(4, "dwm.exe", true),
        });

        client.EmitStatus(new Status { State = ServiceState.Normal, TrialPassed = true, ServiceVersion = "0.1.0-test" });
        await vm.OpenGpuUsersAsync();

        // One that cannot be closed here is in the way of parking too. It is shown, and cannot be ticked.
        var other = vm.GpuUsers.Users.Single(u => u.ProcessId == 2002);
        other.IsSelected = true;
        Assert.IsFalse(other.CanSelect || other.IsSelected);
        StringAssert.Contains(other.KindLabel, "cannot be closed here");
        StringAssert.Contains(vm.GpuUsers.StatusMessage, "Close the others yourself");
        Assert.AreEqual(4, vm.GpuUsers.Users.Count);
        Assert.IsTrue(vm.GpuUsers.Users.All(u => !u.IsSelected));
        Assert.IsFalse(vm.GpuUsers.CloseSelectedCommand.CanExecute(null));

        var systemUser = vm.GpuUsers.Users.Single(u => u.IsSystem);
        Assert.IsFalse(systemUser.CanSelect);
        systemUser.IsSelected = true;
        Assert.IsFalse(systemUser.IsSelected);

        // Verify 20-second default grace period on real Win32ProcessCloser and non-blocking closing message.
        Assert.AreEqual(TimeSpan.FromSeconds(20), new Win32ProcessCloser().GracefulWaitPeriod);

        vm.GpuUsers.Users[0].IsSelected = true;
        vm.GpuUsers.Users[1].IsSelected = true;
        var tcs = new TaskCompletionSource<CloseAttemptResult>();
        closer.GracefulAsyncHandler = _ => tcs.Task;

        var closeTask = vm.GpuUsers.CloseSelectedNormallyAsync();
        Assert.IsTrue(vm.GpuUsers.IsClosing);
        StringAssert.Contains(vm.GpuUsers.StatusMessage.ToLowerInvariant(), "save");
        StringAssert.Contains(vm.GpuUsers.StatusMessage, "20 seconds");

        tcs.SetResult(new CloseAttemptResult(new[] { 1001 }, new[] { 1002 }));
        await closeTask;

        Assert.AreEqual(1, closer.GracefulCalls.Count);
        Assert.AreEqual(0, closer.ForceCalls.Count);
        CollectionAssert.DoesNotContain(closer.GracefulCalls[0].Select(t => t.ProcessId).ToList(), 4);
        Assert.IsTrue(vm.GpuUsers.NeedsForceConfirmation);
        StringAssert.Contains(vm.GpuUsers.ForceWarningText.ToLowerInvariant(), "unsaved work");
        StringAssert.Contains(vm.GpuUsers.ForceWarningText.ToLowerInvariant(), "save");

        closer.ForceHandler = _ => new CloseAttemptResult(new[] { 1002 }, Array.Empty<int>());
        await vm.GpuUsers.ForceClosePendingAsync();

        Assert.AreEqual(1, closer.ForceCalls.Count);
        CollectionAssert.AreEqual(new[] { 1002 }, closer.ForceCalls[0].Select(t => t.ProcessId).ToList());
        Assert.IsFalse(vm.GpuUsers.NeedsForceConfirmation);
    }

    /// <summary>Methods and constructors of a type that call another one, or make a delegate of it.</summary>
    private static System.Collections.Generic.IEnumerable<string> MethodsThatUse(MethodInfo wanted, Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
        {
            var il = method.GetMethodBody()?.GetILAsByteArray();
            if (il == null) continue;
            for (var i = 0; i <= il.Length - 5; i++)
            {
                var twoBytes = il[i] == 0xFE && i <= il.Length - 6 && il[i + 1] == 0x06;      // ldftn
                if (il[i] != 0x28 && il[i] != 0x6F && !twoBytes) continue;                    // call, callvirt
                MethodBase? used = null;
                // These bytes may just as well be part of something else, and then name no method.
                try { used = type.Module.ResolveMethod(BitConverter.ToInt32(il, twoBytes ? i + 2 : i + 1)); }
                catch (Exception e) when (e is ArgumentException or BadImageFormatException) { }
                if (used == null || used != wanted) continue;
                yield return $"{type.FullName}.{method.Name}";
                break;
            }
        }
    }

    /// <summary>Never runs. For the test of the search above.</summary>
    private sealed class UsesTheUncheckedConnection
    {
        private readonly Func<string, int, CancellationToken, Task<System.IO.Pipes.NamedPipeClientStream>> _delegate;
        private readonly Func<Task<System.IO.Pipes.NamedPipeClientStream>> _lambda = () => PipeClient.ConnectUncheckedAsync("x", 1, default);
        public UsesTheUncheckedConnection() => _delegate = PipeClient.ConnectUncheckedAsync;
        public Task<System.IO.Pipes.NamedPipeClientStream> Method() => _delegate == null ? _lambda() : PipeClient.ConnectUncheckedAsync("x", 1, default);
    }

    /// <summary>The service was restarted, or the lock was taken: there is no answer, and an older one must not stand in for it.</summary>
    [TestMethod]
    [DataRow(OperationKind.None, Outcome.None)]
    [DataRow(OperationKind.Trial, Outcome.Failed)]
    [DataRow(OperationKind.Trial, Outcome.Interrupted)]
    public void ATrialThatWasCutShortEndsWithoutAnAnswer(OperationKind last, Outcome outcome)
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        client.EmitStatus(new Status { State = ServiceState.Trial, Operation = OperationKind.Trial, Step = OperationStep.WatchingSleep, ServiceVersion = "0.1.0-test" });
        Assert.AreEqual(TrialStage.Progress, vm.Trial.Stage);
        client.EmitConnectionState(ServiceConnectionState.Disconnected);
        client.EmitStatus(new Status
        {
            State = ServiceState.Normal, TrialPassed = true, Verdict = TrialVerdict.Works, LastOperation = last, LastOutcome = outcome,
            LastRefusal = outcome == Outcome.Failed ? Refusal.Busy : Refusal.None, ServiceVersion = "0.1.0-test",
        });
        Assert.AreEqual((TrialStage.Result, TrialVerdict.NoAnswer), (vm.Trial.Stage, vm.Trial.Verdict));
    }

    [TestMethod]
    public async Task AGpuUserCheckThatFailsDoesNotKeepTheOldAnswer()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        client.EmitStatus(new Status { State = ServiceState.Normal, TrialPassed = true, ServiceVersion = "0.1.0-test" });
        client.NextGpuUsers = new GpuUsers(true, Array.Empty<GpuUser>());
        await vm.GpuUsers.RefreshAsync();
        StringAssert.Contains(vm.GpuUsers.StatusMessage, "asleep");

        client.Responder = (_, _) => new CommandReply(Refusal.Failed);
        await vm.GpuUsers.RefreshAsync();
        Assert.IsTrue(vm.GpuUsers.HasErrorBanner);
        Assert.IsFalse(vm.GpuUsers.GpuAsleep || vm.GpuUsers.StatusMessage.Contains("asleep"));
        StringAssert.Contains(vm.GpuUsers.StatusMessage, "could not check");
    }

    [TestMethod]
    public async Task ATrayActionThatFailsOpensTheWindowAndOneThatWorksDoesNot()
    {
        var before = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
        Status Now(ServiceState state, Outcome outcome = Outcome.None, Refusal refusal = Refusal.None, OperationKind running = OperationKind.None, int finished = 0) => new()
        {
            State = state, TrialPassed = true, ServiceVersion = "0.1.0-test", Operation = running, LastOperation = OperationKind.Park, LastOutcome = outcome, LastRefusal = refusal,
            LastFinished = before.AddMinutes(finished),
        };
        async Task<int> OpenedAsync(Refusal answer, params Status[] then)
        {
            var (vm, client, _, _, _) = CreateVm();
            using var _ = vm;
            var opened = 0;
            vm.TrayActionFailed += () => opened++;
            client.EmitStatus(Now(ServiceState.Normal));
            client.Responder = (command, _) => command == Command.Park ? new CommandReply(answer) : new CommandReply(Refusal.Failed);
            await vm.ParkFromTrayAsync();
            foreach (var s in then) client.EmitStatus(s);
            return opened;
        }
        var parking = Now(ServiceState.Parking, running: OperationKind.Park);
        Assert.AreEqual(1, await OpenedAsync(Refusal.GpuInUse), "refused at once");
        Assert.AreEqual(1, await OpenedAsync(Refusal.None, parking, Now(ServiceState.Normal, Outcome.Failed, Refusal.DisplayAttached, finished: 1), Now(ServiceState.Normal, Outcome.Failed, Refusal.DisplayAttached, finished: 1)), "failed later, and once only");
        Assert.AreEqual(1, await OpenedAsync(Refusal.None, parking, Now(ServiceState.RestartNeeded, Outcome.RestartNeeded, Refusal.RestartNeeded, finished: 1)));
        Assert.AreEqual(0, await OpenedAsync(Refusal.None, parking, Now(ServiceState.Parked, Outcome.Succeeded, finished: 1)));

        // The same from the window opens nothing.
        var (own, ownClient, _, _, _) = CreateVm();
        using var __ = own;
        own.TrayActionFailed += () => Assert.Fail("not from the tray");
        ownClient.EmitStatus(Now(ServiceState.Normal));
        ownClient.Responder = (_, _) => new CommandReply(Refusal.GpuInUse);
        await own.ParkAsync();
        Assert.IsTrue(own.HasAlertBanner);
    }

    private static Status In(ServiceState state, bool missing = false, bool trialPassed = true, OperationKind last = OperationKind.None, Outcome outcome = Outcome.None) => new()
    {
        State = state, Parked = state == ServiceState.Parked ? ParkedDetail.Off : ParkedDetail.None, OriginalDriverMissing = missing, TrialPassed = trialPassed,
        LastOperation = last, LastOutcome = outcome, ServiceVersion = "0.1.0-test",
    };

    [TestMethod]
    public void TheFirstThingInTheWayIsNamedBesideTheMainButton()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        client.NextReadiness = Says(
            new ReadinessItem(ReadinessCode.UsbControllerOnGpu, Severity.Notice),
            new ReadinessItem(ReadinessCode.AppsUsingGpu, Severity.BlocksParking, "PhotoEditor"),
            new ReadinessItem(ReadinessCode.DisplayOnGpu, Severity.BlocksParking, "Monitor"),
            new ReadinessItem(ReadinessCode.TaskManagerOpen, Severity.BlocksTrial));
        client.EmitStatus(In(ServiceState.Normal));
        StringAssert.Contains(vm.FirstBlockerTitle, "PhotoEditor");
        StringAssert.StartsWith(vm.MoreBlockersText, "1 more thing");      // the charger is only in the way of a trial
        Assert.AreEqual("Also in the way", vm.OtherItemsHeading);
        CollectionAssert.AreEqual(new[] { ReadinessCode.UsbControllerOnGpu, ReadinessCode.DisplayOnGpu, ReadinessCode.TaskManagerOpen }, vm.OtherItems.Select(i => i.Item.Code).ToList(), "nothing is said twice");

        // Nothing is in the way, and no other state shows it.
        vm.ApplyReadiness(Says(new ReadinessItem(ReadinessCode.UsbControllerOnGpu, Severity.Notice)));
        Assert.IsFalse(vm.HasFirstBlocker);
        Assert.AreEqual((true, "Good to know", ""), (vm.HasOtherItems, vm.OtherItemsHeading, vm.MoreBlockersText));
        client.EmitStatus(In(ServiceState.Parked));
        Assert.IsFalse(vm.HasFirstBlocker || vm.HasOtherItems);

        // Before the trial, what stops the trial counts. That it is needed is what the state says already.
        client.NextReadiness = Says(new ReadinessItem(ReadinessCode.TaskManagerOpen, Severity.BlocksTrial), new ReadinessItem(ReadinessCode.TrialNeeded, Severity.Notice));
        client.EmitStatus(In(ServiceState.Normal, trialPassed: false));
        StringAssert.Contains(vm.FirstBlockerTitle, "Task Manager");
        Assert.IsFalse(vm.HasOtherItems);
        client.EmitConnectionState(ServiceConnectionState.Disconnected);
        Assert.IsFalse(vm.HasFirstBlocker);
    }

    [TestMethod]
    public async Task ARefusalBecauseOfAppsIsExplainedWhereItLeadsAndEndsWithItsCause()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        client.EmitStatus(In(ServiceState.Normal));
        client.NextGpuUsers = new GpuUsers(false, new[] { new GpuUser(1001, "EditorApp", false), new GpuUser(4, "dwm.exe", true) });
        CommandReply Answer(Command command, int? _) => command switch
        {
            Command.Park => new CommandReply(Refusal.GpuInUse),
            Command.GetGpuUsers => new CommandReply(Refusal.None, client.NextGpuUsers.ToFields()),
            _ => new CommandReply(Refusal.None, client.NextReadiness.ToFields()),
        };
        client.Responder = Answer;

        await vm.ParkAsync();
        Assert.AreEqual(AppPage.GpuUsers, vm.ActivePage);
        Assert.IsTrue(vm.ShowAlertBanner, "the reason is on the page that opened");
        vm.ActivePage = AppPage.Help;
        Assert.IsFalse(vm.ShowAlertBanner);
        vm.ActivePage = AppPage.Overview;
        Assert.IsTrue(vm.ShowAlertBanner);

        vm.ActivePage = AppPage.GpuUsers;
        vm.GpuUsers.Users.Single(u => u.CanSelect).IsSelected = true;
        await vm.GpuUsers.CloseSelectedNormallyAsync();
        Assert.IsFalse(vm.HasAlertBanner, "the app is closed, and Windows' own programs are not in the way");

        // The list never showed a cause: then the alert is all that says why nothing happened.
        client.NextGpuUsers = new GpuUsers(false, Array.Empty<GpuUser>());
        await vm.ParkAsync();
        vm.ApplyReadiness(Says());
        Assert.IsTrue(vm.ShowAlertBanner);
    }

    [TestMethod]
    public async Task ARefusalAsksAgainWhatIsInTheWayAndGoesOnceThatIsOver()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        client.EmitStatus(In(ServiceState.Normal));
        client.NextReadiness = Says(new ReadinessItem(ReadinessCode.DisplayOnGpu, Severity.BlocksParking, "Monitor"));
        client.Responder = (command, _) => command == Command.Park ? new CommandReply(Refusal.DisplayAttached) : new CommandReply(Refusal.None, client.NextReadiness.ToFields());
        await vm.ParkAsync();
        Assert.IsTrue(vm.ShowAlertBanner && vm.HasFirstBlocker);
        vm.ApplyReadiness(Says());
        Assert.IsFalse(vm.HasAlertBanner || vm.HasFirstBlocker);
    }

    [TestMethod]
    public async Task WithoutTheNvidiaDriverTheMainButtonIsToGetIt()
    {
        var (vm, client, _, _, launcher) = CreateVm();
        using var _ = vm;
        foreach (var (state, bringBack) in new[] { (ServiceState.Parked, true), (ServiceState.NeedsAttention, true), (ServiceState.RestartNeeded, false) })
        {
            client.EmitStatus(In(state, missing: true));
            Assert.AreEqual("Get the NVIDIA driver", vm.PrimaryActionLabel, state.ToString());
            Assert.AreEqual((true, bringBack, false), (vm.CanRunPrimaryAction, vm.ShowBringBackAsSecondary, vm.ShowDriverPageAsSecondary), state.ToString());
            launcher.OpenedUrls.Clear();
            await vm.ExecutePrimaryActionAsync();
            Assert.AreEqual(MainViewModel.DriverPageUrl, launcher.OpenedUrls.Single());
        }
        Assert.IsFalse(client.SentCommands.Any(c => c.Command == Command.BringBack));

        // What replaced ours can be the new NVIDIA driver already.
        client.EmitStatus(In(ServiceState.Replaced, missing: true));
        Assert.AreEqual(("Park GPU again", true, true), (vm.PrimaryActionLabel, vm.ShowBringBackAsSecondary, vm.ShowDriverPageAsSecondary));
        client.EmitStatus(In(ServiceState.Parked));
        Assert.AreEqual(("Bring back GPU", false, false), (vm.PrimaryActionLabel, vm.ShowBringBackAsSecondary, vm.ShowDriverPageAsSecondary));
    }

    [TestMethod]
    public void WhatHappensBehindAHiddenWindowIsNoticedOnce()
    {
        List<AppNotice> After(Action<StubServiceClient> change, params Status[] before)
        {
            var (vm, client, _, _, _) = CreateVm();
            using var _ = vm;
            foreach (var s in before) client.EmitStatus(s);
            var notices = new List<AppNotice>();
            vm.NoticeRaised += notices.Add;
            change(client);
            return notices;
        }

        foreach (var state in new[] { ServiceState.Replaced, ServiceState.NeedsAttention, ServiceState.RestartNeeded })
        {
            var once = After(c =>
            {
                c.EmitStatus(In(state));
                c.EmitStatus(In(state));
                c.EmitConnectionState(ServiceConnectionState.Disconnected);
                c.EmitStatus(In(state));
            }, In(ServiceState.Parked));
            Assert.AreEqual(AppPage.Overview, once.Single().Page, state.ToString());
            // For example after an update that restarted Windows: the app starts in the tray.
            Assert.AreEqual(1, After(c => c.EmitStatus(In(state))).Count, $"{state} at the start");
            Assert.AreEqual(2, After(c => { c.EmitStatus(In(state)); c.EmitStatus(In(ServiceState.Normal)); c.EmitStatus(In(state)); }).Count, $"{state} a second time");
        }

        var running = new Status { State = ServiceState.Trial, Operation = OperationKind.Trial, Step = OperationStep.WatchingSleep, ServiceVersion = "0.1.0-test" };
        var ended = In(ServiceState.Normal, last: OperationKind.Trial, outcome: Outcome.Succeeded);
        ended.Verdict = TrialVerdict.Works;
        var trial = After(c => { c.EmitStatus(ended); c.EmitStatus(ended); }, running).Single();
        Assert.AreEqual(AppPage.Trial, trial.Page);
        StringAssert.Contains(trial.Message.Detail, "passed");
        Assert.AreEqual(0, After(c => c.EmitStatus(In(ServiceState.Normal, last: OperationKind.Trial, outcome: Outcome.Cancelled)), running).Count, "the user cancelled it");
        Assert.AreEqual(0, After(c => { c.EmitStatus(In(ServiceState.Normal)); c.EmitStatus(In(ServiceState.Parked)); }).Count, "nothing to call the user for");
    }

    [TestMethod]
    public async Task ATrayActionThatOpensTheWindowNeedsNoNotificationToo()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        var (opened, noticed) = (0, 0);
        vm.TrayActionFailed += () => opened++;
        vm.NoticeRaised += _ => noticed++;
        client.EmitStatus(In(ServiceState.Normal));
        await vm.ParkFromTrayAsync();
        var failed = In(ServiceState.RestartNeeded, last: OperationKind.Park, outcome: Outcome.RestartNeeded);
        failed.LastFinished = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
        client.EmitStatus(failed);
        Assert.AreEqual((1, 0), (opened, noticed));
    }

    [TestMethod]
    public void TheQrCodeLeadsToTheRecoveryGuide()
    {
        Assert.AreEqual(RecoveryGuide.Url, ReadQrCode(RecoveryGuide.QrRows));
        StringAssert.StartsWith(CompatibilityReportBuilder.NewIssueBaseUrl, RecoveryGuide.Url.Substring(0, RecoveryGuide.Url.IndexOf("/blob/", StringComparison.Ordinal)));
        var (vm, _, _, _, launcher) = CreateVm();
        using var _ = vm;
        vm.Help.OpenRecoveryGuideCommand.Execute(null);
        Assert.AreEqual(RecoveryGuide.Url, launcher.OpenedUrls.Single());
    }

    /// <summary>Just enough for ours: version 4, error correction L (so all data is in one block), bytes. Corrects no errors.</summary>
    private static string ReadQrCode(string[] rows)
    {
        var n = rows.Length;
        Assert.AreEqual(33, n);
        Assert.IsTrue(rows.All(r => r.Length == n));
        bool Dark(int r, int c) => rows[r][c] == '#';
        var format = 0;
        for (var c = 0; c < 5; c++) format = format << 1 | (Dark(8, c) ? 1 : 0);
        format ^= 0b10101;
        Assert.AreEqual(1, format >> 3, "level L");
        bool Masked(int r, int c) => (format & 7) switch
        {
            0 => (r + c) % 2 == 0,
            1 => r % 2 == 0,
            2 => c % 3 == 0,
            3 => (r + c) % 3 == 0,
            4 => (r / 2 + c / 3) % 2 == 0,
            5 => r * c % 2 + r * c % 3 == 0,
            6 => (r * c % 2 + r * c % 3) % 2 == 0,
            _ => ((r + c) % 2 + r * c % 3) % 2 == 0,
        };
        bool IsPattern(int r, int c) => r < 9 && (c < 9 || c >= n - 8) || r >= n - 8 && c < 9 || r == 6 || c == 6 || Math.Abs(r - (n - 7)) <= 2 && Math.Abs(c - (n - 7)) <= 2;

        var bits = new List<bool>();
        var up = true;
        for (var right = n - 1; right > 0; right -= 2)
        {
            if (right == 6) right--;
            for (var i = 0; i < n; i++)
            {
                var r = up ? n - 1 - i : i;
                foreach (var c in new[] { right, right - 1 })
                    if (!IsPattern(r, c)) bits.Add(Dark(r, c) ^ Masked(r, c));
            }
            up = !up;
        }
        int Number(int from, int length) => bits.Skip(from).Take(length).Aggregate(0, (value, bit) => value << 1 | (bit ? 1 : 0));
        Assert.AreEqual(4, Number(0, 4), "bytes");
        return Encoding.ASCII.GetString(Enumerable.Range(0, Number(4, 8)).Select(i => (byte)Number(12 + 8 * i, 8)).ToArray());
    }

    [TestMethod]
    public async Task ACheckSaysThatItRunsAndWhatCameOut()
    {
        var client = new StubServiceClient();
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
        client.EmitStatus(In(ServiceState.Normal));
        Assert.AreEqual("Ready to park.", vm.ReadinessNote);
        StringAssert.StartsWith(vm.ReadinessTime, "Checked at");

        client.ReadinessWaits = new();
        var check = vm.CheckReadinessAsync();
        StringAssert.StartsWith(vm.ReadinessNote, "Checking");
        Assert.AreEqual("", vm.ReadinessTime);
        client.ReadinessWaits.Single().SetResult((Refusal.None, Says(new ReadinessItem(ReadinessCode.DisplayOnGpu, Severity.BlocksParking))));
        await check;
        Assert.AreEqual("Not ready yet.", vm.ReadinessNote);

        // Without an answer it does not repeat an older one.
        client.ReadinessWaits.Clear();
        check = vm.CheckReadinessAsync();
        client.ReadinessWaits.Single().SetResult((Refusal.Failed, null));
        await check;
        Assert.AreEqual("", vm.ReadinessNote);
        client.EmitStatus(In(ServiceState.Parked));
        Assert.AreEqual("", vm.ReadinessNote);

        // The list of apps and the trial say it too.
        client.Responder = (command, _) =>
        {
            if (command == Command.GetGpuUsers) StringAssert.StartsWith(vm.GpuUsers.StatusMessage, "Checking");
            return new CommandReply(Refusal.None, client.NextGpuUsers.ToFields());
        };
        await vm.GpuUsers.RefreshAsync();
        StringAssert.StartsWith(vm.GpuUsers.StatusMessage, "No apps");
    }

    private static WakeReport Counted(
        int normal,
        double normalMinutes,
        int parked,
        double parkedMinutes,
        bool tracking = true,
        bool watching = true,
        DateTime? trackingSince = null,
        double? normalAwakeSeconds = null,
        double? parkedAwakeSeconds = null) => new()
    {
        Tracking = tracking,
        TrackingSince = tracking ? trackingSince ?? new DateTime(2026, 12, 29, 14, 10, 0, DateTimeKind.Utc) : null,
        Watching = watching,
        Since = new DateTime(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc),
        Normal = new WakeTotals { Count = normal, SecondsWatched = normalMinutes * 60, SecondsAwake = normalAwakeSeconds ?? normal * 13.5 },
        Parked = new WakeTotals { Count = parked, SecondsWatched = parkedMinutes * 60, SecondsAwake = parkedAwakeSeconds ?? parked * 13.5 },
        Reasons = normal > 0 ? new[] { new WakeReason(GpuMode.Normal, WakeCause.Program, "PhotoEditor", normal) } : Array.Empty<WakeReason>(),
        Log = normal > 0 ? new[] { new WakeEntry(new DateTime(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc), GpuMode.Normal, WakeCause.Program, "PhotoEditor", 13.5) } : Array.Empty<WakeEntry>(),
    };

    [TestMethod]
    public async Task WakeTrackingSwitchFollowsTheServiceAndHandlesRefusalAndDisconnect()
    {
        var now = new DateTime(2026, 12, 29, 15, 0, 0, DateTimeKind.Utc);
        var since = new DateTime(2026, 12, 29, 14, 10, 0, DateTimeKind.Utc);
        var client = new StubServiceClient { NextWakes = new WakeReport { Tracking = false, Watching = false, Since = since.AddDays(-1) } };
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a(), utcNow: () => now);
        client.EmitStatus(In(ServiceState.Parked));

        await vm.LookAtWakesAsync();
        Assert.AreEqual(0, client.SentCommands.Count(c => c.Command == Command.GetWakes), "nobody looks");

        // If the first GetWakes fails while off, a later timer tick recovers and enables the switch.
        client.Responder = (cmd, _) => cmd == Command.GetWakes ? new CommandReply(Refusal.Failed) : new CommandReply(Refusal.None);
        await vm.OpenWakesAsync();
        Assert.IsTrue(vm.IsWakesPage);
        Assert.IsFalse(vm.Wakes.HasReport);
        Assert.IsFalse(vm.Wakes.ToggleTrackingCommand.CanExecute(null));
        Assert.IsTrue(vm.Wakes.HasErrorBanner);

        client.Responder = null;
        await vm.LookAtWakesAsync();
        Assert.IsTrue(vm.Wakes.HasReport);
        Assert.IsFalse(vm.Wakes.HasErrorBanner);
        Assert.IsFalse(vm.Wakes.IsTracking);
        Assert.AreEqual("Off. Nothing is recorded.", vm.Wakes.TrackingStatus);
        Assert.IsTrue(vm.Wakes.ShowOffEmptyNote);
        Assert.IsFalse(vm.Wakes.ShowResults);
        Assert.AreEqual("", vm.Wakes.WatchingNote, "no Windows-not-telling note while off");
        Assert.IsTrue(vm.Wakes.ToggleTrackingCommand.CanExecute(null));

        // Switching on keeps the switch enabled (so Space keeps keyboard focus), ignores further presses
        // while in flight without showing a wish, then refreshes.
        var trackWait = new TaskCompletionSource<CommandReply>();
        client.AsyncResponder = (cmd, _) => cmd switch
        {
            Command.TrackWakes => trackWait.Task,
            Command.GetWakes => Task.FromResult(new CommandReply(Refusal.None, client.NextWakes.ToFields())),
            _ => Task.FromResult(new CommandReply(Refusal.None)),
        };
        var turnOnTask = vm.Wakes.ToggleTrackingCommand.ExecuteAsync();
        Assert.IsFalse(vm.Wakes.IsTracking, "switch shows the service state, not a wish");
        Assert.IsTrue(vm.Wakes.ToggleTrackingCommand.CanExecute(null), "switch stays enabled so keyboard focus stays on it");
        await vm.Wakes.ToggleTrackingCommand.ExecuteAsync();
        Assert.AreEqual(1, client.SentCommands.Count(c => c.Command == Command.TrackWakes), "further presses are ignored until answered");

        client.NextWakes = Counted(12, 130, 1, 14, tracking: true, watching: true, trackingSince: since, normalAwakeSeconds: 1404, parkedAwakeSeconds: 17);
        trackWait.SetResult(new CommandReply(Refusal.None));
        await turnOnTask;
        client.AsyncResponder = null;

        Assert.IsTrue(vm.Wakes.IsTracking);
        Assert.IsTrue(vm.Wakes.ToggleTrackingCommand.CanExecute(null));
        var expectedLocal = since.ToLocalTime();
        Assert.AreEqual($"On since {expectedLocal.ToString("dddd", System.Globalization.CultureInfo.CurrentCulture)} {expectedLocal.ToString("t", System.Globalization.CultureInfo.CurrentCulture)}", vm.Wakes.TrackingStatus);
        Assert.IsFalse(vm.Wakes.ShowOffEmptyNote);
        Assert.IsTrue(vm.Wakes.ShowResults);
        Assert.AreEqual(1, client.SentCommands.Count(c => c.Command == Command.TrackWakes));
        Assert.AreEqual(3, client.SentCommands.Count(c => c.Command == Command.GetWakes));

        // Switching off sends StopTrackingWakes, refreshes, and keeps earlier results visible.
        client.NextWakes = Counted(12, 130, 1, 14, tracking: false, watching: false, normalAwakeSeconds: 1404, parkedAwakeSeconds: 17);
        await vm.Wakes.ToggleTrackingCommand.ExecuteAsync();
        Assert.AreEqual(1, client.SentCommands.Count(c => c.Command == Command.StopTrackingWakes));
        Assert.IsFalse(vm.Wakes.IsTracking);
        Assert.AreEqual("Off. Nothing is recorded.", vm.Wakes.TrackingStatus);
        Assert.IsTrue(vm.Wakes.ShowResults, "earlier results stay visible while off");
        Assert.IsFalse(vm.Wakes.ShowOffEmptyNote);
        Assert.AreEqual("", vm.Wakes.WatchingNote, "no Windows-not-telling note while off");

        // Refused TrackWakes keeps the switch off and shows the error banner.
        client.Responder = (cmd, _) => cmd == Command.TrackWakes ? new CommandReply(Refusal.Failed) : new CommandReply(Refusal.None, client.NextWakes.ToFields());
        await vm.Wakes.ToggleTrackingCommand.ExecuteAsync();
        Assert.IsFalse(vm.Wakes.IsTracking);
        Assert.IsTrue(vm.Wakes.HasErrorBanner);
        client.Responder = null;

        // Disconnected disables the switch and Clear, and sends nothing.
        var sentBeforeDisconnect = client.SentCommands.Count;
        client.EmitConnectionState(ServiceConnectionState.Disconnected);
        Assert.IsFalse(vm.Wakes.ToggleTrackingCommand.CanExecute(null));
        Assert.IsFalse(vm.Wakes.ClearCommand.CanExecute(null));
        Assert.IsTrue(vm.Wakes.HasErrorBanner);
        await vm.Wakes.ToggleTrackingCommand.ExecuteAsync();
        Assert.AreEqual(sentBeforeDisconnect, client.SentCommands.Count);
    }

    [TestMethod]
    public async Task SilentWakeRefreshDoesNotDisableButtonsOrOverrideUserClick()
    {
        var since = new DateTime(2026, 12, 29, 14, 10, 0, DateTimeKind.Utc);
        var initial = Counted(12, 130, 1, 14, tracking: false, watching: false, normalAwakeSeconds: 1404, parkedAwakeSeconds: 17);
        var client = new StubServiceClient { NextWakes = initial };
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a(), confirm: _ => true);
        client.EmitStatus(In(ServiceState.Normal));
        await vm.OpenWakesAsync();

        var switchCanExecuteChanges = 0;
        var clearCanExecuteChanges = 0;
        vm.Wakes.ToggleTrackingCommand.CanExecuteChanged += (_, _) => switchCanExecuteChanges++;
        vm.Wakes.ClearCommand.CanExecuteChanged += (_, _) => clearCanExecuteChanges++;

        // Silent refresh in flight must never change CanExecute of either command.
        var staleRefresh = new TaskCompletionSource<CommandReply>();
        var getWakesCalls = 0;
        client.AsyncResponder = (cmd, _) => cmd switch
        {
            Command.GetWakes when ++getWakesCalls == 1 => staleRefresh.Task,
            Command.GetWakes => Task.FromResult(new CommandReply(Refusal.None, client.NextWakes.ToFields())),
            _ => Task.FromResult(new CommandReply(Refusal.None)),
        };

        var refreshTask = vm.LookAtWakesAsync();
        Assert.IsTrue(vm.Wakes.ToggleTrackingCommand.CanExecute(null), "silent refresh must not disable the switch");
        Assert.IsTrue(vm.Wakes.ClearCommand.CanExecute(null), "silent refresh must not disable Clear");
        Assert.AreEqual((0, 0), (switchCanExecuteChanges, clearCanExecuteChanges));

        // Clicking the switch while that silent refresh is still running must not be lost.
        client.NextWakes = Counted(12, 130, 1, 14, tracking: true, watching: true, trackingSince: since, normalAwakeSeconds: 1404, parkedAwakeSeconds: 17);
        await vm.Wakes.ToggleTrackingCommand.ExecuteAsync();
        Assert.AreEqual(1, client.SentCommands.Count(c => c.Command == Command.TrackWakes));
        Assert.IsTrue(vm.Wakes.IsTracking);

        // When the older silent refresh finishes later with Tracking = false, it must be dropped.
        staleRefresh.SetResult(new CommandReply(Refusal.None, initial.ToFields()));
        await refreshTask;
        Assert.IsTrue(vm.Wakes.IsTracking, "an answer asked before the switch must not revert it");

        // Same for Clear while a silent refresh is in flight.
        var staleBeforeClear = new TaskCompletionSource<CommandReply>();
        getWakesCalls = 0;
        client.AsyncResponder = (cmd, _) => cmd switch
        {
            Command.GetWakes when ++getWakesCalls == 1 => staleBeforeClear.Task,
            Command.GetWakes => Task.FromResult(new CommandReply(Refusal.None, client.NextWakes.ToFields())),
            _ => Task.FromResult(new CommandReply(Refusal.None)),
        };
        var refreshBeforeClear = vm.LookAtWakesAsync();
        client.NextWakes = new WakeReport { Tracking = true, TrackingSince = since, Watching = true, Since = since };
        await vm.Wakes.ClearCommand.ExecuteAsync();
        Assert.AreEqual(1, client.SentCommands.Count(c => c.Command == Command.ResetWakes));
        Assert.IsFalse(vm.Wakes.HasResults);

        staleBeforeClear.SetResult(new CommandReply(Refusal.None, initial.ToFields()));
        await refreshBeforeClear;
        Assert.IsFalse(vm.Wakes.HasResults, "an answer asked before Clear must not bring old results back");
        Assert.IsTrue(vm.Wakes.IsTracking);
    }

    [TestMethod]
    public async Task WakesTextsCoverNeverWatchedUnderAndOverThirtyMinutesAndCopyLog()
    {
        var localNow = new DateTime(2027, 1, 5, 15, 0, 0, DateTimeKind.Local);
        var now = localNow.ToUniversalTime();
        var countedSince = new DateTime(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc);
        var client = new StubServiceClient
        {
            NextWakes = Counted(12, 130, 1, 14, tracking: true, watching: true, trackingSince: now.AddHours(-1), normalAwakeSeconds: 1404, parkedAwakeSeconds: 17),
        };
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a(), utcNow: () => now);
        client.EmitStatus(In(ServiceState.Normal));
        await vm.OpenWakesAsync();

        // Over 30 minutes shows per-hour rate; under 30 minutes omits rate (uses WakeTotals.PerHour).
        Assert.AreEqual(("12 wakes in 2 h 10 min", "5.5 per hour", "GPU on 18% of the time"),
            (vm.Wakes.Normal!.Headline, vm.Wakes.Normal.Rate, vm.Wakes.Normal.Awake));
        Assert.AreEqual(("1 wake in 14 min", "", "GPU on 2% of the time"),
            (vm.Wakes.Parked!.Headline, vm.Wakes.Parked.Rate, vm.Wakes.Parked.Awake));
        Assert.AreEqual("", vm.Wakes.WatchingNote);
        Assert.AreEqual("PhotoEditor", vm.Wakes.Wakes.Single().Text);

        // TrackingStatus: weekday and time within the last 6 days; date and time ("g") at 7 days or older.
        var sixLocal = localNow.AddDays(-6);
        vm.Wakes.Apply(Counted(1, 10, 0, 0, tracking: true, watching: true, trackingSince: sixLocal.ToUniversalTime()));
        Assert.AreEqual($"On since {sixLocal.ToString("dddd", System.Globalization.CultureInfo.CurrentCulture)} {sixLocal.ToString("t", System.Globalization.CultureInfo.CurrentCulture)}", vm.Wakes.TrackingStatus);

        foreach (var olderLocal in new[] { localNow.AddDays(-7).AddHours(2), localNow.AddDays(-7), localNow.AddDays(-20) })
        {
            vm.Wakes.Apply(Counted(1, 10, 0, 0, tracking: true, watching: true, trackingSince: olderLocal.ToUniversalTime()));
            Assert.AreEqual($"On since {olderLocal.ToString("g", System.Globalization.CultureInfo.CurrentCulture)}", vm.Wakes.TrackingStatus);
        }

        // Copy log works without WakeComparison, keeps "Counting since <g>.", and raw details stay only in the copied text.
        vm.Wakes.Apply(Counted(12, 130, 1, 14, tracking: true, watching: true, trackingSince: now.AddHours(-1), normalAwakeSeconds: 1404, parkedAwakeSeconds: 17));
        StringAssert.Contains(vm.Wakes.AsText(), $"Counting since {countedSince.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}.");
        StringAssert.Contains(vm.Wakes.AsText(), "\tNormal\t13.5\tPhotoEditor\t\t");
        vm.Wakes.Apply(new WakeReport
        {
            Tracking = true,
            Watching = false,
            TrackingSince = now.AddHours(-1),
            Since = countedSince,
            Log = new[]
            {
                new WakeEntry(DateTime.UtcNow, GpuMode.Parked, WakeCause.Driver, "HDAudBus", 13.5, CardPart.Audio),
                new WakeEntry(DateTime.UtcNow, GpuMode.Parked, WakeCause.Unknown, null, 13.5, CardPart.Slot, "no stack"),
            },
        });
        Assert.AreEqual(("Not watched yet", "", ""), (vm.Wakes.Normal!.Headline, vm.Wakes.Normal.Rate, vm.Wakes.Normal.Awake));
        Assert.AreEqual(("Not watched yet", "", ""), (vm.Wakes.Parked!.Headline, vm.Wakes.Parked.Rate, vm.Wakes.Parked.Awake));
        StringAssert.Contains(vm.Wakes.WatchingNote, "Windows does not say when the GPU turns on");
        StringAssert.Contains(vm.Wakes.AsText(), "\tA driver: HDAudBus\tSound\t");
        StringAssert.Contains(vm.Wakes.AsText(), "\tNot known\tSlot\tno stack");
        Assert.IsFalse(vm.Wakes.Wakes.Any(w => w.Text.Contains("stack")), "only in the copied log");

        // Off with no results explains what tracking does and mentions processor time.
        StringAssert.Contains(WakesViewModel.OffEmptyNote.ToLowerInvariant(), "processor time");
        StringAssert.Contains(WakesViewModel.CompareNote, "Wakes depend on what you do");

        // Timeout on refresh surfaces ErrorBanner.
        client.Responder = (_, _) => throw new TimeoutException();
        await vm.LookAtWakesAsync();
        Assert.IsTrue(vm.Wakes.HasErrorBanner);
    }

    [TestMethod]
    public async Task ClearingWakesRequiresAYesAndKeepsTheSwitch()
    {
        var since = new DateTime(2026, 12, 29, 14, 10, 0, DateTimeKind.Utc);
        var client = new StubServiceClient { NextWakes = Counted(12, 130, 0, 0, tracking: true, watching: true, trackingSince: since) };
        var answer = false;
        string? asked = null;
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a(), confirm: q =>
        {
            asked = q;
            return answer;
        });
        client.EmitStatus(In(ServiceState.Parked));
        await vm.OpenWakesAsync();

        await vm.Wakes.ClearCommand.ExecuteAsync();
        Assert.AreEqual(0, client.SentCommands.Count(c => c.Command == Command.ResetWakes));
        StringAssert.Contains(asked!, "Clear");
        Assert.IsFalse(asked!.Contains("Start anew"));

        answer = true;
        client.NextWakes = new WakeReport { Tracking = true, TrackingSince = since, Watching = true, Since = DateTime.UtcNow };
        await vm.Wakes.ClearCommand.ExecuteAsync();
        Assert.AreEqual(1, client.SentCommands.Count(c => c.Command == Command.ResetWakes));
        Assert.AreEqual(0, client.SentCommands.Count(c => c.Command is Command.TrackWakes or Command.StopTrackingWakes), "Clear does not change the switch");
        Assert.IsTrue(vm.Wakes.IsTracking, "switch stays on after Clear");
        Assert.AreEqual(("Not watched yet", false, false), (vm.Wakes.Normal!.Headline, vm.Wakes.HasWakes, vm.Wakes.HasResults));

        // While off with earlier results, Clear empties them, shows the off-empty note, and keeps the switch off.
        vm.Wakes.Apply(Counted(5, 60, 0, 0, tracking: false, watching: false));
        client.NextWakes = new WakeReport { Tracking = false, Watching = false, Since = DateTime.UtcNow };
        await vm.Wakes.ClearCommand.ExecuteAsync();
        Assert.AreEqual(2, client.SentCommands.Count(c => c.Command == Command.ResetWakes));
        Assert.AreEqual(0, client.SentCommands.Count(c => c.Command is Command.TrackWakes or Command.StopTrackingWakes));
        Assert.IsFalse(vm.Wakes.IsTracking);
        Assert.IsTrue(vm.Wakes.ShowOffEmptyNote);
        Assert.IsFalse(vm.Wakes.ShowResults);
    }

    [TestMethod]
    public async Task OverviewShowsTrackingLineOnlyWhileTracksWakesIsTrueAndRaisesNoNotification()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        var notices = new List<AppNotice>();
        vm.NoticeRaised += notices.Add;

        var off = In(ServiceState.Normal);
        off.TracksWakes = false;
        client.EmitStatus(off);
        Assert.IsFalse(vm.TracksWakes);

        var on = In(ServiceState.Normal);
        on.TracksWakes = true;
        client.EmitStatus(on);
        Assert.IsTrue(vm.TracksWakes);
        Assert.AreEqual(0, notices.Count, "no notification for wake tracking");

        await vm.OpenWakesCommand.ExecuteAsync();
        Assert.AreEqual(AppPage.Wakes, vm.ActivePage);
        Assert.AreEqual(1, client.SentCommands.Count(c => c.Command == Command.GetWakes));

        client.EmitStatus(off);
        Assert.IsFalse(vm.TracksWakes);
        Assert.AreEqual(0, notices.Count);

        client.EmitStatus(on);
        client.EmitConnectionState(ServiceConnectionState.Disconnected);
        Assert.IsFalse(vm.TracksWakes);
    }

    [TestMethod]
    public void NoWakeVerdictTypesRemainInApp()
    {
        var types = typeof(WakesViewModel).Assembly.GetTypes().Select(t => t.Name).ToList();
        CollectionAssert.DoesNotContain(types, "WakeComparison");
        CollectionAssert.DoesNotContain(types, "WakeComparisonView");
        CollectionAssert.DoesNotContain(types, "ShareBar");
    }

    [TestMethod]
    public void TheTrialSaysWhatItChecked()
    {
        string Text(bool? off, int? asked, int? woke) => string.Join("|", TrialCheck.From(off, asked, woke).Select(c => (c.Badge == StatusBadgeKind.ParkedOff ? "+" : "-") + c.Text));
        Assert.AreEqual("+The parked GPU turned off.|+It stayed off each of the 3 times it was called directly.", Text(true, 3, 0));
        Assert.AreEqual("+The parked GPU turned off.|-It woke up 6 of the 6 times it was called directly.", Text(true, 6, 6));
        Assert.AreEqual("+The parked GPU turned off.|-It did not stay off by itself.", Text(true, null, null));
        Assert.AreEqual("-The parked GPU did not turn off.", Text(false, null, null));
        Assert.AreEqual("", Text(null, null, null), "a trial of an older version");
    }

    [TestMethod]
    public async Task TheTrialTabShowsTheLastResultWithWhatComesNext()
    {
        async Task<MainViewModel> OpenedAsync(TrialVerdict verdict, bool passed)
        {
            var (vm, client, _, _, _) = CreateVm();
            var status = In(ServiceState.Normal, trialPassed: passed);
            status.Verdict = verdict;
            client.EmitStatus(status);
            await vm.OpenTrialAsync();
            return vm;
        }
        foreach (var (verdict, label, again, share, close) in new[]
        {
            (TrialVerdict.Works, "Park GPU", true, true, false), (TrialVerdict.DoesNotWork, "Share compatibility report", true, false, true),
            (TrialVerdict.Unclear, "Run the trial again", false, true, true), (TrialVerdict.NoAnswer, "Run the trial again", false, false, true),
        })
        {
            using var vm = await OpenedAsync(verdict, verdict == TrialVerdict.Works);
            Assert.AreEqual((TrialStage.Result, label), (vm.Trial.Stage, vm.Trial.ResultActionLabel));
            Assert.AreEqual((again, share, close), (vm.Trial.ShowRunAgainAsSecondary, vm.Trial.ShowShareAsSecondary, vm.Trial.ShowCloseAsSecondary), label);
        }
        using (var none = await OpenedAsync(TrialVerdict.None, false)) Assert.AreEqual(TrialStage.Readiness, none.Trial.Stage);
        using (var old = await OpenedAsync(TrialVerdict.Works, false)) Assert.AreEqual(TrialStage.Readiness, old.Trial.Stage, "it passed for another BIOS version");

        var (own, ownClient, _, _, _) = CreateVm();
        using var _ = own;
        var works = In(ServiceState.Normal);
        works.Verdict = TrialVerdict.Works;
        ownClient.EmitStatus(works);
        await own.OpenTrialAsync();
        await own.Trial.RunAgainCommand.ExecuteAsync();
        Assert.AreEqual(TrialStage.Readiness, own.Trial.Stage);
        Assert.IsFalse(own.Trial.ConsentAccepted);
        await own.OpenTrialAsync();
        own.Trial.ResultActionCommand.Execute(null);
        Assert.AreEqual(AppPage.Overview, own.ActivePage);
        Assert.AreEqual(1, ownClient.SentCommands.Count(c => c.Command == Command.Park));
    }

    [TestMethod]
    public void TheProgressOfTheTrialFollowsTheTimeAndNeverGoesBack()
    {
        var now = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
        var client = new StubServiceClient();
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a(), utcNow: () => now);
        void Step(OperationStep step, int left) => client.EmitStatus(new Status { State = ServiceState.Trial, Operation = OperationKind.Trial, Step = step, SecondsLeft = left, ServiceVersion = "0.1.0-test" });
        Step(OperationStep.WaitingForPowerOff, 130);
        var before = vm.Trial.StepProgressPercent;
        for (var i = 0; i < 3; i++)
        {
            now = now.AddSeconds(10);
            vm.RefreshTimeLeft();
            Assert.IsTrue(vm.Trial.StepProgressPercent >= before);
        }
        Assert.IsTrue(vm.Trial.StepProgressPercent > before + 10, "it moves within a step");

        // A step that takes longer waits where the next step begins.
        now = now.AddSeconds(600);
        vm.RefreshTimeLeft();
        var waiting = vm.Trial.StepProgressPercent;
        Assert.IsTrue(waiting < 50, $"{waiting}");
        Step(OperationStep.WatchingSleep, 100);
        Assert.IsTrue(vm.Trial.StepProgressPercent >= waiting);
    }

    [TestMethod]
    public void AtMostTwoButtonsStandBesideTheMainOne()
    {
        foreach (ServiceState state in Enum.GetValues(typeof(ServiceState)))
            foreach (var missing in new[] { false, true })
                foreach (var passed in new[] { false, true })
                    foreach (var paused in new[] { false, true })
                        foreach (var blocked in new[] { false, true })
                        {
                            var (vm, client, _, _, _) = CreateVm();
                            using var _ = vm;
                            client.NextReadiness = blocked ? Says(new ReadinessItem(ReadinessCode.AppsUsingGpu, Severity.BlocksParking, "Editor")) : Says();
                            var status = In(state, missing, passed);
                            status.PausedForUpdate = paused;
                            client.EmitStatus(status);
                            var beside = new[] { vm.ShowBringBackAsSecondary, vm.ShowDriverPageAsSecondary, vm.ShowRestartAsSecondary, vm.ShowRecoveryStepsAsSecondary, vm.ShowAppsButton, vm.CanOfferUpdateHelp, vm.ShowCheckReadiness };
                            Assert.IsTrue(beside.Count(shown => shown) <= 2, $"{state}, missing {missing}, passed {passed}, blocked {blocked}");
                        }
    }

    [TestMethod]
    public async Task PausingForAnUpdateIsExplainedFirst()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        client.EmitStatus(In(ServiceState.Normal, trialPassed: false));
        Assert.IsFalse(vm.CanOfferUpdateHelp, "nothing to pause before the first trial");
        client.EmitStatus(In(ServiceState.Parked));
        vm.ToggleUpdateHelpCommand.Execute(null);
        Assert.IsTrue(vm.IsUpdateHelpOpen);
        Assert.IsFalse(client.SentCommands.Any(c => c.Command == Command.PauseForUpdate));
        StringAssert.StartsWith(vm.PauseActionLabel, "Bring back GPU");
        await vm.PauseForUpdateAsync();
        Assert.AreEqual(1, client.SentCommands.Count(c => c.Command == Command.PauseForUpdate));
        var paused = In(ServiceState.Normal);
        paused.PausedForUpdate = true;
        client.EmitStatus(paused);
        Assert.AreEqual(("Paused", false), (vm.StatusBadgeLabel, vm.IsUpdateHelpOpen));
    }

    [TestMethod]
    public async Task WindowsIsOnlyRestartedAfterAYes()
    {
        var (answer, asked) = (false, 0);
        var client = new StubServiceClient();
        var launcher = new StubExternalLauncher();
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), launcher, dispatch: a => a(), confirm: question =>
        {
            StringAssert.Contains(question, "Save your work");
            asked++;
            return answer;
        });
        client.EmitStatus(In(ServiceState.RestartNeeded));
        Assert.IsTrue(vm.CanRunPrimaryAction);
        await vm.ExecutePrimaryActionAsync();
        Assert.AreEqual((1, 0), (asked, launcher.Restarts));
        answer = true;
        await vm.ExecutePrimaryActionAsync();
        Assert.AreEqual((2, 1), (asked, launcher.Restarts));

        // Nobody to ask: no.
        var (silent, silentClient, _, _, silentLauncher) = CreateVm();
        using var _ = silent;
        silentClient.EmitStatus(In(ServiceState.RestartNeeded));
        await silent.ExecutePrimaryActionAsync();
        Assert.AreEqual(0, silentLauncher.Restarts);
    }

    [TestMethod]
    public async Task ALostConnectionThatLastsLeadsToTheRecoverySteps()
    {
        var now = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
        var client = new StubServiceClient();
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a(), utcNow: () => now);
        client.EmitStatus(In(ServiceState.Parked));
        now = now.AddHours(1);
        client.EmitConnectionState(ServiceConnectionState.Disconnected);
        StringAssert.Contains(vm.StatusDetail, "cannot tell");
        Assert.IsFalse(vm.CanRunPrimaryAction);
        now = now.AddSeconds(MainViewModel.LateAfterSeconds);
        client.EmitConnectionState(ServiceConnectionState.Disconnected);      // a further try does not start the time again
        vm.RefreshTimeLeft();
        Assert.AreEqual(("Open recovery steps", true), (vm.PrimaryActionLabel, vm.CanRunPrimaryAction));
        await vm.ExecutePrimaryActionAsync();
        Assert.AreEqual(AppPage.Help, vm.ActivePage);
        client.EmitStatus(In(ServiceState.Parked));
        Assert.AreEqual("Bring back GPU", vm.PrimaryActionLabel);
        await vm.BringBackFromHelpCommand.ExecuteAsync();
        Assert.AreEqual((AppPage.Overview, 1), (vm.ActivePage, client.SentCommands.Count(c => c.Command == Command.BringBack)));
    }

    [TestMethod]
    public async Task AppsHaveTheirOwnNamesAndAfterThemTheWayGoesOn()
    {
        var (vm, client, _, closer, _) = CreateVm();
        using var _ = vm;
        closer.Inspector = (pid, name, system) => new ProcessTarget(pid, name, system ? null : name, system ? null : DateTime.UtcNow, !system) { FriendlyName = pid == 1001 ? "Photo Editor" : null };
        client.NextGpuUsers = new GpuUsers(false, new[] { new GpuUser(1001, "phed64", false), new GpuUser(1002, "game", false), new GpuUser(4, "dwm", true) });
        client.EmitStatus(In(ServiceState.Normal));
        await vm.OpenGpuUsersAsync();
        var users = vm.GpuUsers;
        Assert.AreEqual("Photo Editor", users.Users[0].Name);
        StringAssert.Contains(users.Users[0].KindLabel, "phed64");
        Assert.AreEqual("game", users.Users[1].Name);

        Assert.IsFalse(users.Users.Single(u => u.IsSystem).IsShown);
        users.ToggleSystemCommand.Execute(null);
        Assert.IsTrue(users.Users.All(u => u.IsShown));

        // The button names what it closes, and that is not each app with a tick.
        closer.GracefulHandler = targets => new CloseAttemptResult(Array.Empty<int>(), targets.Select(t => t.ProcessId).ToList());
        users.Users[0].IsSelected = true;
        await users.CloseSelectedNormallyAsync();
        users.Users[1].IsSelected = true;
        Assert.AreEqual("Force close Photo Editor", users.ForceCloseLabel);
        await users.ForceClosePendingAsync();
        Assert.IsFalse(users.CanGoOn, "the game is still in the way");

        closer.GracefulHandler = null;
        await users.CloseSelectedNormallyAsync();
        Assert.AreEqual((true, "Park GPU", false), (users.CanGoOn, users.NextLabel, users.ShowCloseSelected));
        await users.GoOnCommand.ExecuteAsync();
        Assert.AreEqual((AppPage.Overview, 1), (vm.ActivePage, client.SentCommands.Count(c => c.Command == Command.Park)));

        client.EmitStatus(In(ServiceState.Normal, trialPassed: false));
        Assert.AreEqual("Continue with the trial", users.NextLabel);
        await users.GoOnCommand.ExecuteAsync();
        Assert.AreEqual(AppPage.Trial, vm.ActivePage);
    }

    [TestMethod]
    public void AProgramCannotWriteWhatItLikesIntoTheList()
    {
        Assert.AreEqual("Two lines", ProgramInfo.Clean(" Two\nlines "));
        Assert.IsNull(ProgramInfo.Clean("  \u200F "));
        Assert.IsNull(ProgramInfo.Clean(null));
        Assert.IsTrue(ProgramInfo.Clean(new string('x', 500))!.Length <= 60);
        using var self = Process.GetCurrentProcess();
        Assert.IsTrue(File.Exists(ProgramInfo.Of(self.Id).Path));
        Assert.IsNull(ProgramInfo.Of(-1).Path);
    }

    [TestMethod]
    public void HidingTheWindowIsExplainedOnce()
    {
        var key = @"Software\GpuValet.Test." + Guid.NewGuid().ToString("N");
        try
        {
            Assert.IsTrue(new FirstTime(key).Is("Hiding"));
            Assert.IsFalse(new FirstTime(key).Is("Hiding"));
            Assert.IsTrue(new FirstTime(key).Is("SomethingElse"));
        }
        finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false); }
    }

    [TestMethod]
    public void DetailsAreForThoseWhoAsk()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        client.EmitStatus(In(ServiceState.Parked));
        Assert.AreEqual((0, "Show details"), (vm.Details.Count, vm.DetailsLabel));
        vm.ToggleDetailsCommand.Execute(null);
        Assert.AreEqual("Hide details", vm.DetailsLabel);
        Assert.IsTrue(vm.Details.Any(d => d.Value == "Parked, Off"));
        var first = vm.Details[0];
        client.EmitStatus(In(ServiceState.Parked));
        Assert.AreSame(first, vm.Details[0], "the same again is not built anew under a screen reader");
        client.EmitConnectionState(ServiceConnectionState.Disconnected);
        Assert.AreEqual(0, vm.Details.Count);
    }

    [TestMethod]
    public async Task AnAppWithoutAWindowIsLeftToTheUser()
    {
        var closer = new StubProcessCloser { GracefulHandler = targets => new CloseAttemptResult(Array.Empty<int>(), Array.Empty<int>(), targets.Select(t => t.ProcessId).ToList()) };
        var users = new GpuUsersViewModel(new StubServiceClient(), closer);
        users.ApplyUsers(new GpuUsers(false, new[] { new GpuUser(1001, "BrowserHelper", false) }));
        users.Users[0].IsSelected = true;
        await users.CloseSelectedNormallyAsync();
        Assert.IsFalse(users.NeedsForceConfirmation, "ending a helper by force ends nothing");
        StringAssert.Contains(users.StatusMessage, "BrowserHelper");
        StringAssert.Contains(users.StatusMessage, "yourself");
        Assert.AreEqual(1, users.Users.Count);
    }

    [TestMethod]
    public void AppsThatCannotBeClosedHereAreListedAndEndedOnesAreNot()
    {
        var closer = new StubProcessCloser { Inspector = (pid, name, _) => pid == 7 ? ProcessTarget.Ended(pid, name) : new ProcessTarget(pid, name, null, null, false) };
        var users = new GpuUsersViewModel(new StubServiceClient(), closer);
        users.ApplyUsers(new GpuUsers(false, new[] { new GpuUser(7, "Gone", false), new GpuUser(8, "ElevatedGame", false) }));
        Assert.AreEqual("ElevatedGame", users.Users.Single().Name);
        StringAssert.Contains(users.StatusMessage, "Close them yourself");
    }

    /// <summary>The preview is what the user agreed to save.</summary>
    [TestMethod]
    public async Task OnlyDiagnosticsThatWereShownAreSaved()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        client.EmitStatus(new Status { State = ServiceState.Normal, TrialPassed = true, ServiceVersion = "0.1.0-test" });
        await vm.Help.LoadDiagnosticsAsync();
        Assert.IsTrue(vm.Help.CanSaveDiagnostics);
        var seen = vm.Help.DiagnosticsPreview;
        bool? whileLoading = null;
        client.Responder = (_, _) =>
        {
            whileLoading = vm.Help.CanSaveDiagnostics;
            return new CommandReply(Refusal.None, new Diagnostics(new[] { new System.Collections.Generic.KeyValuePair<string, string>("New", "text") }).ToFields());
        };
        await vm.Help.LoadDiagnosticsAsync();
        Assert.AreEqual(false, whileLoading);
        Assert.AreNotEqual(seen, vm.Help.DiagnosticsPreview);
        var file = Path.GetTempFileName();
        try
        {
            vm.Help.SaveDiagnosticsToFile(file, seen);
            Assert.AreEqual(seen, File.ReadAllText(file));
        }
        finally { File.Delete(file); }
    }

    private sealed class BrokenLauncher : IExternalLauncher
    {
        public void OpenUrl(string url) => throw new System.ComponentModel.Win32Exception(1155);
        public void OpenStartupSettings() => throw new System.ComponentModel.Win32Exception(1155);
        public void RestartWindows() => throw new System.ComponentModel.Win32Exception(5);
    }

    [TestMethod]
    public void AMissingBrowserIsSaidAndDoesNotEndTheApp()
    {
        using var vm = new MainViewModel(new StubServiceClient(), new StubScreenAwakeController(), new StubProcessCloser(), new BrokenLauncher(), dispatch: a => a());
        foreach (var command in new[] { vm.Help.OpenCompatibilityReportCommand, vm.Help.OpenStartupSettingsCommand, vm.Help.OpenRecoveryGuideCommand })
        {
            command.Execute(null);
            Assert.IsFalse(string.IsNullOrWhiteSpace(vm.Help.ErrorBanner?.NextStep));
        }
        vm.ApplyStatusDirect(In(ServiceState.Parked, missing: true));
        vm.PrimaryActionCommand.Execute(null);
        StringAssert.Contains(vm.AlertBanner!.NextStep, "nvidia.com/drivers");
    }

    [TestMethod]
    public async Task AnAnswerThatCannotBeReadIsShown()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        client.EmitStatus(new Status { State = ServiceState.Normal, TrialPassed = true, ServiceVersion = "0.1.0-test" });
        client.Responder = (_, _) => throw new ProtocolException("broken", Refusal.UnsupportedVersion);
        foreach (var ask in new Func<Task>[] { vm.ParkAsync, vm.PauseForUpdateAsync, vm.CheckReadinessAsync })
        {
            vm.DismissAlertCommand.Execute(null);
            await ask();
            Assert.IsTrue(vm.HasAlertBanner && vm.IsConnected);
        }
    }

    [TestMethod]
    public void ConsentIsAskedForAgainIfTheSigningRouteChanges()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;
        Status With(SigningRoute route) => new() { State = ServiceState.Normal, ServiceVersion = "0.1.0-test", Signing = route };
        client.EmitStatus(With(SigningRoute.PublicCertificate));
        vm.Trial.ConsentAccepted = true;
        client.EmitStatus(With(SigningRoute.PublicCertificate));
        Assert.IsTrue(vm.Trial.ConsentAccepted);
        client.EmitStatus(With(SigningRoute.LocalCertificate));
        Assert.IsFalse(vm.Trial.ConsentAccepted);
    }

    [TestMethod]
    public void TheTimeLeftGoesDownBetweenTwoSteps()
    {
        var now = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
        var client = new StubServiceClient();
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a(), utcNow: () => now);
        client.EmitStatus(new Status { State = ServiceState.Trial, Operation = OperationKind.Trial, Step = OperationStep.WatchingSleep, SecondsLeft = 450, ServiceVersion = "0.1.0-test" });
        Assert.AreEqual(("About 7 min 30 s left", "About 7 min 30 s left"), (vm.OperationTimeLeftText, vm.Trial.TimeLeftText));
        now = now.AddSeconds(91);
        vm.RefreshTimeLeft();
        Assert.AreEqual(("About 6 minutes left", "About 6 minutes left"), (vm.OperationTimeLeftText, vm.Trial.TimeLeftText));
        now = now.AddHours(1);
        vm.RefreshTimeLeft();
        Assert.AreEqual("About 5 seconds left", vm.OperationTimeLeftText);
    }

    [TestMethod]
    public void TheAverageOfAParkedGpuBeginsOnceItIsOff()
    {
        var tracker = new PowerAverageTracker();
        Status Parked(ParkedDetail detail, double watts) => new() { State = ServiceState.Parked, Parked = detail, OnCharger = false, Watts = watts };
        tracker.Update(Parked(ParkedDetail.TurningOff, 20));
        tracker.Update(Parked(ParkedDetail.Off, 5));
        tracker.Update(Parked(ParkedDetail.Off, 7));
        Assert.AreEqual((6.0, 2), (tracker.AverageWatts!.Value, tracker.SampleCount));
    }

    /// <summary>A dialog blocks the window, and cleaning up waits for that window.</summary>
    [TestMethod]
    public void TheWatchdogEndsTheAppEvenIfCleaningUpHangs()
    {
        using var ended = new ManualResetEventSlim();
        ExitWatchdog.Start(() => false, () => Thread.Sleep(Timeout.Infinite), ended.Set, afterMs: 50, cleanUpMs: 100);
        Assert.IsTrue(ended.Wait(5000));

        using var never = new ManualResetEventSlim();
        ExitWatchdog.Start(() => true, never.Set, never.Set, afterMs: 50, cleanUpMs: 100);
        Assert.IsFalse(never.Wait(500), "it has ended by itself");
    }

    /// <summary>Setup may run under another account than the app.</summary>
    [TestMethod]
    public void AnAdministratorMayAskTheAppToExit()
    {
        var (mutexName, exitName) = (@"Local\GpuValet.Test.Rules." + Guid.NewGuid().ToString("N"), @"Local\GpuValet.Test.RulesExit." + Guid.NewGuid().ToString("N"));
        using var app = new AppInstanceManager(mutexName, exitName, @"Local\GpuValet.Test.RulesActivate." + Guid.NewGuid().ToString("N"));
        Assert.IsTrue(app.TryAcquirePrimaryInstance());
        app.StartWatchingSignals();
        using var mutex = Mutex.OpenExisting(mutexName, System.Security.AccessControl.MutexRights.ReadPermissions);
        using var exit = EventWaitHandle.OpenExisting(exitName, System.Security.AccessControl.EventWaitHandleRights.ReadPermissions);
        foreach (System.Security.AccessControl.NativeObjectSecurity rules in new System.Security.AccessControl.NativeObjectSecurity[] { mutex.GetAccessControl(), exit.GetAccessControl() })
            StringAssert.Contains(rules.GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access), ";;;BA)");
    }

    [TestMethod]
    public async Task ForceCloseLeavesOutAppsThatTheUserUntickedAfterTheWarning()
    {
        async Task<(GpuUsersViewModel Users, StubProcessCloser Closer)> TwoAppsThatStayOpenAsync(Action<GpuUsersViewModel>? whileAsking = null)
        {
            var closer = new StubProcessCloser();
            var users = new GpuUsersViewModel(new StubServiceClient(), closer);
            users.ApplyUsers(new GpuUsers(false, new[] { new GpuUser(1001, "EditorA", false), new GpuUser(1002, "EditorB", false) }));
            foreach (var u in users.Users) u.IsSelected = true;
            closer.GracefulHandler = targets =>
            {
                whileAsking?.Invoke(users);
                return new CloseAttemptResult(Array.Empty<int>(), targets.Select(t => t.ProcessId).ToList());
            };
            await users.CloseSelectedNormallyAsync();
            return (users, closer);
        }
        static void Untick(GpuUsersViewModel users, int pid) => users.Users.Single(u => u.ProcessId == pid).IsSelected = false;

        var (one, closer1) = await TwoAppsThatStayOpenAsync();
        StringAssert.Contains(one.ForceWarningText, "EditorA, EditorB");
        Untick(one, 1002);
        StringAssert.Contains(one.ForceWarningText, "EditorA");
        Assert.IsFalse(one.ForceWarningText.Contains("EditorB"), "the warning names what will be closed");
        await one.ForceClosePendingAsync();
        CollectionAssert.AreEqual(new[] { 1001 }, closer1.ForceCalls.Single().Select(t => t.ProcessId).ToList());
        Assert.IsTrue(one.Users.Any(u => u.ProcessId == 1002));

        // Nothing is left to force.
        var (none, closer2) = await TwoAppsThatStayOpenAsync();
        Untick(none, 1001);
        Untick(none, 1002);
        Assert.IsFalse(none.NeedsForceConfirmation || none.ForceCloseCommand.CanExecute(null));
        await none.ForceClosePendingAsync();
        Assert.AreEqual(0, closer2.ForceCalls.Count);

        // The boxes can be changed while the apps are being asked, too.
        var (during, closer3) = await TwoAppsThatStayOpenAsync(users => Untick(users, 1002));
        Assert.IsFalse(during.ForceWarningText.Contains("EditorB"));
        await during.ForceClosePendingAsync();
        CollectionAssert.AreEqual(new[] { 1001 }, closer3.ForceCalls.Single().Select(t => t.ProcessId).ToList());
    }

    [TestMethod]
    public async Task ProcessCloserGuardsAgainstPidReuseOnOwnHelperProcess()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "GpuValetPidGuardTest_" + Guid.NewGuid().ToString("N"));
        Process? helper = null;
        try
        {
            var exePath = TempHelperCompiler.CompileExecutable(tempDir, "GpuValetTestSleeper.exe", @"
using System.Threading;
public static class Program { public static void Main() { Thread.Sleep(30000); } }");

            helper = Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = false, CreateNoWindow = true })!;
            var closer = new Win32ProcessCloser(TimeSpan.FromMilliseconds(200));

            var inspected = closer.InspectProcess(helper.Id, "GpuValetTestSleeper", reportedSystem: false);
            Assert.IsTrue(inspected.CanCloseInCurrentSession);
            Assert.IsNotNull(inspected.CapturedStartTimeUtc);
            Assert.AreEqual("GpuValetTestSleeper", inspected.CapturedProcessName);

            // The list said another name, so that program has ended and this one has its number now.
            Assert.IsTrue(closer.InspectProcess(helper.Id, "SomeGame", reportedSystem: false).HasEnded);
            // It has no window, so it was not asked, and nobody may say that it does not want to close.
            var asked = await closer.RequestGracefulCloseAsync(new[] { inspected });
            Assert.AreEqual((0, 0, helper.Id), (asked.ClosedPids.Count, asked.StillRunningPids.Count, asked.WithoutWindowPids.Single()));

            // Simulate PID reuse: wrong start time -> must NOT kill helper and must treat original app as closed.
            var reusedStartTarget = new ProcessTarget(
                helper.Id,
                "OldApp",
                inspected.CapturedProcessName,
                inspected.CapturedStartTimeUtc!.Value.AddSeconds(-30),
                canCloseInCurrentSession: true);
            var startMismatchResult = await closer.ForceCloseAsync(new[] { reusedStartTarget });
            CollectionAssert.Contains(startMismatchResult.ClosedPids.ToList(), helper.Id);
            Assert.IsFalse(helper.HasExited, "Process with mismatched start time must NEVER be killed.");

            // Simulate PID reuse: wrong process name -> must NOT kill helper.
            var reusedNameTarget = new ProcessTarget(
                helper.Id,
                "DifferentApp",
                "DifferentApp",
                inspected.CapturedStartTimeUtc,
                canCloseInCurrentSession: true);
            var nameMismatchResult = await closer.ForceCloseAsync(new[] { reusedNameTarget });
            CollectionAssert.Contains(nameMismatchResult.ClosedPids.ToList(), helper.Id);
            Assert.IsFalse(helper.HasExited, "Process with mismatched name must NEVER be killed.");

            // Matching identity (same PID, same name, same start time) -> kills our own helper cleanly.
            var validResult = await closer.ForceCloseAsync(new[] { inspected });
            CollectionAssert.Contains(validResult.ClosedPids.ToList(), helper.Id);
            Assert.IsTrue(helper.WaitForExit(3000), "Matching helper process should be closed.");
        }
        finally
        {
            if (helper != null)
            {
                try { if (!helper.HasExited) helper.Kill(); } catch { }
                helper.Dispose();
            }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [TestMethod]
    public async Task ExitCommandTerminatesBlockedModalHelperWithin5SecondsAndWaitsForProcessExit()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "GpuValetExitTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var exePath = TempHelperCompiler.CompileExecutable(tempDir, "GpuValetExitHelper.exe", @"
using System;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Threading;
public static class Program
{
    public static int Main(string[] args)
    {
        var mode = args[0];
        var mutexName = args[1];
        var exitName = args[2];
        var readyName = args[3];

        bool created;
        var mutex = new Mutex(true, mutexName, out created);
        var pidMap = MemoryMappedFile.CreateOrOpen(mutexName + "".pid"", 4);
        using (var acc = pidMap.CreateViewAccessor(0, 4)) acc.Write(0, Process.GetCurrentProcess().Id);
        var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, exitName);
        var readyEvent = EventWaitHandle.OpenExisting(readyName);

        if (mode == ""modal"")
        {
            // Simulate a UI thread blocked inside a modal dialog while the watchdog enforces exit within ~1.5s.
            var watcher = new Thread(() =>
            {
                exitEvent.WaitOne();
                var watchdog = new Thread(() =>
                {
                    Thread.Sleep(600);
                    try { pidMap.Dispose(); } catch { }
                    try { mutex.ReleaseMutex(); mutex.Dispose(); } catch { }
                    Environment.Exit(0);
                }) { IsBackground = true };
                watchdog.Start();
            }) { IsBackground = true };
            watcher.Start();
            readyEvent.Set();
            // Blocked indefinitely like a modal MessageBox / SaveFileDialog.
            Thread.Sleep(Timeout.Infinite);
        }
        else if (mode == ""delayed-after-mutex"")
        {
            readyEvent.Set();
            exitEvent.WaitOne();
            // Release mutex early, then keep process alive for 500ms to verify --exit waits for process termination.
            mutex.ReleaseMutex();
            mutex.Dispose();
            Thread.Sleep(500);
            pidMap.Dispose();
            return 0;
        }
        return 0;
    }
}");

            // Case 8(a): Helper blocked behind modal dialog must terminate within 5 seconds.
            var s1 = Guid.NewGuid().ToString("N");
            var m1 = @"Local\GpuValet.Test.Modal." + s1;
            var e1 = @"Local\GpuValet.Test.ModalExit." + s1;
            var r1 = @"Local\GpuValet.Test.ModalReady." + s1;
            using (var ready1 = new EventWaitHandle(false, EventResetMode.ManualReset, r1))
            using (var p1 = Process.Start(new ProcessStartInfo(exePath, $"modal {m1} {e1} {r1}") { UseShellExecute = false, CreateNoWindow = true })!)
            {
                Assert.IsTrue(ready1.WaitOne(5000), "Modal helper did not start in time.");
                var sw = Stopwatch.StartNew();
                var code = await Task.Run(() => AppInstanceManager.SignalExitAndWait(TimeSpan.FromSeconds(5), m1, e1));
                sw.Stop();
                Assert.AreEqual(0, code);
                Assert.IsTrue(p1.HasExited, "Modal helper process must have fully exited before --exit returned.");
                Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(5), $"--exit took {sw.Elapsed.TotalSeconds:0.0}s, exceeding 5s limit.");
            }

            // Case 8(b): Helper releases mutex early and exits 500ms later -> --exit must wait until process itself exits.
            var s2 = Guid.NewGuid().ToString("N");
            var m2 = @"Local\GpuValet.Test.Delay." + s2;
            var e2 = @"Local\GpuValet.Test.DelayExit." + s2;
            var r2 = @"Local\GpuValet.Test.DelayReady." + s2;
            using (var ready2 = new EventWaitHandle(false, EventResetMode.ManualReset, r2))
            using (var p2 = Process.Start(new ProcessStartInfo(exePath, $"delayed-after-mutex {m2} {e2} {r2}") { UseShellExecute = false, CreateNoWindow = true })!)
            {
                Assert.IsTrue(ready2.WaitOne(5000), "Delayed helper did not start in time.");
                var code = await Task.Run(() => AppInstanceManager.SignalExitAndWait(TimeSpan.FromSeconds(10), m2, e2));
                Assert.AreEqual(0, code);
                Assert.IsTrue(p2.HasExited, "--exit must not return while the old process is still alive after releasing the mutex.");
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [TestMethod]
    public async Task ClosingWindowDuringTrialAndExitSignalBehaveSafely()
    {
        var (vm, client, awake, _, _) = CreateVm();
        using var _ = vm;

        client.EmitStatus(new Status
        {
            State = ServiceState.Trial,
            Operation = OperationKind.Trial,
            Step = OperationStep.CallingGpu,
            SecondsLeft = 90,
            ServiceVersion = "0.1.0-test",
        });

        Assert.IsTrue(awake.IsKeepingScreenOn);
        Assert.AreEqual(WindowCloseDecision.HideToTray, vm.EvaluateWindowClose(forcedByExitSignal: false, hasTrayIcon: true));
        Assert.AreEqual(WindowCloseDecision.WarnTrialRunsInService, vm.EvaluateWindowClose(forcedByExitSignal: false, hasTrayIcon: false));
        Assert.AreEqual(ExitPromptKind.ConfirmWhileTrialRunning, vm.EvaluateUserExitPrompt(forcedByExitSignal: false));

        Assert.AreEqual(WindowCloseDecision.CloseImmediately, vm.EvaluateWindowClose(forcedByExitSignal: true, hasTrayIcon: true));
        Assert.AreEqual(ExitPromptKind.None, vm.EvaluateUserExitPrompt(forcedByExitSignal: true));
        Assert.IsFalse(client.SentCommands.Any(c => c.Command == Command.CancelTrial));

        var suffix = Guid.NewGuid().ToString("N");
        var mutexName = @"Local\GpuValet.Test.Mutex." + suffix;
        var exitEventName = @"Local\GpuValet.Test.Exit." + suffix;
        var activateEventName = @"Local\GpuValet.Test.Activate." + suffix;

        Assert.AreEqual(0, AppInstanceManager.SignalExitAndWait(TimeSpan.FromSeconds(2), mutexName, exitEventName));

        var exitSignaled = new ManualResetEventSlim(false);
        var holderReady = new ManualResetEventSlim(false);

        var holderThread = new Thread(() =>
        {
            using var primary = new AppInstanceManager(mutexName, exitEventName, activateEventName);
            Assert.IsTrue(primary.TryAcquirePrimaryInstance());
            primary.ExitRequested += () =>
            {
                Assert.AreEqual(WindowCloseDecision.CloseImmediately, vm.EvaluateWindowClose(forcedByExitSignal: true, hasTrayIcon: true));
                vm.Dispose();
                exitSignaled.Set();
            };
            primary.StartWatchingSignals();
            holderReady.Set();
            Assert.IsTrue(exitSignaled.Wait(TimeSpan.FromSeconds(5)));
        });
        holderThread.Start();
        Assert.IsTrue(holderReady.Wait(TimeSpan.FromSeconds(3)));

        var exitCode = await Task.Run(() => AppInstanceManager.SignalExitAndWait(TimeSpan.FromSeconds(5), mutexName, exitEventName));
        holderThread.Join(TimeSpan.FromSeconds(5));

        Assert.AreEqual(0, exitCode);
        Assert.IsTrue(exitSignaled.IsSet);
        Assert.IsFalse(awake.IsKeepingScreenOn, "Screen awake must be cleared when exiting during a trial.");
        Assert.IsFalse(client.SentCommands.Any(c => c.Command == Command.CancelTrial), "--exit must not cancel the trial or change the GPU.");
    }

    [TestMethod]
    public void UserExitWhileParkedWarnsThatGpuStaysParked()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;

        client.EmitStatus(new Status
        {
            State = ServiceState.Parked,
            Parked = ParkedDetail.Off,
            TrialPassed = true,
            ServiceVersion = "0.1.0-test",
        });

        var prompt = vm.EvaluateUserExitPrompt(forcedByExitSignal: false);
        Assert.AreEqual(ExitPromptKind.ConfirmWhileParked, prompt);
        var text = vm.GetExitPromptMessage(prompt);
        StringAssert.Contains(text.ToLowerInvariant(), "stay parked");
        StringAssert.Contains(text.ToLowerInvariant(), "does not change");
    }

    [TestMethod]
    public void UpdateFlowAndOriginalDriverMissingSurfaceCorrectly()
    {
        var (vm, client, _, _, _) = CreateVm();
        using var _ = vm;

        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            PausedForUpdate = true,
            UpdateFinished = true,
            ServiceVersion = "0.1.0-test",
        });
        Assert.IsTrue(vm.ShowUpdateFinishedBanner);
        Assert.IsTrue(vm.CanPark);

        client.EmitStatus(new Status
        {
            State = ServiceState.Parked,
            Parked = ParkedDetail.Off,
            TrialPassed = true,
            OriginalDriverMissing = true,
            ServiceVersion = "0.1.0-test",
        });
        StringAssert.Contains(vm.StatusSentence.ToLowerInvariant(), "missing");
        StringAssert.Contains(vm.StatusDetail.ToLowerInvariant(), "not be enough");
    }

    [TestMethod]
    public async Task DiagnosticsPreviewMustBeLoadedBeforeSavingAndCompatibilityReportIsBoundedAndPrivate()
    {
        var (vm, client, _, _, launcher) = CreateVm();
        using var _ = vm;

        Assert.IsFalse(vm.Help.HasDiagnosticsPreview);
        Assert.ThrowsException<InvalidOperationException>(() => vm.Help.SaveDiagnosticsToFile("ignored.txt", vm.Help.DiagnosticsPreview));

        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            Verdict = TrialVerdict.Works,
            TrialTurnedOff = true,
            TrialAsked = 3,
            TrialWoke = 0,
            ServiceVersion = "0.1.0-test",
            Signing = SigningRoute.PublicCertificate,
        });

        await vm.Help.LoadDiagnosticsAsync();
        Assert.IsTrue(vm.Help.HasDiagnosticsPreview);

        var tempFile = Path.Combine(Path.GetTempPath(), $"gpuvalet-diag-{Guid.NewGuid():N}.txt");
        try
        {
            vm.Help.SaveDiagnosticsToFile(tempFile, vm.Help.DiagnosticsPreview);
            Assert.AreEqual(vm.Help.DiagnosticsPreview, File.ReadAllText(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }

        var hugeReadiness = new Readiness(
            FirmwareHint.LooksSupported,
            Enumerable.Range(0, 20).Select(i => new ReadinessItem((ReadinessCode)(i % 17), Severity.Notice, new string('X', 500))).ToList());
        var report = CompatibilityReportBuilder.Build(
            new Status { GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU", Verdict = TrialVerdict.Works, ServiceVersion = "0.1.0" },
            hugeReadiness,
            "0.1.0");

        StringAssert.StartsWith(report.Url, CompatibilityReportBuilder.NewIssueBaseUrl);
        Assert.IsTrue(report.Url.Length < 6000, $"URL length {report.Url.Length} exceeded limit.");
        if (!string.IsNullOrWhiteSpace(Environment.UserName) && Environment.UserName.Length >= 3)
        {
            Assert.IsFalse(report.Body.IndexOf(Environment.UserName, StringComparison.OrdinalIgnoreCase) >= 0, "Report must not contain user name.");
        }
        if (!string.IsNullOrWhiteSpace(Environment.MachineName) && Environment.MachineName.Length >= 3)
        {
            Assert.IsFalse(report.Body.IndexOf(Environment.MachineName, StringComparison.OrdinalIgnoreCase) >= 0, "Report must not contain machine name.");
        }

        vm.Help.OpenCompatibilityReportCommand.Execute(null);
        Assert.AreEqual(1, launcher.OpenedUrls.Count);
        StringAssert.StartsWith(launcher.OpenedUrls[0], CompatibilityReportBuilder.NewIssueBaseUrl);

        vm.Help.OpenStartupSettingsCommand.Execute(null);
        Assert.AreEqual(1, launcher.StartupSettingsOpens);
    }

    [TestMethod]
    public void ReleaseBuildContainsNoFakePipeSwitchOrUncheckedConnect()
    {
        var appAssembly = typeof(MainViewModel).Assembly;
        var exePath = appAssembly.Location;
        Assert.IsTrue(File.Exists(exePath));

#if !DEBUG
        Assert.IsFalse(AppLaunchOptions.TryParse(new[] { "--fake" }, out _, out _), "Release build must reject --fake.");

        var rawBytes = File.ReadAllBytes(exePath);
        var asciiStripped = Encoding.ASCII.GetString(rawBytes).Replace("\0", string.Empty);

        Assert.IsFalse(asciiStripped.Contains("GpuValet.Fake"),
            "Release GpuValet.exe must not contain GpuValet.Fake.");
        Assert.IsFalse(asciiStripped.Contains("--fake"),
            "Release GpuValet.exe must not contain the --fake switch.");

        var uncheckedMethod = typeof(PipeClient).GetMethod(nameof(PipeClient.ConnectUncheckedAsync), BindingFlags.Public | BindingFlags.Static)!;
        var found = appAssembly.GetTypes().SelectMany(type => MethodsThatUse(uncheckedMethod, type)).ToList();
        Assert.AreEqual("", string.Join(", ", found), "Release code must not reference ConnectUncheckedAsync.");

        // The search has to be able to find one, in each kind of place.
        var known = MethodsThatUse(uncheckedMethod, typeof(UsesTheUncheckedConnection)).Concat(typeof(UsesTheUncheckedConnection)
            .GetNestedTypes(BindingFlags.NonPublic).SelectMany(type => MethodsThatUse(uncheckedMethod, type))).ToList();
        Assert.AreEqual(3, known.Count, string.Join(", ", known));
#else
        Assert.IsTrue(AppLaunchOptions.TryParse(new[] { "--fake" }, out var opts, out _));
        Assert.IsTrue(opts.UseFakeService);
#endif
    }
}
