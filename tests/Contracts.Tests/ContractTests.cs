using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Contracts.Tests;

[TestClass]
public class ContractTests
{
    private static async Task<Fields?> Read(byte[] bytes) => await Frame.ReadAsync(new MemoryStream(bytes));
    private static byte[] Raw(byte[] body, int? length = null) => BitConverter.GetBytes(length ?? body.Length).Concat(body).ToArray();
    private static byte[] Raw(string json) => Raw(Encoding.UTF8.GetBytes(json));
    private static async Task<Fields> OverTheWire(Fields f)
    {
        var s = new MemoryStream();
        await Frame.WriteAsync(s, f);
        s.Position = 0;
        return (await Frame.ReadAsync(s))!;
    }
    private static Request Parse(string json) => Request.From(Fields.Parse(json));
    private static void Refused(string json, Refusal why = Refusal.BadRequest) =>
        Assert.AreEqual(why, Assert.ThrowsException<ProtocolException>(() => Parse(json), json).Refusal, json);

    [TestMethod]
    public async Task EveryRequestSurvivesTheWire()
    {
        foreach (Command c in Enum.GetValues(typeof(Command)))
        {
            var r = Request.From(await OverTheWire(new Request(7, c, c == Command.StartTrial ? 3 : null).ToFields()));
            Assert.AreEqual(7, r.Id);
            Assert.AreEqual(c, r.Command);
            Assert.AreEqual(c == Command.StartTrial ? 3 : (int?)null, r.Consent);
        }
    }

    [TestMethod]
    public async Task FullStatusSurvivesTheWire()
    {
        var sent = new Status
        {
            State = ServiceState.Parked, Parked = ParkedDetail.Off, Operation = OperationKind.Trial, Step = OperationStep.CallingGpu,
            SecondsLeft = 90, LastOperation = OperationKind.Park, LastOutcome = Outcome.Failed, LastRefusal = Refusal.GpuInUse,
            LastFinished = new DateTime(2026, 12, 28, 1, 2, 3, 456, DateTimeKind.Utc), GpuName = "GPU \"ü\" \\ 名", TrialPassed = true,
            Verdict = TrialVerdict.Works, TrialTurnedOff = true, TrialAsked = 4, TrialWoke = 1, PausedForUpdate = true, UpdateFinished = true, OriginalDriverMissing = true,
            TracksWakes = true,
            OnCharger = false, BatteryPercent = 71, Watts = 4.25, ServiceVersion = "0.1.0", Signing = SigningRoute.PublicCertificate, Order = 12,
        };
        var reply = Reply.From(await OverTheWire(Reply.Event(sent).ToFields()));
        Assert.IsTrue(reply.IsEvent);
        var got = Status.From(reply.Data!);
        foreach (var p in typeof(Status).GetProperties()) Assert.AreEqual(p.GetValue(sent), p.GetValue(got), p.Name);
    }

    [TestMethod]
    public void AStatusWithoutANumberIsNeverOld()
    {
        Status S(int? order) => new() { Order = order };
        Assert.IsTrue(S(1).IsOlderThan(S(2)));
        foreach (var (one, other) in new[] { (S(2), S(1)), (S(1), S(1)), (S(null), S(1)), (S(1), S(null)), (S(1), null) }) Assert.IsFalse(one.IsOlderThan(other));
    }

    [TestMethod]
    public async Task EmptyStatusSurvivesTheWire()
    {
        var got = Status.From(await OverTheWire(new Status().ToFields()));
        foreach (var p in typeof(Status).GetProperties()) Assert.AreEqual(p.GetValue(new Status()), p.GetValue(got), p.Name);

        // Missing tracksWakes from an older service defaults to false.
        var json = new Status().ToFields().ToJson().Replace(",\"tracksWakes\":false", "").Replace("\"tracksWakes\":false,", "");
        Assert.IsFalse(json.Contains("tracksWakes"));
        Assert.IsFalse(Status.From(Fields.Parse(json)).TracksWakes);
    }

