using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using GpuValet.Contracts;

namespace GpuValet.Core;

/// <summary>
/// The service without its pipe: knows the state, says which command is allowed when, runs one operation at a time, and
/// notices what others change. Calls from any thread are fine.
/// </summary>
internal sealed class Valet
{
    /// <summary>Between two operations, so that a program cannot keep switching the GPU.</summary>
    private const double PauseBetween = 5;
    private const double LockSeconds = 20, LockSecondsAtStart = 600;
    private const double MissingCheckSeconds = 3600, UpdateSettledSeconds = 60;
    private static readonly TimeSpan PauseExpires = TimeSpan.FromDays(7);

    private readonly World _w;
    private readonly IEngineLock _lock;
    private readonly Operations _operations;
    private readonly Action<Action> _background;
    private readonly Func<Valet, Diagnostics> _diagnostics;
    private readonly string _version;
    private readonly WakeTracker? _wakes;
    private bool _cardTold;

    private readonly object _gate = new();
    private ServiceState _state = ServiceState.Normal;
    private Running? _running;
    private bool _started, _stopping, _recoverLater;
    private double _lastEnd = double.NegativeInfinity;
    private OperationKind _lastOperation;
    private Outcome _lastOutcome;
    private Refusal _lastRefusal;
    private DateTime? _lastFinished;
    private TrialVerdict? _verdictNow;
    private bool _fileSeen, _missing, _updateFinished;
    private double _missingChecked = double.NegativeInfinity, _graceEnds, _updateSince = -1;
    private string _updateSeen = "";
    private ParkedDetail _detail;
    /// <summary>Parked, but not seen off yet since Windows started or woke up. The log then says when it is.</summary>
    private bool _noteOff;
    private BatteryReading? _battery;
    private string? _gpuName;
    private string _sent = "";

    private sealed class Running
    {
        public Running(OperationKind kind) => Kind = kind;
        public readonly OperationKind Kind;
        public readonly CancellationTokenSource Cancel = new();
        public OperationStep Step = OperationStep.Checking;
        public double StepStarted;
        public bool InTrial => Kind == OperationKind.Trial;
    }

    public Valet(World world, IEngineLock engineLock, string version, Func<Valet, Diagnostics> diagnostics, Action<Action> background, WakeTracker? wakes = null) =>
        (_w, _lock, _version, _diagnostics, _background, _wakes, _operations) = (world, engineLock, version, diagnostics, background, wakes, new Operations(world));

    /// <summary>After every change of the status, and with new battery values.</summary>
    public event Action<Status>? StatusChanged;

    public World World => _w;

    // ---------------------------------------------------------------- commands

    public Reply Handle(Request r)
    {
        try
        {
            switch (r.Command)
            {
                case Command.GetStatus:
                case Command.Subscribe:
                    if (_started) Look();
                    ReadBattery();
                    return Reply.Accept(r.Id, GetStatus().ToFields());
                case Command.GetReadiness: return Reply.Accept(r.Id, GetReadiness().ToFields());
                case Command.GetGpuUsers: return Reply.Accept(r.Id, GetGpuUsers().ToFields());
                case Command.GetDiagnostics: return Reply.Accept(r.Id, _diagnostics(this).ToFields());
                case Command.GetWakes: return _wakes == null ? Reply.Refuse(r.Id, Refusal.Failed) : Reply.Accept(r.Id, _wakes.Read().ToFields());
                case Command.ResetWakes:
                    _wakes?.Reset();
                    return Reply.Accept(r.Id);
                case Command.TrackWakes:
                    if (_wakes == null) return Reply.Refuse(r.Id, Refusal.Failed);
                    _wakes.StartTracking();
                    Announce();
                    return Reply.Accept(r.Id);
                case Command.StopTrackingWakes:
                    if (_wakes == null) return Reply.Refuse(r.Id, Refusal.Failed);
                    _wakes.StopTracking();
                    Announce();
                    return Reply.Accept(r.Id);
                default:
                    var refusal = Start(r.Command, r.Consent);
                    return refusal == Refusal.None ? Reply.Accept(r.Id) : Reply.Refuse(r.Id, refusal);
            }
        }
        catch (Exception e)
        {
            _w.Log.Write($"{r.Command} failed: {e.GetType().Name}: {e.Message}");
            return Reply.Refuse(r.Id, e is Refused known && known.Reason != Refusal.None ? known.Reason : Refusal.Failed);
        }
    }

