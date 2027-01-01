using System;
using System.Collections.Generic;
using GpuValet.App.Copy;
using GpuValet.Contracts;

namespace GpuValet.App.ViewModels;

public sealed class TrialCheck
{
    public TrialCheck(string text, bool passed) => (Text, Badge) = (text, passed ? StatusBadgeKind.ParkedOff : StatusBadgeKind.Warning);
    public string Text { get; }
    public StatusBadgeKind Badge { get; }

    /// <summary>What the trial found out, one line each. Empty after a trial of an older version, which did not check this.</summary>
    public static IReadOnlyList<TrialCheck> From(bool? turnedOff, int? asked, int? woke)
    {
        if (turnedOff == null) return Array.Empty<TrialCheck>();
        if (turnedOff == false) return new[] { new TrialCheck("The parked GPU did not turn off.", false) };
        var checks = new List<TrialCheck> { new("The parked GPU turned off.", true) };
        if (asked is > 0) checks.Add(woke is null or 0
            ? new TrialCheck($"It stayed off each of the {asked} times it was called directly.", true)
            : new TrialCheck($"It woke up {woke} of the {asked} times it was called directly.", false));
        else checks.Add(new TrialCheck("It did not stay off by itself.", false));
        return checks;
    }
}
