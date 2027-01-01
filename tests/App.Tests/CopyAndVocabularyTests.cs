using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using GpuValet.App.Copy;
using GpuValet.App.ViewModels;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.App.Tests;

[TestClass]
public class CopyAndVocabularyTests
{
    private static readonly Regex ForbiddenWords = new(@"\b(Eco|Hybrid|D3cold|UMDF)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    [TestMethod]
    public void EveryServiceStateAndParkedDetailHasClearTextAndNextStep()
    {
        var seenTitles = new HashSet<string>(StringComparer.Ordinal);
        foreach (ServiceState state in Enum.GetValues(typeof(ServiceState)))
        {
            if (state == ServiceState.Parked)
            {
                foreach (ParkedDetail detail in new[] { ParkedDetail.Off, ParkedDetail.TurningOff, ParkedDetail.Unknown })
                {
                    var msg = AppCopy.ForState(state, detail, trialPassed: true, pausedForUpdate: false, updateFinished: false);
                    AssertValidCopy(msg, $"State={state}, Parked={detail}");
                    Assert.IsTrue(seenTitles.Add(msg.Title), $"Duplicate headline for {state}/{detail}: {msg.Title}");

                    if (detail == ParkedDetail.TurningOff || detail == ParkedDetail.Unknown)
                    {
                        Assert.IsFalse(
                            msg.Title.IndexOf("parked and off", StringComparison.OrdinalIgnoreCase) >= 0,
                            $"Must not claim Off when detail is {detail}: {msg.Title}");
                    }
                }

                var missingParked = AppCopy.ForState(ServiceState.Parked, ParkedDetail.Off, true, false, false, originalDriverMissing: true);
                AssertValidCopy(missingParked, "Parked+OriginalDriverMissing");
                StringAssert.Contains(missingParked.Title.ToLowerInvariant(), "missing");
                StringAssert.Contains(missingParked.NextStep.ToLowerInvariant(), "nvidia");
                StringAssert.Contains(missingParked.Detail.ToLowerInvariant(), "not be enough");
            }
            else
            {
                var msg = AppCopy.ForState(state, ParkedDetail.None, trialPassed: true, pausedForUpdate: false, updateFinished: false);
                AssertValidCopy(msg, $"State={state}");
                Assert.IsTrue(seenTitles.Add(msg.Title), $"Duplicate headline for {state}: {msg.Title}");

                if (state == ServiceState.RestartNeeded)
                {
                    StringAssert.Contains(msg.Detail, "Restart");
                    StringAssert.Contains(msg.Detail, "Shut down");
                    StringAssert.Contains(msg.Detail, "Fast Startup");
                }
            }
        }

        var missingReplaced = AppCopy.ForState(ServiceState.Replaced, ParkedDetail.None, true, false, false, originalDriverMissing: true);
        AssertValidCopy(missingReplaced, "Replaced+OriginalDriverMissing");
        StringAssert.Contains(missingReplaced.Title.ToLowerInvariant(), "missing");
        StringAssert.Contains(missingReplaced.Detail.ToLowerInvariant(), "not be enough");
    }

    [TestMethod]
    public void EveryRefusalCodeHasUniqueClearTextAndNextStep()
    {
        var seenTitles = new HashSet<string>(StringComparer.Ordinal);
        foreach (Refusal refusal in Enum.GetValues(typeof(Refusal)))
        {
            if (refusal == Refusal.None) continue;
            var msg = AppCopy.ForRefusal(refusal);
            AssertValidCopy(msg, $"Refusal={refusal}");
            Assert.IsTrue(seenTitles.Add(msg.Title), $"Duplicate refusal headline for {refusal}: {msg.Title}");

            if (refusal == Refusal.RestartNeeded)
            {
                StringAssert.Contains(msg.Detail, "Restart");
                StringAssert.Contains(msg.Detail, "Shut down");
                StringAssert.Contains(msg.Detail, "Fast Startup");
            }

            if (refusal == Refusal.Failed)
            {
                Assert.IsFalse(msg.Detail.IndexOf("restored", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Refusal.Failed must not claim the GPU was restored when the app does not know.");
            }
        }
    }

    [TestMethod]
    public void EveryReadinessCodeHasClearTextAndNextStep()
    {
        foreach (ReadinessCode code in Enum.GetValues(typeof(ReadinessCode)))
        {
            var msg = AppCopy.ForReadiness(new ReadinessItem(code, Severity.BlocksParking, "SampleItem"));
            AssertValidCopy(msg, $"Readiness={code}");

            if (code == ReadinessCode.SmartAppControlOn)
            {
                Assert.IsFalse(msg.NextStep.IndexOf("Windows Security", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Smart App Control message must not suggest changing Windows Security settings.");
                StringAssert.Contains(msg.NextStep.ToLowerInvariant(), "do not turn off");
            }

        }
    }

    [TestMethod]
    public void RestartPendingNoticeAllowsContinuingAndBlockingSeverityPausesSwitches()
    {
        var noticeWithDevice = AppCopy.ForReadiness(new ReadinessItem(
            ReadinessCode.RestartPending,
            Severity.Notice,
            "NVIDIA GeForce RTX 4070 Laptop GPU"));
        AssertValidCopy(noticeWithDevice, "RestartPending Notice with subject");
        StringAssert.Contains(noticeWithDevice.Title, "suggests a restart");
        StringAssert.Contains(noticeWithDevice.Title, "NVIDIA GeForce RTX 4070 Laptop GPU");
        StringAssert.Contains(noticeWithDevice.Detail.ToLowerInvariant(), "go on");
        Assert.IsFalse(
            noticeWithDevice.Detail.IndexOf("paused", StringComparison.OrdinalIgnoreCase) >= 0,
            "RestartPending Notice must not claim driver switches are paused.");
        StringAssert.Contains(noticeWithDevice.NextStep, "Restart");
        StringAssert.Contains(noticeWithDevice.NextStep, "Start menu");

        var noticeNoDevice = AppCopy.ForReadiness(new ReadinessItem(ReadinessCode.RestartPending, Severity.Notice));
        AssertValidCopy(noticeNoDevice, "RestartPending Notice without subject");
        StringAssert.Contains(noticeNoDevice.Title, "suggests a restart");
        Assert.IsFalse(noticeNoDevice.Title.Contains("("), "Without a device subject there should be no empty parentheses.");

        foreach (var blockingSeverity in new[] { Severity.BlocksParking, Severity.BlocksTrial })
        {
            var blocking = AppCopy.ForReadiness(new ReadinessItem(ReadinessCode.RestartPending, blockingSeverity, "NVIDIA GPU"));
            AssertValidCopy(blocking, $"RestartPending {blockingSeverity}");
            Assert.AreEqual("Windows has a restart pending.", blocking.Title);
            StringAssert.Contains(blocking.Detail, "Driver switches are paused until Windows restarts");
            StringAssert.Contains(blocking.Detail, "Fast Startup");
            StringAssert.Contains(blocking.NextStep, "Restart in the Start menu");
        }
    }

    [TestMethod]
    public void TrialVerdictRefusalFailedAndReplacedExitDoNotMakeFalseClaims()
    {
        foreach (TrialVerdict verdict in new[] { TrialVerdict.Works, TrialVerdict.DoesNotWork, TrialVerdict.Unclear, TrialVerdict.NoAnswer })
        {
            foreach (var badState in new[] { ServiceState.RestartNeeded, ServiceState.NeedsAttention })
            {
                var msg = AppCopy.ForTrialVerdict(verdict, badState);
                AssertValidCopy(msg, $"Verdict={verdict}, State={badState}");
                Assert.IsFalse(msg.Detail.IndexOf("came back normally", StringComparison.OrdinalIgnoreCase) >= 0,
                    $"Must not claim came back normally in state {badState}: {msg.Detail}");
                Assert.IsFalse(msg.Detail.IndexOf("is back to normal", StringComparison.OrdinalIgnoreCase) >= 0,
                    $"Must not claim back to normal in state {badState}: {msg.Detail}");
            }

            var normalMsg = AppCopy.ForTrialVerdict(verdict, ServiceState.Normal);
            Assert.IsFalse(normalMsg.Detail.IndexOf("hours", StringComparison.OrdinalIgnoreCase) >= 0,
                $"Trial verdict must not promise hours of battery life: {normalMsg.Detail}");
        }

        // Refusal.Failed must not claim the GPU was restored.
        var failed = AppCopy.ForRefusal(Refusal.Failed);
        Assert.IsFalse(failed.Detail.IndexOf("restored your gpu", StringComparison.OrdinalIgnoreCase) >= 0);

        // Exit prompt in Replaced state must not claim the GPU will stay parked.
        var client = new StubServiceClient();
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
        client.EmitStatus(new Status { State = ServiceState.Replaced, TrialPassed = true, ServiceVersion = "0.1.0" });
        var prompt = vm.EvaluateUserExitPrompt(forcedByExitSignal: false);
        Assert.AreEqual(ExitPromptKind.ConfirmWhileReplaced, prompt);
        var text = vm.GetExitPromptMessage(prompt);
        Assert.IsFalse(text.IndexOf("will stay parked", StringComparison.OrdinalIgnoreCase) >= 0,
            "Exit prompt in Replaced state must not say the GPU will stay parked.");
    }

    [TestMethod]
    public void EveryFirmwareHintAndTrialVerdictHasHonestText()
    {
        foreach (FirmwareHint hint in Enum.GetValues(typeof(FirmwareHint)))
        {
            var msg = AppCopy.ForFirmwareHint(hint);
            AssertValidCopy(msg, $"FirmwareHint={hint}");
            StringAssert.Contains(msg.NextStep.ToLowerInvariant(), "advice only");
        }

        foreach (TrialVerdict verdict in Enum.GetValues(typeof(TrialVerdict)))
        {
            var msg = AppCopy.ForTrialVerdict(verdict, ServiceState.Normal);
            AssertValidCopy(msg, $"TrialVerdict={verdict}");
            Assert.IsFalse(msg.Detail.IndexOf("hours", StringComparison.OrdinalIgnoreCase) >= 0,
                $"Trial verdict must not promise hours of battery life: {msg.Detail}");
            Assert.IsFalse(msg.NextStep.IndexOf("shows over time whether it helps", StringComparison.OrdinalIgnoreCase) >= 0,
                $"Trial verdict must not imply wakes are always counted or give a verdict: {msg.NextStep}");
        }
    }

    /// <summary>Windows cuts off what is longer, without a word.</summary>
    [TestMethod]
    public void EveryNotificationFitsAndSaysWhatToDo()
    {
        var all = new List<CopyMessage>();
        foreach (ServiceState state in Enum.GetValues(typeof(ServiceState)))
            foreach (var missing in new[] { false, true })
                if (AppCopy.ForNotification(state, missing) is { } notice) all.Add(notice);
        Assert.AreEqual(6, all.Count);
        foreach (TrialVerdict verdict in Enum.GetValues(typeof(TrialVerdict)))
            all.Add(AppCopy.ForTrialNotification(AppCopy.ForTrialVerdict(verdict)));
        foreach (var notice in all)
        {
            AssertValidCopy(notice, notice.Title);
            Assert.IsTrue(notice.Title.Length <= AppCopy.MaxNotificationTitle, notice.Title);
            Assert.IsTrue($"{notice.Detail} {notice.NextStep}".Length <= AppCopy.MaxNotificationText, notice.Detail);
            Assert.IsFalse(ForbiddenWords.IsMatch($"{notice.Title} {notice.Detail} {notice.NextStep}"), notice.Title);
        }
    }

    [TestMethod]
    public void FirstTimeUsersAreToldWhatParkingIs()
    {
        var first = AppCopy.ForState(ServiceState.Normal, ParkedDetail.None, trialPassed: false, pausedForUpdate: false, updateFinished: false);
        Assert.AreEqual(AppCopy.WhatParkingDoes, first.Detail);
        StringAssert.Contains(first.NextStep, "3-minute trial");
    }

    [TestMethod]
    public void ConsentPointsMatchContractWordForWordForBothRoutes()
    {
        foreach (SigningRoute route in new[] { SigningRoute.PublicCertificate, SigningRoute.LocalCertificate, SigningRoute.Test })
        {
            var expected = Consent.Points(route);
            var actual = AppCopy.ConsentPoints(route);
            CollectionAssert.AreEqual(expected.ToList(), actual.ToList(), $"Consent mismatch for {route}");
        }
    }

    [TestMethod]
    public void RecoveryCommandUsesFullProgramFilesPathInPowerShellForm()
    {
        var expectedPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Names.ProgramFolder, "valetctl.exe");
        var expectedCmd = $"& \"{expectedPath}\" recover";

        var help = new HelpViewModel(new StubServiceClient(), new StubExternalLauncher());
        Assert.AreEqual(expectedCmd, help.RecoveryCommandText);
        Assert.IsTrue(help.RecoverySteps.Any(s => s.Contains(expectedCmd)), "Recovery steps must include the full PowerShell recovery command.");
    }

    [TestMethod]
    public void DocsUserRecoverySecurityBatteryAndUninstallWordingMeetRequirements()
    {
        var root = FindRepoRoot();
        var fullCmd = "& \"C:\\Program Files\\GPU Valet\\valetctl.exe\" recover";

        var recovery = File.ReadAllText(Path.Combine(root, "docs", "user", "recovery.md"));
        StringAssert.Contains(recovery, fullCmd);
        Assert.IsFalse(Regex.IsMatch(recovery, @"(?m)^valetctl recover\s*$"), "recovery.md must not print bare valetctl recover.");
        StringAssert.Contains(recovery, "Device Manager");
        StringAssert.Contains(recovery, "System devices");
        StringAssert.Contains(recovery, "NVIDIA GPU (parked by GPU Valet)");
        StringAssert.Contains(recovery, "Attempt to remove the driver for this device");
        StringAssert.Contains(recovery, "Scan for hardware changes");
        StringAssert.Contains(recovery, "BitLocker");

        var questions = File.ReadAllText(Path.Combine(root, "docs", "user", "questions.md"));
        Assert.IsFalse(questions.IndexOf("Windows Security settings", StringComparison.OrdinalIgnoreCase) >= 0);
        StringAssert.Contains(questions.ToLowerInvariant(), "do not turn off smart app control");

        var trial = File.ReadAllText(Path.Combine(root, "docs", "user", "trial.md"));
        StringAssert.Contains(trial, "3-minute trial");
        StringAssert.Contains(trial, "wakes.md");

        var uninstall = File.ReadAllText(Path.Combine(root, "docs", "user", "uninstall.md"));
        StringAssert.Contains(uninstall.ToLowerInvariant(), "missing or damaged");
        StringAssert.Contains(uninstall.ToLowerInvariant(), "repair");

        var daily = File.ReadAllText(Path.Combine(root, "docs", "user", "daily-use.md"));
        StringAssert.Contains(daily, "& \"C:\\Program Files\\GPU Valet\\valetctl.exe\" status");
    }

    [TestMethod]
    public void UserFacingCopyContainsNoForbiddenJargon()
    {
        var texts = new List<string>();
        foreach (ServiceState s in Enum.GetValues(typeof(ServiceState)))
            foreach (ParkedDetail d in Enum.GetValues(typeof(ParkedDetail)))
                AddMessage(texts, AppCopy.ForState(s, d, true, false, false));

        AddMessage(texts, AppCopy.ForState(ServiceState.Normal, ParkedDetail.None, false, false, false));
        AddMessage(texts, AppCopy.ForState(ServiceState.Normal, ParkedDetail.None, true, true, false));
        AddMessage(texts, AppCopy.ForState(ServiceState.Normal, ParkedDetail.None, true, true, true));
        AddMessage(texts, AppCopy.ForState(ServiceState.Parked, ParkedDetail.Off, true, false, false, true));
        AddMessage(texts, AppCopy.ForState(ServiceState.Replaced, ParkedDetail.None, true, false, false, true));
        AddMessage(texts, AppCopy.ForState(ServiceState.RestartNeeded, ParkedDetail.None, true, false, false, true));
        AddMessage(texts, AppCopy.ForState(ServiceState.NeedsAttention, ParkedDetail.None, true, false, false, true));
        AddMessage(texts, AppCopy.ForCommandTimeout("Checking readiness"));
        AddMessage(texts, AppCopy.ForDisconnected(true));
        AddMessage(texts, AppCopy.ForDisconnected(false));

        foreach (Refusal r in Enum.GetValues(typeof(Refusal)))
            if (r != Refusal.None) AddMessage(texts, AppCopy.ForRefusal(r));

        foreach (ReadinessCode c in Enum.GetValues(typeof(ReadinessCode)))
        {
            AddMessage(texts, AppCopy.ForReadiness(new ReadinessItem(c, Severity.BlocksParking)));
            AddMessage(texts, AppCopy.ForReadiness(new ReadinessItem(c, Severity.Notice, "NVIDIA GPU")));
        }

        foreach (FirmwareHint h in Enum.GetValues(typeof(FirmwareHint)))
            AddMessage(texts, AppCopy.ForFirmwareHint(h));

        foreach (TrialVerdict v in Enum.GetValues(typeof(TrialVerdict)))
            foreach (ServiceState s in new[] { ServiceState.Normal, ServiceState.RestartNeeded, ServiceState.NeedsAttention })
                AddMessage(texts, AppCopy.ForTrialVerdict(v, s));

        foreach (OperationKind op in Enum.GetValues(typeof(OperationKind)))
            foreach (OperationStep step in Enum.GetValues(typeof(OperationStep)))
                texts.Add(AppCopy.ForOperationStep(op, step));

        foreach (WakeCause cause in Enum.GetValues(typeof(WakeCause)))
            foreach (var name in new[] { null, "App" }) texts.Add(AppCopy.ForWakeCause(cause, name));
        texts.Add(AppCopy.ClearWakesQuestion);
        texts.Add(WakesViewModel.OffEmptyNote);
        texts.Add(WakesViewModel.CompareNote);

        foreach (var text in texts)
        {
            Assert.IsFalse(ForbiddenWords.IsMatch(text), $"Forbidden word found in user-facing copy: {text}");
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GpuValet.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate GpuValet.slnx above test output directory.");
    }

    private static void AddMessage(List<string> texts, CopyMessage msg)
    {
        texts.Add(msg.Title);
        texts.Add(msg.Detail);
        texts.Add(msg.NextStep);
    }

    private static void AssertValidCopy(CopyMessage msg, string context)
    {
        Assert.IsFalse(string.IsNullOrWhiteSpace(msg.Title), $"Missing title for {context}");
        Assert.IsFalse(string.IsNullOrWhiteSpace(msg.Detail), $"Missing detail for {context}");
        Assert.IsFalse(string.IsNullOrWhiteSpace(msg.NextStep), $"Missing next step for {context}");
    }
}