    /// <summary>contracts/README.md, "Which commands work when".</summary>
    private Refusal Start(Command command, int? consent)
    {
        lock (_gate)
        {
            if (_running != null)
            {
                if (command != Command.CancelTrial) return Refusal.Busy;
                if (!_running.InTrial) return Refusal.NothingToDo;
                _w.Log.Write("The trial was cancelled");
                _running.Cancel.Cancel();
                return Refusal.None;
            }
            if (!_started || _stopping || _recoverLater) return Refusal.Busy;
            // valetctl recover, or an NVIDIA update, may have changed something since the last look.
            try { Look(); }
            catch (Exception e) { _w.Log.Write($"Looking at the GPU failed: {e.GetType().Name}: {e.Message}"); }
            if (_state == ServiceState.RestartNeeded) return Refusal.RestartNeeded;
            if (command == Command.CancelTrial) return Refusal.NothingToDo;

            var parked = _state is ServiceState.Parked or ServiceState.Replaced;
            switch (command)
            {
                case Command.BringBack:
                    if (_state == ServiceState.Normal) return Refusal.NothingToDo;
                    Begin(OperationKind.BringBack, p => _operations.BringBack(p));
                    return Refusal.None;
                case Command.PauseForUpdate:
                    if (_state == ServiceState.NeedsAttention) return Refusal.NotReady;
                    if (_state == ServiceState.Normal && _w.Pause.Load() != null) return Refusal.NothingToDo;
                    Begin(OperationKind.PauseForUpdate, p => _operations.PauseForUpdate(p));
                    return Refusal.None;
                case Command.Park:
                    if (_state == ServiceState.Parked) return Refusal.NothingToDo;
                    if (_state == ServiceState.NeedsAttention) return Refusal.NotReady;
                    if (_w.Package.Route == SigningRoute.Test) return Refusal.SignatureProblem;
                    if (_w.Problem != null) return Refusal.Failed;
                    if (!TrialPassed(out _)) return Refusal.TrialNeeded;
                    Begin(OperationKind.Park, p => _operations.Park(p));
                    return Refusal.None;
                case Command.StartTrial:
                    if (parked || _state == ServiceState.NeedsAttention) return Refusal.NotReady;
                    if (consent != Consent.Version) return Refusal.ConsentNeeded;
                    if (_w.Package.Route == SigningRoute.Test) return Refusal.SignatureProblem;
                    if (_w.Problem != null) return Refusal.Failed;
                    Begin(OperationKind.Trial, p => _operations.Trial(p));
                    return Refusal.None;
                default: return Refusal.BadRequest;
            }
        }
    }

    private Readiness GetReadiness()
    {
        bool busy, restart;
        lock (_gate) (busy, restart) = (IsBusy(), _state == ServiceState.RestartNeeded);
        var check = new ReadinessCheck(_w);
        var loaded = _w.State.Load();
        if (loaded.Kind == StateKind.None) return check.Run(mayAskGpu: () => !IsBusy());
        // An empty list would say that nothing is in the way.
        if (loaded.State == null)
            throw new Refused(busy || loaded.InUse ? Refusal.Busy : restart ? Refusal.RestartNeeded : Refusal.Failed, "Something was parked, and the saved state cannot be used");
        return check.RunWhileParked(loaded.State);
    }

    private bool IsBusy() { lock (_gate) return _running != null; }

