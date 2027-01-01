using System;
using System.Collections.Generic;
using System.Linq;

namespace GpuValet.Contracts;

public static class Protocol
{
    public const int Version = 1;
}

/// <summary>From a client to the service. The service reads these strictly.</summary>
public sealed class Request
{
    public Request(int id, Command command, int? consent = null)
    {
        if ((command == Command.StartTrial) != (consent != null)) throw new ProtocolException("consent goes with StartTrial, and only with it");
        (Id, Command, Consent) = (id, command, consent);
    }

    /// <summary>Chosen by the client. Comes back in the response.</summary>
    public int Id { get; }
    public Command Command { get; }
    /// <summary>StartTrial only: the version of the consent text that the user agreed to.</summary>
    public int? Consent { get; }

    public Fields ToFields() => new Fields().Set("v", Protocol.Version).Set("id", Id).Set("cmd", Command).Set("consent", Consent);

    public static Request From(Fields f)
    {
        // The version first: a newer client may send fields that this version does not know.
        if (f.Int("v") != Protocol.Version) throw new ProtocolException("other protocol version", Refusal.UnsupportedVersion);
        f.AllowOnly("v", "id", "cmd", "consent");
        return new Request(f.Int("id"), f.Enum<Command>("cmd"), f.OptionalInt("consent"));
    }
}

/// <summary>
/// From the service to a client. Either the response to a request, or a status event, which has no id.
/// Clients ignore fields they do not know.
/// </summary>
public sealed class Reply
{
    private Reply(int? id, Refusal refusal, Fields? data) => (Id, Refusal, Data) = (id, refusal, data);

    /// <summary>Null for an event, and for a request that was too broken to have an id.</summary>
    public int? Id { get; }
    public Refusal Refusal { get; }
    /// <summary>For an operation this means "started". How it went follows in the status.</summary>
    public bool Ok => Refusal == Refusal.None;
    public Fields? Data { get; }
    public bool IsEvent => Id == null && Ok;

    public static Reply Accept(int id, Fields? data = null) => new(id, Refusal.None, data);
    public static Reply Refuse(int? id, Refusal refusal) =>
        refusal == Refusal.None ? throw new ArgumentException("a refusal needs a reason") : new(id, refusal, null);
    public static Reply Event(Status status) => new(null, Refusal.None, status.ToFields());

    public Fields ToFields() => new Fields().Set("v", Protocol.Version).Set("id", Id).Set("refusal", Refusal).Set("data", Data);

    public static Reply From(Fields f)
    {
        if (f.Int("v") != Protocol.Version) throw new ProtocolException("other protocol version", Refusal.UnsupportedVersion);
        return new Reply(f.OptionalInt("id"), f.Enum<Refusal>("refusal"), f.OptionalObject("data"));
    }
}

/// <summary>Everything a client shows. Sent for GetStatus, for Subscribe, and after each change to subscribers.</summary>
public sealed class Status
{
    public ServiceState State { get; set; }
    public ParkedDetail Parked { get; set; }

    public OperationKind Operation { get; set; }
    public OperationStep Step { get; set; }
    /// <summary>Estimate for the whole operation. Null if there is none.</summary>
    public int? SecondsLeft { get; set; }

    public OperationKind LastOperation { get; set; }
    public Outcome LastOutcome { get; set; }
    /// <summary>Why the last operation did not succeed.</summary>
    public Refusal LastRefusal { get; set; }
    public DateTime? LastFinished { get; set; }

    public string? GpuName { get; set; }
    /// <summary>True if a trial passed with this GPU and this BIOS version.</summary>
    public bool TrialPassed { get; set; }
    public TrialVerdict Verdict { get; set; }
    /// <summary>In the trial that the verdict is from: did the parked GPU and its slot turn off? Null if not known, as with a trial of an older version.</summary>
    public bool? TrialTurnedOff { get; set; }
    /// <summary>How often the parked GPU was called directly, and how often that turned it on.</summary>
    public int? TrialAsked { get; set; }
    public int? TrialWoke { get; set; }

    /// <summary>The GPU was brought back for an NVIDIA update.</summary>
    public bool PausedForUpdate { get; set; }
    /// <summary>A new NVIDIA driver is installed and working, so the app can offer to park again.</summary>
    public bool UpdateFinished { get; set; }

    /// <summary>While parked: the original NVIDIA package is no longer on this PC, so the GPU cannot simply be brought back.</summary>
    public bool OriginalDriverMissing { get; set; }

    /// <summary>True while wake tracking is switched on.</summary>
    public bool TracksWakes { get; set; }

    public bool? OnCharger { get; set; }
    public int? BatteryPercent { get; set; }
    /// <summary>What the battery gives now. Null on the charger, or if it cannot be read.</summary>
    public double? Watts { get; set; }

    public string ServiceVersion { get; set; } = "";
    public SigningRoute Signing { get; set; }

    /// <summary>
    /// Counts up. Replies and events can overtake each other, so within a connection a client drops a status with a lower
    /// number than the last one it got. Null if the service does not say.
    /// </summary>
    public int? Order { get; set; }

    /// <summary>True if the other one was made later.</summary>
    public bool IsOlderThan(Status? other) => Order < other?.Order;

