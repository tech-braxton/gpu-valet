using System;
using System.Collections.Generic;
using System.Globalization;
using GpuValet.Contracts;

namespace GpuValet.App.Copy;

public enum StatusBadgeKind
{
    Normal,
    ParkedOff,
    TurningOff,
    Busy,
    Warning,
    Error,
    Disconnected,
}

public sealed class CopyMessage
{
    public CopyMessage(string title, string detail, string nextStep, StatusBadgeKind badge = StatusBadgeKind.Normal)
    {
        Title = title;
        Detail = detail;
        NextStep = nextStep;
        Badge = badge;
    }

    public string Title { get; }
    public string Detail { get; }
    public string NextStep { get; }
    public StatusBadgeKind Badge { get; }
}

/// <summary>
/// Plain-English copy for every contract state, refusal, readiness code, trial verdict, and firmware hint.
/// Uses "Park", "Bring back", and "parked". Avoids internal driver jargon.
/// </summary>
public static class AppCopy
{
    /// <summary>For people who see the app for the first time, before anything asks them to do something.</summary>
    public const string WhatParkingDoes =
        "Some apps keep waking your NVIDIA GPU, and that uses battery. Parking stops them from waking it, so it can stay off until you bring it back.";

    /// <summary>Near each button that switches the driver.</summary>
    public const string SaveWorkFirst = "Save your work first: each switch carries a small risk of a freeze.";

    public const string RestartQuestion =
        "Windows closes all apps and restarts. Save your work first.\n\nRestart Windows now?";

