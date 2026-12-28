using System;
using System.Threading;
using GpuValet.Contracts;

namespace GpuValet.App.SystemIntegration;

/// <summary>
/// Holds the per-session app mutex, listens for the "--exit" event (Names.AppExitEvent),
/// and wakes the existing window when the app is launched a second time.
/// </summary>
internal sealed class AppInstanceManager : IDisposable
{
    public const string DefaultActivateEventName = @"Local\GpuValet.App.Activate.v1";

    private readonly string _mutexName;
    private readonly string _exitEventName;
    private readonly string _activateEventName;

    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _exitEvent;
    private EventWaitHandle? _activateEvent;
    private ManualResetEvent? _stopEvent;
    private Thread? _watchThread;
    private bool _disposed;

    public AppInstanceManager(
        string? mutexName = null,
        string? exitEventName = null,
        string? activateEventName = null)
    {
        _mutexName = string.IsNullOrWhiteSpace(mutexName) ? Names.AppMutex : mutexName!;
        _exitEventName = string.IsNullOrWhiteSpace(exitEventName) ? Names.AppExitEvent : exitEventName!;
        _activateEventName = string.IsNullOrWhiteSpace(activateEventName) ? DefaultActivateEventName : activateEventName!;
    }

    public event Action? ExitRequested;
    public event Action? ActivateRequested;

    /// <summary>
    /// Attempts to claim the single-instance session mutex. Returns false if another instance already holds it.
    /// </summary>
    public bool TryAcquirePrimaryInstance()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AppInstanceManager));

        bool createdNew;
        _mutex = new Mutex(initiallyOwned: true, name: _mutexName, createdNew: out createdNew);
        if (!createdNew)
        {
            try
            {
                _ownsMutex = _mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                _ownsMutex = true;
            }
        }
        else
        {
            _ownsMutex = true;
        }

        if (!_ownsMutex)
        {
            _mutex.Dispose();
            _mutex = null;
            return false;
        }

        _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _exitEventName);
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _activateEventName);
        _stopEvent = new ManualResetEvent(false);

        _watchThread = new Thread(WatchSignals)
        {
            IsBackground = true,
            Name = "GpuValet.InstanceSignals",
        };
        _watchThread.Start();
        return true;
    }

    /// <summary>Signals the running instance in this session to bring its window to the front.</summary>
    public static void SignalActivate(string? activateEventName = null)
    {
        var name = string.IsNullOrWhiteSpace(activateEventName) ? DefaultActivateEventName : activateEventName!;
        try
        {
            using var ev = EventWaitHandle.OpenExisting(name);
            ev.Set();
        }
        catch (WaitHandleCannotBeOpenedException) { }
    }

    /// <summary>
    /// Implements "GpuValet.exe --exit": signals Names.AppExitEvent and waits up to timeout (default 10s)
    /// for the running app in this session to release Names.AppMutex. Returns 0 if none is left, 1 on timeout.
    /// </summary>
    public static int SignalExitAndWait(
        TimeSpan? timeout = null,
        string? mutexName = null,
        string? exitEventName = null)
    {
        var waitTime = timeout ?? TimeSpan.FromSeconds(10);
        var mName = string.IsNullOrWhiteSpace(mutexName) ? Names.AppMutex : mutexName!;
        var eName = string.IsNullOrWhiteSpace(exitEventName) ? Names.AppExitEvent : exitEventName!;

        using var mutex = new Mutex(initiallyOwned: false, name: mName);
        var acquiredImmediately = false;
        try
        {
            acquiredImmediately = mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            acquiredImmediately = true;
        }

        if (acquiredImmediately)
        {
            try
            {
                using var leftover = new EventWaitHandle(false, EventResetMode.AutoReset, eName);
                leftover.WaitOne(0);
            }
            catch { }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
            return 0;
        }

        using var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eName);
        exitEvent.Set();

        bool acquiredAfterSignal;
        try
        {
            acquiredAfterSignal = mutex.WaitOne(waitTime);
        }
        catch (AbandonedMutexException)
        {
            acquiredAfterSignal = true;
        }

        if (acquiredAfterSignal)
        {
            try
            {
                exitEvent.WaitOne(0);
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
            return 0;
        }

        return 1;
    }

    private void WatchSignals()
    {
        var handles = new WaitHandle[] { _stopEvent!, _exitEvent!, _activateEvent! };
        while (true)
        {
            int index;
            try
            {
                index = WaitHandle.WaitAny(handles);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (index == 0)
            {
                return;
            }

            if (index == 1)
            {
                ExitRequested?.Invoke();
                return;
            }

            if (index == 2)
            {
                ActivateRequested?.Invoke();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _stopEvent?.Set(); } catch { }
        if (_watchThread != null && _watchThread.IsAlive && Thread.CurrentThread != _watchThread)
        {
            try { _watchThread.Join(1000); } catch { }
        }

        try { _exitEvent?.Dispose(); } catch { }
        try { _activateEvent?.Dispose(); } catch { }
        try { _stopEvent?.Dispose(); } catch { }

        if (_mutex != null)
        {
            if (_ownsMutex)
            {
                try { _mutex.ReleaseMutex(); } catch { }
                _ownsMutex = false;
            }
            try { _mutex.Dispose(); } catch { }
            _mutex = null;
        }
    }
}
