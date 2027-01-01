using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuValet.Core.Windows;

/// <summary>
/// Listens to a few of Windows' own events: which device turns on and off, which program asks for a GPU, which programs
/// start, and when Windows looks for new hardware. Nothing is written to disk. Only administrators and SYSTEM may do this.
/// </summary>
internal sealed class PowerTrace : IPowerEvents
{
    private const string Session = "GpuValetWakes";
    private const int FlushSeconds = 5;
    internal static readonly Guid Graphics = new("802ec45a-1e99-4b83-9920-87c98277ba9d"), Power = new("331c3b3a-2005-44c2-ac5e-77220c37d6b4"),
        Processes = new("22fb2cd6-0e7b-422b-a0c7-2fad1fd0e716"), Management = new("1418ef04-b0b4-4623-bf7e-d74ab47bbdaa"),
        Hardware = new("9c205a39-1250-487d-abd7-e831c6290539");

    private const int PropertiesSize = 120, NameBytes = 512, LogFileSize = 448;
    private const uint RealTime = 0x100, EventRecords = 0x10000000;
    private const int NotFound = 4201, ControlStop = 1, ControlFlush = 3, StackTrace64 = 6;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void OnEvent(IntPtr record);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int StartTraceW(out ulong session, string name, IntPtr properties);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int ControlTraceW(ulong session, string name, IntPtr properties, uint code);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern int EnableTraceEx2(ulong session, ref Guid provider, uint code, byte level, ulong any, ulong all, uint timeout, IntPtr parameters);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] private static extern ulong OpenTraceW(IntPtr logFile);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern int ProcessTrace(ulong[] traces, uint count, IntPtr from, IntPtr to);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern int CloseTrace(ulong trace);

    private volatile Thread? _listener;

    public bool IsRunning => _listener?.IsAlive == true;
    /// <summary>Whether Windows agreed to tell where a device was asked for.</summary>
    internal bool HasStacks { get; private set; }

    public void Start(Action<PowerEvent> seen)
    {
        Control(ControlStop);      // one that a crash left behind
        ulong session = 0;
        WithProperties(p => { Check(StartTraceW(out session, Session, p), "starting to listen"); return 0; });
        try
        {
            Enable(session, Graphics, 0x200, 237);
            ushort[] power = { 303, 304, 305, 307, 308 };
            HasStacks = Try(() => Enable(session, Power, 0x100, power, withStack: 307));
            if (!HasStacks) Enable(session, Power, 0x100, power);
            Enable(session, Processes, 0x10, 1, 2);
            Enable(session, Management, 0, 11);
            Try(() => Enable(session, Hardware, 0x90000, 220, 250));      // only adds to what the others tell
            var ready = new ManualResetEventSlim();
            Exception? problem = null;
            var listener = new Thread(() => Listen(Session, RealTime, seen, e => { problem = e; ready.Set(); })) { IsBackground = true, Name = "Power events" };
            _listener = listener;
            listener.Start();
            if (!ready.Wait(10000)) throw new TimeoutException("Windows did not begin to hand over its events");
            if (problem != null) throw problem;
            // Ask for the devices that are there already.
            var provider = Power;
            Check(EnableTraceEx2(session, ref provider, 2, 5, 0x100, 0, 0, IntPtr.Zero), "listing the devices");
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Flush() { if (IsRunning) Control(ControlFlush); }

    public void Stop()
    {
        Control(ControlStop);      // ends ProcessTrace too
        _listener?.Join(5000);
        _listener = null;
    }

    /// <summary>For tests: the same from a file, on this thread.</summary>
    internal static void ReadFile(string path, Action<PowerEvent> seen)
    {
        Exception? problem = null;
        Listen(path, 0, seen, e => problem = e);
        if (problem != null) throw problem;
    }

    /// <param name="opened">Called once: with null when it begins, or with the reason why it does not.</param>
    private static void Listen(string name, uint mode, Action<PowerEvent> seen, Action<Exception?> opened)
    {
        OnEvent onEvent = record =>
        {
            // An exception must not get into Windows' code. One strange event is no reason to stop.
            try { if (Read(record) is { } e) seen(e); }
            catch (Exception) { }
        };
        var file = Marshal.AllocHGlobal(LogFileSize);      // EVENT_TRACE_LOGFILEW
        var text = Marshal.StringToHGlobalUni(name);
        try
        {
            for (var i = 0; i < LogFileSize; i += 8) Marshal.WriteInt64(file, i, 0);
            Marshal.WriteIntPtr(file, mode == RealTime ? 8 : 0, text);
            Marshal.WriteInt32(file, 28, unchecked((int)(mode | EventRecords)));
            Marshal.WriteIntPtr(file, 424, Marshal.GetFunctionPointerForDelegate(onEvent));
            var trace = OpenTraceW(file);
            if (trace == ulong.MaxValue) { opened(new Win32Exception(Marshal.GetLastWin32Error())); return; }
            opened(null);
            ProcessTrace(new[] { trace }, 1, IntPtr.Zero, IntPtr.Zero);      // returns when the session ends
            CloseTrace(trace);
        }
        finally
        {
            Marshal.FreeHGlobal(text);
            Marshal.FreeHGlobal(file);
            GC.KeepAlive(onEvent);
        }
    }

    /// <summary>EVENT_RECORD</summary>
    private static PowerEvent? Read(IntPtr record)
    {
        var provider = (Guid)Marshal.PtrToStructure(IntPtr.Add(record, 24), typeof(Guid));
        var data = new byte[(ushort)Marshal.ReadInt16(record, 86)];
        if (data.Length > 0) Marshal.Copy(Marshal.ReadIntPtr(record, 96), data, 0, data.Length);
        var e = Parse(provider, (ushort)Marshal.ReadInt16(record, 40), Marshal.ReadByte(record, 42), Marshal.ReadInt32(record, 12), DateTime.FromFileTimeUtc(Marshal.ReadInt64(record, 16)), data);
        if (e?.Kind == PowerEventKind.Need) e.Stack = StackOf((ushort)Marshal.ReadInt16(record, 84), Marshal.ReadIntPtr(record, 88));
        return e;
    }

    /// <summary>From the list of EVENT_HEADER_EXTENDED_DATA_ITEM: a number that matters to nobody here, and then the addresses.</summary>
    internal static ulong[] StackOf(int count, IntPtr items)
    {
        for (var i = 0; i < count && items != IntPtr.Zero; i++)
        {
            var item = IntPtr.Add(items, i * 16);
            if (Marshal.ReadInt16(item, 2) != StackTrace64) continue;
            var stack = new ulong[Math.Max(0, ((ushort)Marshal.ReadInt16(item, 6) - 8) / 8)];
            var at = Marshal.ReadIntPtr(item, 8);
            for (var k = 0; k < stack.Length; k++) stack[k] = unchecked((ulong)Marshal.ReadInt64(at, 8 + k * 8));
            return stack;
        }
        return Array.Empty<ulong>();
    }

    /// <summary>The layouts are those that Windows' own manifests give. Null for an event that is not needed, or too short.</summary>
    internal static PowerEvent? Parse(Guid provider, int id, int version, int pid, DateTime utc, byte[] d)
    {
        bool Has(int bytes) => d.Length >= bytes;
        if (provider == Power)
            switch (id)
            {
                case 303 or 304 when Has(23):      // token, plugin, state, status, length, name
                    var length = BitConverter.ToUInt16(d, 21) * 2;
                    return !Has(23 + length) ? null : new PowerEvent(PowerEventKind.Device, utc) { Device = BitConverter.ToUInt64(d, 0), State = d[16], Name = Encoding.Unicode.GetString(d, 23, length).TrimEnd('\0') };
                case 305 when Has(8): return new PowerEvent(PowerEventKind.Gone, utc) { Device = BitConverter.ToUInt64(d, 0) };
                case 307 when Has(9): return new PowerEvent(PowerEventKind.Need, utc) { Pid = pid, Device = BitConverter.ToUInt64(d, 0), State = d[8] != 0 ? 1 : 0 };
                case 308 when Has(9): return new PowerEvent(PowerEventKind.Power, utc) { Device = BitConverter.ToUInt64(d, 0), State = d[8] };
                default: return null;
            }
        // The length of the name, and the name.
        if (provider == Hardware) return id is 220 or 250 && Has(4) ? new PowerEvent(PowerEventKind.Scan, utc) { Name = Encoding.Unicode.GetString(d, 2, (d.Length - 2) & ~1).TrimEnd('\0') } : null;
        // Adapter and DEVICE_POWER_STATE, in which 1 is D0.
        if (provider == Graphics) return id == 237 && Has(12) && BitConverter.ToUInt32(d, 8) == 1 ? new PowerEvent(PowerEventKind.Ask, utc) { Pid = pid } : null;
        if (provider == Processes)
        {
            if (id == 2 && Has(4)) return new PowerEvent(PowerEventKind.ProcessEnd, utc) { Pid = BitConverter.ToInt32(d, 0) };
            if (id != 1 || version > 4) return null;
            // Up to version 2: number, time, parent, session, flags (from 1 on), name. Then with more numbers, and a SID before the name.
            var (parent, name) = version == 0 ? (12, 20) : version < 3 ? (12, 24) : Has(50) ? (20, 48 + 8 + 4 * d[49]) : (0, int.MaxValue);
            return name > d.Length ? null : new PowerEvent(PowerEventKind.ProcessStart, utc) { Pid = BitConverter.ToInt32(d, 0), ParentPid = BitConverter.ToInt32(d, parent), Name = Text(d, ref name) };
        }
        if (provider == Management && id == 11)
        {
            // Correlation, two numbers, operation, computer, its full name, user, and the process that asks. Only that one is kept.
            var at = 0;
            Text(d, ref at);
            at += 8;
            for (var i = 0; i < 4; i++) Text(d, ref at);
            return Has(at + 4) ? new PowerEvent(PowerEventKind.Management, utc) { Pid = BitConverter.ToInt32(d, at) } : null;
        }
        return null;
    }

    /// <summary>Up to the zero at its end, and moves behind that.</summary>
    private static string Text(byte[] d, ref int at)
    {
        var start = at;
        while (at + 1 < d.Length && (d[at] != 0 || d[at + 1] != 0)) at += 2;
        var text = start < d.Length ? Encoding.Unicode.GetString(d, start, Math.Min(at, d.Length) - start) : "";
        at += 2;
        return text;
    }

    // ---------------------------------------------------------------- the session

    private static void Control(uint code)
    {
        var error = WithProperties(p => ControlTraceW(0, Session, p, code));
        if (code == ControlStop && error is not (0 or NotFound)) throw new Win32Exception(error);
    }

    /// <summary>EVENT_TRACE_PROPERTIES, followed by room for the names.</summary>
    private static int WithProperties(Func<IntPtr, int> use)
    {
        const int size = PropertiesSize + 2 * NameBytes;
        var p = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i += 8) Marshal.WriteInt64(p, i, 0);
            Marshal.WriteInt32(p, 0, size);
            Marshal.WriteInt32(p, 40, 1);               // times from the performance counter
            Marshal.WriteInt32(p, 44, 0x20000);
            Marshal.WriteInt32(p, 48, 64);              // KB for each buffer, and how many
            Marshal.WriteInt32(p, 52, 4);
            Marshal.WriteInt32(p, 56, 32);
            Marshal.WriteInt32(p, 64, (int)RealTime);
            Marshal.WriteInt32(p, 68, FlushSeconds);
            Marshal.WriteInt32(p, 112, PropertiesSize + NameBytes);
            Marshal.WriteInt32(p, 116, PropertiesSize);
            return use(p);
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    private static void Enable(ulong session, Guid provider, ulong keywords, params ushort[] ids) => Enable(session, provider, keywords, ids, 0);

    /// <summary>
    /// Keeps only the events with these numbers. Windows filters by event number only after building each event of the
    /// keyword, so every event of the keyword still costs CPU; this is why the session runs only while tracking is on.
    /// </summary>
    /// <param name="withStack">For this one, Windows also tells where it was asked. 0 for none.</param>
    private static void Enable(ulong session, Guid provider, ulong keywords, ushort[] ids, ushort withStack)
    {
        IntPtr filter = Filter(ids), stack = Filter(withStack), descriptors = Marshal.AllocHGlobal(32), parameters = Marshal.AllocHGlobal(48);
        try
        {
            Describe(0, filter, ids.Length, 0x80000200);      // EVENT_FILTER_TYPE_EVENT_ID and _STACKWALK
            Describe(16, stack, 1, 0x80001000);
            for (var i = 0; i < 48; i += 8) Marshal.WriteInt64(parameters, i, 0);
            Marshal.WriteInt32(parameters, 0, 2);             // ENABLE_TRACE_PARAMETERS, version 2
            Marshal.WriteInt32(parameters, 4, withStack == 0 ? 0 : 4);
            Marshal.WriteInt64(parameters, 32, descriptors.ToInt64());
            Marshal.WriteInt32(parameters, 40, withStack == 0 ? 1 : 2);
            Check(EnableTraceEx2(session, ref provider, 1, 5, keywords, 0, 0, parameters), "choosing the events");
        }
        finally { foreach (var p in new[] { filter, stack, descriptors, parameters }) Marshal.FreeHGlobal(p); }

        void Describe(int at, IntPtr what, int count, uint type)
        {
            Marshal.WriteInt64(descriptors, at, what.ToInt64());
            Marshal.WriteInt32(descriptors, at + 8, 4 + count * 2);
            Marshal.WriteInt32(descriptors, at + 12, unchecked((int)type));
        }
    }

    /// <summary>EVENT_FILTER_EVENT_ID: these, and no others</summary>
    private static IntPtr Filter(params ushort[] ids)
    {
        var filter = Marshal.AllocHGlobal(4 + ids.Length * 2);
        Marshal.WriteInt16(filter, 0, 1);
        Marshal.WriteInt16(filter, 2, (short)ids.Length);
        for (var i = 0; i < ids.Length; i++) Marshal.WriteInt16(filter, 4 + i * 2, (short)ids[i]);
        return filter;
    }

    /// <summary>For what is nice to have. False if Windows refuses it.</summary>
    private static bool Try(Action enable)
    {
        try { enable(); return true; }
        catch (Win32Exception) { return false; }
    }

    private static void Check(int error, string what)
    {
        if (error != 0) throw new Win32Exception(error, $"{what}: {new Win32Exception(error).Message}");
    }
}
