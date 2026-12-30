using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using GpuValet.Contracts;

namespace GpuValet.Core;

/// <summary>How long the trial measures. Only the machine-test build uses other values.</summary>
internal sealed class TrialTimes
{
    public double WaitForSleep = 45, Settle = 10, Sample = 120, Quiet = 200, Max = 330;
}

internal sealed class Reading
{
    /// <summary>Average.</summary>
    public double Watts;
    /// <summary>How much the two halves differ.</summary>
    public double Noise;
    public double Seconds;
    /// <summary>False: the slot never left full power. Null: Windows does not say. True does not prove that the power was cut.</summary>
    public bool? SlotSlept;
    /// <summary>How much of the time the slot slept, 0..1.</summary>
    public double SlotShare;
}

/// <summary>
/// Measures on battery. Its watts are of the moment, and some batteries report only once a minute. The energy that is left
/// is better, but one step can be 16 mWh, or 0.5 W over two minutes. So take the average
/// between two reports that are at least that far apart.
/// Best is a stretch in which nothing wakes the GPU. On a real laptop there may be none, so after a while take the quietest
/// one, and preferably one with even power use. The verdict looks at how much of that time the slot slept.
/// </summary>
internal sealed class Measurement
{
    private const int MaxStartsAfterSleep = 3, MinReports = 3;
    /// <summary>Watts. If the two halves differ by more, it keeps measuring for a calmer stretch while there is time.</summary>
    private const double Calm = 2;
    private readonly World _w;
    public Measurement(World world) => _w = world;

    /// <param name="waitForQuiet">False: something keeps the GPU awake anyway, so take the first stretch, unless it does fall asleep.</param>
    public Reading Run(string label, Card card, bool waitForQuiet, CancellationToken cancel)
    {
        double begin = _w.Clock.Seconds, before = begin, quietFrom = begin;
        double? last = null;
        var restarts = 0;
        var awake = !waitForQuiet;
        var wakes = new List<double>();
        var points = new List<(double Time, double Energy)>();
        var slot = new List<(double Time, int State)>();
        Reading? reading;

        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var now = _w.Clock.Seconds;
            if (now - before > Limits.SleptSeconds)      // rule 9
            {
                if (++restarts > MaxStartsAfterSleep) throw new Refused(Refusal.Failed, "The PC kept going to sleep during the measurement");
                (begin, quietFrom, last) = (now, now, null);
                points.Clear();
                slot.Clear();
                wakes.Clear();
            }
            before = now;
            var battery = _w.Pc.Battery() ?? throw new Refused(Refusal.NotReady, "The battery cannot be read");
            if (battery.OnCharger) throw new Refused(Refusal.NotReady, "The charger was plugged in during the measurement");
            var sleeps = _w.Devices.PowerState(card.Gpu.Id) == 3;
            if (!sleeps)
            {
                if (!awake) wakes.Add(now - begin);
                quietFrom = now;
            }
            awake = !sleeps;
            waitForQuiet |= sleeps;
            if (now - begin >= _w.Times.Settle)
            {
                slot.Add((now, _w.Devices.PowerState(card.SlotId)));
                if (last != null && battery.Energy != last) points.Add((now, battery.Energy));
            }
            last = battery.Energy;

            reading = Best(points, slot, quietFrom + _w.Times.Settle);
            if (reading == null && (!waitForQuiet || now - begin >= _w.Times.Quiet)) reading = Best(points, slot, begin);
            if (reading != null && (reading.Noise <= Calm || now - begin >= _w.Times.Max)) break;
            if (now - begin > _w.Times.Max) throw new Refused(Refusal.Failed, $"The battery did not report often enough: {points.Count} times in {now - begin:0} s");
            _w.Clock.Sleep(1);
        }

