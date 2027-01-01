using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using GpuValet.Contracts;

namespace GpuValet.App.Protocol;

/// <summary>
/// Reconnecting named-pipe client for the GpuValet v1 protocol.
/// Connects exclusively via <see cref="PipeClient.ConnectToServiceAsync"/> in production.
/// Uses 60-second timeouts for slow GPU-waking inspection commands (GetReadiness, GetGpuUsers, GetDiagnostics),
/// and throws <see cref="TimeoutException"/> on timeout without tearing down an otherwise healthy connection.
/// </summary>
internal sealed class PipeServiceClient : IServiceClient
{
    private readonly Func<int, CancellationToken, Task<NamedPipeClientStream>> _connectAsync;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _fastRequestTimeout;
    private readonly TimeSpan _slowRequestTimeout;
    private readonly TimeSpan _initialReconnectDelay;
    private readonly TimeSpan _maxReconnectDelay;

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<Reply>> _pending = new();
    private readonly object _stateLock = new();

    private CancellationTokenSource? _cts;
    private NamedPipeClientStream? _pipe;
    private ServiceConnectionState _connectionState = ServiceConnectionState.Connecting;
    private int _nextId;
    private bool _disposed;

    /// <summary>Production constructor: connects only to the real installed GpuValet service.</summary>
    public PipeServiceClient()
        : this(PipeClient.ConnectToServiceAsync)
    {
    }

    internal PipeServiceClient(
        Func<int, CancellationToken, Task<NamedPipeClientStream>> connectAsync,
        TimeSpan? connectTimeout = null,
        TimeSpan? requestTimeout = null,
        TimeSpan? slowRequestTimeout = null,
        TimeSpan? initialReconnectDelay = null,
        TimeSpan? maxReconnectDelay = null)
    {
        _connectAsync = connectAsync ?? throw new ArgumentNullException(nameof(connectAsync));
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(2);
        _fastRequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(15);
        _slowRequestTimeout = slowRequestTimeout ?? TimeSpan.FromSeconds(60);
        _initialReconnectDelay = initialReconnectDelay ?? TimeSpan.FromMilliseconds(400);
        _maxReconnectDelay = maxReconnectDelay ?? TimeSpan.FromSeconds(4);
    }

    public ServiceConnectionState ConnectionState
    {
        get { lock (_stateLock) return _connectionState; }
    }

    public string? LastConnectionError { get; private set; }

    public event Action<ServiceConnectionState>? ConnectionStateChanged;
    public event Action<Status>? StatusReceived;

    internal TimeSpan GetTimeoutFor(Command command) => command switch
    {
        Command.GetReadiness or Command.GetGpuUsers or Command.GetDiagnostics => _slowRequestTimeout,
        _ => _fastRequestTimeout,
    };

