using System;
using System.Collections.Generic;
using System.Linq;

namespace GpuValet.Contracts;

/// <summary>The two states in which wakes are recorded. While the service switches between them, nothing is counted.</summary>
public enum GpuMode
{
    /// <summary>NVIDIA's own driver, which lets the GPU sleep while nothing uses it.</summary>
    Normal,
    Parked,
}

/// <summary>What turned the GPU on.</summary>
public enum WakeCause
{
    /// <summary>Nobody could be named. The name, if there is one, is a program that was active just before: a hint, and no proof.</summary>
    Unknown,
    /// <summary>This program asked Windows for the GPU.</summary>
    Program,
    /// <summary>This program asked Windows Management about the GPU.</summary>
    WindowsManagement,
    Windows,
    /// <summary>Windows looked for new or changed hardware on the card or its slot.</summary>
    DeviceScan,
    /// <summary>This driver asked for a device of the card. Which program was behind it, if any, is not known.</summary>
    Driver,
    /// <summary>The parked driver turns the GPU off a second time, about 17 seconds after each start or wake.</summary>
    ParkedDriver,
    /// <summary>The laptop itself woke up, and its firmware turned the GPU on.</summary>
    PcWokeUp,
    /// <summary>GPU Valet asked which programs use the GPU. In the log, but not in the totals.</summary>
    GpuValet,
}

/// <summary>The slot, and everything that sits in it.</summary>
public enum CardPart { Slot, Gpu, Audio, Usb, Other }

/// <summary>One wake lasts from the moment the GPU is turned on until it and its slot are off again.</summary>
public sealed class WakeTotals
{
    public const double MinSecondsForRate = 30 * 60;
    public int Count { get; set; }
    /// <summary>How long this state was watched, without the time that the PC slept.</summary>
    public double SecondsWatched { get; set; }
    /// <summary>How much of it the GPU or its slot was on.</summary>
    public double SecondsAwake { get; set; }
    /// <summary>Wakes per hour, or null until enough time has been watched.</summary>
    public double? PerHour => SecondsWatched < MinSecondsForRate ? null : Count / (SecondsWatched / 3600);

    internal Fields ToFields() => new Fields().Set("count", Count).Set("secondsWatched", Math.Round(SecondsWatched, 1)).Set("secondsAwake", Math.Round(SecondsAwake, 1));
    internal static WakeTotals From(Fields? f) => f == null ? throw new ProtocolException("totals are missing")
        : new() { Count = f.Int("count"), SecondsWatched = f.OptionalNumber("secondsWatched") ?? 0, SecondsAwake = f.OptionalNumber("secondsAwake") ?? 0 };
}

public sealed class WakeReason
{
    public WakeReason(GpuMode mode, WakeCause cause, string? name, int count) => (Mode, Cause, Name, Count) = (mode, cause, name, count);
    public GpuMode Mode { get; }
    public WakeCause Cause { get; }
    public string? Name { get; }
    public int Count { get; }
}

public sealed class WakeEntry
{
    public WakeEntry(DateTime time, GpuMode mode, WakeCause cause, string? name, double? seconds, CardPart? first = null, string? details = null) =>
        (Time, Mode, Cause, Name, Seconds, First, Details) = (time, mode, cause, name, seconds, first, details);
    public DateTime Time { get; }
    public GpuMode Mode { get; }
    public WakeCause Cause { get; }
    /// <summary>Of a program or a driver, without its folder.</summary>
    public string? Name { get; }
    /// <summary>Null while it lasts, or if its end was not seen.</summary>
    public double? Seconds { get; }
    /// <summary>The part of the card that somebody needed first. Null if Windows did not say.</summary>
    public CardPart? First { get; }
    /// <summary>What Windows said about a wake while parked whose cause is not known. For whoever wants to find it out: not for display.</summary>
    public string? Details { get; }
}

/// <summary>How often the GPU was turned on, in each state, and by what.</summary>
public sealed class WakeReport
{
    /// <summary>True while wake tracking is switched on.</summary>
    public bool Tracking { get; set; }
    /// <summary>When tracking was last switched on, in UTC. Null while off.</summary>
    public DateTime? TrackingSince { get; set; }
    /// <summary>True only while events really arrive. False while off, or if Windows does not tell yet.</summary>
    public bool Watching { get; set; }
    /// <summary>When the count was last cleared, in UTC.</summary>
    public DateTime Since { get; set; }
    public WakeTotals Normal { get; set; } = new();
    public WakeTotals Parked { get; set; } = new();
    /// <summary>The most frequent first.</summary>
    public IReadOnlyList<WakeReason> Reasons { get; set; } = Array.Empty<WakeReason>();
    /// <summary>The newest first. Older ones are left out if it gets too long.</summary>
    public IReadOnlyList<WakeEntry> Log { get; set; } = Array.Empty<WakeEntry>();

    public WakeTotals Of(GpuMode mode) => mode == GpuMode.Parked ? Parked : Normal;

    public Fields ToFields() => new Fields().Set("tracking", Tracking).Set("trackingSince", TrackingSince)
        .Set("watching", Watching).Set("since", Since).Set("normal", Normal.ToFields()).Set("parked", Parked.ToFields())
        .Set("reasons", Reasons.Select(r => new Fields().Set("mode", r.Mode).Set("cause", r.Cause).Set("name", r.Name).Set("count", r.Count)))
        .Set("log", Log.Select(e => new Fields().Set("time", e.Time).Set("mode", e.Mode).Set("cause", e.Cause).Set("name", e.Name).Set("seconds", e.Seconds)
            .Set("first", e.First).Set("details", e.Details)));

    public static WakeReport From(Fields f) => new()
    {
        Tracking = f.Bool("tracking"), TrackingSince = f.OptionalTime("trackingSince"),
        Watching = f.Bool("watching"), Since = f.OptionalTime("since") ?? throw new ProtocolException("field since is missing"),
        Normal = WakeTotals.From(f.OptionalObject("normal")), Parked = WakeTotals.From(f.OptionalObject("parked")),
        Reasons = f.List("reasons").Select(r => new WakeReason(r.Enum<GpuMode>("mode"), r.Enum<WakeCause>("cause"), r.OptionalText("name"), r.Int("count"))).ToList(),
        Log = f.List("log").Select(e => new WakeEntry(e.OptionalTime("time") ?? throw new ProtocolException("field time is missing"),
            e.Enum<GpuMode>("mode"), e.Enum<WakeCause>("cause"), e.OptionalText("name"), e.OptionalNumber("seconds"),
            e.Has("first") ? e.Enum<CardPart>("first") : null, e.OptionalText("details"))).ToList(),
    };
}
