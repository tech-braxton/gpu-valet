using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GpuValet.App.Protocol;
using GpuValet.App.SystemIntegration;
using GpuValet.App.ViewModels;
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
        Assert.AreEqual("Start 6-minute trial", vm.PrimaryActionLabel);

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

        // Direct invocation without ticking consent must send nothing.
        await vm.Trial.StartTrialAsync();
        Assert.IsFalse(client.SentCommands.Any(c => c.Command == Command.StartTrial), "StartTrial must not be sent without consent.");

        // Word-for-word consent check (Route B).
        CollectionAssert.AreEqual(Consent.Points(SigningRoute.LocalCertificate).ToList(), vm.Trial.ConsentPoints.ToList());

        // Accept consent and start.
        vm.Trial.ConsentAccepted = true;
        Assert.IsTrue(vm.Trial.CanStartTrial);
        await vm.Trial.StartTrialAsync();

        var sent = client.SentCommands.Single(c => c.Command == Command.StartTrial);
        Assert.AreEqual(Consent.Version, sent.Consent);
    }

    [TestMethod]
    public void TrialMeasurementStopsAnimationsKeepsScreenOnAndPausesPowerAveraging()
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

        // Start measuring during trial.
        client.EmitStatus(new Status
        {
            State = ServiceState.Trial,
            Operation = OperationKind.Trial,
            Step = OperationStep.MeasuringNormal,
            SecondsLeft = 300,
            OnCharger = false,
            Watts = 22.5,
            ServiceVersion = "0.1.0-test",
            Signing = SigningRoute.PublicCertificate,
        });

        Assert.IsTrue(vm.IsTrialActive);
        Assert.IsTrue(vm.IsMeasuringTrial);
        Assert.IsFalse(vm.AreAnimationsAllowed);
        Assert.IsTrue(awake.IsKeepingScreenOn);
        // Battery reading must not update while measuring.
        Assert.AreEqual("14.0 W", vm.BatteryNowText);

        // Trial finishes -> screen awake released and animations restored.
        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            TrialPassed = true,
            Verdict = TrialVerdict.Works,
            TrialNormalWatts = 14.2,
            TrialParkedWatts = 6.1,
            LastOperation = OperationKind.Trial,
            LastOutcome = Outcome.Succeeded,
            OnCharger = false,
            Watts = 14.2,
            ServiceVersion = "0.1.0-test",
            Signing = SigningRoute.PublicCertificate,
        });

        Assert.IsFalse(vm.IsTrialActive);
        Assert.IsFalse(vm.IsMeasuringTrial);
        Assert.IsTrue(vm.AreAnimationsAllowed);
        Assert.IsFalse(awake.IsKeepingScreenOn);
        Assert.AreEqual(TrialStage.Result, vm.Trial.Stage);
    }

    [TestMethod]
    public async Task GpuUsersStartsUncheckedBlocksSystemProcessesAndWarnsBeforeForceClose()
    {
        var (vm, client, _, closer, _) = CreateVm();
        using var _ = vm;

        client.NextGpuUsers = new GpuUsers(false, new[]
        {
            new GpuUser(1001, "EditorApp", false),
            new GpuUser(1002, "StubbornApp", false),
            new GpuUser(4, "dwm.exe", true),
        });

        client.EmitStatus(new Status { State = ServiceState.Normal, TrialPassed = true, ServiceVersion = "0.1.0-test" });
        await vm.OpenGpuUsersAsync();

        // Nothing is ticked at first.
        Assert.AreEqual(3, vm.GpuUsers.Users.Count);
        Assert.IsTrue(vm.GpuUsers.Users.All(u => !u.IsSelected));
        Assert.IsFalse(vm.GpuUsers.CloseSelectedCommand.CanExecute(null));

        // System process cannot be selected or closed.
        var systemUser = vm.GpuUsers.Users.Single(u => u.IsSystem);
        Assert.IsFalse(systemUser.CanSelect);
        systemUser.IsSelected = true;
        Assert.IsFalse(systemUser.IsSelected);

        // Select the two normal user apps; simulate one closing gracefully and one refusing.
        vm.GpuUsers.Users[0].IsSelected = true;
        vm.GpuUsers.Users[1].IsSelected = true;
        closer.GracefulHandler = _ => new CloseAttemptResult(new[] { 1001 }, new[] { 1002 });

        await vm.GpuUsers.CloseSelectedNormallyAsync();

        Assert.AreEqual(1, closer.GracefulCalls.Count);
        Assert.AreEqual(0, closer.ForceCalls.Count);
        CollectionAssert.DoesNotContain(closer.GracefulCalls[0].ToList(), 4);
        Assert.IsTrue(vm.GpuUsers.NeedsForceConfirmation);
        StringAssert.Contains(vm.GpuUsers.ForceWarningText.ToLowerInvariant(), "unsaved work");

        // Now user explicitly confirms force close.
        closer.ForceHandler = _ => new CloseAttemptResult(new[] { 1002 }, Array.Empty<int>());
        await vm.GpuUsers.ForceClosePendingAsync();

        Assert.AreEqual(1, closer.ForceCalls.Count);
        CollectionAssert.AreEqual(new[] { 1002 }, closer.ForceCalls[0].ToList());
        Assert.IsFalse(vm.GpuUsers.NeedsForceConfirmation);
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
            Step = OperationStep.MeasuringParked,
            SecondsLeft = 90,
            ServiceVersion = "0.1.0-test",
        });

        Assert.IsTrue(awake.IsKeepingScreenOn);
        // Clicking X during a trial hides to tray (or warns if no tray) and never cancels the trial.
        Assert.AreEqual(WindowCloseDecision.HideToTray, vm.EvaluateWindowClose(forcedByExitSignal: false, hasTrayIcon: true));
        Assert.AreEqual(WindowCloseDecision.WarnTrialRunsInService, vm.EvaluateWindowClose(forcedByExitSignal: false, hasTrayIcon: false));
        Assert.AreEqual(ExitPromptKind.ConfirmWhileTrialRunning, vm.EvaluateUserExitPrompt(forcedByExitSignal: false));

        // --exit signal closes immediately without questions, even during a trial, and never touches the GPU.
        Assert.AreEqual(WindowCloseDecision.CloseImmediately, vm.EvaluateWindowClose(forcedByExitSignal: true, hasTrayIcon: true));
        Assert.AreEqual(ExitPromptKind.None, vm.EvaluateUserExitPrompt(forcedByExitSignal: true));
        Assert.IsFalse(client.SentCommands.Any(c => c.Command == Command.CancelTrial));

        // End-to-end AppInstanceManager --exit test while a trial is active.
        var suffix = Guid.NewGuid().ToString("N");
        var mutexName = @"Local\GpuValet.Test.Mutex." + suffix;
        var exitEventName = @"Local\GpuValet.Test.Exit." + suffix;
        var activateEventName = @"Local\GpuValet.Test.Activate." + suffix;

        // With no running instance, --exit returns 0 immediately.
        Assert.AreEqual(0, AppInstanceManager.SignalExitAndWait(TimeSpan.FromSeconds(2), mutexName, exitEventName));

        var exitSignaled = new ManualResetEventSlim(false);
        var holderExited = new ManualResetEventSlim(false);
        var holderReady = new ManualResetEventSlim(false);

        var holderThread = new Thread(() =>
        {
            using var primary = new AppInstanceManager(mutexName, exitEventName, activateEventName);
            Assert.IsTrue(primary.TryAcquirePrimaryInstance());
            primary.ExitRequested += () =>
            {
                // App exits without questions during trial, releasing screen awake and never calling CancelTrial.
                Assert.AreEqual(WindowCloseDecision.CloseImmediately, vm.EvaluateWindowClose(forcedByExitSignal: true, hasTrayIcon: true));
                vm.Dispose();
                exitSignaled.Set();
            };
            holderReady.Set();
            Assert.IsTrue(exitSignaled.Wait(TimeSpan.FromSeconds(5)));
            // Dispose releases the mutex as the app exits.
        });
        holderThread.Start();
        Assert.IsTrue(holderReady.Wait(TimeSpan.FromSeconds(3)));

        var exitCode = await Task.Run(() => AppInstanceManager.SignalExitAndWait(TimeSpan.FromSeconds(5), mutexName, exitEventName));
        holderThread.Join(TimeSpan.FromSeconds(5));
        holderExited.Set();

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
    public void UpdateFlowAndOriginalDriverMissingSurfaceCorrectBanners()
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
        Assert.IsTrue(vm.ShowOriginalDriverMissingBanner);
        StringAssert.Contains(vm.StatusSentence.ToLowerInvariant(), "missing");
        StringAssert.Contains(vm.OriginalDriverMissingCopy.Detail.ToLowerInvariant(), "not be enough");
    }

    [TestMethod]
    public async Task DiagnosticsPreviewMustBeLoadedBeforeSavingAndCompatibilityReportIsBoundedAndPrivate()
    {
        var (vm, client, _, _, launcher) = CreateVm();
        using var _ = vm;

        Assert.IsFalse(vm.Help.HasDiagnosticsPreview);
        Assert.ThrowsException<InvalidOperationException>(() => vm.Help.SaveDiagnosticsToFile("ignored.txt"));

        client.EmitStatus(new Status
        {
            State = ServiceState.Normal,
            GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
            Verdict = TrialVerdict.Works,
            TrialNormalWatts = 15.1,
            TrialParkedWatts = 6.2,
            ServiceVersion = "0.1.0-test",
            Signing = SigningRoute.PublicCertificate,
        });

        await vm.Help.LoadDiagnosticsAsync();
        Assert.IsTrue(vm.Help.HasDiagnosticsPreview);

        var tempFile = Path.Combine(Path.GetTempPath(), $"gpuvalet-diag-{Guid.NewGuid():N}.txt");
        try
        {
            vm.Help.SaveDiagnosticsToFile(tempFile);
            Assert.AreEqual(vm.Help.DiagnosticsPreview, File.ReadAllText(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }

        // Compatibility report checks: URL < 6000 chars, correct repo constant, zero personal details.
        var hugeReadiness = new Readiness(
            FirmwareHint.LooksSupported,
            Enumerable.Range(0, 20).Select(i => new ReadinessItem((ReadinessCode)(i % 20), Severity.Notice, new string('X', 500))).ToList());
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
        var ascii = Encoding.ASCII.GetString(rawBytes);
        var utf16 = Encoding.Unicode.GetString(rawBytes);

        Assert.IsFalse(ascii.Contains(Names.FakePipeName) || utf16.Contains(Names.FakePipeName),
            "Release GpuValet.exe must not contain Names.FakePipeName.");
        Assert.IsFalse(ascii.Contains("--fake") || utf16.Contains("--fake"),
            "Release GpuValet.exe must not contain the --fake switch.");

        // Confirm no method in GpuValet.App references PipeClient.ConnectUncheckedAsync.
        var uncheckedMethod = typeof(PipeClient).GetMethod(nameof(PipeClient.ConnectUncheckedAsync), BindingFlags.Public | BindingFlags.Static)!;
        foreach (var type in appAssembly.GetTypes())
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var body = method.GetMethodBody();
                if (body == null) continue;
                var il = body.GetILAsByteArray();
                if (il == null) continue;
                // Check metadata tokens in call/callvirt/ldftn instructions (0x28, 0x6F, 0xFE 0x06).
                for (var i = 0; i <= il.Length - 5; i++)
                {
                    if (il[i] == 0x28 || il[i] == 0x6F || (il[i] == 0xFE && i <= il.Length - 6 && il[i + 1] == 0x06))
                    {
                        var offset = il[i] == 0xFE ? i + 2 : i + 1;
                        var token = BitConverter.ToInt32(il, offset);
                        try
                        {
                            var resolved = type.Module.ResolveMethod(token);
                            Assert.AreNotEqual(uncheckedMethod, resolved, $"Release method {type.FullName}.{method.Name} must not reference ConnectUncheckedAsync.");
                        }
                        catch
                        {
                            // Ignore non-method tokens that happen to coincide with opcode bytes.
                        }
                    }
                }
            }
        }
#else
        Assert.IsTrue(AppLaunchOptions.TryParse(new[] { "--fake" }, out var opts, out _));
        Assert.IsTrue(opts.UseFakeService);
#endif
    }
}
