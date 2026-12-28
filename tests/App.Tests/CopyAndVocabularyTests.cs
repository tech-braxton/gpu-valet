using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using GpuValet.App.Copy;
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

                var missing = AppCopy.ForState(ServiceState.Parked, ParkedDetail.Off, true, false, false, originalDriverMissing: true);
                AssertValidCopy(missing, "Parked+OriginalDriverMissing");
                StringAssert.Contains(missing.Title.ToLowerInvariant(), "missing");
                StringAssert.Contains(missing.NextStep.ToLowerInvariant(), "nvidia");
                StringAssert.Contains(missing.Detail.ToLowerInvariant(), "not be enough");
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
        }
    }

    [TestMethod]
    public void EveryReadinessCodeHasClearTextAndNextStep()
    {
        foreach (ReadinessCode code in Enum.GetValues(typeof(ReadinessCode)))
        {
            var msg = AppCopy.ForReadiness(new ReadinessItem(code, Severity.BlocksParking, "SampleItem"));
            AssertValidCopy(msg, $"Readiness={code}");
        }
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
            var msg = AppCopy.ForTrialVerdict(verdict, 15.2, 6.1);
            AssertValidCopy(msg, $"TrialVerdict={verdict}");
            Assert.IsFalse(msg.Detail.IndexOf("hours", StringComparison.OrdinalIgnoreCase) >= 0,
                $"Trial verdict must not promise hours of battery life: {msg.Detail}");
        }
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
        AddMessage(texts, AppCopy.ForOriginalDriverMissing());
        AddMessage(texts, AppCopy.ForDisconnected(true));
        AddMessage(texts, AppCopy.ForDisconnected(false));

        foreach (Refusal r in Enum.GetValues(typeof(Refusal)))
            if (r != Refusal.None) AddMessage(texts, AppCopy.ForRefusal(r));

        foreach (ReadinessCode c in Enum.GetValues(typeof(ReadinessCode)))
            AddMessage(texts, AppCopy.ForReadiness(new ReadinessItem(c, Severity.BlocksParking)));

        foreach (FirmwareHint h in Enum.GetValues(typeof(FirmwareHint)))
            AddMessage(texts, AppCopy.ForFirmwareHint(h));

        foreach (TrialVerdict v in Enum.GetValues(typeof(TrialVerdict)))
            AddMessage(texts, AppCopy.ForTrialVerdict(v, 15.0, 6.0));

        foreach (OperationKind op in Enum.GetValues(typeof(OperationKind)))
            foreach (OperationStep step in Enum.GetValues(typeof(OperationStep)))
                texts.Add(AppCopy.ForOperationStep(op, step));

        foreach (var text in texts)
        {
            Assert.IsFalse(ForbiddenWords.IsMatch(text), $"Forbidden word found in user-facing copy: {text}");
        }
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
