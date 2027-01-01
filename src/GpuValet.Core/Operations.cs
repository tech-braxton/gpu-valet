using System;
using System.Threading;
using GpuValet.Contracts;

namespace GpuValet.Core;

internal sealed class OperationResult
{
    public OperationResult(ServiceState state, Outcome outcome, Refusal refusal = Refusal.None) => (State, Outcome, Refusal) = (state, outcome, refusal);
    public ServiceState State { get; }
    public Outcome Outcome { get; }
    public Refusal Refusal { get; }
    /// <summary>Trial only.</summary>
    public TrialResult? Trial { get; set; }
    /// <summary>A Windows call never came back. Its thread is still there.</summary>
    public bool Stuck { get; set; }
    /// <summary>What a crash had cut short, if this is the recovery from it.</summary>
    public OperationKind? Interrupted { get; set; }
}

/// <summary>
/// The operations a user can start, from the first check to the state they end in. The caller holds the engine lock. Rule 12:
/// whatever goes wrong after the first change ends in bringing the GPU back.
/// </summary>
internal sealed class Operations
{
    private readonly World _w;
    private readonly Engine _engine;
    private readonly ReadinessCheck _check;

    public Operations(World world) => (_w, _engine, _check) = (world, new Engine(world), new ReadinessCheck(world));

    public Engine Engine => _engine;

    public OperationResult Park(Progress progress)
    {
        progress.At(ServiceState.Parking, OperationStep.Checking);
        // Something of ours is still there: the parked driver was replaced, or a mess. Start from the original drivers.
        if (_engine.Inspect() != StartAction.Normal)
        {
            var cleaned = BringBack(progress);
            if (cleaned.State != ServiceState.Normal) return cleaned;
            progress.At(ServiceState.Parking, OperationStep.Checking);
        }
        Card card;
        try
        {
            card = CheckedCard(forTrial: false, progress.Cancel);
            if (_w.Trial.Load()?.Passed(card.Gpu.HardwareIds[0], _w.Pc.BiosVersion()) != true)      // rule 18
                throw new Refused(Refusal.TrialNeeded, "No trial has passed with this GPU and BIOS version");
            progress.At(ServiceState.Parking, OperationStep.WakingGpu);
            _engine.WakeGpu(card.Gpu.Id, progress.Cancel);
            _w.Pause.Delete();
        }
        catch (Exception e) { return NothingChanged(e); }

        try
        {
            var state = _engine.SwapToParked(card, keepParked: true, ServiceState.Parking, progress);
            progress.At(ServiceState.Parking, OperationStep.WaitingForPowerOff);
            var off = _engine.WaitForPowerOff(state, card.SlotId, progress.Cancel);
            if (off is not (PowerOff.Off or PowerOff.Later)) throw new Refused(Refusal.Failed, $"The GPU did not turn off ({off})");
            _engine.ConfirmParked(state);
            _w.Log.Write(off == PowerOff.Off ? "Parked. Windows reports the GPU and its slot asleep" : "Parked. Windows has just started, so the GPU turns off later");
            return new OperationResult(ServiceState.Parked, Outcome.Succeeded);
        }
        catch (Exception e) { return Undo(e, ServiceState.BringingBack, progress); }
    }

    public OperationResult BringBack(Progress progress) => Restore(ServiceState.BringingBack, progress, new OperationResult(ServiceState.Normal, Outcome.Succeeded));

    /// <summary>Brings the GPU back if needed, and remembers its driver, so that a new one is noticed.</summary>
    public OperationResult PauseForUpdate(Progress progress)
    {
        if (_engine.Inspect() != StartAction.Normal)
        {
            var back = BringBack(progress);
            if (back.State != ServiceState.Normal) return back;
        }
        try
        {
            var gpu = Card.Find(_w.Devices)?.Gpu ?? throw new Refused(Refusal.NotReady, "There is not exactly one NVIDIA GPU");
            _w.Pause.Save(new PauseInfo { Inf = gpu.Inf, Version = gpu.DriverVersion, Time = _w.Clock.UtcNow });
            _w.Log.Write($"Paused for an NVIDIA update. Driver now: {gpu.DriverVersion}");
            return new OperationResult(ServiceState.Normal, Outcome.Succeeded);
        }
        catch (Exception e) { return NothingChanged(e); }
    }

