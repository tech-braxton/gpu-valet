using System;
using System.Threading;
using System.Threading.Tasks;
using GpuValet.App.Protocol;
using GpuValet.App.ViewModels;
using GpuValet.Contracts;
using GpuValet.FakeService;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.App.Tests;

[TestClass]
public class PipeAndDisconnectTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Condition did not become true before timeout.");
            }
            await Task.Delay(25);
        }
    }

    [TestMethod]
    public async Task LostConnectionInEveryStateClearsOldStatusAndReconnects()
    {
        var pipeName = "GpuValet.AppTest." + Guid.NewGuid().ToString("N");
        var controller = new FakeServiceController(FakeScenario.Ready);
        using var server = new FakeServiceServer(pipeName, controller);
        server.Start();

        using var client = new PipeServiceClient(
            (ms, ct) => PipeClient.ConnectUncheckedAsync(pipeName, ms, ct),
            connectTimeout: TimeSpan.FromSeconds(2),
            requestTimeout: TimeSpan.FromSeconds(3),
            initialReconnectDelay: TimeSpan.FromMilliseconds(80),
            maxReconnectDelay: TimeSpan.FromMilliseconds(250));

        var awake = new StubScreenAwakeController();
        using var vm = new MainViewModel(client, awake, new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
        vm.Start();

        await WaitUntilAsync(() => vm.IsConnected && vm.CurrentStatus != null);

        foreach (ServiceState state in Enum.GetValues(typeof(ServiceState)))
        {
            controller.UpdateStatus(s =>
            {
                s.State = state;
                s.Parked = state == ServiceState.Parked ? ParkedDetail.Off : ParkedDetail.None;
                s.Operation = state == ServiceState.Trial ? OperationKind.Trial : OperationKind.None;
                s.Step = state == ServiceState.Trial ? OperationStep.MeasuringNormal : OperationStep.None;
                s.TrialPassed = true;
            });

            await WaitUntilAsync(() => vm.IsConnected && vm.CurrentStatus?.State == state);

            // Stop server abruptly to simulate service crash/stop in this state.
            await server.StopAsync();

            await WaitUntilAsync(() => !vm.IsConnected && vm.CurrentStatus == null);
            Assert.IsNull(vm.CurrentStatus, $"Stale status must be cleared on disconnect in state {state}.");
            Assert.IsFalse(vm.CanPark, $"CanPark must be false while disconnected from {state}.");
            Assert.IsFalse(vm.CanBringBack, $"CanBringBack must be false while disconnected from {state}.");
            Assert.IsFalse(vm.CanRunPrimaryAction, $"Primary button must be disabled while disconnected from {state}.");
            Assert.IsFalse(awake.IsKeepingScreenOn, $"Keep-awake must be released on disconnect in state {state}.");
            StringAssert.Contains(vm.StatusSentence.ToLowerInvariant(), "lost connection");

            // Restart server and verify automatic reconnection receives fresh status.
            server.Start();
            await WaitUntilAsync(() => vm.IsConnected && vm.CurrentStatus?.State == state);
        }
    }

    /// <summary>The service pushes a newer status before its reply to Subscribe gets through.</summary>
    [TestMethod]
    public async Task AReplyThatWasOvertakenDoesNotBringBackAnOldStatus()
    {
        var pipeName = "GpuValet.OrderTest." + Guid.NewGuid().ToString("N");
        using var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
        using var client = new PipeServiceClient((ms, ct) => PipeClient.ConnectUncheckedAsync(pipeName, ms, ct));
        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
        vm.Start();
        await server.WaitForConnectionAsync();
        var subscribe = Request.From((await Frame.ReadAsync(server))!);
        Status S(ServiceState state, int order) => new() { State = state, ServiceVersion = "0.1.0-test", Order = order };
        await Frame.WriteAsync(server, Reply.Event(S(ServiceState.Parked, 8)).ToFields());
        await Frame.WriteAsync(server, Reply.Accept(subscribe.Id, S(ServiceState.Parking, 7).ToFields()).ToFields());
        await WaitUntilAsync(() => client.ConnectionState == ServiceConnectionState.Connected);
        await Task.Delay(200);
        Assert.AreEqual(ServiceState.Parked, vm.CurrentStatus?.State);
        await Frame.WriteAsync(server, Reply.Event(S(ServiceState.BringingBack, 9)).ToFields());
        await WaitUntilAsync(() => vm.CurrentStatus?.State == ServiceState.BringingBack);
    }

    [TestMethod]
    public async Task EveryRefusalOverTheWireProducesClearBannerAndNextStep()
    {
        var pipeName = "GpuValet.RefusalTest." + Guid.NewGuid().ToString("N");
        var controller = new FakeServiceController(FakeScenario.Ready);
        using var server = new FakeServiceServer(pipeName, controller);
        server.Start();

        using var client = new PipeServiceClient(
            (ms, ct) => PipeClient.ConnectUncheckedAsync(pipeName, ms, ct),
            connectTimeout: TimeSpan.FromSeconds(2),
            requestTimeout: TimeSpan.FromSeconds(3),
            initialReconnectDelay: TimeSpan.FromMilliseconds(80),
            maxReconnectDelay: TimeSpan.FromMilliseconds(250));

        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
        vm.Start();

        await WaitUntilAsync(() => vm.IsConnected && vm.CanPark);

        foreach (Refusal refusal in Enum.GetValues(typeof(Refusal)))
        {
            if (refusal == Refusal.None) continue;

            controller.SetForcedRefusal(Command.Park, refusal);
            vm.DismissAlertCommand.Execute(null);
            await vm.ParkAsync();

            Assert.IsTrue(vm.HasAlertBanner, $"Expected alert banner for refusal {refusal}.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(vm.AlertBanner!.Title), $"Missing title for {refusal}.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(vm.AlertBanner!.NextStep), $"Missing next step for {refusal}.");
        }
    }

    [TestMethod]
    public async Task FakeServiceSuppressesBatteryEventsDuringTrialMeasurement()
    {
        var pipeName = "GpuValet.MeasureTest." + Guid.NewGuid().ToString("N");
        var controller = new FakeServiceController(FakeScenario.TrialMeasuring);
        using var server = new FakeServiceServer(pipeName, controller);
        server.Start();

        using var client = new PipeServiceClient(
            (ms, ct) => PipeClient.ConnectUncheckedAsync(pipeName, ms, ct),
            connectTimeout: TimeSpan.FromSeconds(2),
            requestTimeout: TimeSpan.FromSeconds(3),
            initialReconnectDelay: TimeSpan.FromMilliseconds(80),
            maxReconnectDelay: TimeSpan.FromMilliseconds(250));

        var receivedCount = 0;
        client.StatusReceived += _ => Interlocked.Increment(ref receivedCount);
        client.Start();

        await WaitUntilAsync(() => receivedCount >= 1);
        var countBefore = receivedCount;

        // Pushing battery ticks while measuring must NOT broadcast status events.
        server.PushBatteryTick(9.5, onCharger: false, batteryPercent: 74);
        server.PushBatteryTick(9.1, onCharger: false, batteryPercent: 73);
        await Task.Delay(200);

        Assert.AreEqual(countBefore, receivedCount, "No battery events should be pushed while a trial measures.");
    }

    [TestMethod]
    public async Task CommandTimeoutKeepsConnectionAndStatusAndSlowCommandsUse60Seconds()
    {
        var defaultClient = new PipeServiceClient();
        Assert.AreEqual(TimeSpan.FromSeconds(60), defaultClient.GetTimeoutFor(Command.GetReadiness));
        Assert.AreEqual(TimeSpan.FromSeconds(60), defaultClient.GetTimeoutFor(Command.GetGpuUsers));
        Assert.AreEqual(TimeSpan.FromSeconds(60), defaultClient.GetTimeoutFor(Command.GetDiagnostics));
        defaultClient.Dispose();

        var pipeName = "GpuValet.TimeoutTest." + Guid.NewGuid().ToString("N");
        var controller = new FakeServiceController(FakeScenario.Ready);
        using var server = new FakeServiceServer(pipeName, controller)
        {
            CommandDelayMs = cmd => cmd == Command.GetReadiness ? 600 : 0,
        };
        server.Start();

        using var client = new PipeServiceClient(
            (ms, ct) => PipeClient.ConnectUncheckedAsync(pipeName, ms, ct),
            connectTimeout: TimeSpan.FromSeconds(2),
            requestTimeout: TimeSpan.FromSeconds(3),
            slowRequestTimeout: TimeSpan.FromMilliseconds(150),
            initialReconnectDelay: TimeSpan.FromMilliseconds(80),
            maxReconnectDelay: TimeSpan.FromMilliseconds(250));

        using var vm = new MainViewModel(client, new StubScreenAwakeController(), new StubProcessCloser(), new StubExternalLauncher(), dispatch: a => a());
        vm.Start();

        await WaitUntilAsync(() => vm.IsConnected && vm.CurrentStatus?.State == ServiceState.Normal);

        // Trigger a slow GetReadiness that exceeds the test's 150ms slowRequestTimeout.
        await vm.CheckReadinessAsync();

        // App must NOT get stuck on "Lost connection": it stays connected, keeps Status, and shows a timeout alert.
        Assert.IsTrue(vm.IsConnected, "A command timeout must not falsely mark the app disconnected.");
        Assert.IsNotNull(vm.CurrentStatus, "CurrentStatus must be preserved on command timeout.");
        Assert.IsTrue(vm.HasAlertBanner, "Timeout should surface an informative alert banner.");
        StringAssert.Contains(vm.AlertBanner!.Title.ToLowerInvariant(), "too long");
    }
}
