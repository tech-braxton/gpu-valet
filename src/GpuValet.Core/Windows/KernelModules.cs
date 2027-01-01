using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace GpuValet.Core.Windows;

/// <summary>Tells which driver a place in Windows' memory belongs to. Windows gives the addresses only to administrators and SYSTEM.</summary>
internal static class KernelModules
{
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern bool K32EnumDeviceDrivers([Out] IntPtr[] bases, int bytes, out int needed);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint K32GetDeviceDriverBaseNameW(IntPtr at, StringBuilder name, uint length);

    private const int Most = 32;

    /// <summary>Such as pci.sys+0x1a2b, without the address itself. Reads the list each time, as drivers come and go, and this is rarely asked.</summary>
    public static IReadOnlyList<string> Describe(ulong[] stack) => stack.Length == 0 ? Array.Empty<string>() : Describe(stack, Bases(), NameAt);

    internal static IReadOnlyList<string> Describe(ulong[] stack, ulong[] sortedBases, Func<ulong, string> nameAt)
    {
        var lines = new List<string>();
        foreach (var at in stack)
        {
            if (lines.Count == Most) break;
            if (at >> 63 == 0) { lines.Add("program"); break; }      // from here on it is a program's own code
            var i = Array.BinarySearch(sortedBases, at);
            if (i < 0) i = ~i - 1;
            var name = i < 0 ? "" : nameAt(sortedBases[i]);
            lines.Add(name == "" ? "?" : FormattableString.Invariant($"{name}+0x{at - sortedBases[i]:x}"));
        }
        return lines;
    }

    private static ulong[] Bases()
    {
        var bases = new IntPtr[1024];
        if (!K32EnumDeviceDrivers(bases, bases.Length * IntPtr.Size, out var bytes)) return Array.Empty<ulong>();
        var all = new List<ulong>();
        for (var i = 0; i < Math.Min(bases.Length, bytes / IntPtr.Size); i++)
            if (bases[i] != IntPtr.Zero) all.Add(unchecked((ulong)bases[i].ToInt64()));
        all.Sort();
        return all.ToArray();
    }

    private static string NameAt(ulong start)
    {
        var name = new StringBuilder(260);
        return K32GetDeviceDriverBaseNameW(new IntPtr(unchecked((long)start)), name, (uint)name.Capacity) == 0 ? "" : name.ToString();
    }
}