    public static CopyMessage ForState(
        ServiceState state,
        ParkedDetail parkedDetail,
        bool trialPassed,
        bool pausedForUpdate,
        bool updateFinished,
        bool originalDriverMissing = false)
    {
        switch (state)
        {
            case ServiceState.Normal:
                if (updateFinished)
                {
                    return new CopyMessage(
                        "Your NVIDIA GPU is active and the NVIDIA update finished.",
                        "A new NVIDIA driver is installed and working.",
                        "Select Park GPU to park it again, or leave it active.",
                        StatusBadgeKind.Normal);
                }
                if (pausedForUpdate)
                {
                    return new CopyMessage(
                        "GPU Valet is paused while you update your NVIDIA driver.",
                        "Your NVIDIA GPU is active so the installer can finish normally.",
                        "Install your NVIDIA update. GPU Valet will offer to park again once it finishes.",
                        StatusBadgeKind.Warning);
                }
                if (!trialPassed)
                {
                    return new CopyMessage(
                        "Your NVIDIA GPU is active.",
                        WhatParkingDoes,
                        "Start with the 8-minute trial on battery. It shows whether parking works on this laptop.",
                        StatusBadgeKind.Normal);
                }
                return new CopyMessage(
                    "Your NVIDIA GPU is active.",
                    "Apps and games can use the NVIDIA GPU normally.",
                    "Select Park GPU when you want to park it on battery.",
                    StatusBadgeKind.Normal);

            case ServiceState.Trial:
                return new CopyMessage(
                    "The 8-minute trial is running.",
                    "GPU Valet is testing battery use and will always bring the GPU back when finished.",
                    "Leave the laptop on battery and avoid opening heavy apps until the trial finishes.",
                    StatusBadgeKind.Busy);

            case ServiceState.Parking:
                return new CopyMessage(
                    "Parking your NVIDIA GPU.",
                    "GPU Valet is switching the NVIDIA card to its parked state.",
                    "Wait a moment for the switch to finish.",
                    StatusBadgeKind.Busy);

            case ServiceState.Parked:
                if (originalDriverMissing)
                {
                    return new CopyMessage(
                        "Your NVIDIA GPU is parked, but the original NVIDIA driver is missing from this PC.",
                        "Windows no longer has the original NVIDIA driver package stored, so Bring back alone may not be enough.",
                        "Download and install the NVIDIA driver again from NVIDIA or your laptop maker, then use Bring back GPU.",
                        StatusBadgeKind.Error);
                }
                return parkedDetail switch
                {
                    ParkedDetail.Off => new CopyMessage(
                        "Your NVIDIA GPU is parked and off.",
                        "Windows confirms that the GPU is asleep.",
                        "Select Bring back GPU when you want to use it again.",
                        StatusBadgeKind.ParkedOff),
                    ParkedDetail.TurningOff => new CopyMessage(
                        "Your NVIDIA GPU is parked and turning off.",
                        "Windows has not confirmed yet that the GPU is asleep.",
                        "Wait a few moments for it to finish turning off, or select Bring back GPU.",
                        StatusBadgeKind.TurningOff),
                    _ => new CopyMessage(
                        "Your NVIDIA GPU is parked, but its power state is unknown.",
                        "Windows did not say whether the GPU is asleep.",
                        "Check battery draw below, or select Bring back GPU if anything looks wrong.",
                        StatusBadgeKind.Warning),
                };

            case ServiceState.Replaced:
                if (originalDriverMissing)
                {
                    return new CopyMessage(
                        "The parked driver was replaced, and the original NVIDIA driver is missing from this PC.",
                        "Windows no longer has the original NVIDIA driver package stored, so Bring back alone may not be enough and your GPU may be using power.",
                        "Install the driver again from NVIDIA or your laptop maker, then select Bring back GPU or Park GPU again.",
                        StatusBadgeKind.Error);
                }
                return new CopyMessage(
                    "Something replaced the parked driver, so your GPU may be using power.",
                    "This usually happens after Windows or an NVIDIA installer updates the driver.",
                    "Select Park GPU again to re-park it, or Bring back GPU to return to normal.",
                    StatusBadgeKind.Warning);

            case ServiceState.RestartNeeded or ServiceState.NeedsAttention when originalDriverMissing:
                return new CopyMessage(
                    "Your GPU could not come back, because the original NVIDIA driver is missing from this PC.",
                    "Windows no longer has the original NVIDIA driver package stored, so a restart alone is not enough.",
                    state == ServiceState.RestartNeeded
                        ? "Install the driver again from NVIDIA or your laptop maker, then choose Restart in the Start menu."
                        : "Install the driver again from NVIDIA or your laptop maker, then select Bring back GPU.",
                    StatusBadgeKind.Error);

            case ServiceState.BringingBack:
                return new CopyMessage(
                    "Bringing your NVIDIA GPU back.",
                    "GPU Valet is restoring the original NVIDIA driver.",
                    "Wait a moment for your GPU to return.",
                    StatusBadgeKind.Busy);

            case ServiceState.RestartNeeded:
                return new CopyMessage(
                    "Restart Windows before using GPU Valet again.",
                    "A previous step did not finish in time or Windows has a pending restart. Choose Restart, not Shut down: with Fast Startup, a shutdown is not enough.",
                    "Save your work and choose Restart in the Start menu. GPU Valet will recover automatically.",
                    StatusBadgeKind.Error);

            case ServiceState.NeedsAttention:
                return new CopyMessage(
                    "Your NVIDIA GPU needs attention.",
                    "GPU Valet could not confirm that the original driver came back.",
                    "Select Bring back GPU, or open Help for step-by-step recovery instructions.",
                    StatusBadgeKind.Error);

            default:
                return new CopyMessage(
                    "Status is unavailable.",
                    "The service returned a state this app does not recognize.",
                    "Open Help or restart GPU Valet.",
                    StatusBadgeKind.Warning);
        }
    }

    public static CopyMessage ForCommandTimeout(string actionName) => new(
        $"{actionName} took too long to answer.",
        "The GPU Valet service is still connected, but the request did not finish within the time limit.",
        "Wait a moment and try again. If this keeps happening, check Diagnostics in Help.",
        StatusBadgeKind.Warning);

    /// <param name="late">It has lasted so long that waiting is no longer good advice.</param>
    public static CopyMessage ForDisconnected(bool connecting, bool late = false)
    {
        if (late)
        {
            return new CopyMessage(
                "GPU Valet cannot reach its background service.",
                "So it cannot tell whether your GPU is on, parked or off. It keeps trying.",
                "Open the recovery steps. They work without the service.",
                StatusBadgeKind.Disconnected);
        }
        return connecting
            ? new CopyMessage(
                "Connecting to the GPU Valet service.",
                "Until it answers, GPU Valet cannot tell whether your GPU is on, parked or off.",
                "This usually takes a few seconds.",
                StatusBadgeKind.Disconnected)
            : new CopyMessage(
                "Lost connection to the GPU Valet service.",
                "The service may be restarting. Until it is back, GPU Valet cannot tell whether your GPU is on, parked or off.",
                "GPU Valet reconnects by itself, usually within seconds.",
                StatusBadgeKind.Disconnected);
    }

