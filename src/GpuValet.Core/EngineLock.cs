using System;
using System.Collections.Generic;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using GpuValet.Contracts;

namespace GpuValet.Core;

internal interface IEngineLock
{
    /// <summary>Null if somebody else holds it for longer than this.</summary>
    IHeldLock? TryTake(double seconds);
}

internal interface IHeldLock : IDisposable
{
    /// <summary>A Windows call is stuck: nobody may touch the GPU until this process ends.</summary>
    void KeepForever();
}

/// <summary>
/// Our lock and BladeEco's, always both and in this order. Made once and kept open: while they are open, nobody can make one
/// under the same name with other rights. A lock that an ordinary user made is ignored, as it would only serve to block us.
/// The service and valetctl also hold a file that ordinary users cannot open. It keeps the two apart even then.
/// </summary>
internal sealed class EngineLock : IEngineLock, IDisposable
{
    public static readonly IReadOnlyList<string> RealNames = new[] { Names.EngineLock, Names.BladeEcoLock };
    public const string FileName = "engine.lock";
    private readonly List<Mutex> _locks = new();
    private readonly string? _file;
    private readonly ILog _log;

    /// <param name="folder">The data folder. Null if it is not safe.</param>
    /// <param name="names">Others only in tests.</param>
    public EngineLock(ILog log, string? folder, IReadOnlyList<string>? names = null)
    {
        (_log, _file) = (log, folder == null ? null : System.IO.Path.Combine(folder, FileName));
        foreach (var name in names ?? RealNames)
        {
            var mutex = Open(name, forTest: names != null);
            if (mutex == null) log.Write($"The lock {name} belongs to an ordinary user and is ignored");
            else _locks.Add(mutex);
        }
    }

    private static Mutex? Open(string name, bool forTest)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var rules = new MutexSecurity();
        rules.AddAccessRule(new MutexAccessRule(system, MutexRights.FullControl, AccessControlType.Allow));
        rules.AddAccessRule(new MutexAccessRule(admins, MutexRights.FullControl, AccessControlType.Allow));
        Mutex mutex;
        try { mutex = new Mutex(false, name, out _, rules); }
        catch (UnauthorizedAccessException) { return null; }        // ours and BladeEco's let SYSTEM and administrators in
        catch (WaitHandleCannotBeOpenedException) { return null; }  // something else has the name
        SecurityIdentifier? owner = null;
        try { owner = (SecurityIdentifier?)mutex.GetAccessControl().GetOwner(typeof(SecurityIdentifier)); }
        catch (UnauthorizedAccessException) { }                     // made so that we may use it, but not look at it
        if (owner != null && (owner == system || owner == admins || forTest)) return mutex;
        mutex.Dispose();
        return null;
    }

    public IHeldLock? TryTake(double seconds)
    {
        var held = new Held(_locks, _file, _log);
        if (held.Take(TimeSpan.FromSeconds(seconds))) return held;
        held.Dispose();
        return null;
    }

    public void Dispose() { foreach (var m in _locks) m.Dispose(); }

    /// <summary>A mutex belongs to a thread. This one does nothing but hold them, so that the lock can outlive an operation.</summary>
    private sealed class Held : IHeldLock
    {
        private readonly IReadOnlyList<Mutex> _locks;
        private readonly string? _file;
        private readonly ILog _log;
        private readonly ManualResetEventSlim _answered = new(), _release = new(), _released = new();
        private bool _taken, _forever;
        public Held(IReadOnlyList<Mutex> locks, string? file, ILog log) => (_locks, _file, _log) = (locks, file, log);

        public bool Take(TimeSpan atMost)
        {
            new Thread(() => Hold(atMost)) { IsBackground = true, Name = "Engine lock" }.Start();
            _answered.Wait();
            return _taken;
        }

        private void Hold(TimeSpan atMost)
        {
            var mine = new List<Mutex>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            System.IO.FileStream? file = null;
            try
            {
                foreach (var m in _locks)
                {
                    var left = atMost - clock.Elapsed;
                    bool ok;
                    try { ok = m.WaitOne(left < TimeSpan.Zero ? TimeSpan.Zero : left); }
                    catch (AbandonedMutexException) { ok = true; }      // its owner died. The saved state says what is left to do
                    if (!ok) return;
                    mine.Add(m);
                }
                while (_file != null && file == null)
                    try { file = SafeFile.Hold(_file); }
                    catch (Exception e) when (SafeFile.IsHeldByOthers(e))
                    {
                        if (clock.Elapsed >= atMost) return;
                        Thread.Sleep(50);
                    }
                    catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                    {
                        // A full disk, for example. Bringing the GPU back must not depend on this one.
                        _log.Write("The lock file cannot be used: " + e.Message);
                        break;
                    }
                _taken = true;
                _answered.Set();
                _release.Wait();
            }
            finally
            {
                file?.Dispose();
                for (var i = mine.Count - 1; i >= 0; i--) mine[i].ReleaseMutex();
                _answered.Set();
                _released.Set();
            }
        }

        public void KeepForever() => _forever = true;

        public void Dispose()
        {
            if (_forever) return;
            _release.Set();
            _released.Wait();
        }
    }
}
