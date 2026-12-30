using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using GpuValet.Contracts;

namespace GpuValet.App.SystemIntegration;

/// <summary>
/// Holds the per-session app mutex, publishes the owning PID so "--exit" waits until the process truly terminates,
/// listens for Names.AppExitEvent (after handlers are attached), and wakes the existing window on second launch.
/// </summary>
internal sealed class AppInstanceManager : IDisposable
{
    public const string DefaultActivateEventName = @"Local\GpuValet.App.Activate.v1";

    private readonly string _mutexName;
    private readonly string _exitEventName;
    private readonly string _activateEventName;
    private readonly string _pidMapName;

    private Mutex? _mutex;
    private bool _ownsMutex;
    private MemoryMappedFile? _pidMap;
    private EventWaitHandle? _exitEvent;
    private EventWaitHandle? _activateEvent;
    private ManualResetEvent? _stopEvent;
    private Thread? _watchThread;
    private bool _watching;
    private bool _disposed;

    public AppInstanceManager(
        string? mutexName = null,
        string? exitEventName = null,
        string? activateEventName = null)
    {
        _mutexName = string.IsNullOrWhiteSpace(mutexName) ? Names.AppMutex : mutexName!;
        _exitEventName = string.IsNullOrWhiteSpace(exitEventName) ? Names.AppExitEvent : exitEventName!;
        _activateEventName = string.IsNullOrWhiteSpace(activateEventName) ? DefaultActivateEventName : activateEventName!;
        _pidMapName = _mutexName + ".pid";
    }

