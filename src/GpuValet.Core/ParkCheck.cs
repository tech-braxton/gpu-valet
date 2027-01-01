using System;
using System.Linq;
using System.Threading;
using GpuValet.Contracts;

namespace GpuValet.Core;

/// <summary>How long the trial watches. Only the machine-test build uses other values.</summary>
internal sealed class TrialTimes
{
    /// <summary>It has to stay off for this long by itself, and there is this long to manage that.</summary>
    public double Quiet = 20, QuietWithin = 120;
    /// <summary>It is watched for this long each time it is asked. A GPU that wakes stays on for at least 2 seconds.</summary>
    public double AfterAsking = 5;
}

internal sealed class ParkCheckResult
{
    public TrialVerdict Verdict;
    /// <summary>How often it was asked to turn on, and how often it did.</summary>
    public int Asked, Woke;
}

/// <summary>
/// The question of the trial: does the parked GPU turn off, stay off, and stay off when a program calls it directly? The call
/// is the one that turned it on right before parking, when NVIDIA's driver was still there. Nothing about power use: that
/// depends on everything else that the laptop does.
/// </summary>
internal sealed class ParkCheck
{
    /// <summary>In a row. Something else may wake it just then, so one wake is no answer yet.</summary>
    internal const int Enough = 3, AtMost = 6;
    private const double StaysOn = 45, Look = 0.25;
    private const int MaxStartsAfterSleep = 3;
    private readonly World _w;
    private readonly SavedState _state;
    private readonly string _slotId;
    private readonly CancellationToken _cancel;
    private double _before;
    private int _restarts;

    public ParkCheck(World world, SavedState state, string slotId, CancellationToken cancel) => (_w, _state, _slotId, _cancel, _before) = (world, state, slotId, cancel, world.Clock.Seconds);

    private bool IsOff() => _state.Devices.All(d => _w.Devices.PowerState(d.Id) == 3) && _w.Devices.PowerState(_slotId) > 0;

    /// <summary>False if the PC slept meanwhile. The firmware turned the GPU on then, so what was seen before counts for nothing (rule 9).</summary>
    private bool Wait()
    {
        _cancel.ThrowIfCancellationRequested();
        _w.Clock.Sleep(Look);
        var now = _w.Clock.Seconds;
        var slept = now - _before > Limits.SleptSeconds;
        _before = now;
        if (slept && ++_restarts > MaxStartsAfterSleep) throw new Refused(Refusal.Failed, "The PC kept going to sleep during the trial");
        return !slept;
    }

    /// <summary>Null if it does. Otherwise the verdict.</summary>
    public TrialVerdict? StaysOff()
    {
        double begin = _before, offSince = -1, onSince = begin;
        var wakes = 0;
        while (true)
        {
            var now = _before;
            if (IsOff())
            {
                if (offSince < 0) offSince = now;
                if (now - offSince >= _w.Times.Quiet)
                {
                    _w.Log.Write(FormattableString.Invariant($"The parked GPU and its slot stayed off for {now - offSince:0} s{(wakes == 0 ? "" : $", after {wakes} wakes")}"));
                    return null;
                }
            }
            else
            {
                if (offSince >= 0) (wakes, onSince, offSince) = (wakes + 1, now, -1);
                if (now - onSince >= StaysOn)
                {
                    _w.Log.Write("The parked GPU or its slot is stuck on");
                    return TrialVerdict.DoesNotWork;
                }
            }
            if (now - begin >= _w.Times.QuietWithin)
            {
                _w.Log.Write($"The parked GPU kept waking up by itself: {wakes} times");
                return TrialVerdict.Unclear;
            }
            if (!Wait()) (begin, offSince, onSince) = (_before, -1, _before);
        }
    }

    public ParkCheckResult StaysOffWhenAsked()
    {
        var result = new ParkCheckResult();
        var inARow = 0;
        while (inARow < Enough && result.Asked < AtMost)
        {
            if (!TurnsOffAgain())
            {
                _w.Log.Write("The parked GPU did not turn off again");
                result.Verdict = TrialVerdict.DoesNotWork;
                return result;
            }
            if (Ask() is not { } woke) continue;
            result.Asked++;
            if (woke) result.Woke++;
            inARow = woke ? 0 : inARow + 1;
        }
        result.Verdict = inARow >= Enough ? TrialVerdict.Works : result.Woke == result.Asked ? TrialVerdict.DoesNotWork : TrialVerdict.Unclear;
        _w.Log.Write($"The parked GPU was called directly {result.Asked} times, and woke up {result.Woke} times");
        return result;
    }

    private bool TurnsOffAgain()
    {
        for (var start = _before; !IsOff();)
        {
            if (_before - start >= StaysOn) return false;
            if (!Wait()) start = _before;
        }
        return true;
    }

    /// <summary>Did it wake? Null if the PC slept meanwhile.</summary>
    private bool? Ask()
    {
        var woke = false;
        using var call = _w.Pc.WakeGpu();
        for (var start = _before; _before - start < _w.Times.AfterAsking || !call.HasExited && _before - start < 2 * _w.Times.AfterAsking;)
        {
            if (!Wait()) return null;
            woke |= !IsOff();
        }
        return woke;
    }
}
