using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using GpuValet.Contracts;

namespace GpuValet.Core;

internal enum PowerEventKind
{
    /// <summary>Windows manages the power of this device from now on, or did already. With its name and state.</summary>
    Device,
    Gone,
    /// <summary>Somebody needs the device, or nobody does any more.</summary>
    Need,
    /// <summary>It reached this power state.</summary>
    Power,
    /// <summary>A program asks Windows to turn a GPU on.</summary>
    Ask,
    ProcessStart,
    ProcessEnd,
    /// <summary>A program asks Windows Management something.</summary>
    Management,
    /// <summary>Windows begins to look for what is connected to this device, or to set it up.</summary>
    Scan,
}

internal sealed class PowerEvent
{
    public PowerEvent(PowerEventKind kind, DateTime utc) => (Kind, Utc) = (kind, utc);
    public PowerEventKind Kind { get; }
    public DateTime Utc { get; }
    /// <summary>Who asks, starts or ends.</summary>
    public int Pid;
    public int ParentPid;
    /// <summary>Windows' own number for a device.</summary>
    public ulong Device;
    /// <summary>0..3 for D0..D3. For Need: 1 or 0.</summary>
    public int State;
    public string Name = "";
    /// <summary>Of Need: where in Windows it was asked, the innermost first. Empty if Windows did not say.</summary>
    public ulong[] Stack = Array.Empty<ulong>();
}

/// <summary>Tells about events a few seconds late at most, on a thread of its own, and in order.</summary>
internal interface IPowerEvents
{
    bool IsRunning { get; }
    void Start(Action<PowerEvent> seen);
    /// <summary>Somebody is looking: do not wait until the events come by themselves.</summary>
    void Flush();
    void Stop();
}

/// <summary>One device of the card, by its ID and as the power events call it.</summary>
internal sealed class CardDevice
{
    public CardDevice(CardPart part, string id, string traceName) => (Part, Id, TraceName) = (part, id, traceName);
    public CardPart Part { get; }
    public string Id { get; }
    public string TraceName { get; }
}

internal interface IWakeFile
{
    WakeReport? Load();
    void Save(WakeReport report);
}

/// <summary>
/// Counts how often the GPU is turned on, with NVIDIA's driver and while parked, and finds out by what. It listens only
/// while switched on and never wakes the GPU. Calls from any thread are fine.
/// </summary>
internal sealed class WakeTracker
{
    /// <summary>Windows hands over its events every 5 seconds. Before this has passed, one may still be on its way.</summary>
    internal const double Late = 8;
    /// <summary>The service ticks at least every 30 seconds. After a longer silence the PC slept.</summary>
    internal const double Alive = 60;
    private const double TryAgain = 300, SaveAfterWake = 60, SaveAnyway = 600;
    internal const int MaxLog = 300, MaxReasons = 200;
    private const int MaxName = 60, MaxDetails = 900, MaxWithDetails = 20, MaxMessage = 48 * 1024;

    private readonly IPowerEvents _events;
    private readonly IWakeFile _file;
    private readonly ILog _log;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<int, string?> _nameOf;
    private readonly Func<ulong[], IReadOnlyList<string>> _where;
    private readonly int _ownPid;
    // Lock order: _starting, then _saving, then _gate. Never call IPowerEvents.Start or Stop with _gate held.
    private readonly object _gate = new(), _starting = new(), _saving = new();

    // What was counted
    private DateTime _since;
    private WakeTotals _normal = new(), _parked = new();
    private Dictionary<(GpuMode, WakeCause, string?), int> _reasons = new();
    private readonly List<Wake> _wakes = new();      // oldest first
    private volatile bool _tracking;
    private DateTime? _trackingSince;

