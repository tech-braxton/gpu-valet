using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GpuValet.App.Protocol;
using GpuValet.App.SystemIntegration;
using GpuValet.Contracts;
using Microsoft.CSharp;

namespace GpuValet.App.Tests;

internal sealed class StubServiceClient : IServiceClient
{
    public ServiceConnectionState ConnectionState { get; private set; } = ServiceConnectionState.Connected;
    public List<(Command Command, int? Consent)> SentCommands { get; } = new();
    public Func<Command, int?, CommandReply>? Responder { get; set; }
    public Func<Command, int?, Task<CommandReply>>? AsyncResponder { get; set; }
    public Status NextStatus { get; set; } = new() { State = ServiceState.Normal, ServiceVersion = "0.1.0-test", Signing = SigningRoute.LocalCertificate };
    public Readiness NextReadiness { get; set; } = new(FirmwareHint.LooksSupported, Array.Empty<ReadinessItem>());
    public GpuUsers NextGpuUsers { get; set; } = new(false, Array.Empty<GpuUser>());
    public Diagnostics NextDiagnostics { get; set; } = new(new[] { new KeyValuePair<string, string>("Summary", "OK") });
    public WakeReport NextWakes { get; set; } = new() { Since = new DateTime(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc) };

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
        if (AsyncResponder != null)
        {
            return AsyncResponder(command, consent);
        }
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
            Command.GetWakes => Task.FromResult(new CommandReply(Refusal.None, NextWakes.ToFields())),
            _ => Task.FromResult(new CommandReply(Refusal.None)),
        };
    }

    public async Task<(Refusal Refusal, Status? Value)> GetStatusAsync(CancellationToken cancel = default)
    {
        var r = await SendAsync(Command.GetStatus, null, cancel);
        return r.Ok && r.Data != null ? (Refusal.None, Status.From(r.Data)) : (r.Refusal, null);
    }

    /// <summary>If set, each question about readiness waits here for its answer.</summary>
    public List<TaskCompletionSource<(Refusal, Readiness?)>>? ReadinessWaits { get; set; }

    public async Task<(Refusal Refusal, Readiness? Value)> GetReadinessAsync(CancellationToken cancel = default)
    {
        if (ReadinessWaits != null)
        {
            var wait = new TaskCompletionSource<(Refusal, Readiness?)>();
            ReadinessWaits.Add(wait);
            return await wait.Task;
        }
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

    public async Task<(Refusal Refusal, WakeReport? Value)> GetWakesAsync(CancellationToken cancel = default)
    {
        var r = await SendAsync(Command.GetWakes, null, cancel);
        return r.Ok && r.Data != null ? (Refusal.None, WakeReport.From(r.Data)) : (r.Refusal, null);
    }

    public async Task<Refusal> ResetWakesAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.ResetWakes, null, cancel)).Refusal;

    public async Task<Refusal> TrackWakesAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.TrackWakes, null, cancel)).Refusal;

    public async Task<Refusal> StopTrackingWakesAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.StopTrackingWakes, null, cancel)).Refusal;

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
    public TimeSpan GracefulWaitPeriod { get; set; } = TimeSpan.FromSeconds(20);
    public Func<int, string, bool, ProcessTarget>? Inspector { get; set; }
    public List<IReadOnlyList<ProcessTarget>> GracefulCalls { get; } = new();
    public List<IReadOnlyList<ProcessTarget>> ForceCalls { get; } = new();
    public Func<IReadOnlyList<ProcessTarget>, Task<CloseAttemptResult>>? GracefulAsyncHandler { get; set; }
    public Func<IReadOnlyList<ProcessTarget>, CloseAttemptResult>? GracefulHandler { get; set; }
    public Func<IReadOnlyList<ProcessTarget>, CloseAttemptResult>? ForceHandler { get; set; }

    public ProcessTarget InspectProcess(int processId, string reportedName, bool reportedSystem)
    {
        if (Inspector != null) return Inspector(processId, reportedName, reportedSystem);
        return reportedSystem
            ? new ProcessTarget(processId, reportedName, null, null, canCloseInCurrentSession: false)
            : new ProcessTarget(processId, reportedName, reportedName, new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc), canCloseInCurrentSession: true);
    }

    public Task<CloseAttemptResult> RequestGracefulCloseAsync(IReadOnlyList<ProcessTarget> targets, CancellationToken cancel = default)
    {
        GracefulCalls.Add(targets);
        if (GracefulAsyncHandler != null) return GracefulAsyncHandler(targets);
        return Task.FromResult(GracefulHandler?.Invoke(targets) ?? new CloseAttemptResult(targets.Select(t => t.ProcessId).ToList(), Array.Empty<int>()));
    }

    public Task<CloseAttemptResult> ForceCloseAsync(IReadOnlyList<ProcessTarget> targets, CancellationToken cancel = default)
    {
        ForceCalls.Add(targets);
        return Task.FromResult(ForceHandler?.Invoke(targets) ?? new CloseAttemptResult(targets.Select(t => t.ProcessId).ToList(), Array.Empty<int>()));
    }
}

internal sealed class StubExternalLauncher : IExternalLauncher
{
    public List<string> OpenedUrls { get; } = new();
    public int StartupSettingsOpens { get; private set; }

    public void OpenUrl(string url) => OpenedUrls.Add(url);
    public void OpenStartupSettings() => StartupSettingsOpens++;
    public int Restarts { get; private set; }
    public void RestartWindows() => Restarts++;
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

/// <summary>
/// Compiles tiny temporary helper executables so tests can verify real OS process lifetime, PID reuse guards,
/// and --exit handling without ever starting or closing any other program on the machine.
/// </summary>
internal static class TempHelperCompiler
{
    public static string CompileExecutable(string directory, string exeName, string csharpSource, params string[] extraReferences)
    {
        Directory.CreateDirectory(directory);
        var outputPath = Path.Combine(directory, exeName);
        using var provider = new CSharpCodeProvider();
        var parameters = new CompilerParameters
        {
            GenerateExecutable = true,
            OutputAssembly = outputPath,
            IncludeDebugInformation = false,
        };
        parameters.ReferencedAssemblies.Add("System.dll");
        parameters.ReferencedAssemblies.Add("System.Core.dll");
        foreach (var r in extraReferences)
        {
            parameters.ReferencedAssemblies.Add(r);
        }

        var results = provider.CompileAssemblyFromSource(parameters, csharpSource);
        if (results.Errors.HasErrors)
        {
            var errors = string.Join(Environment.NewLine, results.Errors.Cast<CompilerError>().Select(e => e.ToString()));
            throw new InvalidOperationException("Failed to compile test helper: " + errors);
        }

        return outputPath;
    }
}
