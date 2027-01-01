using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GpuValet.Contracts;
using GpuValet.Core;

namespace GpuValet.Cli;

/// <summary>valetctl. Options, output and exit codes are fixed in contracts/build-and-test.md, section 2.</summary>
internal sealed class App
{
    internal const string Help = @"valetctl - parks the NVIDIA GPU and brings it back

  valetctl status        what is going on
  valetctl check         is anything in the way? Changes nothing
  valetctl trial         find out in about 3 minutes whether parking works on this laptop
  valetctl park          park the GPU
  valetctl back          bring the GPU back
  valetctl pause         bring the GPU back for an NVIDIA update
  valetctl wakes         what turned the GPU on, and how often, normally and parked
  valetctl diagnostics   text for a bug report. It is not sent anywhere
  valetctl recover       bring the GPU back without the service. Needs administrator rights

Options
  --json                 one JSON object, for scripts
  --no-wait              do not wait until the GPU has been switched
  trial --accept <n>     you have read version <n> of the notes that 'valetctl trial' shows
  wakes --on             start counting what wakes the GPU
  wakes --off            stop counting what wakes the GPU (keeps the results)
  wakes --reset          start that count anew

Exit codes
  0  done, or there was nothing to do
  1  failed, cancelled or interrupted
  2  wrong use of this command line
  3  refused: something is in the way
  4  Windows has to restart. Run it again afterwards
  5  the service cannot be reached
  6  busy
  7  needs administrator rights
  8  the trial ended normally, but parking does not work here, or that is unclear";

    private readonly Func<Task<Stream>> _connect;
    private readonly Func<int> _recover;
    private readonly Func<bool> _isElevated;
    private readonly bool _canAsk;
    private readonly TextReader _in;
    private readonly TextWriter _out, _err;
    private bool _json, _noWait;
    private Command? _wakeAction;
    private int? _accept;

    public App(Func<Task<Stream>> connect, Func<int> recover, Func<bool> isElevated, bool canAsk, TextReader input, TextWriter output, TextWriter error) =>
        (_connect, _recover, _isElevated, _canAsk, _in, _out, _err) = (connect, recover, isElevated, canAsk, input, output, error);

    public App(Func<Task<System.IO.Pipes.NamedPipeClientStream>> connect, Func<int> recover, Func<bool> isElevated, bool canAsk, TextReader input, TextWriter output, TextWriter error)
        : this(async () => (Stream)await connect().ConfigureAwait(false), recover, isElevated, canAsk, input, output, error) { }

    /// <summary>How a command ended.</summary>
    private sealed class End
    {
        public int Code;
        public Refusal Refusal;
        public Outcome Outcome;
        public Fields? Data;
        public string Text = "";
    }