    // What is known now. All times are those of the events, which come late.
    private string _gpu = "", _slot = "";
    private IReadOnlyList<CardDevice> _card = Array.Empty<CardDevice>();
    private readonly Dictionary<ulong, (string Name, int State)> _devices = new();
    private readonly Dictionary<int, (string Name, int Parent)> _programs = new();
    private readonly Queue<(DateTime Utc, int Pid)> _ended = new();
    private readonly Queue<(DateTime Utc, GpuMode? Mode)> _modes = new();
    private GpuMode? _mode, _asked;
    private bool _slotSleeps;
    private bool? _awake;
    private Wake? _now;
    private DateTime _at, _alive, _need, _lastOn, _driverStarted, _parkedSince, _resumed;
    private (DateTime Utc, int Pid) _ask, _management, _started;
    private (DateTime Utc, CardPart? Part) _scan;            // null: a device that is not on the card
    private (PowerEvent Event, CardPart Part)? _first;       // since the card went off

    private bool _pcSleeps, _stopped, _failed, _stopFailed, _leftoverStopped, _changed, _wakeSinceSave;
    private DateTime _tried, _saved;
    private long _saveOrder;

    private sealed class Wake
    {
        public DateTime Start;
        public GpuMode Mode;
        public WakeCause Cause;
        public string? Name;
        public double? Seconds;
        public CardPart? First;
        public string? Details;
    }

    public WakeTracker(IPowerEvents events, IWakeFile file, ILog log, Func<DateTime> utcNow, Func<int, string?> nameOf, int ownPid,
        Func<ulong[], IReadOnlyList<string>>? where = null)
    {
        _where = where ?? (_ => Array.Empty<string>());
        (_events, _file, _log, _utcNow, _nameOf, _ownPid) = (events, file, log, utcNow, nameOf, ownPid);
        _at = _saved = _since = _utcNow();
        if (file.Load() is not { } before) return;
        (_since, _normal, _parked) = (before.Since, before.Normal, before.Parked);
        _tracking = before.Tracking;
        _trackingSince = before.Tracking ? before.TrackingSince : null;
        _leftoverStopped = before.Tracking;
        foreach (var r in before.Reasons) _reasons[(r.Mode, r.Cause, r.Name)] = r.Count;
        _wakes.AddRange(before.Log.Reverse().Select(e => new Wake { Start = e.Time, Mode = e.Mode, Cause = e.Cause, Name = e.Name, Seconds = e.Seconds, First = e.First, Details = e.Details }));
    }

    // ---------------------------------------------------------------- from the service

    /// <summary>True while wake tracking is switched on. Lock-free so Status can read it under Valet's gate.</summary>
    public bool Tracking => _tracking;

    /// <summary>The GPU, its slot, and whatever else sits there.</summary>
    public void SetCard(IReadOnlyList<CardDevice> card)
    {
        lock (_gate)
        {
            _card = card;
            _gpu = card.FirstOrDefault(d => d.Part == CardPart.Gpu)?.TraceName ?? "";
            _slot = card.FirstOrDefault(d => d.Part == CardPart.Slot)?.TraceName ?? "";
        }
    }

    /// <summary>Null while the GPU is being switched, and in every other state that is not one of the two.</summary>
    public void SetMode(GpuMode? mode)
    {
        lock (_gate)
        {
            if (_asked == mode) return;
            _asked = mode;
            if (_tracking && !_pcSleeps) _modes.Enqueue((_utcNow(), mode));      // events from before this moment are still on their way
        }
    }

    /// <summary>The PC goes to sleep: nothing is counted until it wakes up.</summary>
    public void PcSleeps() { lock (_gate) { _pcSleeps = true; if (_tracking) _modes.Enqueue((_utcNow(), null)); } }
    public void PcWokeUp()
    {
        lock (_gate)
        {
            _resumed = _utcNow();
            if (_pcSleeps && _tracking) _modes.Enqueue((_resumed, _asked));
            _pcSleeps = false;
        }
    }