    public OperationResult Trial(Progress progress)
    {
        progress.At(ServiceState.Trial, OperationStep.Checking);
        var result = new TrialResult { Verdict = TrialVerdict.NoAnswer };
        Card card;
        _w.Pc.KeepAwake(true);
        try
        {
            NoteNoAnswer();      // at the beginning, so that it is right however this one ends
            try
            {
                if (_engine.Inspect() != StartAction.Normal) throw new Refused(Refusal.Failed, "Something of an earlier switch is left");
                card = CheckedCard(forTrial: true, progress.Cancel);
                (result.HardwareId, result.Bios, result.GpuName, result.Time) = (card.Gpu.HardwareIds[0], _w.Pc.BiosVersion(), card.Gpu.Name, _w.Clock.UtcNow);
                if (result.Bios == "") throw new Refused(Refusal.Failed, "Windows does not say which BIOS version this is, so a result could not be used");
                if (_w.Trial.Load()?.IsFor(result.HardwareId, result.Bios) != true) _w.Trial.Save(result);      // "no answer", for now
                progress.At(ServiceState.Trial, OperationStep.WakingGpu);
                // This also shows that the call does turn the GPU on while NVIDIA's driver is there. The parked GPU gets the same one.
                _engine.WakeGpu(card.Gpu.Id, progress.Cancel);
                ReadinessCheck.RefuseIfChanged(_w.Devices, card);      // the check can take a while, as the NVIDIA driver is asked more than once
                progress.Cancel.ThrowIfCancellationRequested();
            }
            catch (Exception e)
            {
                var early = NothingChanged(e);
                early.Trial = result;
                return early;
            }

            OperationResult end;
            try
            {
                result.Verdict = CheckParked(card, result, progress);
                end = Restore(ServiceState.Trial, progress, new OperationResult(ServiceState.Normal, Outcome.Succeeded));
            }
            catch (Exception e) { end = Undo(e, ServiceState.Trial, progress); }

            // The answer counts if the GPU came back, or will after a restart. Otherwise there is none.
            if (end.Outcome is not (Outcome.Succeeded or Outcome.RestartNeeded)) result.Verdict = TrialVerdict.NoAnswer;
            result.Time = _w.Clock.UtcNow;
            if (result.Verdict != TrialVerdict.NoAnswer) SaveTrial(result);

            _w.Log.Write($"Trial: {result.Verdict}, {end.Outcome}");
            end.Trial = result;
            return end;
        }
        finally { _w.Pc.KeepAwake(false); }
    }

    private void SaveTrial(TrialResult result)
    {
        try { _w.Trial.Save(result); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            _w.Log.Write("The result could not be saved: " + e.Message);
            result.Verdict = TrialVerdict.NoAnswer;
        }
    }

