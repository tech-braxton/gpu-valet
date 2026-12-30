using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Threading;
using System.Threading.Tasks;
using GpuValet.Contracts;
using GpuValet.Core.Windows;

namespace GpuValet.Core.Pipe;

/// <summary>The limits in contracts/README.md. Tests use shorter times.</summary>
internal sealed class PipeLimits
{
    public int Connections = 16, PerProcess = 4;
    public TimeSpan Message = TimeSpan.FromSeconds(5), Write = TimeSpan.FromSeconds(5), Idle = TimeSpan.FromMinutes(2);
}

/// <summary>
/// The boundary between ordinary programs and SYSTEM. It never acts as the caller, and passes on nothing but a Request, which
/// has no paths, IDs or text in it.
/// </summary>
internal sealed class PipeServer : IDisposable
{
    /// <summary>
    /// No network; SYSTEM and administrators everything; users who are signed in at this PC read and write, but without
    /// FILE_CREATE_PIPE_INSTANCE, so that they cannot add a server of their own.
    /// </summary>
    internal const string Rules = "D:P(D;;GA;;;NU)(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x0012019b;;;IU)";

    private readonly string _name, _rules;
    private readonly Func<Request, Reply> _handle;
    private readonly ILog _log;
    private readonly PipeLimits _limits;
    private readonly object _gate = new();
    private readonly List<Client> _clients = new();
    private readonly SemaphoreSlim _places;
    /// <summary>For the slow questions of all clients together. One that has left may still have some under way.</summary>
    private readonly SemaphoreSlim _slowPlaces = new(4);
    private readonly CancellationTokenSource _stop = new();
    private NamedPipeServerStream? _listening;
    private int _refusedAt = Environment.TickCount - 60000;

    /// <param name="rules">Others only in tests, which run as an ordinary user and could not add an instance themselves.</param>
    public PipeServer(string name, Func<Request, Reply> handle, ILog log, PipeLimits? limits = null, string rules = Rules)
    {
        (_name, _handle, _log, _limits, _rules) = (name, handle, log, limits ?? new(), rules);
        _places = new SemaphoreSlim(_limits.Connections);
    }

    /// <summary>True if somebody has subscribed, so that new battery values are worth reading.</summary>
    public bool HasSubscribers { get { lock (_gate) return _clients.Any(c => c.Subscribed); } }

    /// <summary>Throws if a pipe with this name exists already: then another program poses as the service.</summary>
    public void Start()
    {
        _listening = Create(first: true);
        _ = AcceptAsync(_listening);
    }