    private GpuUsers GetGpuUsers()
    {
        // Never say asleep, or that nobody uses it, without having looked.
        if (IsBusy()) throw new Refused(Refusal.Busy, "The GPU is being switched");
        var gpu = Card.Find(_w.Devices)?.Gpu ?? throw new Refused(Refusal.NotReady, "There is not exactly one NVIDIA GPU");
        if (gpu.RunsParkedDriver) return new GpuUsers(_w.Devices.PowerState(gpu.Id) > 0, Array.Empty<GpuUser>());      // no program can use it
        return new GpuUserList(_w).Read(gpu.Id, () => !IsBusy()) ??
            throw (IsBusy() ? new Refused(Refusal.Busy, "The GPU is being switched") : new Refused(Refusal.Failed, "The NVIDIA driver did not answer"));
    }

    // ---------------------------------------------------------------- operations

    /// <summary>Call with the gate held.</summary>
    private void Begin(OperationKind kind, Func<Progress, OperationResult> work, double lockSeconds = LockSeconds)
    {
        var running = new Running(kind) { StepStarted = _w.Clock.Seconds };
        _running = running;
        _state = kind switch
        {
            OperationKind.Trial => ServiceState.Trial,
            OperationKind.Park => ServiceState.Parking,
            OperationKind.BringBack => ServiceState.BringingBack,
            _ => _state,
        };
        _wakes?.SetMode(null);
        _background(() => Run(running, work, lockSeconds));
    }

    private void Run(Running running, Func<Progress, OperationResult> work, double lockSeconds)
    {
        OperationResult? result = null;
        try
        {
            Announce();
            if (running.Kind != OperationKind.Recovery)
                while (_w.Clock.Seconds - _lastEnd < PauseBetween && !running.Cancel.IsCancellationRequested) _w.Clock.Sleep(0.25);
            using var held = _lock.TryTake(lockSeconds, toBringBack: running.Kind is OperationKind.BringBack or OperationKind.Recovery);
            if (held == null)
            {
                _w.Log.Write($"{running.Kind}: another program is switching the GPU");
                if (running.Kind == OperationKind.Recovery) lock (_gate) _recoverLater = true;
            }
            else
            {
                _w.Log.Write($"{running.Kind} started");
                result = work(new Progress((state, step, _) => Report(running, state, step), running.Cancel.Token));
                // The thread of the stuck call is still in there. Nobody else may touch the GPU now.
                if (result.Stuck) held.KeepForever();
            }
        }
        catch (Exception e)
        {
            _w.Log.Write($"{running.Kind} failed: {e.GetType().Name}: {e.Message}");
            result = new OperationResult(StateFromFile(), Outcome.Failed, Refusal.Failed);
        }
        finally { Finish(running, result); }
    }

    private void Finish(Running running, OperationResult? result)
    {
        lock (_gate)
        {
            _state = result?.State ?? StateFromFile();
            // It never got the lock, and whoever has it is bringing the GPU back. Look again when they are done, or gave up.
            if (result == null && _state == ServiceState.BringingBack) _recoverLater = true;
            // Nothing runs any more, so nothing can be on its way.
            if (_state == ServiceState.BringingBack && !_recoverLater) _state = _operations.Engine.AfterFailure();
            if (result != null ? result.Outcome != Outcome.None : running.Kind != OperationKind.Recovery)
            {
                _lastOperation = result?.Interrupted ?? running.Kind;
                _lastOutcome = result?.Outcome ?? Outcome.Failed;
                _lastRefusal = result?.Refusal ?? Refusal.Busy;
                _lastFinished = _w.Clock.UtcNow;
            }
            if (result?.Trial != null) _verdictNow = result.Trial.Verdict;
            if (_state == ServiceState.Parked) _graceEnds = GraceFromNow();
            if (running.Kind == OperationKind.Park) _noteOff = _w.Clock.Seconds < Limits.JustStartedSeconds;      // otherwise it was seen off
            _missingChecked = _lastEnd = double.NegativeInfinity;
            if (running.Kind != OperationKind.Recovery) _lastEnd = _w.Clock.Seconds;
            _running = null;
            _w.Log.Write($"{running.Kind} ended: {_state}, {_lastOutcome}, {_lastRefusal}");
        }
        // The operation has ended, whatever Windows cannot say now. An exception here would end the service.
        try { Look(); }
        catch (Exception e) { _w.Log.Write($"Looking at the GPU failed: {e.GetType().Name}: {e.Message}"); }
        Announce();
    }