    public static CopyMessage ForRefusal(Refusal refusal) => refusal switch
    {
        Refusal.None => new CopyMessage(string.Empty, string.Empty, string.Empty),
        Refusal.BadRequest => new CopyMessage(
            "The service did not accept that request.",
            "The message sent to the service was not recognized.",
            "Close and reopen GPU Valet. If it keeps happening, reinstall the latest version.",
            StatusBadgeKind.Error),
        Refusal.UnsupportedVersion => new CopyMessage(
            "The app and service versions do not match.",
            "GPU Valet was updated partially or an older window is still open.",
            "Close GPU Valet and open the installed version, or run the installer again.",
            StatusBadgeKind.Error),
        Refusal.NotReady => new CopyMessage(
            "Your laptop is not ready right now.",
            "One or more checks are blocking this action.",
            "Fix what is listed below as in the way, then try again.",
            StatusBadgeKind.Warning),
        Refusal.TrialNeeded => new CopyMessage(
            "Run the trial before parking.",
            "GPU Valet only parks after a trial has passed on this laptop. A BIOS update or another GPU needs a new one.",
            "Set up the trial. It takes about 8 minutes on battery.",
            StatusBadgeKind.Warning),
        Refusal.ConsentNeeded => new CopyMessage(
            "Please review and accept the current consent notice.",
            "The consent terms changed since they were last accepted.",
            "Open the trial screen, read every point, and tick the consent box before starting.",
            StatusBadgeKind.Warning),
        Refusal.GpuInUse => new CopyMessage(
            "Apps are still using the NVIDIA GPU.",
            "GPU Valet cannot park the GPU while programs are using it.",
            "Close the ones you choose under Apps using GPU, then try again.",
            StatusBadgeKind.Warning),
        Refusal.DisplayAttached => new CopyMessage(
            "A display is connected to the NVIDIA GPU.",
            "Parking the GPU would turn off that screen.",
            "Unplug the external display or switch it to another port, then try again.",
            StatusBadgeKind.Warning),
        Refusal.Busy => new CopyMessage(
            "Another GPU switch is already running.",
            "GPU Valet or BladeEco is busy with an operation right now.",
            "Wait until that is done, then try again.",
            StatusBadgeKind.Busy),
        Refusal.RestartNeeded => new CopyMessage(
            "Windows needs a restart first.",
            "GPU Valet cannot switch drivers until Windows restarts. Choose Restart, not Shut down: with Fast Startup, a shutdown is not enough.",
            "Save your work and choose Restart in the Start menu, then try again.",
            StatusBadgeKind.Error),
        Refusal.OtherAppActive => new CopyMessage(
            "BladeEco currently has the GPU turned off.",
            "GPU Valet will not change the GPU while another tool controls it.",
            "Bring the GPU back in BladeEco first, then try again here.",
            StatusBadgeKind.Warning),
        Refusal.SignatureProblem => new CopyMessage(
            "GPU Valet's driver files did not pass the safety check.",
            "GPU Valet stopped to protect your PC, because its own driver files did not pass the safety check.",
            "Reinstall GPU Valet from an official release, or check Diagnostics in Help.",
            StatusBadgeKind.Error),
        Refusal.NothingToDo => new CopyMessage(
            "Nothing needed to change.",
            "Your GPU is already in the requested state.",
            "No action is required.",
            StatusBadgeKind.Normal),
        Refusal.Failed => new CopyMessage(
            "That action did not finish.",
            "The service could not complete the request. Check the current GPU state shown above.",
            "Review the current status or Diagnostics in Help before trying again.",
            StatusBadgeKind.Error),
        _ => new CopyMessage(
            "The service refused that request.",
            "An unexpected refusal code was returned.",
            "Check Diagnostics in Help for details.",
            StatusBadgeKind.Error),
    };

