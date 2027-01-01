using System;
using System.Threading;
using System.Threading.Tasks;
using GpuValet.Contracts;

namespace GpuValet.App.Protocol;

public enum ServiceConnectionState
{
    Connecting,
    Connected,
    Disconnected,
}

public sealed class CommandReply
{
    public CommandReply(Refusal refusal, Fields? data = null)
    {
        Refusal = refusal;
        Data = data;
    }

    public Refusal Refusal { get; }
    public bool Ok => Refusal == Refusal.None;
    public Fields? Data { get; }
}

/// <summary>Client connection to the GpuValet service over the v1 pipe protocol.</summary>
public interface IServiceClient : IDisposable
{
    ServiceConnectionState ConnectionState { get; }
    event Action<ServiceConnectionState>? ConnectionStateChanged;
    event Action<Status>? StatusReceived;

    void Start();

    Task<CommandReply> SendAsync(Command command, int? consent = null, CancellationToken cancel = default);
    Task<(Refusal Refusal, Status? Value)> GetStatusAsync(CancellationToken cancel = default);
    Task<(Refusal Refusal, Readiness? Value)> GetReadinessAsync(CancellationToken cancel = default);
    Task<(Refusal Refusal, GpuUsers? Value)> GetGpuUsersAsync(CancellationToken cancel = default);
    Task<(Refusal Refusal, Diagnostics? Value)> GetDiagnosticsAsync(CancellationToken cancel = default);
    Task<(Refusal Refusal, WakeReport? Value)> GetWakesAsync(CancellationToken cancel = default);
    Task<Refusal> ResetWakesAsync(CancellationToken cancel = default);
    Task<Refusal> TrackWakesAsync(CancellationToken cancel = default);
    Task<Refusal> StopTrackingWakesAsync(CancellationToken cancel = default);
    Task<Refusal> StartTrialAsync(int consentVersion, CancellationToken cancel = default);
    Task<Refusal> CancelTrialAsync(CancellationToken cancel = default);
    Task<Refusal> ParkAsync(CancellationToken cancel = default);
    Task<Refusal> BringBackAsync(CancellationToken cancel = default);
    Task<Refusal> PauseForUpdateAsync(CancellationToken cancel = default);
}