    private void Report(Running running, ServiceState state, OperationStep step)
    {
        lock (_gate)
        {
            if (running.Step != step) (running.Step, running.StepStarted) = (step, _w.Clock.Seconds);
            _state = state;
        }
        Announce();
    }

    // ---------------------------------------------------------------- start, resume, stop

    /// <summary>When the service starts: finishes or undoes what was cut short. Refuses operations until that is clear.</summary>
    public void Start()
    {
        lock (_gate)
        {
            _state = StateFromFile();
            _started = true;
            _graceEnds = GraceFromNow();
            _noteOff = true;
            Begin(OperationKind.Recovery, Recover, LockSecondsAtStart);
        }
    }

    private OperationResult Recover(Progress progress)
    {
        var engine = _operations.Engine;
        var loaded = _w.State.Load();
        var before = loaded.State;
        var action = engine.Inspect();
        engine.RemoveLeftoverTrust(loaded);
        _w.Log.Write($"Start: {action}" + (before == null ? "" : $" ({before.Phase})"));
        switch (action)
        {
            case StartAction.Normal: return new OperationResult(ServiceState.Normal, Outcome.None);
            case StartAction.StayParked: return new OperationResult(ServiceState.Parked, Outcome.None);
            case StartAction.Restart: return new OperationResult(ServiceState.RestartNeeded, Outcome.RestartNeeded, Refusal.RestartNeeded);
            case StartAction.Attention: return new OperationResult(ServiceState.NeedsAttention, Outcome.None);
        }
        var result = _operations.BringBack(progress);

        // Tell apart what was cut short, and a crash of Windows while everything was in order.
        if (before is not null and not { Phase: Phase.Parked } && result.Outcome == Outcome.Succeeded)
            return new OperationResult(result.State, Outcome.Interrupted)
            {
                Interrupted = before.Phase == Phase.BringingBack ? OperationKind.BringBack : before.KeepParked ? OperationKind.Park : OperationKind.Trial,
            };
        return result;
    }

    /// <summary>
    /// The PC woke up, perhaps from a shutdown with Fast Startup, which the service sleeps through. The firmware turned the
    /// GPU on, so give it time to turn off again, and look at everything afresh.
    /// </summary>
    public void Resumed()
    {
        _wakes?.PcWokeUp();
        lock (_gate)
        {
            _graceEnds = GraceFromNow();
            _noteOff = true;
            _missingChecked = double.NegativeInfinity;
            if (!_started || _running != null || _stopping) return;
        }
        _w.Log.Write("The PC woke up");
        Poll();
    }

    /// <summary>The PC goes to sleep. Nothing is counted until it is awake again.</summary>
    public void Suspending() => _wakes?.PcSleeps();

