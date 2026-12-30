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
    /// <param name="toBringBack">Then a lock that an ordinary user made cannot be in the way for good.</param>
    IHeldLock? TryTake(double seconds, bool toBringBack = false);
}

internal interface IHeldLock : IDisposable
{
    /// <summary>A Windows call is stuck: nobody may touch the GPU until this process ends.</summary>
    void KeepForever();
}

/// <summary>
/// Our lock and BladeEco's, always both and in this order. Made once and kept open: while they are open, nobody can make one
/// under the same name with other rights. An ordinary user may have made one before that:
/// - Ours is ignored then. The service and valetctl also hold a file that ordinary users cannot open, which keeps the two apart.
/// - BladeEco's is not ignored, because BladeEco would still use it. Without it, nothing is parked. Bringing the GPU back goes
///   on without it after a while: nobody may keep the GPU off.
/// </summary>
internal sealed class EngineLock : IEngineLock, IDisposable
{
    public static readonly IReadOnlyList<string> RealNames = new[] { Names.EngineLock, Names.BladeEcoLock };
    public const string FileName = "engine.lock";
    /// <summary>How long bringing back waits for a lock that an ordinary user made. BladeEco may really be at work.</summary>
    public const double Patience = 120;
    private readonly List<Named> _locks = new();
    private readonly string? _file;
    private readonly ILog _log;
    private readonly double _patience;
    /// <summary>Since when BladeEco's lock, made by an ordinary user, could not be taken, and when that was last seen.</summary>
    private readonly System.Diagnostics.Stopwatch _inTheWay = new(), _seenInTheWay = new();

    /// <param name="folder">The data folder. Null if it is not safe.</param>
    /// <param name="names">Others only in tests. Ours is the first.</param>
    /// <param name="patience">Shorter only in tests.</param>
    public EngineLock(ILog log, string? folder, IReadOnlyList<string>? names = null, double patience = Patience)
    {
        (_log, _file, _patience) = (log, folder == null ? null : System.IO.Path.Combine(folder, FileName), patience);
        foreach (var name in names ?? RealNames)
        {
            var one = new Named(name, isOurs: _locks.Count == 0, forTest: names != null, log);
            _locks.Add(one);
            if (one.Open(out var trusted) is { } mutex && !trusted) mutex.Dispose();
        }
    }

    /// <summary>One name. Nobody else can make it with other rights as long as Safe is open.</summary>
    private sealed class Named
    {
        private readonly string _name;
        private readonly bool _forTest;
        private readonly ILog _log;
        private bool _told;
        public Named(string name, bool isOurs, bool forTest, ILog log) => (_name, IsOurs, _forTest, _log) = (name, isOurs, forTest, log);
        public bool IsOurs { get; }
        public Mutex? Safe { get; private set; }

        /// <summary>Null if we may not even wait for it. If it is not trusted, an ordinary user made it: close it after use, so that it can go away.</summary>
        public Mutex? Open(out bool trusted)
        {
            lock (this)
            {
                trusted = true;
                if (Safe != null) return Safe;
                var mutex = EngineLock.Open(_name, _forTest, out trusted);
                if (trusted) (Safe, _told) = (mutex, false);
                else if (!_told)
                {
                    _told = true;
                    _log.Write($"The lock {_name} belongs to an ordinary user" + (IsOurs ? " and is ignored" : ". Nothing is parked while it is taken"));
                }
                return mutex;
            }
        }
    }

    private static Mutex? Open(string name, bool forTest, out bool trusted)
    {
        trusted = false;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var rules = new MutexSecurity();
        rules.AddAccessRule(new MutexAccessRule(system, MutexRights.FullControl, AccessControlType.Allow));
        rules.AddAccessRule(new MutexAccessRule(admins, MutexRights.FullControl, AccessControlType.Allow));
        Mutex mutex;
        try { mutex = new Mutex(false, name, out _, rules); }
        catch (UnauthorizedAccessException) { return null; }        // ours and BladeEco's let SYSTEM and administrators in
        catch (WaitHandleCannotBeOpenedException) { return null; }  // something else has the name
        catch (System.IO.IOException) { return null; }
        SecurityIdentifier? owner = null;
        try { owner = (SecurityIdentifier?)mutex.GetAccessControl().GetOwner(typeof(SecurityIdentifier)); }
        catch (UnauthorizedAccessException) { }                     // made so that we may use it, but not look at it
        trusted = owner != null && (owner == system || owner == admins || forTest);
        return mutex;
    }