    /// <summary>Switches tracking on, saves it, and starts listening right away.</summary>
    public void StartTracking()
    {
        lock (_starting)
        {
            WakeReport? save = null;
            long order = 0;
            lock (_gate)
            {
                if (_stopped) return;
                if (_tracking)
                {
                    if (_events.IsRunning) return;
                    _tried = default;
                }
                else
                {
                    var now = _utcNow();
                    _tracking = true;
                    _trackingSince = now;
                    (_tried, _failed) = (default, false);
                    _at = now;
                    _mode = _pcSleeps ? null : _asked;
                    _modes.Clear();
                    (_saved, _changed, _wakeSinceSave) = (now, false, false);
                    (save, order) = (Fitting(), ++_saveOrder);
                }
            }
            if (save != null) Save(save, order);
            StartIfNeeded();
        }
    }

    /// <summary>Stops listening, closes the totals, forgets what was only known while listening, and saves.</summary>
    public void StopTracking()
    {
        lock (_starting)
        {
            lock (_gate) if (_stopped || !_tracking) return;
            // Stop with _tracking still on and without _gate, so events already handed over are still counted.
            StopEvents();
            WakeReport last;
            long order;
            lock (_gate)
            {
                if (_stopped || !_tracking) return;
                var now = _utcNow();
                GoOn(now);
                _tracking = false;
                _trackingSince = null;
                ForgetLive();
                (_failed, _saved, _changed, _wakeSinceSave) = (false, now, false, false);
                (last, order) = (Fitting(), ++_saveOrder);
            }
            _log.Write("Stopped counting what wakes the GPU");
            Save(last, order);
        }
    }

    /// <summary>Every 30 seconds or more often.</summary>
    public void Tick()
    {
        if (_tracking) StartIfNeeded();
        else StopLeftoverIfNeeded();
        WakeReport? save = null;
        long order = 0;
        lock (_gate)
        {
            if (_stopped || !_tracking) return;
            var now = _utcNow();
            GoOn(now.AddSeconds(-Late));
            if (_events.IsRunning)
            {
                if (now > _alive) { Advance(now); _at = now; }      // it was away. That time does not count
                _alive = now.AddSeconds(Alive);
            }
            var since = (now - _saved).TotalSeconds;
            if (_changed && (since < 0 || since >= (_wakeSinceSave ? SaveAfterWake : SaveAnyway)))
            {
                (save, _saved, _changed, _wakeSinceSave, order) = (Fitting(), now, false, false, ++_saveOrder);
            }
        }
        if (save != null) Save(save, order);
    }

    public WakeReport Read()
    {
        if (_tracking) _events.Flush();
        lock (_gate)
        {
            if (_tracking) GoOn(_utcNow().AddSeconds(-Late));
            return Fitting();
        }
    }

    /// <summary>Names can be long, and one message holds 64 KB. The file is read with the same limit.</summary>
    private WakeReport Fitting()
    {
        for (var most = MaxLog; ; most = most * 3 / 4)
        {
            var report = Report(most);
            if (most < 10 || Encoding.UTF8.GetByteCount(report.ToFields().ToJson()) <= MaxMessage) return report;
        }
    }

    public void Reset()
    {
        WakeReport empty;
        long order;
        lock (_gate)
        {
            if (_tracking) GoOn(_utcNow().AddSeconds(-Late));
            (_normal, _parked, _reasons) = (new(), new(), new());
            _wakes.Clear();
            _now = null;
            // What happened before belongs to the old count, also if Windows tells about it only now.
            _since = _saved = _at = _utcNow();
            (_changed, _wakeSinceSave) = (false, false);
            (empty, order) = (Report(0), ++_saveOrder);
        }
        Save(empty, order);
    }

    /// <summary>For service shutdown: stops the trace if running, keeps the switch, and saves.</summary>
    public void Stop()
    {
        lock (_starting)
        {
            bool tracking, needStop;
            lock (_gate)
            {
                if (_stopped) return;
                (tracking, needStop) = (_tracking, _tracking || !_leftoverStopped);
            }
            if (needStop) StopEvents();
            WakeReport? last = null;
            long order = 0;
            lock (_gate)
            {
                if (_stopped) return;
                _stopped = true;
                if (tracking)
                {
                    GoOn(_utcNow());
                    (last, order) = (Fitting(), ++_saveOrder);
                }
            }
            if (last != null) Save(last, order);
        }
    }

