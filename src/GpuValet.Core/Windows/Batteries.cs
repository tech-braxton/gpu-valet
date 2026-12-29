using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace GpuValet.Core.Windows;

/// <summary>
/// Asks the battery itself. WMI's BatteryStatus only repeats the last answer that somebody else asked for: on a Blade 16 that
/// was 64 seconds old, and much older while the GPU was parked and nothing else ran.
/// </summary>
internal static class Batteries
{
    private const uint QueryTag = 0x294040, QueryInformation = 0x294044, QueryStatus = 0x29404C;      // IOCTL_BATTERY_*
    private const uint SystemBattery = 0x80000000, Relative = 0x40000000, OnLine = 1, Unknown = 0xFFFFFFFF;
    private const int UnknownRate = unchecked((int)0x80000000);
    private static readonly Guid Interface = new("72631e54-78a4-11d0-bcf7-00aa00b7b32a");

    /// <summary>Energy in mWh, and what it gives in mW. Null: Windows does not know.</summary>
    public struct Answer { public bool OnCharger; public double? Energy, Rate; }

    /// <summary>The batteries that run this PC, not those of a mouse or a UPS that do not.</summary>
    public static List<Answer> Read()
    {
        var all = new List<Answer>();
        foreach (var path in Paths())
        {
            using var battery = Native.CreateFileW(path, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);      // to read, shared, existing
            if (battery.IsInvalid) throw new Win32Exception();
            var tag = Ask(battery, QueryTag, new byte[4], 4);
            if (tag == null || BitConverter.ToUInt32(tag, 0) == 0) continue;      // an empty bay
            var information = Ask(battery, QueryInformation, Join(tag, new byte[8]), 36) ?? throw new Win32Exception();
            var kind = BitConverter.ToUInt32(information, 0);
            if ((kind & SystemBattery) == 0) continue;
            // Tag, and zeros: do not wait for a change, answer now.
            var status = Ask(battery, QueryStatus, Join(tag, new byte[16]), 16) ?? throw new Win32Exception();
            var energy = BitConverter.ToUInt32(status, 4);
            var rate = BitConverter.ToInt32(status, 12);
            var inWatts = (kind & Relative) == 0;
            all.Add(new Answer
            {
                OnCharger = (BitConverter.ToUInt32(status, 0) & OnLine) != 0,
                Energy = inWatts && energy != Unknown ? energy : null, Rate = inWatts && rate != UnknownRate ? -(double)rate : null,
            });
        }
        return all;
    }

    private static byte[] Join(byte[] a, byte[] b) { var c = new byte[a.Length + b.Length]; a.CopyTo(c, 0); b.CopyTo(c, a.Length); return c; }

    private static byte[]? Ask(Microsoft.Win32.SafeHandles.SafeFileHandle battery, uint what, byte[] question, int size)
    {
        var answer = new byte[size];
        return Native.DeviceIoControl(battery, what, question, question.Length, answer, size, out var got, IntPtr.Zero) && got == size ? answer : null;
    }

    private static string[] Paths()
    {
        var kind = Interface;
        for (var i = 0; i < 5; i++)
        {
            var error = Native.CM_Get_Device_Interface_List_SizeW(out var length, ref kind, null, 0);
            if (error != 0) throw new IOException($"The batteries cannot be listed ({error})");
            var list = new char[length];
            error = Native.CM_Get_Device_Interface_ListW(ref kind, null, list, length, 0);
            if (error == Native.BufferSmall) continue;      // one more since
            if (error != 0) throw new IOException($"The batteries cannot be listed ({error})");
            return new string(list).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }
        throw new IOException("The list of batteries keeps changing");
    }
}