    public static CopyMessage ForReadiness(ReadinessItem item)
    {
        var subject = string.IsNullOrWhiteSpace(item.Subject) ? null : item.Subject!.Trim();
        var badge = item.Severity == Severity.Notice ? StatusBadgeKind.Normal : StatusBadgeKind.Warning;

        return item.Code switch
        {
            ReadinessCode.UnsupportedWindows => new CopyMessage(
                "Windows 11 (64-bit) is required.",
                "This PC is running a Windows version that GPU Valet does not support.",
                "GPU Valet can only park GPUs on Windows 11 x64.",
                StatusBadgeKind.Error),
            ReadinessCode.NotLaptop => new CopyMessage(
                "This PC does not look like a laptop.",
                "GPU Valet is built only for laptops, where another graphics chip runs the screen.",
                "Do not park the GPU on a desktop PC.",
                StatusBadgeKind.Error),
            ReadinessCode.NoNvidiaGpu => new CopyMessage(
                "No NVIDIA GPU was found.",
                "GPU Valet only works with laptops that have an NVIDIA GPU.",
                "Check Device Manager if your laptop has an NVIDIA GPU that is disabled.",
                StatusBadgeKind.Error),
            ReadinessCode.SeveralNvidiaGpus => new CopyMessage(
                "More than one NVIDIA GPU is connected.",
                "GPU Valet only supports laptops with exactly one NVIDIA GPU.",
                "Disconnect any external NVIDIA GPU and check again.",
                StatusBadgeKind.Error),
            ReadinessCode.NotNvidiaDriver => new CopyMessage(
                "The NVIDIA GPU is not using NVIDIA's driver.",
                subject != null ? $"Current driver: {subject}." : "Another driver is currently loaded on the GPU.",
                "Install or restore the official NVIDIA driver before parking.",
                badge),
            ReadinessCode.DeviceNotWorking => new CopyMessage(
                subject != null ? $"A device on the NVIDIA card has a problem ({subject})." : "A device on the NVIDIA card has a problem.",
                "Windows reports that the device is disabled or showing an error.",
                "Re-enable or repair the device in Device Manager, or restart Windows.",
                badge),
            ReadinessCode.OriginalPackageMissing => new CopyMessage(
                "The original NVIDIA driver package is missing from Windows.",
                "Without it there is no safe way back, so GPU Valet will not park.",
                "Reinstall the NVIDIA driver, then check readiness again.",
                StatusBadgeKind.Error),
            ReadinessCode.SmartAppControlOn => new CopyMessage(
                "Windows Smart App Control would block the parked driver.",
                "Smart App Control only lets drivers through that it knows. No version of GPU Valet works with it yet.",
                "Do not turn off Smart App Control for this. Wait for a version that supports it.",
                StatusBadgeKind.Error),
            ReadinessCode.DisplayOnGpu => new CopyMessage(
                subject != null ? $"A display is running on the NVIDIA GPU ({subject})." : "A display is running on the NVIDIA GPU.",
                "Parking the GPU would turn off that screen.",
                "Unplug that monitor or move it to a port wired to your integrated graphics.",
                badge),
            ReadinessCode.OtherAppActive => new CopyMessage(
                "BladeEco has the GPU turned off.",
                "Both apps cannot control the GPU at the same time.",
                "Bring the GPU back in BladeEco first.",
                badge),
            ReadinessCode.RestartPending => item.Severity == Severity.Notice
                ? new CopyMessage(
                    subject != null
                        ? $"Windows suggests a restart ({subject})."
                        : "Windows suggests a restart.",
                    "The right driver is running, so you can go on with parking or the trial.",
                    "Choose Restart in the Start menu when it is convenient to clear this notice.",
                    StatusBadgeKind.Normal)
                : new CopyMessage(
                    "Windows has a restart pending.",
                    "Driver switches are paused until Windows restarts. Choose Restart, not Shut down: with Fast Startup, a shutdown is not enough.",
                    "Save your work and choose Restart in the Start menu.",
                    badge),
            ReadinessCode.JustStarted => new CopyMessage(
                "Windows just started.",
                "In the first few minutes after startup, Windows keeps the GPU awake longer than normal.",
                "Wait a few minutes, then refresh the check.",
                badge),
            ReadinessCode.OnCharger => new CopyMessage(
                "The laptop is plugged in.",
                "The trial needs to measure battery power draw while unplugged.",
                "Unplug the charger, then refresh the check.",
                badge),
            ReadinessCode.BatteryLow => new CopyMessage(
                "Battery charge is too low for the trial.",
                "The trial needs enough charge to run safely for about 8 minutes.",
                "Charge the battery to at least 40%, unplug, and try again.",
                badge),
            ReadinessCode.BatteryUnreadable => new CopyMessage(
                "Battery power draw could not be read.",
                "Windows is not reporting live battery watts right now, so the trial cannot compare power use.",
                "Make sure you are on battery and try refreshing in a moment.",
                badge),
            ReadinessCode.AppsUsingGpu => new CopyMessage(
                subject != null ? $"Apps are using the NVIDIA GPU ({subject})." : "Apps are using the NVIDIA GPU.",
                "Close programs that are using the GPU before parking or starting the trial.",
                "Open Apps using GPU to review and close them.",
                badge),
            ReadinessCode.GpuUsersUnknown => new CopyMessage(
                "GPU Valet could not check which apps use the NVIDIA GPU.",
                "The NVIDIA driver did not answer, so an app may still be using the GPU.",
                "Check again in a moment. If it stays like this, restart Windows.",
                badge),
            ReadinessCode.TaskManagerOpen => new CopyMessage(
                "Task Manager is open.",
                "It can crash when the NVIDIA GPU disappears, and reading the GPU's activity can spoil the trial.",
                "Close Task Manager, then refresh the check.",
                badge),
            ReadinessCode.UsbControllerOnGpu => new CopyMessage(
                "Your NVIDIA card includes a USB-C controller.",
                "Anything plugged into that USB-C port will disconnect while the GPU is parked.",
                "Unplug storage drives or accessories on that port before parking.",
                StatusBadgeKind.Normal),
            ReadinessCode.DriverFilesChanged => new CopyMessage(
                "GPU Valet's driver files changed on disk.",
                "They are not the files that belong to this version.",
                "Reinstall GPU Valet from a verified download.",
                StatusBadgeKind.Error),
            ReadinessCode.TrialNeeded => new CopyMessage(
                "The 8-minute trial has not passed yet.",
                "GPU Valet only parks after a trial has passed on this laptop. A BIOS update or another GPU needs a new one.",
                "Run the trial on battery to test whether parking works on this laptop.",
                badge),
            _ => new CopyMessage(
                "Readiness notice.",
                "The service reported an item that needs review.",
                "Refresh readiness or inspect Diagnostics in Help.",
                badge),
        };
    }