    private void StartIfNeeded()
    {
        lock (_starting)
        {
            lock (_gate)
            {
                var now = _utcNow();
                if (_stopped || !_tracking || _events.IsRunning || _tried != default && (now - _tried).TotalSeconds is >= 0 and < TryAgain) return;
                _tried = now;
                _devices.Clear();
                (_awake, _now, _at, _alive) = (null, null, now, now.AddSeconds(Alive));
            }
            try
            {
                _events.Start(Seen);
                _log.Write("Counting what wakes the GPU");
                lock (_gate) (_failed, _leftoverStopped) = (false, true);
            }
            catch (Exception e)      // counting is an extra: whatever goes wrong here must not stop the service
            {
                lock (_gate)
                {
                    _alive = default;
                    if (!_failed) _log.Write($"What wakes the GPU cannot be counted: {e.GetType().Name}: {e.Message}");
                    _failed = true;
                }
            }
        }
    }

    /// <summary>A trace session outlives a killed process. While tracking is off, stop any leftover once.</summary>
    private void StopLeftoverIfNeeded()
    {
        lock (_starting)
        {
            lock (_gate) if (_stopped || _tracking || _leftoverStopped) return;
            StopEvents();
        }
    }

    /// <summary>Call with _starting held and without _gate.</summary>
    private void StopEvents()
    {
        try
        {
            _events.Stop();
            lock (_gate) (_leftoverStopped, _stopFailed) = (true, false);
        }
        catch (Exception e)
        {
            lock (_gate)
            {
                _leftoverStopped = false;
                if (!_stopFailed) _log.Write($"What wakes the GPU could not be stopped: {e.GetType().Name}: {e.Message}");
                _stopFailed = true;
            }
        }
    }

    /// <summary>Call with _gate held. Keeps the card, mode asked by the service, and counts.</summary>
    private void ForgetLive()
    {
        _devices.Clear();
        _programs.Clear();
        _ended.Clear();
        _modes.Clear();
        (_mode, _slotSleeps, _awake, _now, _first) = (null, false, null, null, null);
        (_alive, _need, _lastOn, _driverStarted, _parkedSince) = (default, default, default, default, default);
        (_ask, _management, _started, _scan) = (default, default, default, default);
    }

    private void Save(WakeReport report, long order)
    {
        lock (_saving)
        {
            lock (_gate) if (order != _saveOrder) return;
            try { _file.Save(report); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.Write("The wake count could not be saved: " + e.Message); }
        }
    }

    private WakeReport Report(int most) => new()
    {
        Tracking = _tracking, TrackingSince = _trackingSince,
        Watching = _tracking && _events.IsRunning && _awake != null, Since = _since,
        Normal = Copy(_normal), Parked = Copy(_parked),
        Reasons = _reasons.OrderByDescending(r => r.Value).ThenBy(r => r.Key.Item3, StringComparer.OrdinalIgnoreCase).Take(MaxReasons)
            .Select(r => new WakeReason(r.Key.Item1, r.Key.Item2, r.Key.Item3, r.Value)).Take(most < MaxLog ? Math.Max(20, most) : MaxReasons).ToList(),
        Log = _wakes.Skip(Math.Max(0, _wakes.Count - most)).Reverse().Select(w => new WakeEntry(w.Start, w.Mode, w.Cause, w.Name, w.Seconds, w.First, w.Details)).ToList(),
    };
    private static WakeTotals Copy(WakeTotals t) => new() { Count = t.Count, SecondsWatched = t.SecondsWatched, SecondsAwake = t.SecondsAwake };

    // ---------------------------------------------------------------- time

    /// <summary>Takes over the modes that were set until then, each at its own moment.</summary>
    private void GoOn(DateTime to)
    {
        while (_modes.Count > 0 && _modes.Peek().Utc <= to)
        {
            var (at, mode) = _modes.Dequeue();
            Advance(at);
            _mode = mode;
            if (mode == GpuMode.Parked) _parkedSince = at;
        }
        Advance(to);
    }

