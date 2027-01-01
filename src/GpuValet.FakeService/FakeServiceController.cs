using System;
using System.Collections.Generic;
using System.Linq;
using GpuValet.Contracts;

namespace GpuValet.FakeService;

/// <summary>Built-in starting presets for running the fake service by hand or in tests.</summary>
public enum FakeScenario
{
    FirstRun,
    Ready,
    ParkedOff,
    ParkedTurningOff,
    ParkedUnknown,
    ParkedOriginalDriverMissing,
    Replaced,
    PausedForUpdate,
    UpdateFinished,
    TrialChecking,
    RestartNeeded,
    NeedsAttention,
    GpuInUse,
    DisplayAttached,
}

/// <summary>Thread-safe state, readiness, GPU users, diagnostics, and refusal controls for the fake service.</summary>
public sealed class FakeServiceController
{
    private readonly object _gate = new();
    private Status _status;
    private Readiness _readiness;
    private GpuUsers _gpuUsers;
    private Diagnostics _diagnostics;
    private WakeReport _wakes = CreateDefaultWakes();
    private readonly Dictionary<Command, Refusal> _forcedRefusals = new();
    private int _expectedConsentVersion = Consent.Version;

    public FakeServiceController(FakeScenario scenario = FakeScenario.FirstRun, SigningRoute signing = SigningRoute.LocalCertificate)
    {
        _status = CreateBaseStatus(signing);
        _readiness = new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>());
        _gpuUsers = new GpuUsers(false, Array.Empty<GpuUser>());
        _diagnostics = CreateDefaultDiagnostics();
        ApplyScenario(scenario, signing);
    }

    public event Action<Status>? StatusUpdated;

    /// <summary>Delay in milliseconds per automatic transition step when operations run in auto-step mode. Zero completes immediately.</summary>
    public int AutoStepDelayMs { get; set; } = 0;

    /// <summary>When false, mutating commands accept and leave the state in the in-progress state so tests can drive steps by hand.</summary>
    public bool AutoCompleteOperations { get; set; } = false;

    public int ExpectedConsentVersion
    {
        get { lock (_gate) return _expectedConsentVersion; }
        set { lock (_gate) _expectedConsentVersion = value; }
    }

    public Status GetStatusSnapshot()
    {
        lock (_gate) return CloneStatus(_status);
    }

    public Readiness GetReadinessSnapshot()
    {
        lock (_gate) return new Readiness(_readiness.Firmware, _readiness.Items.ToList());
    }

    public GpuUsers GetGpuUsersSnapshot()
    {
        lock (_gate) return new GpuUsers(_gpuUsers.GpuAsleep, _gpuUsers.Users.ToList());
    }

    public Diagnostics GetDiagnosticsSnapshot()
    {
        lock (_gate) return new Diagnostics(_diagnostics.Sections.ToList());
    }

    public void ApplyScenario(FakeScenario scenario, SigningRoute? signing = null)
    {
        Status snapshot;
        lock (_gate)
        {
            _forcedRefusals.Clear();
            var route = signing ?? _status.Signing;
            _status = CreateBaseStatus(route);
            _status.TracksWakes = _wakes.Tracking;
            _readiness = new Readiness(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>());
            _gpuUsers = new GpuUsers(false, Array.Empty<GpuUser>());
            _diagnostics = CreateDefaultDiagnostics();

            switch (scenario)
            {
                case FakeScenario.FirstRun:
                    _status.State = ServiceState.Normal;
                    _status.TrialPassed = false;
                    _status.Verdict = TrialVerdict.None;
                    _readiness = new Readiness(FirmwareHint.LooksSupported, new[]
                    {
                        new ReadinessItem(ReadinessCode.TrialNeeded, Severity.BlocksParking),
                    });
                    break;

                case FakeScenario.Ready:
                    _status.State = ServiceState.Normal;
                    _status.TrialPassed = true;
                    _status.Verdict = TrialVerdict.Works;
                    (_status.TrialTurnedOff, _status.TrialAsked, _status.TrialWoke) = (true, 3, 0);
                    _status.Watts = 14.5;
                    break;

                case FakeScenario.ParkedOff:
                    _status.State = ServiceState.Parked;
                    _status.Parked = ParkedDetail.Off;
                    _status.TrialPassed = true;
                    _status.Verdict = TrialVerdict.Works;
                    (_status.TrialTurnedOff, _status.TrialAsked, _status.TrialWoke) = (true, 3, 0);
                    _status.Watts = 6.1;
                    _gpuUsers = new GpuUsers(true, Array.Empty<GpuUser>());
                    break;

                case FakeScenario.ParkedTurningOff:
                    _status.State = ServiceState.Parked;
                    _status.Parked = ParkedDetail.TurningOff;
                    _status.TrialPassed = true;
                    _status.Verdict = TrialVerdict.Works;
                    _status.Watts = 11.4;
                    break;

                case FakeScenario.ParkedUnknown:
                    _status.State = ServiceState.Parked;
                    _status.Parked = ParkedDetail.Unknown;
                    _status.TrialPassed = true;
                    _status.Verdict = TrialVerdict.Works;
                    _status.Watts = 7.9;
                    break;

                case FakeScenario.ParkedOriginalDriverMissing:
                    _status.State = ServiceState.Parked;
                    _status.Parked = ParkedDetail.Off;
                    _status.TrialPassed = true;
                    _status.Verdict = TrialVerdict.Works;
                    _status.OriginalDriverMissing = true;
                    _status.Watts = 6.2;
                    break;

                case FakeScenario.Replaced:
                    _status.State = ServiceState.Replaced;
                    _status.TrialPassed = true;
                    _status.Verdict = TrialVerdict.Works;
                    _status.Watts = 13.6;
                    break;

                case FakeScenario.PausedForUpdate:
                    _status.State = ServiceState.Normal;
                    _status.TrialPassed = true;
                    _status.Verdict = TrialVerdict.Works;
                    _status.PausedForUpdate = true;
                    _status.UpdateFinished = false;
                    _status.Watts = 14.1;
                    break;

                case FakeScenario.UpdateFinished:
                    _status.State = ServiceState.Normal;
                    _status.TrialPassed = true;
                    _status.Verdict = TrialVerdict.Works;
                    _status.PausedForUpdate = true;
                    _status.UpdateFinished = true;
                    _status.Watts = 13.9;
                    break;

                case FakeScenario.TrialChecking:
                    _status.State = ServiceState.Trial;
                    _status.Operation = OperationKind.Trial;
                    _status.Step = OperationStep.WatchingSleep;
                    _status.SecondsLeft = 100;
                    _status.Watts = 15.2;
                    break;

                case FakeScenario.RestartNeeded:
                    _status.State = ServiceState.RestartNeeded;
                    _status.LastOperation = OperationKind.Park;
                    _status.LastOutcome = Outcome.RestartNeeded;
                    _status.LastRefusal = Refusal.RestartNeeded;
                    break;

                case FakeScenario.NeedsAttention:
                    _status.State = ServiceState.NeedsAttention;
                    _status.LastOperation = OperationKind.BringBack;
                    _status.LastOutcome = Outcome.Failed;
                    _status.LastRefusal = Refusal.Failed;
                    break;

                case FakeScenario.GpuInUse:
                    _status.State = ServiceState.Normal;
                    _status.TrialPassed = true;
                    _status.Verdict = TrialVerdict.Works;
                    _readiness = new Readiness(FirmwareHint.LooksSupported, new[]
                    {
                        new ReadinessItem(ReadinessCode.AppsUsingGpu, Severity.BlocksParking, "PhotoEditor"),
                    });
                    _gpuUsers = new GpuUsers(false, new[]
                    {
                        new GpuUser(4100, "PhotoEditor", false),
                        new GpuUser(4200, "Browser", false),
                        new GpuUser(812, "dwm.exe", true),
                    });
                    _forcedRefusals[Command.Park] = Refusal.GpuInUse;
                    break;

                case FakeScenario.DisplayAttached:
                    _status.State = ServiceState.Normal;
                    _status.TrialPassed = true;
                    _status.Verdict = TrialVerdict.Works;
                    _readiness = new Readiness(FirmwareHint.LooksSupported, new[]
                    {
                        new ReadinessItem(ReadinessCode.DisplayOnGpu, Severity.BlocksParking, "External monitor"),
                    });
                    _forcedRefusals[Command.Park] = Refusal.DisplayAttached;
                    break;
            }

            snapshot = CloneStatus(_status);
        }

        StatusUpdated?.Invoke(snapshot);
    }

    public void UpdateStatus(Action<Status> mutate, bool notify = true)
    {
        Status snapshot;
        lock (_gate)
        {
            mutate(_status);
            snapshot = CloneStatus(_status);
        }

        if (notify)
        {
            StatusUpdated?.Invoke(snapshot);
        }
    }

    public void SetReadiness(Readiness readiness)
    {
        lock (_gate) _readiness = readiness ?? throw new ArgumentNullException(nameof(readiness));
    }

    public void SetGpuUsers(GpuUsers users)
    {
        lock (_gate) _gpuUsers = users ?? throw new ArgumentNullException(nameof(users));
    }

    public void SetDiagnostics(Diagnostics diagnostics)
    {
        lock (_gate) _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
    }

    public void SetForcedRefusal(Command command, Refusal refusal)
    {
        lock (_gate)
        {
            if (refusal == Refusal.None)
            {
                _forcedRefusals.Remove(command);
            }
            else
            {
                _forcedRefusals[command] = refusal;
            }
        }
    }

    public void ClearForcedRefusals()
    {
        lock (_gate) _forcedRefusals.Clear();
    }

    public bool IsCheckingTrial()
    {
        lock (_gate)
        {
            return _status.State == ServiceState.Trial &&
                   (_status.Step == OperationStep.WatchingSleep || _status.Step == OperationStep.CallingGpu);
        }
    }

    public Reply HandleRequest(Request request, out Action? postReplyWork)
    {
        postReplyWork = null;
        Status? changedStatus = null;

        Reply reply;
        lock (_gate)
        {
            if (_forcedRefusals.TryGetValue(request.Command, out var forced) && forced != Refusal.None)
            {
                return Reply.Refuse(request.Id, forced);
            }

            switch (request.Command)
            {
                case Command.GetStatus:
                case Command.Subscribe:
                    return Reply.Accept(request.Id, CloneStatus(_status).ToFields());

                case Command.GetReadiness:
                    return Reply.Accept(request.Id, _readiness.ToFields());

                case Command.GetGpuUsers:
                    return Reply.Accept(request.Id, _gpuUsers.ToFields());

                case Command.GetDiagnostics:
                    return Reply.Accept(request.Id, _diagnostics.ToFields());

                case Command.GetWakes:
                    return Reply.Accept(request.Id, _wakes.ToFields());

                case Command.ResetWakes:
                    _wakes = new WakeReport
                    {
                        Tracking = _wakes.Tracking,
                        TrackingSince = _wakes.TrackingSince,
                        Watching = _wakes.Tracking && _wakes.Watching,
                        Since = DateTime.UtcNow,
                    };
                    return Reply.Accept(request.Id);

                case Command.TrackWakes:
                    if (!_wakes.Tracking || !_status.TracksWakes)
                    {
                        if (!_wakes.Tracking) _wakes.TrackingSince = DateTime.UtcNow;
                        _wakes.Tracking = true;
                        _wakes.Watching = true;
                        _status.TracksWakes = true;
                        changedStatus = CloneStatus(_status);
                    }
                    reply = Reply.Accept(request.Id);
                    break;

                case Command.StopTrackingWakes:
                    if (_wakes.Tracking || _status.TracksWakes)
                    {
                        _wakes.Tracking = false;
                        _wakes.TrackingSince = null;
                        _wakes.Watching = false;
                        _status.TracksWakes = false;
                        changedStatus = CloneStatus(_status);
                    }
                    reply = Reply.Accept(request.Id);
                    break;

                case Command.StartTrial:
                    reply = HandleStartTrialLocked(request, out changedStatus, out postReplyWork);
                    break;

                case Command.CancelTrial:
                    reply = HandleCancelTrialLocked(request, out changedStatus, out postReplyWork);
                    break;

                case Command.Park:
                    reply = HandleParkLocked(request, out changedStatus, out postReplyWork);
                    break;

                case Command.BringBack:
                    reply = HandleBringBackLocked(request, out changedStatus, out postReplyWork);
                    break;

                case Command.PauseForUpdate:
                    reply = HandlePauseForUpdateLocked(request, out changedStatus, out postReplyWork);
                    break;

                default:
                    return Reply.Refuse(request.Id, Refusal.BadRequest);
            }
        }

        if (changedStatus != null)
        {
            StatusUpdated?.Invoke(changedStatus);
        }

        return reply;
    }

    private Reply HandleStartTrialLocked(Request request, out Status? changedStatus, out Action? postReplyWork)
    {
        changedStatus = null;
        postReplyWork = null;

        switch (_status.State)
        {
            case ServiceState.RestartNeeded:
                return Reply.Refuse(request.Id, Refusal.RestartNeeded);
            case ServiceState.Parking:
            case ServiceState.BringingBack:
            case ServiceState.Trial:
                return Reply.Refuse(request.Id, Refusal.Busy);
            case ServiceState.Parked:
            case ServiceState.Replaced:
            case ServiceState.NeedsAttention:
                return Reply.Refuse(request.Id, Refusal.NotReady);
        }

        if (request.Consent != _expectedConsentVersion)
        {
            return Reply.Refuse(request.Id, Refusal.ConsentNeeded);
        }

        if (_readiness.Items.Any(i => i.Severity == Severity.BlocksTrial || (i.Severity == Severity.BlocksParking && i.Code != ReadinessCode.TrialNeeded)))
        {
            return Reply.Refuse(request.Id, Refusal.NotReady);
        }

        _status.State = ServiceState.Trial;
        _status.Parked = ParkedDetail.None;
        _status.Operation = OperationKind.Trial;
        _status.Step = OperationStep.Checking;
        _status.SecondsLeft = 180;
        _status.PausedForUpdate = false;
        _status.UpdateFinished = false;
        changedStatus = CloneStatus(_status);

        if (AutoCompleteOperations)
        {
            postReplyWork = RunAutoTrial;
        }

        return Reply.Accept(request.Id);
    }

    private Reply HandleCancelTrialLocked(Request request, out Status? changedStatus, out Action? postReplyWork)
    {
        changedStatus = null;
        postReplyWork = null;

        if (_status.State == ServiceState.RestartNeeded)
        {
            return Reply.Refuse(request.Id, Refusal.RestartNeeded);
        }

        if (_status.State != ServiceState.Trial)
        {
            return Reply.Refuse(request.Id, Refusal.NothingToDo);
        }

        _status.State = ServiceState.Normal;
        _status.Parked = ParkedDetail.None;
        _status.Operation = OperationKind.None;
        _status.Step = OperationStep.None;
        _status.SecondsLeft = null;
        _status.LastOperation = OperationKind.Trial;
        _status.LastOutcome = Outcome.Cancelled;
        _status.LastRefusal = Refusal.None;
        _status.LastFinished = DateTime.UtcNow;
        _status.Verdict = TrialVerdict.NoAnswer;
        changedStatus = CloneStatus(_status);
        return Reply.Accept(request.Id);
    }

    private Reply HandleParkLocked(Request request, out Status? changedStatus, out Action? postReplyWork)
    {
        changedStatus = null;
        postReplyWork = null;

        switch (_status.State)
        {
            case ServiceState.RestartNeeded:
                return Reply.Refuse(request.Id, Refusal.RestartNeeded);
            case ServiceState.Parking:
            case ServiceState.BringingBack:
            case ServiceState.Trial:
                return Reply.Refuse(request.Id, Refusal.Busy);
            case ServiceState.Parked:
                return Reply.Refuse(request.Id, Refusal.NothingToDo);
            case ServiceState.NeedsAttention:
                return Reply.Refuse(request.Id, Refusal.NotReady);
        }

        if (!_status.TrialPassed)
        {
            return Reply.Refuse(request.Id, Refusal.TrialNeeded);
        }

        _status.State = ServiceState.Parking;
        _status.Parked = ParkedDetail.None;
        _status.Operation = OperationKind.Park;
        _status.Step = OperationStep.Preparing;
        _status.SecondsLeft = 20;
        _status.PausedForUpdate = false;
        _status.UpdateFinished = false;
        changedStatus = CloneStatus(_status);

        if (AutoCompleteOperations)
        {
            postReplyWork = RunAutoPark;
        }

        return Reply.Accept(request.Id);
    }

    private Reply HandleBringBackLocked(Request request, out Status? changedStatus, out Action? postReplyWork)
    {
        changedStatus = null;
        postReplyWork = null;

        switch (_status.State)
        {
            case ServiceState.RestartNeeded:
                return Reply.Refuse(request.Id, Refusal.RestartNeeded);
            case ServiceState.Parking:
            case ServiceState.BringingBack:
            case ServiceState.Trial:
                return Reply.Refuse(request.Id, Refusal.Busy);
            case ServiceState.Normal:
                return Reply.Refuse(request.Id, Refusal.NothingToDo);
        }

        _status.State = ServiceState.BringingBack;
        _status.Parked = ParkedDetail.None;
        _status.Operation = OperationKind.BringBack;
        _status.Step = OperationStep.RestoringDriver;
        _status.SecondsLeft = 15;
        changedStatus = CloneStatus(_status);

        if (AutoCompleteOperations)
        {
            postReplyWork = RunAutoBringBack;
        }

        return Reply.Accept(request.Id);
    }

    private Reply HandlePauseForUpdateLocked(Request request, out Status? changedStatus, out Action? postReplyWork)
    {
        changedStatus = null;
        postReplyWork = null;

        switch (_status.State)
        {
            case ServiceState.RestartNeeded:
                return Reply.Refuse(request.Id, Refusal.RestartNeeded);
            case ServiceState.Parking:
            case ServiceState.BringingBack:
            case ServiceState.Trial:
                return Reply.Refuse(request.Id, Refusal.Busy);
            case ServiceState.NeedsAttention:
                return Reply.Refuse(request.Id, Refusal.NotReady);
        }

        if (_status.State == ServiceState.Normal)
        {
            _status.PausedForUpdate = true;
            _status.UpdateFinished = false;
            _status.LastOperation = OperationKind.PauseForUpdate;
            _status.LastOutcome = Outcome.Succeeded;
            _status.LastRefusal = Refusal.None;
            _status.LastFinished = DateTime.UtcNow;
            changedStatus = CloneStatus(_status);
            return Reply.Accept(request.Id);
        }

        _status.State = ServiceState.BringingBack;
        _status.Parked = ParkedDetail.None;
        _status.Operation = OperationKind.PauseForUpdate;
        _status.Step = OperationStep.RestoringDriver;
        _status.SecondsLeft = 15;
        _status.PausedForUpdate = true;
        _status.UpdateFinished = false;
        changedStatus = CloneStatus(_status);

        if (AutoCompleteOperations)
        {
            postReplyWork = RunAutoPauseForUpdate;
        }

        return Reply.Accept(request.Id);
    }

    private void RunAutoPark()
    {
        SleepStep();
        UpdateStatus(s =>
        {
            if (s.State != ServiceState.Parking) return;
            s.Step = OperationStep.SwappingDriver;
            s.SecondsLeft = 10;
        });
        SleepStep();
        UpdateStatus(s =>
        {
            if (s.State != ServiceState.Parking) return;
            s.State = ServiceState.Parked;
            s.Parked = ParkedDetail.TurningOff;
            s.Operation = OperationKind.None;
            s.Step = OperationStep.None;
            s.SecondsLeft = null;
            s.LastOperation = OperationKind.Park;
            s.LastOutcome = Outcome.Succeeded;
            s.LastRefusal = Refusal.None;
            s.LastFinished = DateTime.UtcNow;
        });
        SleepStep();
        UpdateStatus(s =>
        {
            if (s.State != ServiceState.Parked) return;
            s.Parked = ParkedDetail.Off;
            if (s.OnCharger == false) s.Watts = 6.1;
        });
    }

    private void RunAutoBringBack()
    {
        SleepStep();
        UpdateStatus(s =>
        {
            if (s.State != ServiceState.BringingBack) return;
            s.Step = OperationStep.Confirming;
            s.SecondsLeft = 5;
        });
        SleepStep();
        UpdateStatus(s =>
        {
            if (s.State != ServiceState.BringingBack) return;
            s.State = ServiceState.Normal;
            s.Parked = ParkedDetail.None;
            s.Operation = OperationKind.None;
            s.Step = OperationStep.None;
            s.SecondsLeft = null;
            s.LastOperation = OperationKind.BringBack;
            s.LastOutcome = Outcome.Succeeded;
            s.LastRefusal = Refusal.None;
            s.LastFinished = DateTime.UtcNow;
            if (s.OnCharger == false) s.Watts = 14.4;
        });
    }

    private void RunAutoPauseForUpdate()
    {
        SleepStep();
        UpdateStatus(s =>
        {
            if (s.State != ServiceState.BringingBack) return;
            s.State = ServiceState.Normal;
            s.Parked = ParkedDetail.None;
            s.Operation = OperationKind.None;
            s.Step = OperationStep.None;
            s.SecondsLeft = null;
            s.PausedForUpdate = true;
            s.UpdateFinished = false;
            s.LastOperation = OperationKind.PauseForUpdate;
            s.LastOutcome = Outcome.Succeeded;
            s.LastRefusal = Refusal.None;
            s.LastFinished = DateTime.UtcNow;
        });
    }

    private void RunAutoTrial()
    {
        var steps = new (OperationStep Step, int Seconds)[]
        {
            (OperationStep.WakingGpu, 165),
            (OperationStep.SwappingDriver, 150),
            (OperationStep.WaitingForPowerOff, 130),
            (OperationStep.WatchingSleep, 100),
            (OperationStep.CallingGpu, 75),
            (OperationStep.RestoringDriver, 50),
            (OperationStep.Confirming, 20),
        };

        foreach (var (step, seconds) in steps)
        {
            SleepStep();
            var stillInTrial = false;
            UpdateStatus(s =>
            {
                if (s.State != ServiceState.Trial) return;
                stillInTrial = true;
                s.Step = step;
                s.SecondsLeft = seconds;
            });
            if (!stillInTrial) return;
        }

        SleepStep();
        UpdateStatus(s =>
        {
            if (s.State != ServiceState.Trial) return;
            s.State = ServiceState.Normal;
            s.Parked = ParkedDetail.None;
            s.Operation = OperationKind.None;
            s.Step = OperationStep.None;
            s.SecondsLeft = null;
            s.TrialPassed = true;
            s.Verdict = TrialVerdict.Works;
            (s.TrialTurnedOff, s.TrialAsked, s.TrialWoke) = (true, 3, 0);
            s.LastOperation = OperationKind.Trial;
            s.LastOutcome = Outcome.Succeeded;
            s.LastRefusal = Refusal.None;
            s.LastFinished = DateTime.UtcNow;
        });
    }

    private void SleepStep()
    {
        if (AutoStepDelayMs > 0)
        {
            System.Threading.Thread.Sleep(AutoStepDelayMs);
        }
    }

    private static Status CreateBaseStatus(SigningRoute signing) => new()
    {
        State = ServiceState.Normal,
        Parked = ParkedDetail.None,
        Operation = OperationKind.None,
        Step = OperationStep.None,
        GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
        TrialPassed = false,
        Verdict = TrialVerdict.None,
        TracksWakes = true,
        OnCharger = false,
        BatteryPercent = 78,
        Watts = 14.8,
        ServiceVersion = "0.1.0-fake",
        Signing = signing,
    };

    private static WakeReport CreateDefaultWakes()
    {
        var now = DateTime.UtcNow;
        return new WakeReport
        {
            Tracking = true, TrackingSince = now.AddHours(-9), Watching = true, Since = now.AddHours(-9),
            Normal = new WakeTotals { Count = 41, SecondsWatched = 5 * 3600, SecondsAwake = 620 },
            Parked = new WakeTotals { Count = 2, SecondsWatched = 4 * 3600, SecondsAwake = 27 },
            Reasons = new[]
            {
                new WakeReason(GpuMode.Normal, WakeCause.Program, "PhotoEditor", 29), new WakeReason(GpuMode.Normal, WakeCause.WindowsManagement, "HardwareMonitor", 12),
                new WakeReason(GpuMode.Parked, WakeCause.ParkedDriver, null, 1), new WakeReason(GpuMode.Parked, WakeCause.Unknown, null, 1),
            },
            Log = new[]
            {
                new WakeEntry(now.AddMinutes(-50), GpuMode.Parked, WakeCause.Unknown, "SetupHost", 13.5), new WakeEntry(now.AddMinutes(-239), GpuMode.Parked, WakeCause.ParkedDriver, null, 13.4),
                new WakeEntry(now.AddMinutes(-250), GpuMode.Normal, WakeCause.Program, "PhotoEditor", 15.2), new WakeEntry(now.AddMinutes(-261), GpuMode.Normal, WakeCause.WindowsManagement, "HardwareMonitor", 13.5),
            },
        };
    }

    private static Diagnostics CreateDefaultDiagnostics() => new(new[]
    {
        new KeyValuePair<string, string>("Summary", "GPU Valet fake service 0.1.0-fake\nGPU: NVIDIA GeForce RTX 4070 Laptop GPU\nNo personal details are included."),
        new KeyValuePair<string, string>("Service log", "2026-12-28T00:00:00Z Ready (fake service)"),
    });

    public static Status CloneStatus(Status s) => new()
    {
        State = s.State,
        Parked = s.Parked,
        Operation = s.Operation,
        Step = s.Step,
        SecondsLeft = s.SecondsLeft,
        LastOperation = s.LastOperation,
        LastOutcome = s.LastOutcome,
        LastRefusal = s.LastRefusal,
        LastFinished = s.LastFinished,
        GpuName = s.GpuName,
        TrialPassed = s.TrialPassed,
        Verdict = s.Verdict,
        TrialTurnedOff = s.TrialTurnedOff,
        TrialAsked = s.TrialAsked,
        TrialWoke = s.TrialWoke,
        PausedForUpdate = s.PausedForUpdate,
        UpdateFinished = s.UpdateFinished,
        OriginalDriverMissing = s.OriginalDriverMissing,
        TracksWakes = s.TracksWakes,
        OnCharger = s.OnCharger,
        BatteryPercent = s.BatteryPercent,
        Watts = s.Watts,
        ServiceVersion = s.ServiceVersion,
        Signing = s.Signing,
    };
}