    public void Start()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PipeServiceClient));
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        SetConnectionState(ServiceConnectionState.Connecting);
        _ = Task.Run(() => ConnectionLoopAsync(_cts.Token));
    }

    public async Task<CommandReply> SendAsync(Command command, int? consent = null, CancellationToken cancel = default)
    {
        var pipe = _pipe;
        if (pipe == null || !pipe.IsConnected || ConnectionState != ServiceConnectionState.Connected)
        {
            throw new IOException("Not connected to the GPU Valet service.");
        }

        try
        {
            var reply = await SendCoreAsync(pipe, command, consent, GetTimeoutFor(command), cancel).ConfigureAwait(false);
            return new CommandReply(reply.Refusal, reply.Data);
        }
        catch (IOException)
        {
            // Really close the broken pipe so ConnectionLoopAsync reconnects promptly.
            DisposeCurrentPipe();
            throw;
        }
    }

    public async Task<(Refusal Refusal, Status? Value)> GetStatusAsync(CancellationToken cancel = default)
    {
        var r = await SendAsync(Command.GetStatus, null, cancel).ConfigureAwait(false);
        return r.Ok && r.Data != null ? (Refusal.None, Status.From(r.Data)) : (r.Refusal == Refusal.None ? Refusal.Failed : r.Refusal, null);
    }

    public async Task<(Refusal Refusal, Readiness? Value)> GetReadinessAsync(CancellationToken cancel = default)
    {
        var r = await SendAsync(Command.GetReadiness, null, cancel).ConfigureAwait(false);
        return r.Ok && r.Data != null ? (Refusal.None, Readiness.From(r.Data)) : (r.Refusal == Refusal.None ? Refusal.Failed : r.Refusal, null);
    }

    public async Task<(Refusal Refusal, GpuUsers? Value)> GetGpuUsersAsync(CancellationToken cancel = default)
    {
        var r = await SendAsync(Command.GetGpuUsers, null, cancel).ConfigureAwait(false);
        return r.Ok && r.Data != null ? (Refusal.None, GpuUsers.From(r.Data)) : (r.Refusal == Refusal.None ? Refusal.Failed : r.Refusal, null);
    }

    public async Task<(Refusal Refusal, Diagnostics? Value)> GetDiagnosticsAsync(CancellationToken cancel = default)
    {
        var r = await SendAsync(Command.GetDiagnostics, null, cancel).ConfigureAwait(false);
        return r.Ok && r.Data != null ? (Refusal.None, Diagnostics.From(r.Data)) : (r.Refusal == Refusal.None ? Refusal.Failed : r.Refusal, null);
    }

    public async Task<(Refusal Refusal, WakeReport? Value)> GetWakesAsync(CancellationToken cancel = default)
    {
        var r = await SendAsync(Command.GetWakes, null, cancel).ConfigureAwait(false);
        return r.Ok && r.Data != null ? (Refusal.None, WakeReport.From(r.Data)) : (r.Refusal == Refusal.None ? Refusal.Failed : r.Refusal, null);
    }

    public async Task<Refusal> ResetWakesAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.ResetWakes, null, cancel).ConfigureAwait(false)).Refusal;

    public async Task<Refusal> TrackWakesAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.TrackWakes, null, cancel).ConfigureAwait(false)).Refusal;

    public async Task<Refusal> StopTrackingWakesAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.StopTrackingWakes, null, cancel).ConfigureAwait(false)).Refusal;

    public async Task<Refusal> StartTrialAsync(int consentVersion, CancellationToken cancel = default) =>
        (await SendAsync(Command.StartTrial, consentVersion, cancel).ConfigureAwait(false)).Refusal;

    public async Task<Refusal> CancelTrialAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.CancelTrial, null, cancel).ConfigureAwait(false)).Refusal;

    public async Task<Refusal> ParkAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.Park, null, cancel).ConfigureAwait(false)).Refusal;

    public async Task<Refusal> BringBackAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.BringBack, null, cancel).ConfigureAwait(false)).Refusal;

    public async Task<Refusal> PauseForUpdateAsync(CancellationToken cancel = default) =>
        (await SendAsync(Command.PauseForUpdate, null, cancel).ConfigureAwait(false)).Refusal;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        FailAllPending(new ObjectDisposedException(nameof(PipeServiceClient)));
        DisposeCurrentPipe();
        try { _cts?.Dispose(); } catch { }
        try { _writeLock.Dispose(); } catch { }
    }

    private async Task ConnectionLoopAsync(CancellationToken cancel)
    {
        var delay = _initialReconnectDelay;
        while (!cancel.IsCancellationRequested)
        {
            NamedPipeClientStream? pipe = null;
            try
            {
                pipe = await _connectAsync((int)_connectTimeout.TotalMilliseconds, cancel).ConfigureAwait(false);
                LastConnectionError = null;
                lock (_deliverLock) _delivered = null;
                _pipe = pipe;

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                var readTask = Task.Run(() => ReadLoopAsync(pipe, sessionCts.Token));

                Reply subReply;
                try
                {
                    subReply = await SendCoreAsync(pipe, Command.Subscribe, null, _fastRequestTimeout, sessionCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    sessionCts.Cancel();
                    DisposeCurrentPipe();
                    try { await readTask.ConfigureAwait(false); } catch { }
                    throw;
                }

                if (!subReply.Ok || subReply.Data == null)
                {
                    sessionCts.Cancel();
                    DisposeCurrentPipe();
                    try { await readTask.ConfigureAwait(false); } catch { }
                    throw new ProtocolException("Subscribe was refused by the service.", subReply.Refusal);
                }

                delay = _initialReconnectDelay;
                SetConnectionState(ServiceConnectionState.Connected);
                Deliver(Status.From(subReply.Data));

                await readTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                LastConnectionError = ex.Message;
                pipe?.Dispose();
            }
            finally
            {
                DisposeCurrentPipe();
                FailAllPending(new IOException("Connection to the GPU Valet service was lost."));
            }

            if (cancel.IsCancellationRequested) break;

            SetConnectionState(ServiceConnectionState.Disconnected);
            await DelayQuietlyAsync(delay, cancel).ConfigureAwait(false);
            delay = NextDelay(delay);
        }
    }

    private readonly object _deliverLock = new();
    private Status? _delivered;

    /// <summary>An event can overtake the reply to Subscribe, and they arrive on two threads. An older status is dropped.</summary>
    private void Deliver(Status status)
    {
        lock (_deliverLock)
        {
            if (status.IsOlderThan(_delivered)) return;
            _delivered = status;
            StatusReceived?.Invoke(status);
        }
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken cancel)
    {
        try
        {
            while (!cancel.IsCancellationRequested && pipe.IsConnected)
            {
                var raw = await Frame.ReadAsync(pipe, cancel).ConfigureAwait(false);
                if (raw == null) break;

                var reply = Reply.From(raw);
                if (reply.IsEvent)
                {
                    if (reply.Data != null)
                    {
                        Deliver(Status.From(reply.Data));
                    }
                    continue;
                }

                if (reply.Id.HasValue && _pending.TryRemove(reply.Id.Value, out var tcs))
                {
                    tcs.TrySetResult(reply);
                }
                else if (!reply.Id.HasValue && !reply.Ok)
                {
                    FailAllPending(new ProtocolException("Protocol error from service.", reply.Refusal));
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (ProtocolException ex)
        {
            FailAllPending(ex);
        }
    }

    private async Task<Reply> SendCoreAsync(NamedPipeClientStream pipe, Command command, int? consent, TimeSpan timeout, CancellationToken cancel)
    {
        var id = Interlocked.Increment(ref _nextId);
        var request = new Request(id, command, consent);
        var tcs = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        try
        {
            await _writeLock.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                if (!pipe.IsConnected) throw new IOException("Pipe is closed.");
                await Frame.WriteAsync(pipe, request.ToFields(), cancel).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            using var timeoutCts = new CancellationTokenSource(timeout);
            using var cancelReg = cancel.Register(() =>
            {
                if (_pending.TryRemove(id, out var pending))
                {
                    pending.TrySetCanceled();
                }
            });
            using var timeoutReg = timeoutCts.Token.Register(() =>
            {
                if (_pending.TryRemove(id, out var pending))
                {
                    pending.TrySetException(new TimeoutException($"Command {command} timed out after {timeout.TotalSeconds:0} seconds."));
                }
            });

            return await tcs.Task.ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    private void SetConnectionState(ServiceConnectionState next)
    {
        bool changed;
        lock (_stateLock)
        {
            changed = _connectionState != next;
            _connectionState = next;
        }

        if (changed)
        {
            ConnectionStateChanged?.Invoke(next);
        }
    }

    private void DisposeCurrentPipe()
    {
        var current = Interlocked.Exchange(ref _pipe, null);
        if (current != null)
        {
            try { current.Dispose(); } catch { }
        }
    }

    private void FailAllPending(Exception ex)
    {
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out var tcs))
            {
                tcs.TrySetException(ex);
            }
        }
    }

    private TimeSpan NextDelay(TimeSpan current)
    {
        var doubled = TimeSpan.FromMilliseconds(current.TotalMilliseconds * 2);
        return doubled > _maxReconnectDelay ? _maxReconnectDelay : doubled;
    }

    private static async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken cancel)
    {
        try { await Task.Delay(delay, cancel).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }
}