    public IHeldLock? TryTake(double seconds, bool toBringBack = false)
    {
        var held = new Held(this, toBringBack);
        if (held.Take(TimeSpan.FromSeconds(seconds))) return held;
        held.Dispose();
        return null;
    }

    /// <summary>Counts across tries that follow each other closely, as the service looks every few seconds without waiting.</summary>
    private double SecondsInTheWay()
    {
        if (!_inTheWay.IsRunning || _seenInTheWay.Elapsed.TotalSeconds > 60) _inTheWay.Restart();
        _seenInTheWay.Restart();
        return _inTheWay.Elapsed.TotalSeconds;
    }

    public void Dispose() { foreach (var l in _locks) l.Safe?.Dispose(); }

    /// <summary>A mutex belongs to a thread. This one does nothing but hold them, so that the lock can outlive an operation.</summary>
    private sealed class Held : IHeldLock
    {
        private readonly EngineLock _all;
        private readonly bool _toBringBack;
        private readonly ManualResetEventSlim _answered = new(), _release = new(), _released = new();
        private readonly List<Mutex> _mine = new(), _notSafe = new();
        private readonly System.Diagnostics.Stopwatch _clock = new();
        private bool _taken, _forever;
        public Held(EngineLock all, bool toBringBack) => (_all, _toBringBack) = (all, toBringBack);

        public bool Take(TimeSpan atMost)
        {
            new Thread(() => Hold(atMost)) { IsBackground = true, Name = "Engine lock" }.Start();
            _answered.Wait();
            return _taken;
        }

        private void Hold(TimeSpan atMost)
        {
            _clock.Start();
            System.IO.FileStream? file = null;
            try
            {
                foreach (var l in _all._locks) if (!TakeOne(l, atMost)) return;
                while (_all._file != null && file == null)
                    try { file = SafeFile.Hold(_all._file); }
                    catch (Exception e) when (SafeFile.IsHeldByOthers(e))
                    {
                        if (_clock.Elapsed >= atMost) return;
                        Thread.Sleep(50);
                    }
                    catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                    {
                        // A full disk, for example. Bringing the GPU back must not depend on this one.
                        _all._log.Write("The lock file cannot be used: " + e.Message);
                        break;
                    }
                _taken = true;
                _answered.Set();
                _release.Wait();
            }
            finally
            {
                file?.Dispose();
                for (var i = _mine.Count - 1; i >= 0; i--)
                    try { _mine[i].ReleaseMutex(); }
                    catch (ObjectDisposedException) { }      // the service gave up waiting for this operation, and closed it
                foreach (var m in _notSafe) m.Dispose();
                _answered.Set();
                _released.Set();
            }
        }

        private bool TakeOne(Named name, TimeSpan atMost)
        {
            // Who can wait at all gets the GPU back in one go, instead of having to come back.
            var untilPatienceEnds = _toBringBack && atMost > TimeSpan.Zero;
            while (true)
            {
                var mutex = name.Open(out var trusted);
                if (!trusted)
                {
                    if (mutex != null) _notSafe.Add(mutex);
                    if (name.IsOurs) return true;       // the file does its work
                }
                var left = atMost - _clock.Elapsed;
                // In short turns if it is not to be trusted: its maker may go away, and then we make a proper one.
                if (!trusted && (untilPatienceEnds || left > Turn)) left = Turn;
                if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                if (mutex != null && Wait(mutex, left))
                {
                    _mine.Add(mutex);
                    if (!name.IsOurs) _all._inTheWay.Reset();
                    return true;
                }
                if (trusted) return false;
                if (mutex == null) Thread.Sleep(left);
                else
                {
                    _notSafe.Remove(mutex);
                    mutex.Dispose();
                }
                if (_all.SecondsInTheWay() >= _all._patience && _toBringBack)
                {
                    _all._log.Write("Bringing the GPU back without BladeEco's lock: an ordinary user made it, and it stays taken");
                    return true;
                }
                if (_clock.Elapsed >= atMost && !untilPatienceEnds) return false;
            }
        }

        private static readonly TimeSpan Turn = TimeSpan.FromMilliseconds(50);

        private static bool Wait(Mutex m, TimeSpan atMost)
        {
            try { return m.WaitOne(atMost); }
            catch (AbandonedMutexException) { return true; }      // its owner died. The saved state says what is left to do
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
