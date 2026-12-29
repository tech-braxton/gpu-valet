using System;
using System.Collections.Generic;
using System.Threading;
using GpuValet.Contracts;

namespace GpuValet.Core;

/// <summary>How long the trial measures. Only the machine-test build uses other values.</summary>
internal sealed class TrialTimes
{
    public double WaitForSleep = 45, Settle = 10, Sample = 60, Max = 240;
}

internal sealed class Reading
{
    /// <summary>Average.</summary>
    public double Watts;
    /// <summary>How much the two halves differ.</summary>
    public double Noise;
    /// <summary>The GPU slept all the time.</summary>
    public bool Asleep;
    /// <summary>False: the slot never left full power. Null: Windows does not say. True does not prove that the power was cut.</summary>
    public bool? SlotSlept;
    /// <summary>How much of the time the slot slept, 0..1.</summary>
    public double SlotShare;
}

/// <summary>
/// Measures on battery. The battery reports only every 12 to 20 seconds, and its watts are of that moment. Its remaining
/// energy is exact, so take the average between two reports that are far enough apart.
/// </summary>
internal sealed class Measurement
{
    private const int MaxStartsAfterSleep = 3;
    private readonly World _w;
    public Measurement(World world) => _w = world;

    public sealed class KeptAwake : Exception { }

    public Reading Run(string label, Card card, bool asleep, CancellationToken cancel)
    {
        double begin = _w.Clock.Seconds, since = begin, before = begin;
        double? last = null;
        int awake = 0, slotOn = 0, slotOff = 0, restarts = 0;
        bool? slept = null;
        var points = new List<(double Time, double Energy)>();
        void StartOver(double now) { since = now; points.Clear(); slotOn = slotOff = 0; slept = null; }

        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var now = _w.Clock.Seconds;
            if (now - before > Limits.SleptSeconds)      // rule 9
            {
                if (++restarts > MaxStartsAfterSleep) throw new Refused(Refusal.Failed, "The PC kept going to sleep during the measurement");
                begin = now;
                last = null;
                StartOver(now);
            }
            before = now;
            var battery = _w.Pc.Battery() ?? throw new Refused(Refusal.NotReady, "The battery cannot be read");
            if (battery.OnCharger) throw new Refused(Refusal.NotReady, "The charger was plugged in during the measurement");
            if (asleep && _w.Devices.PowerState(card.Gpu.Id) != 3) { awake++; StartOver(now); }
            if (now - since >= _w.Times.Settle)
            {
                var slot = _w.Devices.PowerState(card.SlotId);
                if (slot > 0) slotOff++; else slotOn++;
                if (slot > 0) slept = true; else if (slot == 0 && slept == null) slept = false;
                if (last != null && battery.Energy != last) points.Add((now, battery.Energy));
            }
            last = battery.Energy;
            if (points.Count >= 4 && now - points[0].Time >= _w.Times.Sample) break;
            if (now - begin > _w.Times.Max)
                throw awake > 0 ? new KeptAwake() : new Refused(Refusal.Failed, "The battery did not report often enough");
            _w.Clock.Sleep(1);
        }

        var (first, middle, end) = (points[0], points[points.Count / 2], points[points.Count - 1]);
        var reading = new Reading
        {
            Watts = Average(first, end), Noise = Math.Abs(Average(first, middle) - Average(middle, end)), Asleep = asleep, SlotSlept = slept,
            SlotShare = (double)slotOff / Math.Max(1, slotOn + slotOff),
        };
        _w.Log.Write(FormattableString.Invariant(
            $"{label}: {reading.Watts:0.0} W on average ({points.Count} battery reports, the two halves differ by {reading.Noise:0.0} W, slot {(slept == true ? $"asleep {reading.SlotShare:P0} of the time" : slept == null ? "unknown" : "awake all the time")})"));
        return reading;
    }

    /// <summary>
    /// NVIDIA's own sleep is the best yardstick: with the power cut, a parked GPU cannot use more. On a laptop where
    /// something keeps the GPU awake it is measured as it is, and parking has to save clearly.
    /// </summary>
    public Reading Normal(Card card, CancellationToken cancel)
    {
        for (var i = 0; i < _w.Times.WaitForSleep; i++)
        {
            cancel.ThrowIfCancellationRequested();
            if (_w.Devices.PowerState(card.Gpu.Id) == 3)
            {
                try { return Run("Normal driver, GPU asleep", card, true, cancel); }
                catch (KeptAwake) { _w.Log.Write("The GPU did not stay asleep; measuring it as it is"); break; }
            }
            _w.Clock.Sleep(1);
        }
        return Run("Normal driver, GPU not asleep", card, false, cancel);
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
        if (normal.Asleep && normal.SlotShare >= 0.9)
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
