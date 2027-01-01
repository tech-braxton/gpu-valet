using System;
using System.Globalization;
using GpuValet.Contracts;

namespace GpuValet.App.ViewModels;

/// <summary>The two battery readings of this laptop's trial, side by side. Says what was measured, and promises nothing.</summary>
public sealed class TrialSaving
{
    private TrialSaving(double normal, double parked)
    {
        // As shown, so that the difference fits the numbers beside it.
        var (n, p) = (Math.Round(normal, 1), Math.Round(parked, 1));
        var most = Math.Max(n, p);
        (NormalText, ParkedText) = (Watts(n), Watts(p));
        (NormalShare, ParkedShare) = (n / most, p / most);
        var saved = Math.Round(n - p, 1);
        Summary = saved switch
        {
            >= 0.5 => $"Parking used {Watts(saved)} less in this laptop's trial.",
            <= -0.5 => $"Parking used {Watts(-saved)} more in this laptop's trial.",
            _ => "Parking made no clear difference in this laptop's trial.",
        };
    }

    /// <summary>Null if the trial did not measure both.</summary>
    public static TrialSaving? From(double? normalWatts, double? parkedWatts) =>
        normalWatts is >= 0.1 and < 1000 && parkedWatts is >= 0.1 and < 1000 ? new TrialSaving(normalWatts.Value, parkedWatts.Value) : null;

    public static TrialSaving? From(Status? status) => status == null ? null : From(status.TrialNormalWatts, status.TrialParkedWatts);

    public string NormalText { get; }
    public string ParkedText { get; }
    /// <summary>Of the larger one: 0 to 1.</summary>
    public double NormalShare { get; }
    public double ParkedShare { get; }
    public string Summary { get; }

    private static string Watts(double value) => string.Format(CultureInfo.InvariantCulture, "{0:0.0} W", value);
}
