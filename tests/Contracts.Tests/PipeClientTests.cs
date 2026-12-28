using System;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Contracts.Tests;

[TestClass]
public class PipeClientTests
{
    // As the service does it: users may read and write, but not add a server instance.
    private static NamedPipeServerStream Server(string name)
    {
        var rules = new PipeSecurity();
        rules.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, rules);
    }

    [TestMethod]
    public async Task ConnectsWithoutTheRightToAddAServer()
    {
        var name = "GpuValet.Test." + Guid.NewGuid();
        using var server = Server(name);
        var waiting = server.WaitForConnectionAsync();
        using var client = await PipeClient.ConnectUncheckedAsync(name, 5000);
        await waiting;
        var reading = Frame.ReadAsync(server);
        await Frame.WriteAsync(client, new Request(1, Command.GetStatus).ToFields());
        Assert.AreEqual(Command.GetStatus, Request.From((await reading)!).Command);
    }

    [TestMethod]
    public async Task AnotherProgramIsNotTheService()
    {
        var name = "GpuValet.Test." + Guid.NewGuid();
        using var server = Server(name);
        var waiting = server.WaitForConnectionAsync();
        using var client = await PipeClient.ConnectUncheckedAsync(name, 5000);
        await waiting;
        Assert.IsFalse(PipeClient.IsOurService(client));
    }
}
