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
            State = ServiceState.Parked, Parked = ParkedDetail.Off, Operation = OperationKind.Trial, Step = OperationStep.MeasuringParked,
            SecondsLeft = 90, LastOperation = OperationKind.Park, LastOutcome = Outcome.Failed, LastRefusal = Refusal.GpuInUse,
            LastFinished = new DateTime(2026, 12, 28, 1, 2, 3, 456, DateTimeKind.Utc), GpuName = "GPU \"ü\" \\ 名", TrialPassed = true,
            Verdict = TrialVerdict.Works, TrialNormalWatts = 6, TrialParkedWatts = 3.9, PausedForUpdate = true, UpdateFinished = true, OriginalDriverMissing = true,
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
    }

    [TestMethod]
    public async Task ListsSurviveTheWire()
    {
        var ready = Readiness.From(await OverTheWire(new Readiness(FirmwareHint.LooksSupported, new[]
            { new ReadinessItem(ReadinessCode.OnCharger, Severity.BlocksTrial), new ReadinessItem(ReadinessCode.DeviceNotWorking, Severity.BlocksParking, "Audio") }).ToFields()));
        Assert.AreEqual(FirmwareHint.LooksSupported, ready.Firmware);
        Assert.AreEqual("OnCharger,DeviceNotWorking", string.Join(",", ready.Items.Select(i => i.Code)));
        Assert.IsNull(ready.Items[0].Subject);
        Assert.AreEqual("Audio", ready.Items[1].Subject);

        var users = GpuUsers.From(await OverTheWire(new GpuUsers(false, new[] { new GpuUser(42, "game", false), new GpuUser(4, "dwm", true) }).ToFields()));
        Assert.AreEqual(42, users.Users[0].ProcessId);
        Assert.IsTrue(users.Users[1].System);
        Assert.AreEqual(0, GpuUsers.From(await OverTheWire(new GpuUsers(true, Array.Empty<GpuUser>()).ToFields())).Users.Count);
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