    [TestMethod]
    public async Task ListsSurviveTheWire()
    {
        var ready = Readiness.From(await OverTheWire(new Readiness(FirmwareHint.LooksSupported, new[]
            { new ReadinessItem(ReadinessCode.TaskManagerOpen, Severity.BlocksTrial), new ReadinessItem(ReadinessCode.DeviceNotWorking, Severity.BlocksParking, "Audio") }).ToFields()));
        Assert.AreEqual(FirmwareHint.LooksSupported, ready.Firmware);
        Assert.AreEqual("TaskManagerOpen,DeviceNotWorking", string.Join(",", ready.Items.Select(i => i.Code)));
        Assert.IsNull(ready.Items[0].Subject);
        Assert.AreEqual("Audio", ready.Items[1].Subject);

        var users = GpuUsers.From(await OverTheWire(new GpuUsers(false, new[] { new GpuUser(42, "game", false), new GpuUser(4, "dwm", true) }).ToFields()));
        Assert.AreEqual(42, users.Users[0].ProcessId);
        Assert.IsTrue(users.Users[1].System);
        Assert.AreEqual(0, GpuUsers.From(await OverTheWire(new GpuUsers(true, Array.Empty<GpuUser>()).ToFields())).Users.Count);
    }

    [TestMethod]
    public async Task WakesSurviveTheWire()
    {
        var time = new DateTime(2026, 12, 31, 1, 2, 3, 456, DateTimeKind.Utc);
        var sinceOn = time.AddMinutes(5);
        var sent = new WakeReport
        {
            Tracking = true, TrackingSince = sinceOn,
            Watching = true, Since = time, Normal = new() { Count = 7, SecondsWatched = 3600.5, SecondsAwake = 91.2 }, Parked = new() { Count = 1, SecondsWatched = 1799 },
            Reasons = new[] { new WakeReason(GpuMode.Normal, WakeCause.Program, "App \"\u00fc\"", 7) },
            Log = new[] { new WakeEntry(time, GpuMode.Parked, WakeCause.Unknown, null, null), new WakeEntry(time, GpuMode.Normal, WakeCause.Program, "App", 13.5, CardPart.Audio, "stack a < b") },
        };
        var wire = await OverTheWire(sent.ToFields());
        Assert.IsFalse(wire.ToJson().Contains("perHour"), "computed only, not in JSON");
        var got = WakeReport.From(wire);
        Assert.AreEqual((true, (DateTime?)sinceOn, true, time, 7, 3600.5, 91.2, 1),
            (got.Tracking, got.TrackingSince, got.Watching, got.Since, got.Of(GpuMode.Normal).Count, got.Normal.SecondsWatched, got.Normal.SecondsAwake, got.Of(GpuMode.Parked).Count));
        Assert.AreEqual((GpuMode.Normal, WakeCause.Program, "App \"\u00fc\"", 7), (got.Reasons[0].Mode, got.Reasons[0].Cause, got.Reasons[0].Name, got.Reasons[0].Count));
        Assert.AreEqual((time, GpuMode.Parked, WakeCause.Unknown, null, null), (got.Log[0].Time, got.Log[0].Mode, got.Log[0].Cause, got.Log[0].Name, got.Log[0].Seconds));
        Assert.AreEqual((null, null, CardPart.Audio, "stack a < b"), (got.Log[0].First, got.Log[0].Details, got.Log[1].First, got.Log[1].Details));
        Assert.AreEqual(13.5, got.Log[1].Seconds);
        Assert.AreEqual(1800, WakeTotals.MinSecondsForRate);
        Assert.IsNull(got.Parked.PerHour, "below 30 minutes");
        Assert.AreEqual(7 / (3600.5 / 3600), got.Normal.PerHour!.Value, 1e-6);
        Assert.AreEqual(6.0, new WakeTotals { Count = 3, SecondsWatched = WakeTotals.MinSecondsForRate }.PerHour!.Value, 1e-6);

        // Missing tracking fields (such as a file from 0.2.0) default to off.
        var old = WakeReport.From(Fields.Parse($"{{\"watching\":true,\"since\":\"{time:o}\",\"normal\":{{\"count\":2,\"secondsWatched\":100,\"secondsAwake\":10}},\"parked\":{{\"count\":0,\"secondsWatched\":0,\"secondsAwake\":0}}}}"));
        Assert.AreEqual((false, (DateTime?)null, true, 2), (old.Tracking, old.TrackingSince, old.Watching, old.Normal.Count));
        Assert.ThrowsException<ProtocolException>(() => WakeReport.From(new Fields().Set("since", time)));
    }