    private void Advance(DateTime to)
    {
        if (to <= _at) return;
        var end = to < _alive ? to : _alive;
        if (_mode != null && _awake != null && end > _at)
        {
            var t = _mode == GpuMode.Parked ? _parked : _normal;
            var seconds = (end - _at).TotalSeconds;
            // What GPU Valet itself wakes up says nothing about either state.
            if (_awake == true && _now?.Cause != WakeCause.GpuValet) t.SecondsAwake += seconds;
            t.SecondsWatched += seconds;
            _changed = true;
        }
        _at = to;
    }

    // ---------------------------------------------------------------- from Windows

    private void Seen(PowerEvent e)
    {
        lock (_gate)
        {
            if (_stopped || !_tracking) return;
            GoOn(e.Utc);
            switch (e.Kind)
            {
                case PowerEventKind.Device:
                    _devices[e.Device] = (e.Name, e.State);
                    if (e.State == 0 && Is(e.Name, _gpu)) _driverStarted = e.Utc;
                    Look(e.Utc);
                    break;
                case PowerEventKind.Gone:
                    if (_devices.Remove(e.Device)) Look(e.Utc);
                    break;
                case PowerEventKind.Need:
                    if (e.State == 0 || _awake != false || !_devices.TryGetValue(e.Device, out var needed) || PartOf(needed.Name) is not { } part) break;
                    if (IsCard(needed.Name)) _need = e.Utc;
                    if (_first is not { } earlier || !IsJustBefore(earlier.Event.Utc, e.Utc)) _first = (e, part);
                    break;
                case PowerEventKind.Power:
                    if (!_devices.TryGetValue(e.Device, out var d)) break;
                    _devices[e.Device] = (d.Name, e.State);
                    if (IsCard(d.Name)) Look(e.Utc);
                    break;
                case PowerEventKind.Ask: _ask = (e.Utc, e.Pid); break;
                case PowerEventKind.Management: _management = (e.Utc, e.Pid); break;
                case PowerEventKind.Scan:
                    var scanned = PartOf(e.Name);
                    // Windows often looks through all devices. The one on the card is what counts.
                    if (scanned != null || _scan.Part == null || !IsJustBefore(_scan.Utc, e.Utc)) _scan = (e.Utc, scanned);
                    break;
                case PowerEventKind.ProcessStart:
                    _programs[e.Pid] = (Clean(e.Name), e.ParentPid);
                    if (!IsOurs(e.Pid)) _started = (e.Utc, e.Pid);
                    break;
                case PowerEventKind.ProcessEnd:
                    _ended.Enqueue((e.Utc, e.Pid));
                    break;
            }
            // Its name can still be needed a moment later. By then Windows may have given the number to another program.
            while (_ended.Count > 0 && (e.Utc - _ended.Peek().Utc).TotalSeconds > 30) _programs.Remove(_ended.Dequeue().Pid);
        }
    }

