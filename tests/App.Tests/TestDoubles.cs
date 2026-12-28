using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GpuValet.App.Protocol;
using GpuValet.App.SystemIntegration;
using GpuValet.Contracts;

namespace GpuValet.App.Tests;

internal sealed class StubServiceClient : IServiceClient
{
    public ServiceConnectionState ConnectionState { get; private set; } = ServiceConnectionState.Connected;
    public List<(Command Command, int? Consent)> SentCommands { get; } = new();
    public Func<Command, int?, CommandReply>? Responder { get; set; }
    public Status NextStatus { get; set; } = new() { State = ServiceState.Normal, ServiceVersion = "0.1.0-test", Signing = SigningRoute.LocalCertificate };
    public Readiness NextReadiness { get; set; } = new(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>());
    public GpuUsers NextGpuUsers { get; set; } = new(false, Array.Empty<GpuUser>());
    public Diagnostics NextDiagnostics { get; set; } = new(new[] { new KeyValuePair<string, string>("Summary", "OK") });

    public event Action<ServiceConnectionState>? ConnectionStateChanged;
    public event Action<Status>? StatusReceived;

    public void Start() { }

    public void EmitConnectionState(ServiceConnectionState state)
    {
        ConnectionState = state;
        ConnectionStateChanged?.Invoke(state);
    }

    public void EmitStatus(Status status)
    {
        ConnectionState = ServiceConnectionState.Connected;
        StatusReceived?.Invoke(status);
    }

    public Task<CommandReply> SendAsync(Command command, int? consent = null, CancellationToken cancel = default)
    {
        SentCommands.Add((command, consent));
        if (Responder != null)
        {
            return Task.FromResult(Responder(command, consent));
        }

        return command switch
        {
            Command.GetStatus => Task.FromResult(new CommandReply(Refusal.None, NextStatus.ToFields())),
            Command.GetReadiness => Task.FromResult(new CommandReply(Refusal.None, NextReadiness.ToFields())),
            Command.GetGpuUsers => Task.FromResult(new CommandReply(Refusal.None, NextGpuUsers.ToFields())),
            Command.GetDiagnostics => Task.FromResult(new CommandReply(Refusal.None, NextDiagnostics.ToFields())),
            _ => Task.FromResult(new CommandReply(Refusal.None)),
        };
    }

    public async Task<(Refusal Refusal, Status? Value)> GetStatusAsync(CancellationToken cancel = default)
    {
        var r = await SendAsync(Command.GetStatus, null, cancel);
        return r.Ok && r.Data != null ? (Refusal.None, Status.From(r.Data)) : (r.Refusal, null);
    }

    public async Task<(Refusal Refusal, Readiness? Value)> GetReadinessAsync(CancellationToken cancel = default)
    {
        var r = await SendAsync(Command.GetReadiness, null, cancel);
        return r.Ok && r.Data != null ? (Refusal.None, Readiness.From(r.Data)) : (r.Refusal, null);
    }

    public async Task<(Refusal Refusal, GpuUsers? Value)> GetGpuUsersAsync(CancellationToken cancel = default)
    {
        var r = await SendAsync(Command.GetGpuUsers, null, cancel);
        return r.Ok && r.Data != null ? (Refusal.None, GpuUsers.From(r.Data)) : (r.Refusal, null);
    }

    public async Task<(Refusal Refusal, Diagnostics? Value)> GetDiagnosticsAsync(CancellationToken cancel = default)
    {
        var r = await SendAsync(Command.GetDiagnostics, null, cancel);
        return r.Ok && r.Data != null ? (Refusal.None, Diagnostics.From(r.Data)) : (r.Refusal, null);
    }

    public async Task<Refusal> StartTrialAsync(int consentVersion, CancellationToken cancel = default) =>
        (await SendAsync(Command.StartTrial, consentVersion, cancel)).Refusal;

    public async Task<Refusal> CancelTrialAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.CancelTrial, null, cancel)).Refusal;

    public async Task<Refusal> ParkAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.Park, null, cancel)).Refusal;

    public async Task<Refusal> BringBackAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.BringBack, null, cancel)).Refusal;

    public async Task<Refusal> PauseForUpdateAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.PauseForUpdate, null, cancel)).Refusal;

    public void Dispose() { }
}

internal sealed class StubScreenAwakeController : IScreenAwakeController
{
    public bool IsKeepingScreenOn { get; private set; }
    public List<bool> History { get; } = new();

    public void SetKeepScreenOn(bool keepOn)
    {
        IsKeepingScreenOn = keepOn;
        History.Add(keepOn);
    }

    public void Dispose() => SetKeepScreenOn(false);
}

internal sealed class StubProcessCloser : IProcessCloser
{
    public List<IReadOnlyList<int>> GracefulCalls { get; } = new();
    public List<IReadOnlyList<int>> ForceCalls { get; } = new();
    public Func<IReadOnlyList<int>, CloseAttemptResult>? GracefulHandler { get; set; }
    public Func<IReadOnlyList<int>, CloseAttemptResult>? ForceHandler { get; set; }

    public Task<CloseAttemptResult> RequestGracefulCloseAsync(IReadOnlyList<int> processIds, CancellationToken cancel = default)
    {
        GracefulCalls.Add(processIds);
        return Task.FromResult(GracefulHandler?.Invoke(processIds) ?? new CloseAttemptResult(processIds, Array.Empty<int>()));
    }

    public Task<CloseAttemptResult> ForceCloseAsync(IReadOnlyList<int> processIds, CancellationToken cancel = default)
    {
        ForceCalls.Add(processIds);
        return Task.FromResult(ForceHandler?.Invoke(processIds) ?? new CloseAttemptResult(processIds, Array.Empty<int>()));
    }
}

internal sealed class StubExternalLauncher : IExternalLauncher
{
    public List<string> OpenedUrls { get; } = new();
    public int StartupSettingsOpens { get; private set; }

    public void OpenUrl(string url) => OpenedUrls.Add(url);
    public void OpenStartupSettings() => StartupSettingsOpens++;
}

internal static class StaRunner
{
    public static void Run(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }
}
