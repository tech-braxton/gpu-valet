using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using GpuValet.Contracts;

namespace GpuValet.Core;

/// <summary>What a report needs from the PC, apart from what the engine knows. Reads only.</summary>
internal interface IReportSource
{
    /// <summary>Name and value, such as the maker and model.</summary>
    IReadOnlyList<KeyValuePair<string, string>> Facts();
    /// <summary>Names and numbers that must never be in a report: of users, this PC, its network, its parts.</summary>
    IReadOnlyList<string> Private();
    /// <summary>Of service.log, oldest first.</summary>
    IReadOnlyList<string> Log();
    /// <summary>What Windows' device installer said about our package.</summary>
    IReadOnlyList<string> SetupLog();
}

/// <summary>Text for a bug report. It is shown to the user before it is saved, and nobody sends it anywhere.</summary>
internal static class DiagnosticsReport
{
    public static Diagnostics Build(Valet valet, IReportSource source)
    {
        var w = valet.World;
        var clean = new Scrubber(source.Private());
        var s = valet.GetStatus();
        var sections = new List<KeyValuePair<string, string>>();
        void Add(string title, Func<IEnumerable<string>> lines)
        {
            string text;
            try { text = string.Join("\n", lines()); }
            catch (Exception e) { text = "Not available: " + e.GetType().Name; }
            sections.Add(new(title, clean.Clean(text)));
        }

        Add("GPU Valet", () => new[] { $"Version {s.ServiceVersion}, signing {s.Signing}", $"State {s.State} {s.Parked}, now {s.Operation} {s.Step}",
            $"Last: {s.LastOperation}, {s.LastOutcome}, {s.LastRefusal}, {s.LastFinished:u}", $"Trial passed: {s.TrialPassed}, verdict {s.Verdict}, turned off {s.TrialTurnedOff}, called {s.TrialAsked} times, woke {s.TrialWoke} times",
            $"Paused for update: {s.PausedForUpdate}, finished {s.UpdateFinished}, original driver missing: {s.OriginalDriverMissing}",
            "Data folder: " + (w.Problem ?? "in order") });
        Add("PC", () => source.Facts().Select(f => f.Key + ": " + f.Value).Concat(new[] { "BIOS: " + w.Pc.BiosVersion(), $"Windows has been on for {w.Clock.Seconds / 60:0} minutes" }));
        Add("Devices", () => Devices(w));
        Add("Saved state", () => State(w));
        Add("Readiness", () =>
        {
            var reply = valet.Handle(new Request(0, Command.GetReadiness));
            if (reply.Data == null) return new[] { reply.Refusal.ToString() };
            var r = Readiness.From(reply.Data);
            return new[] { "Firmware: " + r.Firmware }.Concat(r.Items.Select(i => $"{i.Code} ({i.Severity}) {i.Subject}"));
        });
        var log = source.Log().Select(clean.Clean).ToList();
        var setup = source.SetupLog().Select(clean.Clean).ToList();
        return Fit(sections, setup, log);
    }