    private static bool Is(string name, string wanted) => wanted != "" && string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase);
    private bool IsCard(string name) => Is(name, _gpu) || Is(name, _slot);
    private CardPart? PartOf(string name) => _card.FirstOrDefault(d => Is(d.TraceName, name) || Is(d.Id, name))?.Part;
    /// <summary>A device takes up to 3 seconds to turn on.</summary>
    private static bool IsJustBefore(DateTime first, DateTime at) => (at - first).TotalSeconds is >= 0 and < 3;
    private int? StateOf(string name)
    {
        foreach (var d in _devices.Values) if (Is(d.Name, name)) return d.State;
        return null;
    }

    /// <summary>
    /// The slot goes off about 10 seconds after the GPU. Until then it is all one wake. On a laptop where the slot never sleeps,
    /// and with a driver that says nothing about the GPU, the other one counts alone.
    /// </summary>
    private void Look(DateTime at)
    {
        int? gpu = StateOf(_gpu), slot = StateOf(_slot);
        _slotSleeps |= slot == 3;
        if (gpu == null && slot == null) { (_awake, _now) = (null, null); return; }
        var awake = gpu != null && gpu != 3 || slot != null && slot != 3 && (_slotSleeps || gpu == null);
        var before = _awake;
        if (before == awake) return;
        _awake = awake;
        if (!awake)
        {
            if (_now != null) (_now.Seconds, _changed) = (Math.Round((at - _now.Start).TotalSeconds, 1), true);
            (_now, _first) = (null, null);
        }
        else if (before == false) Begin(IsJustBefore(_need, at) ? _need : at);
        else _lastOn = at;
    }

    private void Begin(DateTime at)
    {
        var (cause, name) = CauseOf(at);
        if (cause != WakeCause.ParkedDriver) _lastOn = at;
        if (_mode is not { } mode || at < _since) return;
        _now = new Wake { Start = at, Mode = mode, Cause = cause, Name = name, First = FirstAt(at)?.Part };
        if (cause == WakeCause.Unknown && mode == GpuMode.Parked) _now.Details = Details(at);
        _wakes.Add(_now);
        // They are long, and would push older wakes out of the log.
        if (_now.Details != null) foreach (var old in _wakes.Where(w => w.Details != null).Reverse().Skip(MaxWithDetails)) old.Details = null;
        if (_wakes.Count > MaxLog) _wakes.RemoveAt(0);
        (_changed, _wakeSinceSave) = (true, true);
        if (cause == WakeCause.GpuValet) return;
        (mode == GpuMode.Parked ? _parked : _normal).Count++;
        var key = (mode, cause, cause == WakeCause.Unknown ? null : name);      // a hint is not worth a count
        if (_reasons.TryGetValue(key, out var n)) _reasons[key] = n + 1;
        else if (_reasons.Count < MaxReasons) _reasons[key] = 1;
    }

    private (WakeCause, string?) CauseOf(DateTime at)
    {
        // The program asks in its own process, and Windows turns the slot on within a few milliseconds.
        if ((at - _ask.Utc).TotalSeconds is > -0.05 and < 0.5)
        {
            if (IsOurs(_ask.Pid)) return (WakeCause.GpuValet, null);
            if (_ask.Pid is 0 or 4) return (WakeCause.Windows, null);
            var name = NameOf(_ask.Pid);
            // Windows Management asks on behalf of another program.
            if (Is(name ?? "", "WmiPrvSE") && (at - _management.Utc).TotalSeconds is > -0.05 and < 5)
                return IsOurs(_management.Pid) ? (WakeCause.GpuValet, null) : (WakeCause.WindowsManagement, NameOf(_management.Pid));
            return name == null ? (WakeCause.Unknown, null) : (WakeCause.Program, name);
        }
        if (Math.Abs((at - _resumed).TotalSeconds) < 30 || _alive != default && at > _alive) return (WakeCause.PcWokeUp, null);
        if (_mode == GpuMode.Parked && (IsSecondTime(_lastOn) || IsSecondTime(_driverStarted) || (at - _parkedSince).TotalSeconds is > -2 and < 12)) return (WakeCause.ParkedDriver, null);
        if (_scan.Part != null && IsJustBefore(_scan.Utc, at)) return (WakeCause.DeviceScan, null);
        var first = FirstAt(at);
        if (first != null && DriverIn(_where(first.Value.Event.Stack)) is { } driver) return (WakeCause.Driver, driver);
        // Windows can ask in the middle of whatever a processor was doing. So the program is a hint here, and no more.
        if (first?.Event.Pid is { } pid and not (0 or 4) && !IsOurs(pid) && NameOf(pid) is { } asking && !Is(asking, "WUDFHost")) return (WakeCause.Unknown, asking);
        // No program asks for a parked GPU, as there is no driver to ask. This is the best that can be said.
        var near = _started.Utc > _management.Utc ? _started : _management;
        return (WakeCause.Unknown, (at - near.Utc).TotalSeconds is >= 0 and < 2 && !IsOurs(near.Pid) ? NameOf(near.Pid) : null);

        // GpuValetPark.c: IDLE_MS and SETTLE_MS after the GPU was on, which is up to 3 seconds after its slot.
        bool IsSecondTime(DateTime first) => (at - first).TotalSeconds is > 15 and < 23;
    }

    private (PowerEvent Event, CardPart Part)? FirstAt(DateTime at) => _first is { } f && IsJustBefore(f.Event.Utc, at) ? f : null;

    /// <summary>Parts of Windows that pass on every request, whoever it is from.</summary>
    private static readonly HashSet<string> Passing = new(StringComparer.OrdinalIgnoreCase) { "ntoskrnl", "hal", "acpi", "pci", "pdc", "intelpep", "amdpep", "wdf01000", "wudfrd" };

    /// <summary>The first driver in the list that asked for itself. Each line is a file, a plus sign, and the place in it.</summary>
    private static string? DriverIn(IReadOnlyList<string> where)
    {
        foreach (var line in where)
        {
            var plus = line.IndexOf('+');
            if (plus <= 0) continue;
            var file = Clean(line.Substring(0, plus));
            if (file.EndsWith(".sys", StringComparison.OrdinalIgnoreCase)) file = file.Substring(0, file.Length - 4);
            if (file != "" && !Passing.Contains(file)) return file;
        }
        return null;
    }

    private string Details(DateTime at)
    {
        string Before(DateTime t) => FormattableString.Invariant($"{(at - t).TotalSeconds:0.000} s before");
        var all = new List<string>();
        if ((at - _scan.Utc).TotalSeconds is >= 0 and < 30) all.Add($"scan of {_scan.Part?.ToString() ?? "another device"} {Before(_scan.Utc)}");
        if (FirstAt(at) is { } first)
        {
            var pid = first.Event.Pid;
            all.Add($"first {first.Part} {Before(first.Event.Utc)}, in process {pid} {(pid is 0 or 4 ? "of Windows" : NameOf(pid))}".TrimEnd());
            all.Add(first.Event.Stack.Length == 0 ? "no stack" : "stack " + string.Join(" < ", _where(first.Event.Stack)));
        }
        else all.Add("no request seen");
        var text = string.Join("; ", all);
        return text.Length <= MaxDetails ? text : text.Substring(0, MaxDetails);
    }

    private bool IsOurs(int pid) => pid == _ownPid || _programs.TryGetValue(pid, out var p) && p.Parent == _ownPid;
    private string? NameOf(int pid)
    {
        if (!_programs.TryGetValue(pid, out var p)) _programs[pid] = p = (Clean(_nameOf(pid) ?? ""), 0);
        return p.Name == "" ? null : p.Name;
    }

    /// <summary>A file name, as somebody else chose it. Without its folder, which can hold the name of a user.</summary>
    internal static string Clean(string name)
    {
        name = name.Substring(name.LastIndexOfAny(new[] { '\\', '/' }) + 1);
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
        name = new string(name.Where(c => !char.IsControl(c) && !char.IsSurrogate(c)).ToArray()).Trim();
        return name.Length <= MaxName ? name : name.Substring(0, MaxName);
    }
}

internal sealed class WakeFile : IWakeFile
{
    private readonly string _path;
    private readonly ILog _log;
    public WakeFile(string folder, ILog log) => (_path, _log) = (Path.Combine(folder, "wakes.json"), log);

    public WakeReport? Load()
    {
        try
        {
            var text = SafeFile.Read(_path);
            if (text == null) return null;
            var f = Fields.Parse(text);
            return f.Int("format") == 1 ? WakeReport.From(f) : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException or ProtocolException)
        {
            _log.Write("The wake count cannot be used, so it starts anew: " + e.Message);
            return null;
        }
    }

    public void Save(WakeReport report) => SafeFile.Write(_path, report.ToFields().Set("format", 1).ToJson(), onlyForUs: true);
}

/// <summary>In place of a file that somebody else may have made.</summary>
internal sealed class NoWakeFile : IWakeFile
{
    public WakeReport? Load() => null;
    public void Save(WakeReport report) { }
}