    public static CopyMessage ForFirmwareHint(FirmwareHint hint) => hint switch
    {
        FirmwareHint.LooksSupported => new CopyMessage(
            "Firmware pre-check: Looks supported",
            "This laptop's firmware information looks compatible with parking.",
            "This is advice only. The 8-minute trial decides.",
            StatusBadgeKind.ParkedOff),
        FirmwareHint.LooksUnsupported => new CopyMessage(
            "Firmware pre-check: Looks unsupported",
            "This laptop's firmware information suggests that the GPU may not turn off.",
            "This is advice only. You can still run the 8-minute trial to find out.",
            StatusBadgeKind.Warning),
        _ => new CopyMessage(
            "Firmware pre-check: Unknown",
            "Windows did not give enough firmware detail to guess ahead of time.",
            "This is advice only. The 8-minute trial decides.",
            StatusBadgeKind.Normal),
    };

    public static string ForOperationStep(OperationKind operation, OperationStep step)
    {
        var prefix = operation switch
        {
            OperationKind.Trial => "Trial: ",
            OperationKind.Park => "Parking: ",
            OperationKind.BringBack => "Bringing back: ",
            OperationKind.PauseForUpdate => "Pausing for update: ",
            OperationKind.Recovery => "Recovery: ",
            _ => string.Empty,
        };

        var detail = step switch
        {
            OperationStep.Checking => "Checking device state",
            OperationStep.MeasuringNormal => "Measuring normal battery use",
            OperationStep.WakingGpu => "Waking the GPU before switching",
            OperationStep.Preparing => "Preparing driver package",
            OperationStep.SwappingDriver => "Switching to the parked driver",
            OperationStep.WaitingForPowerOff => "Waiting for the GPU to turn off",
            OperationStep.MeasuringParked => "Measuring parked battery use",
            OperationStep.RestoringDriver => "Restoring the NVIDIA driver",
            OperationStep.Confirming => "Confirming the driver state",
            _ => "Working",
        };

        return prefix + detail;
    }

    public static string FormatSecondsLeft(int? secondsLeft)
    {
        if (secondsLeft == null || secondsLeft.Value <= 0) return string.Empty;
        var s = secondsLeft.Value;
        if (s < 60) return $"About {s} seconds left";
        var mins = s / 60;
        var rem = s % 60;
        if (rem == 0) return mins == 1 ? "About 1 minute left" : $"About {mins} minutes left";
        return $"About {mins} min {rem} s left";
    }

