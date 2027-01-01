using System.Collections.Generic;
using System.Globalization;
using GpuValet.Contracts;

namespace GpuValet.App.ViewModels;

public sealed class DetailLine
{
    public DetailLine(string label, string value) => (Label, Value) = (label, value);
    public string Label { get; }
    public string Value { get; }
}

/// <summary>What people who know GPUs want to see, in the terms of the service. Everybody else never has to open it.</summary>
public static class StatusDetails
{
    public static IReadOnlyList<DetailLine> From(Status? status, Readiness? readiness)
    {
        var lines = new List<DetailLine>();
        if (status == null) return lines;
        void Add(string label, string value) => lines.Add(new DetailLine(label, value));

        Add("Service state", status.State == ServiceState.Parked ? $"{status.State}, {status.Parked}" : status.State.ToString());
        if (status.State == ServiceState.Parked)
        {
            Add("GPU and its slot", status.Parked switch
            {
                ParkedDetail.Off => "Windows reports both asleep",
                ParkedDetail.TurningOff => "Not reported asleep yet",
                _ => "Windows does not say",
            });
        }
        if (status.State != ServiceState.Normal) Add("Original NVIDIA driver", status.OriginalDriverMissing ? "Missing from this PC" : "Not reported missing");
        if (status.LastOperation != OperationKind.None)
        {
            var when = status.LastFinished == null ? "" : $", {status.LastFinished.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}";
            var why = status.LastRefusal == Refusal.None ? "" : $" ({status.LastRefusal})";
            Add("Last action", $"{status.LastOperation}: {status.LastOutcome}{why}{when}");
        }
        Add("Trial", (status.TrialPassed ? "Passed on this GPU and BIOS version" : "Not passed on this GPU and BIOS version") + (status.Verdict == TrialVerdict.None ? "" : $", last result {status.Verdict}"));
        foreach (var check in TrialCheck.From(status.TrialTurnedOff, status.TrialAsked, status.TrialWoke)) Add("Trial found", check.Text);
        if (readiness != null) Add("Firmware pre-check", readiness.Firmware switch
        {
            FirmwareHint.LooksSupported => "Looks supported",
            FirmwareHint.LooksUnsupported => "Looks unsupported",
            _ => "Unknown",
        });
        Add("Driver signing", status.Signing switch
        {
            SigningRoute.PublicCertificate => "Public certificate",
            SigningRoute.LocalCertificate => "Certificate made on this PC",
            _ => status.Signing.ToString(),
        });
        Add("Service version", status.ServiceVersion);
        Add("From a terminal", "valetctl.exe status, check, park, back, recover");
        return lines;
    }
}
