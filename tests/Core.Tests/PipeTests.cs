using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GpuValet.Contracts;
using GpuValet.Core.Pipe;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

/// <summary>The real pipe server, under a name of its own for each test.</summary>
[TestClass]
public class PipeTests
{
    private readonly string _name = "GpuValet.Test." + Guid.NewGuid().ToString("N");
    private readonly ListLog _log = new();
    private readonly List<IDisposable> _open = new();
    private T Keep<T>(T item) where T : IDisposable { _open.Add(item); return item; }
    [TestCleanup] public void Close() { foreach (var o in Enumerable.Reverse(_open)) o.Dispose(); }

    /// <summary>The real rules, plus the right for this test to add instances. The service has that as SYSTEM.</summary>
    internal static string RulesForMe
    {
        get { using var me = WindowsIdentity.GetCurrent(); return PipeServer.Rules + $"(A;;GA;;;{me.User})"; }
    }

    private PipeServer Server(Func<Request, Reply>? handle = null, PipeLimits? limits = null, bool realRules = false)
    {
        var s = Keep(new PipeServer(_name, handle ?? (r => Reply.Accept(r.Id)), _log, limits ?? new PipeLimits { PerProcess = 16 }, realRules ? PipeServer.Rules : RulesForMe));
        s.Start();
        return s;
    }
    private async Task<NamedPipeClientStream> Connect() => Keep(await PipeClient.ConnectUncheckedAsync(_name, 5000));
    private static async Task<Reply?> Read(Stream s) => await Within(Frame.ReadAsync(s)) is { } f ? Reply.From(f) : null;
    private static async Task<T> Within<T>(Task<T> work, int ms = 10000) => await Task.WhenAny(work, Task.Delay(ms)) == work ? await work : throw new TimeoutException("the server did not answer");
    private static async Task Raw(Stream s, byte[] body, int? length = null)
    {
        var all = BitConverter.GetBytes(length ?? body.Length).Concat(body).ToArray();
        await s.WriteAsync(all, 0, all.Length);
        await s.FlushAsync();
    }
    private static Task Raw(Stream s, string json) => Raw(s, Encoding.UTF8.GetBytes(json));
    private static async Task<bool> IsClosed(Stream s)
    {
        try { return await Within(Frame.ReadAsync(s)) == null; }
        catch (IOException) { return true; }
        catch (ObjectDisposedException) { return true; }
    }
    /// <summary>One bad message: refused without an id, closed, and the server goes on with others.</summary>
    private async Task Refused(Func<Stream, Task> send, Refusal why = Refusal.BadRequest)
    {
        var called = 0;
        Server(r => { called++; return Reply.Accept(r.Id); });
        var bad = await Connect();
        await send(bad);
        var reply = await Read(bad);
        Assert.AreEqual((null, why), (reply!.Id, reply.Refusal));
        Assert.IsTrue(await IsClosed(bad));
        Assert.AreEqual(0, called);
        var good = await Connect();
        await Frame.WriteAsync(good, new Request(5, Command.GetStatus).ToFields());
        Assert.AreEqual(5, (await Read(good))!.Id);
    }

    [TestMethod]
    public async Task AnswersEveryCommandWithItsId()
    {
        var seen = new List<Command>();
        Server(r => { lock (seen) seen.Add(r.Command); return Reply.Accept(r.Id); });
        var c = await Connect();
        foreach (Command command in Enum.GetValues(typeof(Command)))
        {
            await Frame.WriteAsync(c, new Request(100 + (int)command, command, command == Command.StartTrial ? 1 : null).ToFields());
            Assert.AreEqual(100 + (int)command, (await Read(c))!.Id);
        }
        CollectionAssert.AreEqual(Enum.GetValues(typeof(Command)), seen);
    }