    /// <summary>
    /// Ourselves, and administrators: a user without administrator rights lets somebody else approve setup, which then runs
    /// under that account and has to be able to close the app.
    /// </summary>
    private static IEnumerable<SecurityIdentifier> MayAskUsToExit
    {
        get
        {
            using var me = WindowsIdentity.GetCurrent();
            return new[] { me.User!, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) };
        }
    }

    public event Action? ExitRequested;
    public event Action? ActivateRequested;

    /// <summary>
    /// Claims the single-instance session mutex and records this process ID.
    /// Call <see cref="StartWatchingSignals"/> after ExitRequested and ActivateRequested are subscribed.
    /// </summary>
    public bool TryAcquirePrimaryInstance()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AppInstanceManager));

        bool createdNew;
        var mutexRules = new MutexSecurity();
        foreach (var who in MayAskUsToExit) mutexRules.AddAccessRule(new MutexAccessRule(who, MutexRights.FullControl, AccessControlType.Allow));
        _mutex = new Mutex(initiallyOwned: true, name: _mutexName, createdNew: out createdNew, mutexSecurity: mutexRules);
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

        try
        {
            _pidMap = MemoryMappedFile.CreateOrOpen(_pidMapName, 4);
            using var accessor = _pidMap.CreateViewAccessor(0, 4);
            accessor.Write(0, Process.GetCurrentProcess().Id);
        }
        catch
        {
            // Process fallback discovery still works even if the mapping cannot be created.
        }

        return true;
    }

    /// <summary>
    /// Creates Names.AppExitEvent and starts the background signal watcher.
    /// Must be called after ExitRequested is subscribed so no startup exit signal can be missed.
    /// </summary>
    public void StartWatchingSignals()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AppInstanceManager));
        if (!_ownsMutex) throw new InvalidOperationException("Primary instance mutex must be acquired first.");
        if (_watching) return;

        _watching = true;
        var exitRules = new EventWaitHandleSecurity();
        foreach (var who in MayAskUsToExit) exitRules.AddAccessRule(new EventWaitHandleAccessRule(who, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _exitEventName, out _, exitRules);
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _activateEventName);
        _stopEvent = new ManualResetEvent(false);

        _watchThread = new Thread(WatchSignals)
        {
            IsBackground = true,
            Name = "GpuValet.InstanceSignals",
        };
        _watchThread.Start();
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
    /// until both Names.AppMutex is released AND the owning process itself has fully exited so its files are unlocked.
    /// Returns 0 if no running instance remains, 1 on timeout.
    /// </summary>
    public static int SignalExitAndWait(
        TimeSpan? timeout = null,
        string? mutexName = null,
        string? exitEventName = null)
    {
        var waitTime = timeout ?? TimeSpan.FromSeconds(10);
        var mName = string.IsNullOrWhiteSpace(mutexName) ? Names.AppMutex : mutexName!;
        var eName = string.IsNullOrWhiteSpace(exitEventName) ? Names.AppExitEvent : exitEventName!;
        var pidMapName = mName + ".pid";
        var isProduction = string.Equals(mName, Names.AppMutex, StringComparison.Ordinal);
        var deadline = DateTime.UtcNow + waitTime;

        var trackedProcesses = CollectTrackedProcesses(pidMapName, isProduction);
        try
        {
            using var mutex = new Mutex(initiallyOwned: false, name: mName);
            var acquiredImmediately = TryAcquireMutexZero(mutex);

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

                // Even if the mutex was already released, wait for any still-exiting tracked process to finish.
                return WaitForTrackedProcesses(trackedProcesses, deadline) ? 0 : 1;
            }

            using var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eName);
            exitEvent.Set();

            // Wait for the mutex to be released, re-signaling briefly if the running app was still mid-startup.
            var acquiredAfterSignal = false;
            while (DateTime.UtcNow < deadline)
            {
                var remainingMs = Math.Max(1, Math.Min(250, (int)(deadline - DateTime.UtcNow).TotalMilliseconds));
                try
                {
                    if (mutex.WaitOne(remainingMs))
                    {
                        acquiredAfterSignal = true;
                        break;
                    }
                }
                catch (AbandonedMutexException)
                {
                    acquiredAfterSignal = true;
                    break;
                }

                // Refresh tracked process list if it became available after startup, and re-signal once if still alive.
                if (trackedProcesses.Count == 0)
                {
                    trackedProcesses = CollectTrackedProcesses(pidMapName, isProduction);
                }
                try { exitEvent.Set(); } catch { }
            }

            if (!acquiredAfterSignal)
            {
                return 1;
            }

            try
            {
                exitEvent.WaitOne(0);
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }

            // Now wait until the exited process itself has terminated and released all file locks.
            return WaitForTrackedProcesses(trackedProcesses, deadline) ? 0 : 1;
        }
        catch (UnauthorizedAccessException)
        {
            return 1;      // it runs under another account, and does not let us ask
        }
        finally
        {
            foreach (var p in trackedProcesses)
            {
                try { p.Dispose(); } catch { }
            }
        }
    }

    private static bool TryAcquireMutexZero(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    private static List<Process> CollectTrackedProcesses(string pidMapName, bool isProduction)
    {
        var list = new List<Process>();
        var self = Process.GetCurrentProcess();
        var seenPids = new HashSet<int> { self.Id };

        var mappedPid = TryReadPidFromMap(pidMapName);
        if (mappedPid > 0 && seenPids.Add(mappedPid))
        {
            try
            {
                var proc = Process.GetProcessById(mappedPid);
                if (!proc.HasExited && proc.SessionId == self.SessionId)
                {
                    list.Add(proc);
                }
                else
                {
                    proc.Dispose();
                }
            }
            catch { }
        }

        if (isProduction)
        {
            string? selfPath = null;
            try { selfPath = self.MainModule?.FileName; } catch { }

            try
            {
                foreach (var proc in Process.GetProcessesByName(self.ProcessName))
                {
                    if (!seenPids.Add(proc.Id))
                    {
                        proc.Dispose();
                        continue;
                    }

                    var match = false;
                    try
                    {
                        if (!proc.HasExited && proc.SessionId == self.SessionId)
                        {
                            var procPath = proc.MainModule?.FileName;
                            match = string.IsNullOrEmpty(selfPath) || string.IsNullOrEmpty(procPath) ||
                                    string.Equals(selfPath, procPath, StringComparison.OrdinalIgnoreCase);
                        }
                    }
                    catch { }

                    if (match)
                    {
                        list.Add(proc);
                    }
                    else
                    {
                        proc.Dispose();
                    }
                }
            }
            catch { }
        }

        return list;
    }

    private static int TryReadPidFromMap(string pidMapName)
    {
        try
        {
            using var map = MemoryMappedFile.OpenExisting(pidMapName, MemoryMappedFileRights.Read);
            using var accessor = map.CreateViewAccessor(0, 4, MemoryMappedFileAccess.Read);
            return accessor.ReadInt32(0);
        }
        catch
        {
            return 0;
        }
    }

    private static bool WaitForTrackedProcesses(List<Process> processes, DateTime deadline)
    {
        foreach (var proc in processes)
        {
            try
            {
                if (proc.HasExited) continue;
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return false;
                if (!proc.WaitForExit((int)Math.Ceiling(remaining.TotalMilliseconds)))
                {
                    return false;
                }
            }
            catch (InvalidOperationException)
            {
                // Process already exited.
            }
            catch
            {
                return false;
            }
        }
        return true;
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
        try { _pidMap?.Dispose(); } catch { }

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
