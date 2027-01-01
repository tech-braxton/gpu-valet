using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using GpuValet.Contracts;

namespace GpuValet.Core;

internal enum StateKind
{
    /// <summary>No file: nothing is parked.</summary>
    None,
    Good,
    /// <summary>Unreadable or not valid. The same as lost: no part of it is used.</summary>
    Lost,
    /// <summary>Written by a newer version.</summary>
    Newer,
}

internal sealed class LoadedState
{
    public LoadedState(StateKind kind, SavedState? state = null) => (Kind, State) = (kind, state);
    public StateKind Kind { get; }
    public SavedState? State { get; }
    /// <summary>Lost only because another program holds the file open. It may be there again in a moment.</summary>
    public bool InUse { get; set; }
}

internal interface IStateFile
{
    LoadedState Load();
    void Save(SavedState state);
    void Delete();
    /// <summary>There is no saved state, but something is parked. From now on it counts as lost instead, until Delete.</summary>
    void NoteLost();
    /// <summary>For a step that ran out of time while there was no saved state to note it in.</summary>
    void NoteStuck(string bootId);
    bool IsStuckIn(string bootId);
}

/// <summary>The answer of the last trial. It counts for this GPU with this BIOS version, as the firmware does the real work.</summary>
internal sealed class TrialResult
{
    public string HardwareId = "";
    public string Bios = "";
    public string GpuName = "";
    /// <summary>The newest one that was measured.</summary>
    public TrialVerdict Verdict;
    /// <summary>A later trial stopped before it could measure. Verdict still counts for parking.</summary>
    public bool NoAnswerSince;
    /// <summary>Did Windows report the parked GPU and its slot asleep? Null if that is not known.</summary>
    public bool? TurnedOff;
    /// <summary>How often the parked GPU was called directly, and how often that turned it on. Null if it did not get that far.</summary>
    public int? Asked, Woke;
    public DateTime Time;

    public bool Passed(string hardwareId, string bios) => Verdict == TrialVerdict.Works && IsFor(hardwareId, bios);
    public bool IsFor(string hardwareId, string bios) =>
        hardwareId != "" && bios != "" && string.Equals(HardwareId, hardwareId, StringComparison.OrdinalIgnoreCase) && Bios == bios;
}

internal interface ITrialFile
{
    /// <summary>Null if there is none, or it cannot be read.</summary>
    TrialResult? Load();
    void Save(TrialResult result);
}

/// <summary>The NVIDIA driver from before an update.</summary>
internal sealed class PauseInfo
{
    public string Inf = "";
    public string Version = "";
    public DateTime Time;
}

internal interface IPauseFile
{
    PauseInfo? Load();
    void Save(PauseInfo info);
    void Delete();
}

/// <summary>In place of files that somebody else may have made. Nothing can be saved, so nothing can be parked.</summary>
internal sealed class NoFiles : IStateFile, ITrialFile, IPauseFile
{
    LoadedState IStateFile.Load() => new(StateKind.None);
    TrialResult? ITrialFile.Load() => null;
    PauseInfo? IPauseFile.Load() => null;
    public void Save(SavedState state) => throw new IOException("the data folder is not safe");
    public void Save(TrialResult result) => throw new IOException("the data folder is not safe");
    public void Save(PauseInfo info) => throw new IOException("the data folder is not safe");
    public void Delete() { }
    public void NoteLost() => throw new IOException("the data folder is not safe");
    public void NoteStuck(string bootId) => throw new IOException("the data folder is not safe");
    public bool IsStuckIn(string bootId) => false;
}

/// <summary>Small files that are either the old one or the new one, also after a power cut.</summary>
internal static class SafeFile
{
    private const int MaxBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static readonly Lazy<bool> Elevated = new(() =>
    {
        using var me = WindowsIdentity.GetCurrent();
        return !me.IsSystem && new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
    });
    private static readonly Lazy<bool> IsSystem = new(() => { using var me = WindowsIdentity.GetCurrent(); return me.IsSystem; });
    private static FileSecurity OwnedByAdministrators()
    {
        var s = new FileSecurity();
        s.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        return s;
    }