    [TestMethod]
    public void BadRequestsAreRefused()
    {
        Refused("{\"v\":2,\"id\":1,\"cmd\":\"Park\",\"new\":1}", Refusal.UnsupportedVersion);
        Refused("{\"id\":1,\"cmd\":\"Park\"}");
        Refused("{\"v\":1,\"cmd\":\"Park\"}");
        Refused("{\"v\":1,\"id\":\"1\",\"cmd\":\"Park\"}");
        Refused("{\"v\":1,\"id\":1.5,\"cmd\":\"Park\"}");
        Refused("{\"v\":1,\"id\":1,\"cmd\":\"Format\"}");
        Refused("{\"v\":1,\"id\":1,\"cmd\":\"park\"}");
        Refused("{\"v\":1,\"id\":1,\"cmd\":\"7\"}");
        Refused("{\"v\":1,\"id\":1,\"cmd\":\"Park, BringBack\"}");
        Refused("{\"v\":1,\"id\":1,\"cmd\":\"Park\",\"path\":\"C:\\\\x\"}");
        Refused("{\"v\":1,\"id\":1,\"cmd\":\"Park\",\"consent\":1}");
        Refused("{\"v\":1,\"id\":1,\"cmd\":\"TrackWakes\",\"consent\":1}");
        Refused("{\"v\":1,\"id\":1,\"cmd\":\"StopTrackingWakes\",\"consent\":1}");
        Refused("{\"v\":1,\"id\":1,\"cmd\":\"StartTrial\"}");
        Refused("{\"v\":1,\"id\":1,\"cmd\":\"\\uZZZZ\"}");
    }

    [TestMethod]
    public async Task BrokenFramesAreRefused()
    {
        Assert.IsNull(await Read(Array.Empty<byte>()));
        foreach (var bytes in new[]
        {
            new byte[] { 1, 0 }, Raw(new byte[0]), Raw(new byte[2], -1), Raw(new byte[2], int.MaxValue), Raw(new byte[2], Frame.MaxBytes + 1),
            Raw(new byte[2], 3), Raw(new byte[] { 0x22, 0xC3, 0x22 }), Raw("{"), Raw("[]"), Raw("null"), Raw("\"x\""),
            Raw(new string('[', 200) + new string(']', 200)),
            Raw("{\"a\":" + string.Concat(Enumerable.Repeat("{\"a\":", 50)) + "1" + new string('}', 51)),
        })
            await Assert.ThrowsExceptionAsync<ProtocolException>(() => Read(bytes), Encoding.ASCII.GetString(bytes.Take(20).ToArray()));
    }

    [TestMethod]
    public async Task TooLargeIsNotSent() =>
        await Assert.ThrowsExceptionAsync<ProtocolException>(() => Frame.WriteAsync(new MemoryStream(), new Fields().Set("x", new string('é', Frame.MaxBytes / 2 + 1))));

    [TestMethod]
    public void ATypeNamedByTheSenderIsIgnored() =>
        Refused("{\"__type\":\"System.IO.FileInfo\",\"v\":1,\"id\":1,\"cmd\":\"Park\"}");
}

[TestClass]
public class ConsentTests
{
    [TestMethod]
    public void EveryRouteExplainsFreezingRecoveryAndTrust()
    {
        foreach (SigningRoute route in Enum.GetValues(typeof(SigningRoute)))
        {
            var text = string.Join("\n", Consent.Points(route));
            foreach (var must in new[] { "freeze", "Save your work", "power button for 10 seconds", "trust" }) StringAssert.Contains(text, must);
        }
    }
}