    public int Run(string[] args)
    {
        _json = args.Contains("--json");
        End end;
        try { end = Parse(args) is { } command ? Do(command) : new End { Code = ExitCodes.WrongUse, Text = Help }; }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            end = new End { Code = ExitCodes.NoService, Refusal = Refusal.Failed, Text = e is UnauthorizedAccessException
                ? "Another program answers in place of the GPU Valet service, so nothing was sent to it." : "The GPU Valet service cannot be reached. Is it running?" };
        }
        catch (ProtocolException e) { end = new End { Code = ExitCodes.Failed, Refusal = e.Refusal, Text = "The service did not answer as expected. Are both from the same version?" }; }
        Print(end);
        return end.Code;
    }

    private string? Parse(string[] args)
    {
        string? command = null;
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--json": break;
                case "--no-wait": _noWait = true; break;
                case "--on": if (!SetWake(Command.TrackWakes)) return null; break;
                case "--off": if (!SetWake(Command.StopTrackingWakes)) return null; break;
                case "--reset": if (!SetWake(Command.ResetWakes)) return null; break;
                case "--accept":
                    if (++i >= args.Length || !int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
                    _accept = n;
                    break;
                default:
                    if (command != null || args[i].StartsWith("-", StringComparison.Ordinal)) return null;
                    command = args[i];
                    break;
            }
        if (_accept != null && command != "trial") return null;
        if (_wakeAction != null && command != "wakes") return null;
        if (_noWait && command is not ("trial" or "park" or "back" or "pause")) return null;
        return command is "status" or "check" or "trial" or "park" or "back" or "pause" or "wakes" or "diagnostics" or "recover" ? command : null;

        bool SetWake(Command action)
        {
            if (_wakeAction != null) return false;
            _wakeAction = action;
            return true;
        }
    }

    private End Do(string command) => command switch
    {
        "status" => Ask(Command.GetStatus, d => Describe(Status.From(d))),
        "check" => Ask(Command.GetReadiness, d => Describe(Readiness.From(d))),
        "diagnostics" => Ask(Command.GetDiagnostics, d => string.Join("\n\n", Diagnostics.From(d).Sections.Select(s => $"== {s.Key}\n{s.Value}"))),
        "recover" => Recover(),
        "wakes" => _wakeAction is { } wake ? ChangeWakes(wake) : Ask(Command.GetWakes, d => Describe(WakeReport.From(d))),
        "trial" => Trial(),
        "park" => Operate(Command.Park),
        "back" => Operate(Command.BringBack),
        _ => Operate(Command.PauseForUpdate),
    };

    private End Ask(Command command, Func<Fields, string> describe)
    {
        using var link = Open();
        var reply = link.Ask(new Request(link.NextId(), command));
        return reply.Ok && reply.Data != null ? new End { Data = reply.Data, Text = describe(reply.Data) } : Refused(reply.Refusal, null);
    }

    private End ChangeWakes(Command command)
    {
        using var link = Open();
        var reply = link.Ask(new Request(link.NextId(), command));
        if (!reply.Ok) return Refused(reply.Refusal, null);
        return new End
        {
            Text = command switch
            {
                Command.TrackWakes => "Wake tracking is on.",
                Command.StopTrackingWakes => "Wake tracking is off. Earlier results are kept.",
                _ => "The count starts anew.",
            },
        };
    }

    // ---------------------------------------------------------------- operations

    private End Trial()
    {
        if (_accept != null) return Operate(Command.StartTrial, _accept);
        SigningRoute route;
        using (var link = Open()) route = link.Status().Signing;
        _err.WriteLine("Before you start the trial:\n");
        foreach (var p in Consent.Points(route)) _err.WriteLine("  - " + p);
        _err.WriteLine();
        if (!_canAsk)
        {
            _err.WriteLine($"If you agree, run: valetctl trial --accept {Consent.Version}");
            return Refused(Refusal.ConsentNeeded, null);
        }
        _err.Write("Type AGREE to continue: ");
        return _in.ReadLine()?.Trim() == "AGREE" ? Operate(Command.StartTrial, Consent.Version, route) : Refused(Refusal.ConsentNeeded, null);
    }

    /// <param name="agreedFor">The user read the notes of this signing route. Another version may have been installed since.</param>
    private End Operate(Command command, int? consent = null, SigningRoute? agreedFor = null)
    {
        using var link = Open();
        var before = link.Status();
        if (agreedFor != null && before.Signing != agreedFor) return Refused(Refusal.ConsentNeeded, before);
        var reply = link.Ask(new Request(link.NextId(), command, consent));
        // The answer counts, even if the connection ends right after it.
        if (!reply.Ok) return Refused(reply.Refusal, link.StatusIfThere());
        if (_noWait) return new End { Data = link.StatusIfThere()?.ToFields(), Text = "Started. 'valetctl status' tells how it goes." };
        return Finished(command, link.WaitUntilFinished(before.LastFinished, Show, KindOf(command)));
    }

    private static OperationKind KindOf(Command command) => command switch
    {
        Command.StartTrial => OperationKind.Trial, Command.Park => OperationKind.Park, Command.BringBack => OperationKind.BringBack, _ => OperationKind.PauseForUpdate,
    };

    private static End Finished(Command command, Status s)
    {
        var end = new End { Refusal = s.LastRefusal, Outcome = s.LastOutcome, Data = s.ToFields() };
        end.Code = s.LastOutcome switch
        {
            Outcome.Succeeded => command == Command.StartTrial && s.Verdict != TrialVerdict.Works ? ExitCodes.DoesNotWork : ExitCodes.Done,
            Outcome.RestartNeeded => ExitCodes.RestartNeeded,
            Outcome.Failed when s.State is ServiceState.RestartNeeded => ExitCodes.RestartNeeded,
            // It was accepted, and then the closer look found something. Nothing is changed in that case.
            Outcome.Failed => s.LastRefusal is Refusal.Failed or Refusal.None ? ExitCodes.Failed : CodeOf(s.LastRefusal),
            _ => ExitCodes.Failed,
        };
        var failed = end.Code != ExitCodes.Failed ? "" : s.LastOutcome switch
        {
            Outcome.Cancelled => "It was cancelled.\n",
            Outcome.Interrupted => "It was interrupted.\n",
            _ => "It did not work. 'valetctl diagnostics' shows the log, which says why.\n",
        };
        end.Text = end.Code == ExitCodes.Refused || end.Code == ExitCodes.Busy ? Describe(s.LastRefusal) : failed + Describe(s);
        return end;
    }

    /// <summary>The service first: it may be in the middle of something. Then the same work here, which also confirms the result.</summary>
    private End Recover()
    {
        if (!_isElevated()) return new End { Code = ExitCodes.NeedsElevation, Refusal = Refusal.Failed, Text = "This needs administrator rights. Open Terminal (Admin) and run it again." };
        var said = ServiceState.Normal;
        try { said = RecoverByService(); }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException or ObjectDisposedException or ProtocolException)
        { _err.WriteLine("The service does not answer. Going on without it."); }
        _err.WriteLine(said == ServiceState.Normal ? "Checking..." : "Bringing the GPU back...");
        var code = _recover();
        if (code == ExitCodes.Busy && said == ServiceState.RestartNeeded) code = ExitCodes.RestartNeeded;      // the service holds the lock on purpose
        return new End
        {
            Code = code,
            Refusal = code switch { ExitCodes.Done => Refusal.None, ExitCodes.RestartNeeded => Refusal.RestartNeeded, ExitCodes.Busy => Refusal.Busy, _ => Refusal.Failed },
            Outcome = code switch { ExitCodes.Done => Outcome.Succeeded, ExitCodes.RestartNeeded => Outcome.RestartNeeded, ExitCodes.Busy => Outcome.None, _ => Outcome.Failed },
            Text = code switch
            {
                ExitCodes.Done => "The original drivers are back, and nothing of GPU Valet's driver is left.",
                ExitCodes.RestartNeeded => "Restart Windows (choose Restart, not Shut down), then run this again.",
                ExitCodes.Busy => "Another program is switching the GPU. Wait a moment and try again.",
                _ => "The GPU is not fully back. Restart Windows and run this again. Details are in service.log.",
            },
        };
    }

    private ServiceState RecoverByService()
    {
        using var link = Open();
        var s = link.Status();
        if (s.Operation == OperationKind.Trial) link.Ask(new Request(link.NextId(), Command.CancelTrial));
        if (s.Operation != OperationKind.None) s = link.WaitUntilFinished(s.LastFinished, Show, orIdle: true);
        if (s.State == ServiceState.Normal || !link.Ask(new Request(link.NextId(), Command.BringBack)).Ok) return s.State;
        return link.WaitUntilFinished(s.LastFinished, Show, OperationKind.BringBack).State;
    }

    // ---------------------------------------------------------------- output

    private End Refused(Refusal why, Status? status) => new() { Code = CodeOf(why), Refusal = why, Data = status?.ToFields(), Text = Describe(why) };

    private static int CodeOf(Refusal why) => why switch
    {
        Refusal.None or Refusal.NothingToDo => ExitCodes.Done,
        Refusal.Busy => ExitCodes.Busy,
        Refusal.RestartNeeded => ExitCodes.RestartNeeded,
        Refusal.Failed or Refusal.BadRequest or Refusal.UnsupportedVersion => ExitCodes.Failed,
        _ => ExitCodes.Refused,
    };

    private void Print(End end)
    {
        if (!_json)
        {
            (end.Code is ExitCodes.Done or ExitCodes.DoesNotWork ? _out : _err).WriteLine(end.Text);
            return;
        }
        if (end.Code == ExitCodes.WrongUse) _err.WriteLine(end.Text);
        _out.WriteLine(new Fields().Set("ok", end.Code == ExitCodes.Done).Set("exitCode", end.Code).Set("refusal", end.Refusal).Set("outcome", end.Outcome).Set("data", end.Data).ToJson());
    }

    private OperationStep _shown;
    private void Show(Status s)
    {
        if (s.Step == _shown || s.Step == OperationStep.None) return;
        _shown = s.Step;
        _err.WriteLine(Describe(s.Step) + (s.SecondsLeft is > 20 ? $" (about {(s.SecondsLeft.Value + 9) / 10 * 10} seconds left)" : ""));
    }

    private static string Describe(OperationStep step) => step switch
    {
        OperationStep.Checking => "Checking...",
        OperationStep.WakingGpu => "Waking the GPU...",
        OperationStep.Preparing => "Preparing the driver...",
        OperationStep.SwappingDriver => "Switching the driver...",
        OperationStep.WaitingForPowerOff => "Waiting for the GPU to turn off...",
        OperationStep.WatchingSleep => "Checking that the GPU stays off...",
        OperationStep.CallingGpu => "Calling the GPU, to see that it stays off...",
        OperationStep.RestoringDriver => "Bringing the GPU back...",
        _ => "Checking that everything is back...",
    };

    private static string Describe(Refusal why) => why switch
    {
        Refusal.NotReady => "Something is in the way. 'valetctl check' says what.",
        Refusal.TrialNeeded => "Run 'valetctl trial' first. It has to pass with this GPU and BIOS version.",
        Refusal.ConsentNeeded => "The trial was not started. Read the current notes with 'valetctl trial'.",
        Refusal.GpuInUse => "Programs are using the GPU. Close them first. 'valetctl check' lists them.",
        Refusal.DisplayAttached => "A screen runs on the NVIDIA GPU. Unplug it, or choose Optimus or hybrid graphics.",
        Refusal.Busy => "Another switch is running. Wait a moment and try again.",
        Refusal.RestartNeeded => "Restart Windows first. Choose Restart, not Shut down.",
        Refusal.OtherAppActive => "BladeEco has the GPU off. Bring it back there first.",
        Refusal.SignatureProblem => "The driver files are not the right ones, or Windows did not accept them. Install GPU Valet again.",
        Refusal.NothingToDo => "There is nothing to do.",
        Refusal.UnsupportedVersion => "valetctl and the service are from different versions. Install GPU Valet again.",
        _ => "It did not work. Details are in the service log: 'valetctl diagnostics'.",
    };

    private static string Describe(Status s)
    {
        var lines = new List<string>
        {
            s.State switch
            {
                ServiceState.Normal => "The GPU is not parked.",
                ServiceState.Trial => "The trial is running.",
                ServiceState.Parking => "The GPU is being parked.",
                ServiceState.Parked => s.Parked switch
                {
                    ParkedDetail.Off => "The GPU is parked, and Windows reports it off.",
                    ParkedDetail.TurningOff => "The GPU is parked and turning off.",
                    _ => "The GPU is parked. Whether it is off is not known.",
                },
                ServiceState.Replaced => "Something, such as an NVIDIA update, replaced the parked driver. The GPU may be using power. Park it again, or bring it back.",
                ServiceState.BringingBack => "The GPU is being brought back.",
                ServiceState.RestartNeeded => "Windows has to restart. Choose Restart, not Shut down. The GPU is then brought back by itself.",
                _ => "The GPU could not be brought back, and a restart did not help. Run 'valetctl recover' as administrator.",
            },
        };
        if (s.OriginalDriverMissing) lines.Add("The original NVIDIA driver is no longer on this PC. Install it from NVIDIA or your laptop maker after you bring the GPU back.");
        if (s.Verdict != TrialVerdict.None)
            lines.Add(s.Verdict switch
            {
                TrialVerdict.Works => "Trial: parking works on this laptop.",
                TrialVerdict.DoesNotWork => "Trial: parking does not work on this laptop.",
                TrialVerdict.Unclear => "Trial: the result is unclear. Close other programs and try once more.",
                _ => "Trial: it stopped before there was an answer.",
            } + (s.TrialAsked is > 0 ? $" Called directly {s.TrialAsked} times, the parked GPU woke up {s.TrialWoke} times." : s.TrialTurnedOff == false ? " The GPU did not turn off." : ""));
        else lines.Add("No trial has run with this GPU and BIOS version.");
        if (s.PausedForUpdate) lines.Add(s.UpdateFinished ? "The NVIDIA update is finished. You can park the GPU again." : "Paused for an NVIDIA update.");
        if (s.OnCharger == false && s.Watts != null) lines.Add(FormattableString.Invariant($"The battery gives {s.Watts:0.0} W, {s.BatteryPercent}% left."));
        return string.Join("\n", lines);
    }

    private static string Describe(Readiness r)
    {
        var lines = r.Items.Select(i => (i.Severity switch { Severity.BlocksParking => "Blocks parking: ", Severity.BlocksTrial => "Blocks the trial: ", _ => "Note: " }) + Describe(i)).ToList();
        if (!r.Items.Any(i => i.Severity == Severity.BlocksParking))
            lines.Insert(0, r.Items.Any(i => i.Code == ReadinessCode.TrialNeeded) ? "Nothing is in the way, but a trial has to pass before you can park." : "Nothing blocks parking.");
        lines.Add("Firmware: " + r.Firmware switch
        {
            FirmwareHint.LooksSupported => "looks supported. Only the trial can tell.", FirmwareHint.LooksUnsupported => "looks unsupported. Only the trial can tell.", _ => "unknown. The trial finds out.",
        });
        return string.Join("\n", lines);
    }

    private static string Describe(WakeReport r)
    {
        var lines = new List<string>
        {
            r.Tracking
                ? r.TrackingSince is { } onSince
                    ? FormattableString.Invariant($"Wake tracking is on, since {onSince.ToLocalTime():yyyy-MM-dd HH:mm}.")
                    : "Wake tracking is on."
                : "Wake tracking is off. Run 'valetctl wakes --on' to switch it on.",
        };
        if (r.Tracking && !r.Watching)
            lines.Add("Nothing is being counted right now: Windows does not say when the GPU turns on. If this stays so, 'valetctl diagnostics' shows why.");
        lines.Add(FormattableString.Invariant($"Recorded since {r.Since.ToLocalTime():yyyy-MM-dd HH:mm}:"));
        foreach (GpuMode mode in Enum.GetValues(typeof(GpuMode)))
        {
            var t = r.Of(mode);
            var wakes = t.Count == 1 ? "1 wake" : FormattableString.Invariant($"{t.Count} wakes");
            if (t.SecondsWatched < 60)
                lines.Add(t.Count == 0 ? $"{Name(mode)}: not watched yet" : $"{Name(mode)}: {wakes} in under 1 min");
            else
            {
                var rate = t.PerHour is { } perHour ? FormattableString.Invariant($" ({perHour:0.0} per hour)") : "";
                lines.Add(FormattableString.Invariant($"{Name(mode)}: {wakes} in {FormatWatched(t.SecondsWatched)}{rate}, on for {100 * t.SecondsAwake / t.SecondsWatched:0.0}% of the time"));
            }
            lines.AddRange(r.Reasons.Where(x => x.Mode == mode).Take(10).Select(x => $"  {x.Count,5}  {Describe(x.Cause, x.Name)}"));
        }
        if (r.Log.Count > 0) lines.Add("Last wakes:");
        lines.AddRange(r.Log.Take(20).Select(e => FormattableString.Invariant($"  {e.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {Name(e.Mode),-6}  {(e.Seconds == null ? "" : FormattableString.Invariant($"{e.Seconds:0} s")),6}  {Describe(e.Cause, e.Name)}")));
        return string.Join("\n", lines);
    }

    private static string FormatWatched(double seconds) =>
        seconds < 3600 ? FormattableString.Invariant($"{(long)(seconds / 60)} min") : FormattableString.Invariant($"{seconds / 3600:0.0} h");

    private static string Name(GpuMode mode) => mode == GpuMode.Parked ? "Parked" : "Normal";

    private static string Describe(WakeCause cause, string? name) => cause switch
    {
        WakeCause.Program => name ?? "a program",
        WakeCause.WindowsManagement => (name ?? "a program") + ", through Windows Management",
        WakeCause.Windows => "Windows itself",
        WakeCause.DeviceScan => "Windows, looking for changed hardware",
        WakeCause.Driver => name == null ? "a driver" : $"a driver: {name}",
        WakeCause.ParkedDriver => "GPU Valet's parked driver, which turns the GPU off a second time",
        WakeCause.PcWokeUp => "the laptop woke up",
        WakeCause.GpuValet => "GPU Valet, to see which programs use the GPU (not counted)",
        _ => name == null ? "not known" : $"not known. {name} was active just before",
    };

    private static string Describe(ReadinessItem i) => i.Code switch
    {
        ReadinessCode.UnsupportedWindows => "this needs 64-bit Windows 11.",
        ReadinessCode.NotLaptop => "this PC is not a laptop.",
        ReadinessCode.NoNvidiaGpu => "no NVIDIA GPU was found.",
        ReadinessCode.SeveralNvidiaGpus => "there is more than one NVIDIA GPU. Unplug the external one.",
        ReadinessCode.NotNvidiaDriver => "the GPU is not using the NVIDIA driver.",
        ReadinessCode.DeviceNotWorking => $"{i.Subject} is disabled or not working. Look in Device Manager, or restart.",
        ReadinessCode.OriginalPackageMissing => $"the original driver of {i.Subject} is no longer on this PC, so it could not be put back.",
        ReadinessCode.SmartAppControlOn => "Smart App Control is on and would block the driver. Don't turn it off for this.",
        ReadinessCode.DisplayOnGpu => $"a screen runs on the NVIDIA GPU: {i.Subject}. Unplug it, or choose Optimus or hybrid graphics.",
        ReadinessCode.OtherAppActive => "BladeEco has the GPU off. Bring it back there first.",
        ReadinessCode.RestartPending => i.Subject == null ? "Windows is waiting for a restart." : $"Windows asks for a restart because of {i.Subject}.",
        ReadinessCode.JustStarted => "Windows has just started. Wait until it has been on for 6 minutes.",
        ReadinessCode.AppsUsingGpu => $"{i.Subject} is using the GPU. Close it.",
        ReadinessCode.GpuUsersUnknown => "the NVIDIA driver did not say which programs use the GPU. Try again in a moment, or restart.",
        ReadinessCode.TaskManagerOpen => "close Task Manager. It can crash when the GPU disappears.",
        ReadinessCode.UsbControllerOnGpu => $"{i.Subject}: whatever is plugged in there disconnects while the GPU is parked.",
        ReadinessCode.DriverFilesChanged => "the driver files are not the ones of this version. Install GPU Valet again.",
        _ => "the trial has not passed yet with this GPU and BIOS version.",
    };

    // ---------------------------------------------------------------- the service

    private Link Open() => new(_connect().GetAwaiter().GetResult());

    /// <summary>One conversation. Replies and status events come mixed.</summary>
    private sealed class Link : IDisposable
    {
        private static readonly TimeSpan ReplyWithin = TimeSpan.FromSeconds(60);
        private readonly Stream _pipe;
        private int _id;
        private bool _subscribed;
        private Status? _latest;
        public Link(Stream pipe) => _pipe = pipe;
        public int NextId() => ++_id;

        public Reply Ask(Request request)
        {
            Frame.WriteAsync(_pipe, request.ToFields()).GetAwaiter().GetResult();
            while (true)
            {
                var reply = Next(ReplyWithin);
                if (reply.Id == request.Id || reply.Id == null && !reply.Ok) return reply;
            }
        }

        public Status Status()
        {
            // Subscribed from the start, so that no change can be missed.
            var reply = Ask(new Request(NextId(), _subscribed ? Command.GetStatus : Command.Subscribe));
            if (!reply.Ok || reply.Data == null) throw new ProtocolException("no status", reply.Refusal);
            _subscribed = true;
            return Newer(Contracts.Status.From(reply.Data));
        }

        /// <summary>For an answer that is of use without it. Null if the connection has ended.</summary>
        public Status? StatusIfThere()
        {
            try { return Status(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or ProtocolException) { return null; }
        }

        /// <summary>An event can overtake the reply to a request that was sent before it.</summary>
        private Status Newer(Status s) => _latest = _latest != null && s.IsOlderThan(_latest) ? _latest : s;

        /// <param name="before">LastFinished from before: the operation has ended once it is another one.</param>
        /// <param name="kind">Of the operation that we started. Null for one that ran already.</param>
        public Status WaitUntilFinished(DateTime? before, Action<Status> show, OperationKind? kind = null, bool orIdle = false)
        {
            var s = Status();
            // Another client's operation may have ended since, just before ours began.
            if (s.Operation == kind) before = s.LastFinished;
            while (true)
            {
                show(s);
                if (s.LastFinished != before || orIdle && s.Operation == OperationKind.None) return s;
                Next(TimeSpan.FromMinutes(30));
                s = _latest!;
            }
        }

        private Reply Next(TimeSpan atMost)
        {
            using var late = new Timer(_ => _pipe.Dispose(), null, atMost, Timeout.InfiniteTimeSpan);      // ends the read
            var fields = Frame.ReadAsync(_pipe).GetAwaiter().GetResult() ?? throw new IOException("the service closed the connection");
            var reply = Reply.From(fields);
            if (reply.IsEvent && reply.Data != null) Newer(Contracts.Status.From(reply.Data));
            return reply;
        }

        public void Dispose() => _pipe.Dispose();
    }
}