    /// <summary>Within this process, reading and replacing take turns. Without that, one makes the other fail.</summary>
    private static readonly object Turn = new();

    /// <summary>Other programs may look at our files too, for a moment.</summary>
    private static T Patiently<T>(Func<T> work, bool takeTurns = true)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            lock (takeTurns ? Turn : new object())
                try { return work(); }
                catch (Exception e) when (IsInUse(e) && clock.ElapsedMilliseconds < 5000) { }
            System.Threading.Thread.Sleep(20);
        }
    }
    private static bool IsInUse(Exception e) => e is UnauthorizedAccessException || e is IOException && (e.HResult & 0xFFFF) is 5 or 32 or 33;
    /// <summary>Another program has it open and does not share it: says nothing about what is in it.</summary>
    public static bool IsHeldByOthers(Exception e) => e is IOException && (e.HResult & 0xFFFF) is 32 or 33;

    /// <summary>Null only if there is no such file.</summary>
    /// <param name="takeTurns">False only in tests, to read as another process would.</param>
    public static string? Read(string path, bool takeTurns = true) => Patiently(() => ReadNow(path), takeTurns);
    /// <param name="onlyForUs">Ordinary users may not even read it: whoever has a file open can keep us from replacing it.</param>
    public static void Write(string path, string text, bool onlyForUs = false) => Patiently(() => { WriteNow(path, text, onlyForUs); return true; });
    /// <summary>The same without waiting for a program that has the file open: throws then.</summary>
    public static void WriteAtOnce(string path, string text) { lock (Turn) WriteNow(path, text, onlyForUs: false); }
    public static void Delete(string path) => Patiently(() => { File.Delete(path); return true; });

    private static string? ReadNow(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (f.Length > MaxBytes) throw new InvalidDataException("file is too large");
            using var r = new StreamReader(f, Utf8);
            return r.ReadToEnd();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static FileStream Create(string temp, bool onlyForUs)
    {
        if (!onlyForUs || RulesForUs() is not { } rules) return new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        // With its permissions from the first moment. An old one would keep those it has.
        File.Delete(temp);
        return new FileStream(temp, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.WriteThrough, rules);
    }

    /// <summary>Null in tests: there an ordinary user writes, who would lock itself out.</summary>
    private static FileSecurity? RulesForUs()
    {
        if (!Elevated.Value && !IsSystem.Value) return null;
        var rules = Elevated.Value ? OwnedByAdministrators() : new FileSecurity();
        rules.SetSecurityDescriptorSddlForm(Windows.DataFolder.OnlyForUs, AccessControlSections.Access);
        return rules;
    }

    /// <summary>An empty file that nobody else can open until this is disposed. Throws if somebody has it: see IsHeldByOthers.</summary>
    public static FileStream Hold(string path) => RulesForUs() is { } rules
        ? new FileStream(path, FileMode.OpenOrCreate, FileSystemRights.Write, FileShare.None, 1, FileOptions.None, rules)
        : new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);

    private static void WriteNow(string path, string text, bool onlyForUs)
    {
        var temp = path + ".new";
        using (var f = Create(temp, onlyForUs))
        {
            var bytes = Utf8.GetBytes(text);
            f.Write(bytes, 0, bytes.Length);
            f.Flush(flushToDisk: true);
        }
        // valetctl recover runs as a person. What it writes must still count as ours when the service checks the folder.
        if (Elevated.Value) File.SetAccessControl(temp, OwnedByAdministrators());
        // One call for both cases, and it returns once the change is on disk.
        if (!Windows.Native.MoveFileExW(temp, path, Windows.Native.MoveReplaceExisting | Windows.Native.MoveWriteThrough))
        {
            var error = new System.ComponentModel.Win32Exception();
            throw new IOException($"could not replace {Path.GetFileName(path)}: {error.Message}", unchecked((int)0x80070000) | error.NativeErrorCode);
        }
    }
}

internal sealed class StateFile : IStateFile
{
    private readonly string _path, _stuck;
    private readonly ILog _log;
    public StateFile(string folder, ILog log) => (_path, _stuck, _log) = (Path.Combine(folder, "state.json"), Path.Combine(folder, "stuck.json"), log);