    private static IEnumerable<string> Devices(World w)
    {
        var slots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in w.Devices.NvidiaDevices())
        {
            var d = w.Devices.Read(id);
            if (d == null) continue;
            slots.Add(d.Parent);
            yield return $"{d.Name}: {DeviceIds.Short(d.Id)}, class {DeviceIds.PciClass(d.HardwareIds)}, {d.Health}{(d.Starting ? ", starting" : "")}{(d.NeedsRestart ? ", needs a restart" : "")}";
            yield return $"    driver {d.Inf} {d.DriverVersion}, service {d.Service}, runs {string.Join(" ", d.Stack)}, power D{w.Devices.PowerState(id)}, stored: {w.Drivers.IsStored(d.Inf)}";
            if (d.IdleStatus != null) yield return $"    parked driver: settings 0x{d.IdleStatus:X8}, extra cycles {d.Cycles}";
        }
        foreach (var slot in slots) yield return $"Slot: {DeviceIds.Short(slot)}, power D{w.Devices.PowerState(slot)}, {string.Join(" ", w.Devices.Read(slot)?.LocationPaths ?? Array.Empty<string>())}";
        yield return "Our packages: " + string.Join(", ", w.Drivers.OurPackages().DefaultIfEmpty("none"));
    }

    private static IEnumerable<string> State(World w)
    {
        var loaded = w.State.Load();
        yield return loaded.Kind.ToString();
        if (loaded.State is not { } s) yield break;
        yield return $"{s.Phase}, keep parked {s.KeepParked}, stuck {s.Stuck}, this Windows start {s.BootId == w.Pc.BootId}, since {s.Since:u}, certificates {s.Trust.Count}";
        foreach (var d in s.Devices) yield return $"{d.Kind}: {DeviceIds.Short(d.Id)}, {d.Inf}, {d.Service}, settings {d.D3cold.Count}";
    }

    /// <summary>One message holds 64 KB. The oldest log lines go first.</summary>
    private static Diagnostics Fit(List<KeyValuePair<string, string>> sections, List<string> setup, List<string> log)
    {
        while (true)
        {
            var all = new Diagnostics(sections.Concat(new KeyValuePair<string, string>[]
                { new("Windows' device installer", string.Join("\n", setup)), new("Log", string.Join("\n", log)) }).ToList());
            if (Encoding.UTF8.GetByteCount(Reply.Accept(int.MaxValue, all.ToFields()).ToFields().ToJson()) <= Frame.MaxBytes || setup.Count + log.Count == 0) return all;
            var from = setup.Count > log.Count / 2 ? setup : log;
            from.RemoveRange(0, Math.Max(1, from.Count / 10));
        }
    }
}

/// <summary>Takes out what could tell who somebody is.</summary>
internal sealed class Scrubber
{
    private const string Hidden = "[removed]";
    private static readonly Regex
        // The last part of a device ID. It can hold a serial number, and differs on every PC.
        Device = Make(@"\b(ACPI|BTHENUM|BTHLE|DISPLAY|HDAUDIO|HID|MONITOR|NVME|PCI|PCIP|ROOT|SCSI|SD|STORAGE|SWD|UEFI|USB|USBSTOR)(\\|\\\\|\#)([^\\\s""',;#|]+)(\\|\\\\|\#)[^\\\s""',;|)\]]+"),
        Folder = Make(@"([\\/]Users[\\/]+)[^\\/\r\n""<>|:*?]+"),
        Sid = Make(@"\bS-1-\d+(-\d+){2,}"),
        Mac = Make(@"\b[0-9a-f]{2}([:-][0-9a-f]{2}){5}\b"),
        Ip4 = Make(@"(?<![\d.])(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?![\d.])"),
        MaybeIp6 = Make(@"(?<![\w:.])[0-9a-f:]*:[0-9a-f]*:[0-9a-f:]*(?![\w:])"),
        Mail = Make(@"[\w.+-]+@[\w-]+(\.[\w-]+)+");
    private readonly Regex? _private;

    /// <param name="hide">Names and numbers of this PC and its users. Very short ones would hit ordinary words.</param>
    public Scrubber(IEnumerable<string> hide)
    {
        var all = hide.Select(h => h?.Trim() ?? "").Where(h => h.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(h => h.Length).ToList();
        if (all.Count > 0) _private = Make(@"(?<![A-Za-z0-9])(?:" + string.Join("|", all.Select(Regex.Escape)) + @")(?![A-Za-z0-9])");
    }

    private static Regex Make(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    public string Clean(string text)
    {
        text = Mail.Replace(text, Hidden);      // first, and as a whole: without its domain, the name in front would not be recognized
        text = Folder.Replace(text, "$1" + Hidden);
        if (_private != null) text = _private.Replace(text, Hidden);
        text = Device.Replace(text, "$1$2$3$4…");
        text = Sid.Replace(text, Hidden);
        text = Mac.Replace(text, Hidden);
        // A time of day looks similar, so let .NET decide.
        text = MaybeIp6.Replace(text, m => System.Net.IPAddress.TryParse(m.Value, out _) ? Hidden : m.Value);
        // A driver version, such as 32.0.15.7000, does not fit this pattern: its last part is too large. Others are kept by their label.
        return Regex.Replace(text, @"(?<label>driver \S+ )?" + Ip4, m => m.Groups["label"].Success ? m.Value : Hidden, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