    public static CopyMessage ForTrialVerdict(
        TrialVerdict verdict,
        double? normalWatts,
        double? parkedWatts,
        ServiceState currentState = ServiceState.Normal)
    {
        var wattsNote = FormatTrialReadings(normalWatts, parkedWatts);
        var returnNote = currentState switch
        {
            ServiceState.Normal => "Your GPU is back to normal.",
            ServiceState.RestartNeeded => "Windows needs a restart before your GPU can finish returning to normal. Choose Restart, not Shut down.",
            ServiceState.NeedsAttention => "Your GPU has not returned to normal yet. Select Bring back GPU or open Help for recovery steps.",
            _ => "Check the Overview screen for your GPU's current state.",
        };

        var nextAfterFinish = currentState switch
        {
            ServiceState.RestartNeeded => "Save your work and choose Restart in the Start menu.",
            ServiceState.NeedsAttention => "Select Bring back GPU on the Overview screen, or open Help for recovery steps.",
            _ => null,
        };

        return verdict switch
        {
            TrialVerdict.Works => new CopyMessage(
                "The trial passed: parking works on this laptop.",
                currentState == ServiceState.Normal
                    ? $"Your GPU powered down cleanly and came back normally.{wattsNote} Actual battery life depends on what you run."
                    : $"Your GPU powered down during the trial.{wattsNote} {returnNote}",
                nextAfterFinish ?? "You can now use Park GPU whenever you want on battery.",
                currentState == ServiceState.Normal ? StatusBadgeKind.ParkedOff : StatusBadgeKind.Warning),
            TrialVerdict.DoesNotWork => new CopyMessage(
                "Parking did not save power on this laptop.",
                $"{returnNote}{wattsNote} The GPU did not turn off, or the laptop used as much power as before.",
                nextAfterFinish ?? "Parking remains turned off. You can share a compatibility report in Help to document this laptop.",
                StatusBadgeKind.Warning),
            TrialVerdict.Unclear => new CopyMessage(
                "The trial result was unclear.",
                $"{returnNote}{wattsNote} Battery draw changed too much during the test, or the GPU woke up partway through.",
                nextAfterFinish ?? "Close background apps, stay on battery, and try the trial again when the laptop is idle.",
                StatusBadgeKind.Warning),
            TrialVerdict.NoAnswer => new CopyMessage(
                "The trial stopped before it could finish measuring.",
                returnNote,
                nextAfterFinish ?? "You can run the trial again whenever you are ready.",
                currentState == ServiceState.Normal ? StatusBadgeKind.Normal : StatusBadgeKind.Warning),
            _ => new CopyMessage(
                "No trial result yet.",
                "Run the 8-minute trial on battery to check whether parking works on this laptop.",
                "Set up the trial to begin.",
                StatusBadgeKind.Normal),
        };
    }

    public static CopyMessage? ForLastOutcome(OperationKind lastOp, Outcome outcome, Refusal lastRefusal)
    {
        if (outcome == Outcome.None || outcome == Outcome.Succeeded) return null;

        if (lastRefusal != Refusal.None)
        {
            return ForRefusal(lastRefusal);
        }

        var opName = lastOp switch
        {
            OperationKind.Trial => "The trial",
            OperationKind.Park => "Parking",
            OperationKind.BringBack => "Bringing back the GPU",
            OperationKind.PauseForUpdate => "Pausing for an update",
            OperationKind.Recovery => "Recovery",
            _ => "The last action",
        };

        return outcome switch
        {
            Outcome.Cancelled => new CopyMessage(
                $"{opName} was cancelled.",
                "Your GPU was returned to normal.",
                "You can start again when ready.",
                StatusBadgeKind.Normal),
            Outcome.RestartNeeded => new CopyMessage(
                $"{opName} needs a Windows restart.",
                "A driver step took too long and was stopped safely. Choose Restart, not Shut down: with Fast Startup, a shutdown is not enough.",
                "Save your work and choose Restart in the Start menu.",
                StatusBadgeKind.Error),
            Outcome.Interrupted => new CopyMessage(
                $"{opName} was interrupted.",
                "The service or Windows stopped partway through.",
                "Check the current status above. GPU Valet recovers automatically when needed.",
                StatusBadgeKind.Warning),
            Outcome.Failed => new CopyMessage(
                $"{opName} failed.",
                "The service could not complete the operation.",
                "Check Diagnostics in Help or try again after closing apps that use the GPU.",
                StatusBadgeKind.Error),
            _ => null,
        };
    }

