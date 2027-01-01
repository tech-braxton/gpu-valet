using System;
using System.Globalization;
using GpuValet.Contracts;

namespace GpuValet.App.ViewModels;

/// <summary>How often the GPU woke up per hour, normally and parked, side by side. Says what was counted, and promises nothing.</summary>
public sealed class WakeComparison
{
    /// <summary>With less, a single wake would decide.</summary>
    public const double MinSeconds = 30 * 60;

    private WakeComparison(WakeTotals normal, WakeTotals parked)
    {
        double n = PerHour(normal), p = PerHour(parked), most = Math.Max(Math.Max(n, p), 0.1);
        (NormalText, ParkedText) = (Rate(n), Rate(p));
        (NormalShare, ParkedShare) = (n / most, p / most);
        // A few wakes more or less are chance. Twice the spread of a count is about what two counts of the same differ by at most.
        var spread = 2 * Math.Sqrt(Math.Max(1, normal.Count) / Square(normal) + Math.Max(1, parked.Count) / Square(parked));
        Summary = Math.Abs(n - p) <= spread ? "No clear difference so far in how often your GPU woke up."
            : n > p ? "Your GPU woke up less often while parked." : "Your GPU woke up more often while parked.";
    }

    /// <summary>Null until both states were watched for long enough.</summary>
    public static WakeComparison? From(WakeReport? r) =>
        r == null || r.Normal.SecondsWatched < MinSeconds || r.Parked.SecondsWatched < MinSeconds ? null : new WakeComparison(r.Normal, r.Parked);

    public string NormalText { get; }
    public string ParkedText { get; }
    /// <summary>Of the larger one: 0 to 1.</summary>
    public double NormalShare { get; }
    public double ParkedShare { get; }
    public string Summary { get; }

    private static double Square(WakeTotals t) => Math.Pow(t.SecondsWatched / 3600, 2);
    public static double PerHour(WakeTotals t) => t.Count / (t.SecondsWatched / 3600);
    public static string Rate(double perHour) => string.Format(CultureInfo.InvariantCulture, "{0:0.0} per hour", perHour);
}