    /// <summary>Asks a running operation to stop, which brings the GPU back, and waits for its end.</summary>
    public bool Stop(TimeSpan atMost)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        lock (_gate)
        {
            _stopping = true;
            _running?.Cancel.Cancel();
        }
        while (clock.Elapsed < atMost)
        {
            lock (_gate) if (_running == null) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    /// <summary>A driver that starts in the first 5 minutes keeps its device on for 2 more. The rest is time to notice.</summary>
    private double GraceFromNow() => Math.Max(_w.Clock.Seconds + 60, Limits.JustStartedSeconds + 120);

    private ServiceState StateFromFile()
    {
        var loaded = _w.State.Load();
        if (_operations.Engine.IsStuck(loaded)) return ServiceState.RestartNeeded;
        return loaded.Kind switch
        {
            StateKind.None => ServiceState.Normal,
            StateKind.Newer => ServiceState.NeedsAttention,
            StateKind.Lost => ServiceState.BringingBack,
            _ => loaded.State!.Phase == Phase.Parked ? ServiceState.Parked : ServiceState.BringingBack,
        };
    }

    // ---------------------------------------------------------------- watching

    /// <summary>True if there is something that has to be watched closely, even if nobody looks.</summary>
    public bool NeedsWatching { get { lock (_gate) return _running != null || _recoverLater || _state == ServiceState.Parked && _detail != ParkedDetail.Off || _w.Pause.Load() != null; } }

    /// <summary>Every few seconds. Cheap, and wakes nothing.</summary>
    public void Poll(bool withBattery = false)
    {
        lock (_gate)
        {
            if (!_started || _stopping) return;
            if (_running == null && (_recoverLater || SomebodyElseLeftWork()))
            {
                using (var free = _lock.TryTake(0, toBringBack: true)) if (free == null) return;      // it is still at work
                _recoverLater = false;
                Begin(OperationKind.Recovery, Recover, 0);
                return;
            }
        }
        Look();
        if (withBattery) ReadBattery();
        Announce();
    }

    /// <summary>For example valetctl recover, closed half-way. Call with the gate held.</summary>
    private bool SomebodyElseLeftWork() => _state is ServiceState.Normal or ServiceState.Parked or ServiceState.Replaced && _w.State.Load() switch
    {
        { Kind: StateKind.Good } l => l.State!.Phase != Phase.Parked,
        { Kind: StateKind.Lost } l => !l.InUse,      // held open by another program for a moment: look again later
        _ => false,
    };

    /// <summary>What can change while nothing runs: another driver, another program that brought the GPU back, an update.</summary>
    private void Look()
    {
        lock (_gate)
        {
            if (_running != null) return;
            var loaded = _w.State.Load();
            if (loaded.InUse) return;
            var seen = _fileSeen;
            _fileSeen = loaded.Kind != StateKind.None;
            if (loaded.Kind == StateKind.None)
            {
                // valetctl recover did it.
                if (_state != ServiceState.Normal && seen && _w.Drivers.OurPackages().Count == 0) _state = ServiceState.Normal;
            }
            else if (_state is ServiceState.Parked or ServiceState.Replaced && loaded.State != null)
            {
                var replaced = _operations.Engine.IsReplaced(loaded.State);
                if (replaced && _state == ServiceState.Parked) _w.Log.Write("Something replaced the parked driver");
                _state = replaced ? ServiceState.Replaced : ServiceState.Parked;
            }
            // Rule 17. Also after bringing back failed, which is when it matters most.
            if (loaded.State != null) CheckMissing(loaded.State);
            else _missing = false;
            _detail = _state == ServiceState.Parked && loaded.State != null ? Detail(loaded.State) : ParkedDetail.None;
            if (_noteOff && _detail == ParkedDetail.Off)
            {
                _w.Log.Write("Windows reports the parked GPU and its slot asleep");
                _noteOff = false;
            }
            LookForUpdate();
            TellWakes();
        }
    }

    /// <summary>Which of the two states it is, if either, and how Windows calls the card. Call with the gate held.</summary>
    private void TellWakes()
    {
        if (_wakes == null) return;
        if (!_cardTold)
            try
            {
                if (Card.Find(_w.Devices) is { } card)
                {
                    _wakes.SetCard(card.Functions.Select(f => new CardDevice(Card.KindOf(f) switch
                    {
                        DeviceKind.Gpu => CardPart.Gpu, DeviceKind.Audio => CardPart.Audio, DeviceKind.Usb => CardPart.Usb, _ => CardPart.Other,
                    }, f.Id, _w.Devices.TraceName(f.Id))).Concat(new[] { new CardDevice(CardPart.Slot, card.SlotId, _w.Devices.TraceName(card.SlotId)) }).ToList());
                    _cardTold = true;
                }
            }
            catch (Refused) { }      // half-described: look again later
        _wakes.SetMode(_state switch { ServiceState.Normal => GpuMode.Normal, ServiceState.Parked => GpuMode.Parked, _ => null });
    }

    /// <summary>Never says off unless Windows reports the whole card and its slot asleep.</summary>
    private ParkedDetail Detail(SavedState state)
    {
        var slot = _w.Devices.Read(state.Devices[state.Devices.Count - 1].Id)?.Parent;
        if (slot is { Length: > 0 } && _w.Devices.PowerState(slot) > 0 && state.Devices.All(d => _w.Devices.PowerState(d.Id) == 3)) return ParkedDetail.Off;
        return _w.Clock.Seconds < _graceEnds ? ParkedDetail.TurningOff : ParkedDetail.Unknown;
    }

    private void CheckMissing(SavedState state)
    {
        if (_w.Clock.Seconds - _missingChecked < MissingCheckSeconds) return;
        _missingChecked = _w.Clock.Seconds;
        var missing = new ReadinessCheck(_w).Missing(state).Any();
        if (missing && !_missing) _w.Log.Write("The original NVIDIA driver package is no longer on this PC");
        _missing = missing;
    }

    /// <summary>A new NVIDIA driver counts once it has worked for a while: an installer replaces drivers several times.</summary>
    private void LookForUpdate()
    {
        var pause = _w.Pause.Load();
        if (pause != null && _w.Clock.UtcNow - pause.Time > PauseExpires)
        {
            _w.Pause.Delete();
            pause = null;
        }
        if (pause == null || _state != ServiceState.Normal) { (_updateFinished, _updateSeen) = (false, ""); return; }
        DeviceInfo? gpu;
        try { gpu = Card.Find(_w.Devices)?.Gpu; }
        catch (Refused) { gpu = null; }      // half-described: the installer is at it
        var works = gpu != null && gpu.Health == DeviceHealth.Ok && !gpu.Starting && !gpu.IsWrongUntilRestart &&
            (!_w.Pc.NeedsNvidiaDriver || string.Equals(gpu.Service, "nvlddmkm", StringComparison.OrdinalIgnoreCase));
        var now = works ? gpu!.Inf + "|" + gpu.DriverVersion : "";
        if (now != _updateSeen) (_updateSeen, _updateSince) = (now, _w.Clock.Seconds);
        var isNew = works && (!string.Equals(gpu!.DriverVersion, pause.Version, StringComparison.Ordinal) || !string.Equals(gpu.Inf, pause.Inf, StringComparison.OrdinalIgnoreCase));
        var finished = isNew && _w.Clock.Seconds - _updateSince >= UpdateSettledSeconds;
        if (finished && !_updateFinished) _w.Log.Write($"The NVIDIA update is finished: {pause.Version} to {gpu!.DriverVersion}");
        _updateFinished = finished;
    }

    // ---------------------------------------------------------------- status

    private bool TrialPassed(out TrialResult? result)
    {
        result = _w.Trial.Load();
        var id = _w.State.Load().State?.Devices.LastOrDefault()?.HardwareId;
        if (id == null)
            try { id = Card.Find(_w.Devices)?.Gpu.HardwareIds[0]; }
            catch (Refused) { }
        if (result == null || id == null || !result.IsFor(id, _w.Pc.BiosVersion())) { result = null; return false; }
        return result.Verdict == TrialVerdict.Works;
    }

    private void ReadBattery()
    {
        lock (_gate) if (_running?.InTrial == true) return;      // nothing else should go on then
        var battery = _w.Pc.Battery();
        lock (_gate) _battery = battery;
    }

    private string? GpuName(TrialResult? trial)
    {
        if (_state is ServiceState.Normal or ServiceState.Trial)
            try { _gpuName = Card.Find(_w.Devices) is { Gpu.RunsParkedDriver: false } card ? card.Gpu.Name : _gpuName; }
            catch (Refused) { }
        return _gpuName ?? (trial is { GpuName.Length: > 0 } ? trial.GpuName : null);
    }

    private int _order;

    public Status GetStatus()
    {
        lock (_gate)
        {
            var passed = TrialPassed(out var trial);
            var verdict = _verdictNow ?? (trial == null ? TrialVerdict.None : trial.NoAnswerSince ? TrialVerdict.NoAnswer : trial.Verdict);
            var last = verdict == TrialVerdict.NoAnswer ? null : trial;      // what it found belongs to the verdict beside them
            var s = new Status
            {
                State = _state, Parked = _state == ServiceState.Parked ? _detail == ParkedDetail.None ? ParkedDetail.TurningOff : _detail : ParkedDetail.None,
                Operation = _running?.Kind ?? OperationKind.None, Step = _running?.Step ?? OperationStep.None, SecondsLeft = SecondsLeft(),
                LastOperation = _lastOperation, LastOutcome = _lastOutcome, LastRefusal = _lastRefusal, LastFinished = _lastFinished,
                GpuName = GpuName(trial), TrialPassed = passed, Verdict = verdict,
                TrialTurnedOff = last?.TurnedOff, TrialAsked = last?.Asked, TrialWoke = last?.Woke,
                PausedForUpdate = _w.Pause.Load() != null, UpdateFinished = _updateFinished, OriginalDriverMissing = _missing,
                TracksWakes = _wakes?.Tracking == true,
                ServiceVersion = _version, Signing = _w.Package.Route, Order = ++_order,
            };
            if (_battery != null) (s.OnCharger, s.BatteryPercent, s.Watts) = (_battery.OnCharger, _battery.Percent, _battery.OnCharger ? null : Round(_battery.Watts));
            return s;
        }
    }

    private static double? Round(double? watts) => watts == null ? null : Math.Round(watts.Value, 1);

    /// <summary>What usually is left at the beginning of each step, minus the time since.</summary>
    private int? SecondsLeft()
    {
        if (_running == null) return null;
        var trial = _running.InTrial;
        int? atStart = _running.Step switch
        {
            OperationStep.Checking => trial ? 180 : _running.Kind == OperationKind.Park ? 60 : null,
            OperationStep.WakingGpu => trial ? 165 : 50,
            OperationStep.Preparing => trial ? 160 : 45,
            OperationStep.SwappingDriver => trial ? 150 : 35,
            OperationStep.WaitingForPowerOff => trial ? 130 : 20,
            OperationStep.WatchingSleep => 100,
            OperationStep.CallingGpu => 75,
            OperationStep.RestoringDriver => 50,
            OperationStep.Confirming => 20,
            _ => null,
        };
        return atStart == null ? null : (int)Math.Max(5, atStart.Value - Math.Max(0, _w.Clock.Seconds - _running.StepStarted));
    }

    /// <summary>Telling others how it goes never stops the work, least of all a recovery.</summary>
    private void Announce()
    {
        try
        {
            AnnounceNow();
            _announceProblem = "";
        }
        catch (Exception e)
        {
            var problem = $"{e.GetType().Name}: {e.Message}";
            if (problem != _announceProblem) _w.Log.Write("The status could not be read: " + problem);      // once: this is asked every few seconds
            _announceProblem = problem;
        }
    }
    private string _announceProblem = "";

    /// <summary>One at a time, from looking to sending. Otherwise an older status could follow a newer one, and stay.</summary>
    private readonly object _telling = new();

    private void AnnounceNow()
    {
        lock (_telling)
        {
            Status status;
            lock (_gate)
            {
                status = GetStatus();
                // The time that is left changes all the time, and everybody can count.
                var (left, order) = (status.SecondsLeft, status.Order);
                (status.SecondsLeft, status.Order) = (null, null);
                var text = status.ToFields().ToJson();
                if (text == _sent) return;
                _sent = text;
                (status.SecondsLeft, status.Order) = (left, order);
            }
            StatusChanged?.Invoke(status);
        }
    }
}