    /// <summary>The last trial has no answer (yet), also after the next start of the service. One that passed before still counts for parking.</summary>
    private void NoteNoAnswer()
    {
        var before = _w.Trial.Load();
        if (before == null || before.NoAnswerSince) return;
        before.NoAnswerSince = true;
        try { _w.Trial.Save(before); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { _w.Log.Write("The end of the trial could not be noted: " + e.Message); }
    }

    private TrialVerdict CheckParked(Card card, TrialResult result, Progress progress)
    {
        var state = _engine.SwapToParked(card, keepParked: false, ServiceState.Trial, progress);
        progress.At(ServiceState.Trial, OperationStep.WaitingForPowerOff);
        switch (_engine.WaitForPowerOff(state, card.SlotId, progress.Cancel))
        {
            case PowerOff.StayedOn: result.TurnedOff = false; return TrialVerdict.DoesNotWork;
            case PowerOff.SlotUnknown: return TrialVerdict.Unclear;
            case PowerOff.SettingsRefused: throw new Refused(Refusal.Failed, "The parked driver could not set its power settings");
            case PowerOff.Later: throw new Refused(Refusal.NotReady, "Windows started only moments ago");
        }
        _w.Points.Reached(Points.Parked);
        WaitForExtraCycle(card.Gpu.Id, progress.Cancel);
        result.TurnedOff = true;
        var check = new ParkCheck(_w, state, card.SlotId, progress.Cancel);
        progress.At(ServiceState.Trial, OperationStep.WatchingSleep);
        if (check.StaysOff() is { } verdict) return Checked(verdict);
        progress.At(ServiceState.Trial, OperationStep.CallingGpu);
        var asked = check.StaysOffWhenAsked();
        (result.Asked, result.Woke) = (asked.Asked, asked.Woke);
        return Checked(asked.Verdict);

        TrialVerdict Checked(TrialVerdict v) =>
            _engine.IsReplaced(state) ? throw new Refused(Refusal.Failed, "Something replaced the parked driver during the trial") : v;
    }

    /// <summary>Our driver turns the GPU on and off once more after about 20 seconds, as some firmware ignores the first power-off.</summary>
    private void WaitForExtraCycle(string gpuId, CancellationToken cancel)
    {
        if (!Wait.Until(_w.Clock, 40, () => { cancel.ThrowIfCancellationRequested(); return _w.Devices.Read(gpuId)?.Cycles >= 1; }))
            _w.Log.Write("The extra off/on cycle of the parked driver was not seen");
    }

    private Card CheckedCard(bool forTrial, CancellationToken cancel)
    {
        if (_w.Problem != null) throw new Refused(Refusal.Failed, _w.Problem);
        var ready = _check.Run(mayAskGpu: () => !cancel.IsCancellationRequested);
        cancel.ThrowIfCancellationRequested();
        foreach (var i in ready.Items) _w.Log.Write($"Check: {i.Code} ({i.Severity}) {i.Subject}");
        var refusal = ReadinessCheck.Blocking(ready, forTrial);
        if (refusal != Refusal.None) throw new Refused(refusal, "The readiness check found something");
        return Card.Find(_w.Devices) ?? throw new Refused(Refusal.NotReady, "There is not exactly one NVIDIA GPU");
    }

    private OperationResult NothingChanged(Exception e)
    {
        _w.Log.Write("Nothing was changed: " + Describe(e));
        return new OperationResult(ServiceState.Normal, e is OperationCanceledException ? Outcome.Cancelled : Outcome.Failed, ReasonOf(e));
    }

    private OperationResult Undo(Exception e, ServiceState shown, Progress progress)
    {
        _w.Log.Write("Stopped: " + Describe(e));
        // Rule 8: Windows is stuck in a call. Anything more could hang as well, so all that is left is to say so.
        if (e is StuckException) return Stuck();
        return Restore(shown, progress, new OperationResult(ServiceState.Normal, e is OperationCanceledException ? Outcome.Cancelled : Outcome.Failed, ReasonOf(e)));
    }

    /// <param name="whenBack">The result if everything is back.</param>
    private OperationResult Restore(ServiceState shown, Progress progress, OperationResult whenBack)
    {
        try
        {
            var back = _engine.BringBack(shown, progress.Unstoppable());
            _w.Log.Write("Bring back: " + back);
            return back switch
            {
                BackResult.Restored or BackResult.Nothing => whenBack,
                BackResult.Restart => new OperationResult(ServiceState.RestartNeeded, Outcome.RestartNeeded, Refusal.RestartNeeded),
                _ => new OperationResult(_engine.AfterFailure(), Outcome.Failed, Refusal.Failed),
            };
        }
        catch (StuckException e)
        {
            _w.Log.Write("Bring back: " + e.Message);
            return Stuck();
        }
        catch (Exception e)
        {
            _w.Log.Write("Bring back failed: " + Describe(e));
            return new OperationResult(_engine.AfterFailure(), Outcome.Failed, Refusal.Failed);
        }
    }

    private static OperationResult Stuck() => new(ServiceState.RestartNeeded, Outcome.RestartNeeded, Refusal.RestartNeeded) { Stuck = true };
    private static Refusal ReasonOf(Exception e) => e switch { Refused r => r.Reason, OperationCanceledException => Refusal.None, _ => Refusal.Failed };
    private static string Describe(Exception e) => e is Refused or StuckException or OperationCanceledException ? e.Message : e.GetType().Name + ": " + e.Message;
}