    [TestMethod] public Task AMessageThatIsTooLarge() => Refused(s => Raw(s, new byte[0], Frame.MaxBytes + 1));
    [TestMethod] public Task ANegativeLength() => Refused(s => Raw(s, new byte[0], -1));
    [TestMethod] public Task BrokenJson() => Refused(s => Raw(s, "{\"v\":1,"));
    [TestMethod] public Task NoJsonAtAll() => Refused(s => Raw(s, new byte[] { 0xFF, 0xFE, 0x00 }));
    [TestMethod] public Task AnUnknownCommand() => Refused(s => Raw(s, "{\"v\":1,\"id\":1,\"cmd\":\"Format\"}"));
    [TestMethod] public Task AnUnknownField() => Refused(s => Raw(s, "{\"v\":1,\"id\":1,\"cmd\":\"Park\",\"path\":\"C:\\\\x\"}"));
    [TestMethod] public Task AnotherVersion() => Refused(s => Raw(s, "{\"v\":2,\"id\":1,\"cmd\":\"Park\"}"), Refusal.UnsupportedVersion);

    [TestMethod]
    public async Task ANetworkCallerIsRefused()
    {
        // The same PC, but through the network: \\127.0.0.1\pipe\... First a pipe that lets the network in, to see that this way works here at all.
        var open = "GpuValet.Test.Open." + Guid.NewGuid().ToString("N");
        var rules = new PipeSecurity();
        rules.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        Keep(new NamedPipeServerStream(open, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, rules));
        Assert.IsTrue(PipeServer.Rules.StartsWith("D:P(D;;GA;;;NU)"), "network callers are denied first");
        if (!OverTheNetwork(open)) Assert.Inconclusive("This PC does not offer pipes over the network, so only the rules were checked");

        Server(realRules: true);
        Assert.IsFalse(OverTheNetwork(_name));
        await Connect();      // while the local way works
    }