    private NamedPipeServerStream Create(bool first)
    {
        var descriptor = new RawSecurityDescriptor(_rules);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var security = new Native.SecurityAttributes { Length = Marshal.SizeOf(typeof(Native.SecurityAttributes)), Descriptor = pinned.AddrOfPinnedObject() };
            // PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED, and FILE_FLAG_FIRST_PIPE_INSTANCE for the first. Bytes, PIPE_REJECT_REMOTE_CLIENTS.
            var handle = Native.CreateNamedPipeW(@"\\.\pipe\" + _name, 0x40000003u | (first ? 0x00080000u : 0), 0x8, (uint)_limits.Connections + 1, 4096, 4096, 0, ref security);
            if (handle.IsInvalid) throw new IOException("the pipe cannot be created", new Win32Exception());
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally { pinned.Free(); }
    }

    private async Task AcceptAsync(NamedPipeServerStream pipe)
    {
        while (!_stop.IsCancellationRequested)
        {
            var connected = true;
            try
            {
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                await _places.WaitAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (IOException) { connected = false; }                   // gone before we got to it
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { pipe.Dispose(); return; }

            // The next one before this one can close: while any instance is open, the name is ours, and only SYSTEM and
            // administrators can add one.
            NamedPipeServerStream? next = null;
            while (next == null)
                try { next = Create(first: false); }
                catch (IOException e)
                {
                    _log.Write("Pipe: " + e.Message);
                    try { await Task.Delay(1000, _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { pipe.Dispose(); return; }
                }
            if (connected) _ = ServeAsync(new Client(pipe, _limits));
            else pipe.Dispose();
            lock (_gate)
            {
                if (_stop.IsCancellationRequested) { next.Dispose(); return; }
                _listening = pipe = next;
            }
        }
    }

    private async Task ServeAsync(Client client)
    {
        await Task.Yield();
        try
        {
            Native.GetNamedPipeClientProcessId(client.Pipe.SafePipeHandle, out var process);
            client.Process = process;
            lock (_gate)
            {
                _clients.Add(client);
                if (_stop.IsCancellationRequested || _clients.Count(c => c.Process == process) > _limits.PerProcess) return;
            }
            while (await client.ReadAsync().ConfigureAwait(false) is { } fields)
            {
                var request = Request.From(fields);
                if (request.Command is Command.GetReadiness or Command.GetGpuUsers or Command.GetDiagnostics)
                {
                    // These can take seconds, and must not hold up a CancelTrial. One after the other, and not without end.
                    if (!client.Queue(() => AnswerSlowAsync(client, request)))
                        await client.SendAsync(Reply.Refuse(request.Id, Refusal.Busy).ToFields()).ConfigureAwait(false);
                    continue;
                }
                if (request.Command == Command.Subscribe) client.Subscribed = true;      // first, so that no change is missed
                await client.SendAsync(_handle(request).ToFields()).ConfigureAwait(false);
            }
        }
        catch (ProtocolException e)
        {
            // Not for every one: nobody may fill our log by sending nonsense.
            var (now, before) = (Environment.TickCount, Volatile.Read(ref _refusedAt));
            if (now - before is < 0 or > 10000 && Interlocked.CompareExchange(ref _refusedAt, now, before) == before) _log.Write($"Pipe: a message was refused: {e.Message}");
            await client.SendLastAsync(Reply.Refuse(null, e.Refusal).ToFields()).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }      // gone, or too slow
        catch (Exception e) { _log.Write($"Pipe: {e.GetType().Name}: {e.Message}"); }
        finally
        {
            lock (_gate) _clients.Remove(client);
            client.Dispose();
            _places.Release();
        }
    }

    private async Task AnswerSlowAsync(Client client, Request request)
    {
        try
        {
            Reply reply;
            await _slowPlaces.WaitAsync(_stop.Token).ConfigureAwait(false);
            try
            {
                if (client.IsClosed) return;      // nobody waits for the answer any more
                reply = await Task.Run(() => _handle(request)).ConfigureAwait(false);
            }
            finally { _slowPlaces.Release(); }
            await client.SendAsync(reply.ToFields()).ConfigureAwait(false);
        }
        catch (ProtocolException e)
        {
            _log.Write($"Pipe: an answer could not be sent: {e.Message}");
            client.Dispose();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
    }

    /// <summary>To everybody who subscribed. Never waits for them: whoever is slow gets only the newest.</summary>
    public void Publish(Status status)
    {
        List<Client> to;
        lock (_gate) to = _clients.Where(c => c.Subscribed).ToList();
        var fields = Reply.Event(status).ToFields();
        foreach (var c in to) c.Post(fields);
    }

    public void Dispose()
    {
        List<Client> open;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
            open = _clients.ToList();
        }
        _listening?.Dispose();
        foreach (var c in open) c.Dispose();
    }

    /// <summary>One connection. A time limit ends in closing the pipe, which is the only thing that stops a read for sure.</summary>
    private sealed class Client : IDisposable
    {
        private readonly PipeLimits _limits;
        private readonly SemaphoreSlim _writing = new(1);
        private readonly Timer _deadline;
        private Fields? _newest;
        private const int MaxQueued = 4;
        private Task _slow = Task.CompletedTask;
        private int _posting, _queued;
        private bool _disposed;
        public Client(NamedPipeServerStream pipe, PipeLimits limits)
        {
            (Pipe, _limits) = (pipe, limits);
            _deadline = new Timer(_ => Dispose(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public readonly NamedPipeServerStream Pipe;
        public uint Process;
        public volatile bool Subscribed;
        public bool IsClosed { get { lock (_deadline) return _disposed; } }

        /// <summary>False if too many wait already. Called by the reader of this connection only.</summary>
        public bool Queue(Func<Task> work)
        {
            if (Volatile.Read(ref _queued) >= MaxQueued) return false;
            Interlocked.Increment(ref _queued);
            var before = _slow;
            _slow = Task.Run(async () =>
            {
                try { await before.ConfigureAwait(false); }
                catch (Exception) { }      // that was the one before
                try { await work().ConfigureAwait(false); }
                finally { Interlocked.Decrement(ref _queued); }
            });
            return true;
        }

        public async Task<Fields?> ReadAsync()
        {
            Limit(Subscribed ? Timeout.InfiniteTimeSpan : _limits.Idle);
            var fields = await Frame.ReadAsync(new WatchedStream(Pipe, () => Limit(_limits.Message))).ConfigureAwait(false);
            Limit(Timeout.InfiniteTimeSpan);
            return fields;
        }

        private void Limit(TimeSpan time) { lock (_deadline) if (!_disposed) _deadline.Change(time, Timeout.InfiniteTimeSpan); }

        public async Task SendAsync(Fields message)
        {
            using var late = new Timer(_ => Dispose(), null, _limits.Write, Timeout.InfiniteTimeSpan);
            await _writing.WaitAsync().ConfigureAwait(false);
            try { await Frame.WriteAsync(Pipe, message).ConfigureAwait(false); }
            finally { _writing.Release(); }
        }

        /// <summary>Gives the other side the chance to read why the connection ends.</summary>
        public async Task SendLastAsync(Fields message)
        {
            try
            {
                using var late = new Timer(_ => Cut(), null, _limits.Write, Timeout.InfiniteTimeSpan);
                await SendAsync(message).ConfigureAwait(false);
                await Task.Run(() => Pipe.WaitForPipeDrain()).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }

        /// <summary>Waiting for the other side to read keeps the handle open, so closing it does not end that. Disconnecting does.</summary>
        private void Cut()
        {
            try { Pipe.Disconnect(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
            Dispose();
        }

        public void Post(Fields message)
        {
            Interlocked.Exchange(ref _newest, message);
            if (Interlocked.CompareExchange(ref _posting, 1, 0) == 0) _ = PostAsync();
        }

        private async Task PostAsync()
        {
            await Task.Yield();
            try
            {
                while (true)
                {
                    while (Interlocked.Exchange(ref _newest, null) is { } message) await SendAsync(message).ConfigureAwait(false);
                    Interlocked.Exchange(ref _posting, 0);
                    // One may have come in just before that line.
                    if (Volatile.Read(ref _newest) == null || Interlocked.CompareExchange(ref _posting, 1, 0) != 0) return;
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or ProtocolException) { Dispose(); }
        }

        public void Dispose()
        {
            lock (_deadline)
            {
                if (_disposed) return;
                _disposed = true;
                _deadline.Dispose();
            }
            Pipe.Dispose();
        }
    }

    /// <summary>Tells when the first byte of a message has arrived, so that waiting for one has another limit than reading it.</summary>
    private sealed class WatchedStream : Stream
    {
        private readonly Stream _inner;
        private Action? _begun;
        public WatchedStream(Stream inner, Action begun) => (_inner, _begun) = (inner, begun);
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel)
        {
            var n = await _inner.ReadAsync(buffer, offset, count, cancel).ConfigureAwait(false);
            if (n > 0) Interlocked.Exchange(ref _begun, null)?.Invoke();
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