        var slotText = reading.SlotSlept == true ? $"asleep {reading.SlotShare:P0} of the time" : reading.SlotSlept == null ? "unknown" : "awake all the time";
        var wakeText = wakes.Count == 0 ? "" : $"; the GPU woke up {wakes.Count} times, after {string.Join(", ", wakes.Take(12).Select(t => t.ToString("0", CultureInfo.InvariantCulture)))} s";
        _w.Log.Write(FormattableString.Invariant(
            $"{label}: {reading.Watts:0.0} W on average over {reading.Seconds:0} s (the two halves differ by {reading.Noise:0.0} W, slot {slotText}{wakeText})"));
        return reading;
    }

    /// <summary>The best stretch between two battery reports: the slot slept most, and then power use was even. Null: none is long enough yet.</summary>
    private Reading? Best(List<(double Time, double Energy)> points, List<(double Time, int State)> slot, double from)
    {
        Reading? best = null;
        var bestRank = -1.0;
        for (var i = 0; i < points.Count; i++)
        {
            if (points[i].Time < from) continue;
            for (var j = i + MinReports - 1; j < points.Count; j++)
            {
                if (points[j].Time - points[i].Time < _w.Times.Sample) continue;
                var (first, middle, end) = (points[i], points[(i + j + 1) / 2], points[j]);
                var states = slot.Where(s => s.Time >= first.Time && s.Time <= end.Time).Select(s => s.State).ToList();
                var share = (double)states.Count(s => s > 0) / states.Count;
                var noise = Math.Abs(Average(first, middle) - Average(middle, end));
                // Tenths, so that a little more sleep does not outweigh a calm reading. From 90% on, the verdict sees no difference.
                var rank = Math.Min(9, Math.Floor(share * 10)) * 4 + (noise <= Calm ? 2 : 0) + share;
                if (rank <= bestRank) continue;
                bestRank = rank;
                best = new Reading
                {
                    Watts = Average(first, end), Noise = noise, Seconds = end.Time - first.Time,
                    SlotSlept = share > 0 ? true : states.Contains(0) ? false : null, SlotShare = share,
                };
            }
        }
        return best;
    }

    /// <summary>
    /// NVIDIA's own sleep is the best yardstick: with the power cut, a parked GPU cannot use more. On a laptop where
    /// something keeps the GPU awake it is measured as it is, and parking has to save clearly.
    /// </summary>
    public Reading Normal(Card card, CancellationToken cancel)
    {
        var sleeps = false;
        for (var i = 0; i < _w.Times.WaitForSleep && !sleeps; i++)
        {
            cancel.ThrowIfCancellationRequested();
            sleeps = _w.Devices.PowerState(card.Gpu.Id) == 3;
            if (!sleeps) _w.Clock.Sleep(1);
        }
        return Run(sleeps ? "Normal driver" : "Normal driver, GPU awake", card, sleeps, cancel);
    }

    private static double Average((double Time, double Energy) from, (double Time, double Energy) to) =>
        (from.Energy - to.Energy) * 3.6 / (to.Time - from.Time);      // mWh and seconds
}

internal static class Verdicts
{
    /// <summary>The table in SPEC.md, section 6. The first line that fits counts.</summary>
    public static TrialVerdict Of(Reading normal, Reading parked)
    {
        var noise = Math.Max(normal.Noise, parked.Noise);
        if (parked.SlotSlept == false) return TrialVerdict.DoesNotWork;
        if (parked.SlotShare < 0.9) return TrialVerdict.Unclear;      // it kept waking up, or Windows does not say
        if (normal.SlotShare >= 0.9)      // also if the GPU woke now and then: the slot can only sleep while the GPU does
        {
            var extra = parked.Watts - normal.Watts;
            if (extra <= 1.5 && noise <= 3) return TrialVerdict.Works;
            return extra > 6 && extra > 2 * noise ? TrialVerdict.DoesNotWork : TrialVerdict.Unclear;
        }
        // Without that yardstick, a GPU that only sleeps deeper could pass too. It still has to save clearly.
        var saved = normal.Watts - parked.Watts;
        if (saved >= 5 && saved > 2 * noise) return TrialVerdict.Works;
        return saved < 2 && noise <= 2 ? TrialVerdict.DoesNotWork : TrialVerdict.Unclear;
    }
}
