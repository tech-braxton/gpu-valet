using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using GpuValet.Contracts;

namespace GpuValet.App.SystemIntegration;

public sealed class CompatibilityReport
{
    public CompatibilityReport(string title, string body, string url)
    {
        Title = title;
        Body = body;
        Url = url;
    }

    public string Title { get; }
    public string Body { get; }
    public string Url { get; }
}

/// <summary>
/// Builds a privacy-safe GitHub issue preview and pre-filled browser link (always below 6000 characters).
/// Contains no user names, computer names, serial numbers, network details, or full device IDs.
/// </summary>
public static class CompatibilityReportBuilder
{
    public const string NewIssueBaseUrl = "https://github.com/tech-braxton/gpu-valet/issues/new";
    public const int MaxUrlLength = 5999;

    public static CompatibilityReport Build(Status? status, Readiness? readiness, string appVersion)
    {
        var gpu = string.IsNullOrWhiteSpace(status?.GpuName) ? "Unknown NVIDIA GPU" : status!.GpuName!.Trim();
        var verdictText = status?.Verdict switch
        {
            TrialVerdict.Works => "Works",
            TrialVerdict.DoesNotWork => "Does not work",
            TrialVerdict.Unclear => "Unclear",
            TrialVerdict.NoAnswer => "No answer",
            _ => "Not run",
        };

        var title = $"Compatibility report: {gpu} ({verdictText})";
        var sb = new StringBuilder();
        sb.AppendLine("## Laptop and GPU");
        sb.AppendLine("- Laptop model (please fill in): ");
        sb.AppendLine("- BIOS version (optional): ");
        sb.AppendLine($"- GPU: {gpu}");
        sb.AppendLine();
        sb.AppendLine("## Trial result");
        sb.AppendLine($"- Verdict: {verdictText}");

        if (status?.TrialNormalWatts != null)
        {
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- Normal battery draw: {0:0.0} W", status.TrialNormalWatts.Value));
        }

        if (status?.TrialParkedWatts != null)
        {
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- Parked battery draw: {0:0.0} W", status.TrialParkedWatts.Value));
        }

        if (readiness != null)
        {
            sb.AppendLine($"- Firmware pre-check: {readiness.Firmware}");
            if (readiness.Items.Count > 0)
            {
                var codes = string.Join(", ", readiness.Items.Select(i => i.Code.ToString()).Distinct());
                sb.AppendLine($"- Readiness notes: {codes}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Software");
        sb.AppendLine($"- App version: {(string.IsNullOrWhiteSpace(appVersion) ? "unknown" : appVersion)}");
        sb.AppendLine($"- Service version: {(string.IsNullOrWhiteSpace(status?.ServiceVersion) ? "unavailable" : status!.ServiceVersion)}");
        if (status != null)
        {
            sb.AppendLine($"- Signing route: {status.Signing}");
        }
        sb.AppendLine();
        sb.AppendLine("## Notes");
        sb.AppendLine("Add anything else you noticed during the trial or daily use.");

        var body = sb.ToString().TrimEnd();
        var url = BuildBoundedUrl(title, ref body);
        return new CompatibilityReport(title, body, url);
    }

    private static string BuildBoundedUrl(string title, ref string body)
    {
        var encodedTitle = Uri.EscapeDataString(title);
        var encodedBody = Uri.EscapeDataString(body);
        var url = $"{NewIssueBaseUrl}?title={encodedTitle}&body={encodedBody}";

        if (url.Length <= MaxUrlLength)
        {
            return url;
        }

        // Trim the body safely until the encoded URL fits strictly below MaxUrlLength.
        const string suffix = "\n\n(Trimmed to fit link length.)";
        var targetChars = Math.Max(0, body.Length - 128);
        while (url.Length > MaxUrlLength && targetChars > 0)
        {
            var trimmed = body.Substring(0, Math.Min(targetChars, body.Length)) + suffix;
            encodedBody = Uri.EscapeDataString(trimmed);
            url = $"{NewIssueBaseUrl}?title={encodedTitle}&body={encodedBody}";
            if (url.Length <= MaxUrlLength)
            {
                body = trimmed;
                return url;
            }
            targetChars = Math.Max(0, targetChars - 128);
        }

        body = string.Empty;
        return $"{NewIssueBaseUrl}?title={encodedTitle}";
    }
}