    public static CopyMessage ForOriginalDriverMissing() => new(
        "The original NVIDIA driver is no longer on this PC.",
        "Windows removed or replaced the stored NVIDIA driver package while the GPU was parked. Bring back may not be enough by itself.",
        "Install the driver again from NVIDIA or your laptop maker before or after selecting Bring back GPU.",
        StatusBadgeKind.Error);

    /// <summary>Windows cuts off a notification's title after 63 characters, and its text after 255.</summary>
    public const int MaxNotificationTitle = 63, MaxNotificationText = 255;

    /// <summary>For a Windows notification, when nobody may be looking at the window. Null if the state is nothing to call the user for.</summary>
    public static CopyMessage? ForNotification(ServiceState state, bool originalDriverMissing)
    {
        const string openForNextStep = "Open GPU Valet to see what to do next.";
        return state switch
        {
            ServiceState.Replaced => new CopyMessage(
                "Your NVIDIA GPU is no longer parked",
                "Something, usually a driver update, replaced the parked driver. Your GPU may be using power.",
                originalDriverMissing ? openForNextStep : "Open GPU Valet to park it again or bring it back.",
                StatusBadgeKind.Warning),
            ServiceState.RestartNeeded or ServiceState.NeedsAttention when originalDriverMissing => new CopyMessage(
                "Your NVIDIA GPU could not come back",
                "The original NVIDIA driver is missing from this PC.",
                openForNextStep,
                StatusBadgeKind.Error),
            ServiceState.RestartNeeded => new CopyMessage(
                "Windows needs a restart",
                "GPU Valet cannot go on until then.",
                "Save your work and choose Restart in the Start menu, not Shut down.",
                StatusBadgeKind.Error),
            ServiceState.NeedsAttention => new CopyMessage(
                "Your NVIDIA GPU needs attention",
                "GPU Valet could not confirm that the original driver came back.",
                openForNextStep,
                StatusBadgeKind.Error),
            _ => null,
        };
    }

    public static CopyMessage ForTrialNotification(CopyMessage verdict) =>
        new("The trial has finished", verdict.Title, verdict.NextStep, verdict.Badge);

    public static CopyMessage ForPageThatDidNotOpen(string reason, string instead) =>
        new("Windows could not open that page.", reason, instead, StatusBadgeKind.Warning);

    public static IReadOnlyList<string> ConsentPoints(SigningRoute route) => Consent.Points(route);

    public static string BadgeLabel(StatusBadgeKind badge, ServiceState state, ParkedDetail parkedDetail, bool connected)
    {
        if (!connected) return "Disconnected";
        return state switch
        {
            ServiceState.Normal => badge == StatusBadgeKind.Warning ? "Paused" : "Active",      // for an NVIDIA update
            ServiceState.Trial => "Trial running",
            ServiceState.Parking => "Parking",
            ServiceState.Parked => badge == StatusBadgeKind.Error
                ? "Parked (driver missing)"
                : parkedDetail switch
                {
                    ParkedDetail.Off => "Parked (off)",
                    ParkedDetail.TurningOff => "Parked (turning off)",
                    _ => "Parked (unknown)",
                },
            ServiceState.Replaced => badge == StatusBadgeKind.Error ? "Driver missing" : "Driver replaced",
            ServiceState.BringingBack => "Bringing back",
            ServiceState.RestartNeeded => "Restart needed",
            ServiceState.NeedsAttention => "Needs attention",
            _ => badge.ToString(),
        };
    }

    private static string FormatTrialReadings(double? normalWatts, double? parkedWatts)
    {
        // Two of them are compared beside the text, see TrialSaving.
        if (normalWatts == null == (parkedWatts == null)) return string.Empty;
        if (normalWatts != null)
        {
            return string.Format(CultureInfo.InvariantCulture, " Measured {0:0.0} W normally.", normalWatts.Value);
        }
        return string.Format(CultureInfo.InvariantCulture, " Measured {0:0.0} W while parked.", parkedWatts!.Value);
    }
}