    public Fields ToFields() => new Fields()
        .Set("state", State).Set("parked", Parked)
        .Set("operation", Operation).Set("step", Step).Set("secondsLeft", SecondsLeft)
        .Set("lastOperation", LastOperation).Set("lastOutcome", LastOutcome).Set("lastRefusal", LastRefusal).Set("lastFinished", LastFinished)
        .Set("gpuName", GpuName).Set("trialPassed", TrialPassed).Set("verdict", Verdict)
        .Set("trialTurnedOff", TrialTurnedOff).Set("trialAsked", TrialAsked).Set("trialWoke", TrialWoke)
        .Set("pausedForUpdate", PausedForUpdate).Set("updateFinished", UpdateFinished)
        .Set("originalDriverMissing", OriginalDriverMissing)
        .Set("tracksWakes", TracksWakes)
        .Set("onCharger", OnCharger).Set("batteryPercent", BatteryPercent).Set("watts", Watts)
        .Set("serviceVersion", ServiceVersion).Set("signing", Signing).Set("order", Order);

    public static Status From(Fields f) => new()
    {
        State = f.Enum<ServiceState>("state"), Parked = f.Enum<ParkedDetail>("parked"),
        Operation = f.Enum<OperationKind>("operation"), Step = f.Enum<OperationStep>("step"), SecondsLeft = f.OptionalInt("secondsLeft"),
        LastOperation = f.Enum<OperationKind>("lastOperation"), LastOutcome = f.Enum<Outcome>("lastOutcome"),
        LastRefusal = f.Enum<Refusal>("lastRefusal"), LastFinished = f.OptionalTime("lastFinished"),
        GpuName = f.OptionalText("gpuName"), TrialPassed = f.Bool("trialPassed"), Verdict = f.Enum<TrialVerdict>("verdict"),
        TrialTurnedOff = f.Has("trialTurnedOff") ? f.Bool("trialTurnedOff") : null, TrialAsked = f.OptionalInt("trialAsked"), TrialWoke = f.OptionalInt("trialWoke"),
        PausedForUpdate = f.Bool("pausedForUpdate"), UpdateFinished = f.Bool("updateFinished"),
        OriginalDriverMissing = f.Bool("originalDriverMissing"),
        TracksWakes = f.Bool("tracksWakes"),
        OnCharger = f.Has("onCharger") ? f.Bool("onCharger") : null,
        BatteryPercent = f.OptionalInt("batteryPercent"), Watts = f.OptionalNumber("watts"),
        ServiceVersion = f.Text("serviceVersion"), Signing = f.Enum<SigningRoute>("signing"), Order = f.OptionalInt("order"),
    };
}

public sealed class ReadinessItem
{
    public ReadinessItem(ReadinessCode code, Severity severity, string? subject = null) => (Code, Severity, Subject) = (code, severity, subject);
    public ReadinessCode Code { get; }
    public Severity Severity { get; }
    /// <summary>What it is about, such as a device or app name. Never a full device ID.</summary>
    public string? Subject { get; }
}

public sealed class Readiness
{
    public Readiness(FirmwareHint firmware, IReadOnlyList<ReadinessItem> items) => (Firmware, Items) = (firmware, items);
    public FirmwareHint Firmware { get; }
    public IReadOnlyList<ReadinessItem> Items { get; }

    public Fields ToFields() => new Fields().Set("firmware", Firmware)
        .Set("items", Items.Select(i => new Fields().Set("code", i.Code).Set("severity", i.Severity).Set("subject", i.Subject)));

    public static Readiness From(Fields f) => new(f.Enum<FirmwareHint>("firmware"),
        f.List("items").Select(i => new ReadinessItem(i.Enum<ReadinessCode>("code"), i.Enum<Severity>("severity"), i.OptionalText("subject"))).ToList());
}

public sealed class GpuUser
{
    public GpuUser(int processId, string name, bool system) => (ProcessId, Name, System) = (processId, name, system);
    /// <summary>For the app, which closes it as the user. The service never takes one back.</summary>
    public int ProcessId { get; }
    public string Name { get; }
    /// <summary>Part of Windows. The app must not offer to close it.</summary>
    public bool System { get; }
}

public sealed class GpuUsers
{
    public GpuUsers(bool gpuAsleep, IReadOnlyList<GpuUser> users) => (GpuAsleep, Users) = (gpuAsleep, users);
    /// <summary>Then nothing is using it, and it was not woken up to ask.</summary>
    public bool GpuAsleep { get; }
    public IReadOnlyList<GpuUser> Users { get; }

    public Fields ToFields() => new Fields().Set("gpuAsleep", GpuAsleep)
        .Set("users", Users.Select(u => new Fields().Set("pid", u.ProcessId).Set("name", u.Name).Set("system", u.System)));

    public static GpuUsers From(Fields f) => new(f.Bool("gpuAsleep"),
        f.List("users").Select(u => new GpuUser(u.Int("pid"), u.Text("name"), u.Bool("system"))).ToList());
}

public sealed class Diagnostics
{
    public Diagnostics(IReadOnlyList<KeyValuePair<string, string>> sections) => Sections = sections;
    /// <summary>Title and text. The service shortens the oldest log lines until it all fits in one message.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Sections { get; }

    public Fields ToFields() => new Fields().Set("sections", Sections.Select(s => new Fields().Set("title", s.Key).Set("text", s.Value)));

    public static Diagnostics From(Fields f) => new(
        f.List("sections").Select(s => new KeyValuePair<string, string>(s.Text("title"), s.Text("text"))).ToList());
}