    public LoadedState Load()
    {
        try
        {
            var text = SafeFile.Read(_path);
            if (text == null) return new LoadedState(StateKind.None);
            var state = SavedState.FromJson(text);
            return state == null ? new LoadedState(StateKind.Newer) : new LoadedState(StateKind.Good, state);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
        {
            _log.Write("The saved state cannot be used: " + e.Message);
            return new LoadedState(StateKind.Lost) { InUse = SafeFile.IsHeldByOthers(e) };
        }
    }

    public void Save(SavedState state) => SafeFile.Write(_path, state.ToJson(), onlyForUs: true);
    public void Delete()
    {
        SafeFile.Delete(_path);
        SafeFile.Delete(_stuck);
    }

    public void NoteLost() => SafeFile.Write(_path, SavedState.LostNote, onlyForUs: true);

    public void NoteStuck(string bootId) =>
        SafeFile.Write(_stuck, JsonObject.Write(new Dictionary<string, object?> { ["format"] = 1, ["bootId"] = bootId }), onlyForUs: true);

    public bool IsStuckIn(string bootId)
    {
        try { return SafeFile.Read(_stuck) is { } text && JsonObject.Parse(text).Text("bootId") == bootId; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
        {
            _log.Write("The note about a stuck step cannot be used: " + e.Message);
            return false;
        }
    }
}

internal sealed class TrialFile : ITrialFile
{
    private readonly string _path;
    private readonly ILog _log;
    public TrialFile(string folder, ILog log) => (_path, _log) = (Path.Combine(folder, "trial.json"), log);

    public TrialResult? Load()
    {
        try
        {
            var text = SafeFile.Read(_path);
            if (text == null) return null;
            var o = JsonObject.Parse(text);
            if (o.Int("format") != 1) return null;
            return new TrialResult
            {
                HardwareId = o.Text("hardwareId"), Bios = o.Text("bios"), GpuName = o.Has("gpuName") ? o.Text("gpuName") : "", Verdict = o.Enum<TrialVerdict>("verdict"), NoAnswerSince = o.Has("noAnswerSince") && o.Bool("noAnswerSince"),
                TurnedOff = o.Has("turnedOff") ? o.Bool("turnedOff") : null, Asked = o.Has("asked") ? o.Int("asked") : null, Woke = o.Has("woke") ? o.Int("woke") : null, Time = o.Time("time"),
            };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
        {
            _log.Write("The trial result cannot be used: " + e.Message);
            return null;
        }
    }

    public void Save(TrialResult r) => SafeFile.Write(_path, JsonObject.Write(new Dictionary<string, object?>
    {
        ["format"] = 1, ["hardwareId"] = r.HardwareId, ["bios"] = r.Bios, ["gpuName"] = r.GpuName, ["verdict"] = r.Verdict.ToString(), ["noAnswerSince"] = r.NoAnswerSince,
        ["turnedOff"] = r.TurnedOff, ["asked"] = r.Asked, ["woke"] = r.Woke, ["time"] = r.Time.ToUniversalTime().ToString("o"),
    }), onlyForUs: true);
}

internal sealed class PauseFile : IPauseFile
{
    private readonly string _path;
    private readonly ILog _log;
    public PauseFile(string folder, ILog log) => (_path, _log) = (Path.Combine(folder, "pause.json"), log);

    public PauseInfo? Load()
    {
        try
        {
            var text = SafeFile.Read(_path);
            if (text == null) return null;
            var o = JsonObject.Parse(text);
            return o.Int("format") != 1 ? null : new PauseInfo { Inf = o.Text("inf"), Version = o.Text("version"), Time = o.Time("time") };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
        {
            _log.Write("The note about the paused update cannot be used: " + e.Message);
            return null;
        }
    }

    public void Save(PauseInfo p) => SafeFile.Write(_path, JsonObject.Write(new Dictionary<string, object?>
        { ["format"] = 1, ["inf"] = p.Inf, ["version"] = p.Version, ["time"] = p.Time.ToUniversalTime().ToString("o") }), onlyForUs: true);
    public void Delete() => SafeFile.Delete(_path);
}