    private bool OverTheNetwork(string name)
    {
        try
        {
            var c = Keep(new NamedPipeClientStream("127.0.0.1", name, PipeAccessRights.ReadWrite, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None));
            c.Connect(3000);
            return true;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { return false; }
    }

    [TestMethod]
    public void ASecondServerWithTheSameNameStops()
    {
        Server();
        using var second = new PipeServer(_name, r => Reply.Accept(r.Id), _log);
        Assert.ThrowsException<IOException>(second.Start);
        // Also if the other program came first.
        var theirs = "GpuValet.Test." + Guid.NewGuid().ToString("N");
        using var planted = new NamedPipeServerStream(theirs, PipeDirection.InOut, 5);
        using var ours = new PipeServer(theirs, r => Reply.Accept(r.Id), _log);
        Assert.ThrowsException<IOException>(ours.Start);
    }

    [TestMethod]
    public void OrdinaryUsersCannotAddAServer()
    {
        var user = new RawSecurityDescriptor(PipeServer.Rules).DiscretionaryAcl.Cast<CommonAce>().Single(a => a.SecurityIdentifier.IsWellKnown(WellKnownSidType.InteractiveSid));
        Assert.AreEqual((int)PipeAccessRights.ReadWrite | (int)PipeAccessRights.Synchronize, user.AccessMask | (int)PipeAccessRights.Synchronize);
        Assert.AreEqual(0, user.AccessMask & (int)PipeAccessRights.CreateNewInstance & ~(int)PipeAccessRights.ReadWrite);
        Assert.AreEqual(0, user.AccessMask & (int)(PipeAccessRights.ChangePermissions | PipeAccessRights.TakeOwnership | PipeAccessRights.Delete));
    }

    /// <summary>The same rules in action. An administrator may do everything, so there it says that it saw nothing.</summary>
    [TestMethod]
    public void AnOrdinaryUserTriesToAddAServer()
    {
        using (var me = WindowsIdentity.GetCurrent())
            if (new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) Assert.Inconclusive("Needs an ordinary user");
        Server(realRules: true);
        Assert.ThrowsException<UnauthorizedAccessException>(() => new NamedPipeServerStream(_name, PipeDirection.InOut, 17));
    }

    [TestMethod]
    public async Task TwoOperationsAtOnce()
    {
        // The real controller behind the pipe, with an operation that takes as long as the test wants.
        var w = Helpers.Parked();
        using var go = new ManualResetEventSlim();
        using var inside = new ManualResetEventSlim();
        var valet = new Valet(w.World(), w, "test", _ => throw new NotSupportedException(), work => { if (w.OnCall == null) work(); else new Thread(() => work()).Start(); });
        valet.Start();
        w.OnCall = c => { if (c == "reuse") { inside.Set(); go.Wait(); } return null; };
        Server(valet.Handle);
        var one = await Connect();
        var two = await Connect();
        await Frame.WriteAsync(one, new Request(1, Command.BringBack).ToFields());
        Assert.IsTrue((await Read(one))!.Ok, "answered at once");
        Assert.IsTrue(inside.Wait(10000));
        await Frame.WriteAsync(two, new Request(2, Command.BringBack).ToFields());
        Assert.AreEqual(Refusal.Busy, (await Read(two))!.Refusal);
        await Frame.WriteAsync(two, new Request(3, Command.GetStatus).ToFields());
        var s = Status.From((await Read(two))!.Data!);
        Assert.AreEqual((ServiceState.BringingBack, OperationKind.BringBack), (s.State, s.Operation));
        one.Dispose();      // an operation does not belong to a connection
        go.Set();
        Assert.IsTrue(SpinWait.SpinUntil(() => valet.GetStatus().Operation == OperationKind.None, 10000));
        Assert.AreEqual(ServiceState.Normal, valet.GetStatus().State);
        w.IsClean();
    }

    [TestMethod]
    public async Task SubscribersHearOfChangesAndOthersDoNot()
    {
        var server = Server();
        var a = await Connect();
        var b = await Connect();
        await Frame.WriteAsync(a, new Request(1, Command.Subscribe).ToFields());
        await Frame.WriteAsync(b, new Request(1, Command.GetStatus).ToFields());
        await Read(a);
        await Read(b);
        Assert.IsTrue(server.HasSubscribers);
        server.Publish(new Status { State = ServiceState.Parked });
        var e = (await Read(a))!;
        Assert.IsTrue(e.IsEvent);
        Assert.AreEqual(ServiceState.Parked, Status.From(e.Data!).State);
        await Frame.WriteAsync(b, new Request(2, Command.GetStatus).ToFields());
        Assert.AreEqual(2, (await Read(b))!.Id, "no event in between");
        a.Dispose();
        Assert.IsTrue(SpinWait.SpinUntil(() => !server.HasSubscribers, 5000));
        server.Publish(new Status());
    }

    [TestMethod]
    public async Task ASubscriberThatDoesNotReadHoldsNobodyUp()
    {
        var server = Server(limits: new PipeLimits { PerProcess = 16, Write = TimeSpan.FromMilliseconds(500) });
        var lazy = await Connect();
        await Frame.WriteAsync(lazy, new Request(1, Command.Subscribe).ToFields());
        await Read(lazy);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var big = new Status { GpuName = new string('x', 5000) };
        for (var i = 0; i < 200; i++) server.Publish(big);
        Assert.IsTrue(clock.ElapsedMilliseconds < 2000);
        Assert.IsTrue(SpinWait.SpinUntil(() => !server.HasSubscribers, 10000), "it is disconnected");
        await Connect();
    }

    [TestMethod]
    public async Task ASlowMessageAndAnIdleConnectionEnd()
    {
        var server = Server(limits: new PipeLimits { PerProcess = 16, Message = TimeSpan.FromMilliseconds(400), Idle = TimeSpan.FromMilliseconds(1200) });
        var listening = await Connect();
        await Frame.WriteAsync(listening, new Request(1, Command.Subscribe).ToFields());
        await Read(listening);
        var slow = await Connect();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await slow.WriteAsync(new byte[] { 50, 0 }, 0, 2);      // begins, and never goes on
        Assert.IsTrue(await IsClosed(slow));
        Assert.IsTrue(clock.ElapsedMilliseconds < 1100, $"{clock.ElapsedMilliseconds} ms");
        var idle = await Connect();
        Assert.IsTrue(await IsClosed(idle));
        await Task.Delay(1300);
        server.Publish(new Status());
        Assert.IsTrue((await Read(listening))!.IsEvent, "a subscriber may be quiet for as long as it likes");
    }

    [TestMethod]
    public async Task TooManyConnectionsOfOneProcess()
    {
        Server(limits: new PipeLimits { PerProcess = 2 });
        var first = await Connect();
        var second = await Connect();
        foreach (var c in new[] { first, second })
        {
            await Frame.WriteAsync(c, new Request(1, Command.GetStatus).ToFields());
            Assert.IsNotNull(await Read(c));
        }
        Assert.IsTrue(await IsClosed(await Connect()));
        first.Dispose();
        await Task.Delay(300);
        var again = await Connect();
        await Frame.WriteAsync(again, new Request(1, Command.GetStatus).ToFields());
        Assert.IsNotNull(await Read(again));
    }

    /// <summary>It never reads why it is refused. It must not keep its place, nor the thread that waits for it.</summary>
    [TestMethod]
    public async Task NonsenseFromAClientThatDoesNotReadEndsInTime()
    {
        Server(limits: new PipeLimits { Connections = 1, PerProcess = 16, Write = TimeSpan.FromMilliseconds(400) });
        await Raw(await Connect(), "nonsense");
        var next = await Connect();
        await Frame.WriteAsync(next, new Request(1, Command.GetStatus).ToFields());
        Assert.AreEqual(1, (await Read(next))!.Id);
    }

    /// <summary>All places are taken: the next one waits for its turn, and is not turned away.</summary>
    [TestMethod]
    public async Task TheLimitOfAllConnections()
    {
        Server(limits: new PipeLimits { Connections = 2, PerProcess = 16 });
        var first = await Connect();
        foreach (var c in new[] { first, await Connect() })
        {
            await Frame.WriteAsync(c, new Request(1, Command.GetStatus).ToFields());
            Assert.IsNotNull(await Read(c));
        }
        var third = await Connect();
        await Frame.WriteAsync(third, new Request(3, Command.GetStatus).ToFields());
        var answer = Read(third);
        Assert.AreNotSame(answer, await Task.WhenAny(answer, Task.Delay(500)));
        first.Dispose();
        Assert.AreEqual(3, (await answer)!.Id);
    }

    /// <summary>Otherwise a program that comes and goes could pile up work for SYSTEM without end.</summary>
    [TestMethod]
    public async Task QuestionsOfAClientThatLeftAreNotAnswered()
    {
        using var go = new ManualResetEventSlim();
        int asked = 0, atOnce = 0, most = 0;
        var server = Server(r =>
        {
            if (r.Command != Command.GetDiagnostics) return Reply.Accept(r.Id);
            Interlocked.Increment(ref asked);
            var now = Interlocked.Increment(ref atOnce);
            lock (go) most = Math.Max(most, now);
            go.Wait(10000);
            Interlocked.Decrement(ref atOnce);
            return Reply.Accept(r.Id);
        });
        for (var i = 0; i < 8; i++)
        {
            var c = await Connect();
            for (var q = 1; q <= 3; q++) await Frame.WriteAsync(c, new Request(q, Command.GetDiagnostics).ToFields());
            await Frame.WriteAsync(c, new Request(9, Command.GetStatus).ToFields());
            Assert.AreEqual(9, (await Read(c))!.Id, "all of them were read by the server");
            c.Dispose();
        }
        await Task.Delay(500);
        Assert.AreEqual((4, 4), (Volatile.Read(ref asked), most), "of all clients together");
        go.Set();
        await Task.Delay(500);
        Assert.AreEqual(4, Volatile.Read(ref asked), "the rest is dropped");
        var next = await Connect();
        await Frame.WriteAsync(next, new Request(1, Command.GetDiagnostics).ToFields());
        Assert.AreEqual(1, (await Read(next))!.Id);
    }

    [TestMethod]
    public async Task ASlowQuestionDoesNotHoldUpACancel()
    {
        using var go = new ManualResetEventSlim();
        Server(r => { if (r.Command == Command.GetReadiness) go.Wait(); return Reply.Accept(r.Id); });
        var c = await Connect();
        for (var i = 1; i <= 4; i++) await Frame.WriteAsync(c, new Request(i, i == 1 ? Command.GetReadiness : Command.GetGpuUsers).ToFields());
        await Frame.WriteAsync(c, new Request(5, Command.GetReadiness).ToFields());
        var tooMany = (await Read(c))!;
        Assert.AreEqual((5, Refusal.Busy), (tooMany.Id!.Value, tooMany.Refusal));
        await Frame.WriteAsync(c, new Request(6, Command.CancelTrial).ToFields());
        Assert.AreEqual(6, (await Read(c))!.Id);
        go.Set();
        for (var i = 1; i <= 4; i++) Assert.AreEqual((i, true), ((await Read(c))!.Id!.Value, true), "in order");
    }
}
