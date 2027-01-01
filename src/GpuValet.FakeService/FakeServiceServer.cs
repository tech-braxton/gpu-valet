using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using GpuValet.Contracts;

namespace GpuValet.FakeService;

/// <summary>
/// Named-pipe server implementing the GpuValet v1 protocol for local UI development and automated tests.
/// Uses a non-production pipe name and never touches drivers, services, certificates, or hardware.
/// </summary>
public sealed class FakeServiceServer : IDisposable
{
    private readonly string _pipeName;
    private readonly FakeServiceController _controller;
    private readonly ConcurrentDictionary<int, ClientConnection> _clients = new();
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _nextClientId;
    private bool _disposed;

    public FakeServiceServer(string? pipeName = null, FakeServiceController? controller = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? Names.FakePipeName : pipeName!;
        _controller = controller ?? new FakeServiceController();
        _controller.StatusUpdated += OnStatusUpdated;
    }

    public string PipeName => _pipeName;
    public FakeServiceController Controller => _controller;
    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;
    public int ConnectedClientCount => _clients.Count;

    /// <summary>Optional delay per command (milliseconds) to test slow service replies and timeouts.</summary>
    public Func<Command, int>? CommandDelayMs { get; set; }

    public void Start()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FakeServiceServer));
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>Simulates a service crash or restart by abruptly closing every connected pipe.</summary>
    public void DropAllConnections()
    {
        foreach (var pair in _clients)
        {
            if (_clients.TryRemove(pair.Key, out var client))
            {
                client.Dispose();
            }
        }
    }

    /// <summary>Pushes a battery/status event to subscribed clients unless the service is checking the parked GPU in a trial.</summary>
    public void PushBatteryTick(double? watts, bool? onCharger = null, int? batteryPercent = null)
    {
        var suppressBroadcast = _controller.IsCheckingTrial();
        _controller.UpdateStatus(s =>
        {
            if (onCharger.HasValue) s.OnCharger = onCharger.Value;
            if (batteryPercent.HasValue) s.BatteryPercent = batteryPercent.Value;
            s.Watts = s.OnCharger == true ? null : watts;
        }, notify: !suppressBroadcast);
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts == null) return;
        _cts = null;

        cts.Cancel();
        DropAllConnections();

        if (_acceptLoop != null)
        {
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            _acceptLoop = null;
        }

        cts.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controller.StatusUpdated -= OnStatusUpdated;
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
    }

    private async Task AcceptLoopAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await pipe.WaitForConnectionAsync(cancel).ConfigureAwait(false);
                var clientId = Interlocked.Increment(ref _nextClientId);
                var client = new ClientConnection(clientId, pipe);
                _clients[clientId] = client;
                _ = Task.Run(() => HandleClientAsync(client, cancel));
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                pipe?.Dispose();
                break;
            }
            catch (IOException)
            {
                pipe?.Dispose();
                if (!cancel.IsCancellationRequested)
                {
                    try { await Task.Delay(50, cancel).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                }
            }
        }
    }

    private async Task HandleClientAsync(ClientConnection client, CancellationToken serverCancel)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverCancel, client.CancelToken);
        var cancel = linked.Token;
        try
        {
            while (!cancel.IsCancellationRequested && client.Pipe.IsConnected)
            {
                Fields? raw;
                try
                {
                    raw = await Frame.ReadAsync(client.Pipe, cancel).ConfigureAwait(false);
                }
                catch (ProtocolException ex)
                {
                    await client.SendAsync(Reply.Refuse(null, ex.Refusal).ToFields(), cancel).ConfigureAwait(false);
                    break;
                }

                if (raw == null) break;

                Request request;
                try
                {
                    request = Request.From(raw);
                }
                catch (ProtocolException ex)
                {
                    await client.SendAsync(Reply.Refuse(null, ex.Refusal).ToFields(), cancel).ConfigureAwait(false);
                    break;
                }

                if (request.Command == Command.Subscribe)
                {
                    client.Subscribed = true;
                }

                var delayMs = CommandDelayMs?.Invoke(request.Command) ?? 0;
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, cancel).ConfigureAwait(false);
                }

                var reply = _controller.HandleRequest(request, out var postReplyWork);
                await client.SendAsync(reply.ToFields(), cancel).ConfigureAwait(false);

                if (postReplyWork != null)
                {
                    _ = Task.Run(postReplyWork);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            if (_clients.TryRemove(client.Id, out var removed))
            {
                removed.Dispose();
            }
        }
    }

    private void OnStatusUpdated(Status status)
    {
        var eventFields = Reply.Event(status).ToFields();
        foreach (var pair in _clients)
        {
            var client = pair.Value;
            if (!client.Subscribed) continue;
            _ = Task.Run(async () =>
            {
                try
                {
                    await client.SendAsync(eventFields, client.CancelToken).ConfigureAwait(false);
                }
                catch
                {
                    if (_clients.TryRemove(client.Id, out var removed))
                    {
                        removed.Dispose();
                    }
                }
            });
        }
    }

    private sealed class ClientConnection : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly CancellationTokenSource _cts = new();
        private bool _disposed;

        public ClientConnection(int id, NamedPipeServerStream pipe)
        {
            Id = id;
            Pipe = pipe;
        }

        public int Id { get; }
        public NamedPipeServerStream Pipe { get; }
        public bool Subscribed { get; set; }
        public CancellationToken CancelToken => _cts.Token;

        public async Task SendAsync(Fields message, CancellationToken cancel)
        {
            await _writeLock.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                if (_disposed || !Pipe.IsConnected) return;
                await Frame.WriteAsync(Pipe, message, cancel).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { Pipe.Dispose(); } catch { }
            try { _writeLock.Dispose(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }
}
