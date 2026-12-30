using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

[TestClass]
public class DiagnosticsTests
{
    private sealed class Source : IReportSource
    {
        public List<KeyValuePair<string, string>> TheFacts = new();
        public List<string> Hide = new(), TheLog = new(), Setup = new();
        public IReadOnlyList<KeyValuePair<string, string>> Facts() => TheFacts;
        public IReadOnlyList<string> Private() => Hide;
        public IReadOnlyList<string> Log() => TheLog;
        public IReadOnlyList<string> SetupLog() => Setup;
    }

    private static Diagnostics Report(FakeWindows w, Source source)
    {
        var valet = new Valet(w.World(), w, "1.0", v => DiagnosticsReport.Build(v, source), work => work());
        valet.Start();
        return Diagnostics.From(valet.Handle(new Request(1, Command.GetDiagnostics)).Data!);
    }
    private static string Text(Diagnostics d) => string.Join("\n", d.Sections.Select(s => s.Key + "\n" + s.Value));

    /// <summary>Everything that section 7 of SPEC.md lists, planted in every place that a report reads.</summary>
    [TestMethod]
    public void NothingPersonalIsInTheReport()
    {
        const string user = "Zoë Quillfeather", login = "zquill", pc = "QUILL-LAPTOP", serial = "PF4X9ZK2", uuid = "4C4C4544-0051-3910-8052-B4C04F583533", domain = "corp.quill.example",
            sid = "S-1-5-21-1004336348-1177238915-682003330-1001", mac = "A4:5E:60:C2:19:0F", ip = "192.168.17.42", ip6 = "fe80::1c2d:3e4f:5a6b:7c8d", mail = "zoe@quill.example",
            end = "4&1A2B3C4D&0&0008", usb = "0123456789ABCDEF";
        const string short2 = "Jo", colleague = "someone.else";      // a name too short to look for, and one that nobody told us
        var secrets = new[] { $@"Users\\{short2}\\", colleague, user, login, pc, serial, uuid, "corp.quill", sid, "682003330", mac, "A4-5E-60-C2-19-0F", ip, ip6, "zoe@", "1A2B3C4D", usb };
        var planted = new[]
        {
            $@"cmd: C:\Users\{login}\Downloads\setup.exe", $@"Opened C:\Users\{user}\x for {pc}\{login}", $"serial {serial}, board {uuid}", $"account {sid} on {domain}", $"adapter {mac} / {mac.Replace(':', '-')} {ip} [{ip6}]",
            $"mail {mail}", $"mail {colleague}@{domain}", $@"json {{""path"":""C:\\Users\\{short2}\\x""}}", $@"device PCI\VEN_10DE&DEV_28E0&SUBSYS_11111043&REV_A1\{end} started", $@"json {{""id"":""PCI\\VEN_10DE&DEV_28E0\\{end}""}}", $@"USB\VID_046D&PID_C52B\{usb}",
            $@"\\?\PCI#VEN_10DE&DEV_28E0#{end}#{{guid}}",
        };
        var source = new Source { Hide = { user, login, pc, serial, uuid, domain, "", "ab" }, TheLog = planted.ToList(), Setup = planted.ToList() };
        source.TheFacts.Add(new("Maker", $"Maker of {serial}"));
        source.TheFacts.Add(new("Model", $"{pc} Pro 16"));
        foreach (var w in new[] { new FakeWindows(), Helpers.Parked() })
        {
            w.Screens.Add($@"DISPLAY\X\{end}");
            w.Bios = "1.07 " + serial;
            w.Devs[FakeWindows.Audio].Name = $"{login}'s audio";
            w.Devs[FakeWindows.Audio].Works = false;      // its name then shows up in the readiness check
            var text = Text(Report(w, source));
            foreach (var secret in secrets) Assert.IsFalse(text.IndexOf(secret, StringComparison.OrdinalIgnoreCase) >= 0, $"'{secret}' is in the report:\n{text}");

            // It is still of use.
            foreach (var needed in new[] { @"PCI\VEN_10DE&DEV_28E0&SUBSYS_11111043&REV_A1", "32.0.15.7000", "Pro 16", "1.07", "Firmware: LooksSupported", "power D" }) StringAssert.Contains(text, needed);
        }
    }

    [TestMethod]
    public void VersionsAreNotTakenForAddresses()
    {
        var s = new Scrubber(Array.Empty<string>());
        foreach (var fine in new[] { "driver oem7.inf 32.0.15.7000, service nvlddmkm", "Windows 26100.1742", "driver oem7.inf 10.0.1.5, x", "at 12:34:56.789", "2026-12-28 10:11:12.123Z  Park started", "0xE0000242" })
            Assert.AreEqual(fine, s.Clean(fine));
        Assert.AreEqual("[removed]", s.Clean("10.0.1.5"));
    }

    [TestMethod]
    public void TheOldestLogLinesGoIfItDoesNotFit()
    {
        var source = new Source { TheLog = Enumerable.Range(0, 5000).Select(i => $"line {i:0000} \"ü\" \\ {new string('x', 40)}").ToList(), Setup = Enumerable.Range(0, 300).Select(i => $"setup {i}").ToList() };
        var w = new FakeWindows();
        var valet = new Valet(w.World(), w, "1.0", v => DiagnosticsReport.Build(v, source), work => work());
        valet.Start();
        var reply = valet.Handle(new Request(int.MaxValue, Command.GetDiagnostics));
        var bytes = Encoding.UTF8.GetByteCount(reply.ToFields().ToJson());
        Assert.IsTrue(bytes is <= Frame.MaxBytes and > Frame.MaxBytes / 2, $"{bytes} bytes");
        var log = Diagnostics.From(reply.Data!).Sections.Last().Value;
        StringAssert.Contains(log, "line 4999");
        Assert.IsFalse(log.Contains("line 0000"));
    }

    [TestMethod]
    public void OnePartThatFailsDoesNotSpoilTheRest()
    {
        var w = new FakeWindows();
        var d = Report(w, new Source { TheFacts = null! });
        StringAssert.Contains(Text(d), "Not available");
        StringAssert.Contains(Text(d), "NVIDIA GeForce Test");
    }
}
