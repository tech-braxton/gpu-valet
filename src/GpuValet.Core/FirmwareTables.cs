using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using GpuValet.Contracts;

namespace GpuValet.Core;

/// <summary>
/// The firmware pre-check. For a device whose power comes through its slot, Microsoft asks the firmware to declare _PR3 for
/// that slot: the power that Windows may turn off. This looks for it in the ACPI tables, without running any of their code.
/// It is advice only: the trial decides. If in doubt, the answer is Unknown.
/// </summary>
internal static class FirmwareTables
{
    private const int HeaderLength = 36;

    /// <param name="tables">The DSDT and every SSDT, with their headers.</param>
    /// <param name="slotPaths">Location paths of the slot, one of them like ACPI(_SB_)#ACPI(PC00)#ACPI(RP11).</param>
    public static FirmwareHint Check(IReadOnlyList<byte[]> tables, IReadOnlyList<string> slotPaths, bool d3coldTurnedOff)
    {
        var slot = slotPaths.Select(AcpiPath).FirstOrDefault(p => p != null);
        if (slot == null || d3coldTurnedOff || !tables.Any(t => IsTable(t, "DSDT")) || tables.Any(t => !IsTable(t, "DSDT") && !IsTable(t, "SSDT"))) return FirmwareHint.Unknown;
        var found = new Findings();
        foreach (var table in tables) new Walker(table, found).Walk(HeaderLength, table.Length, "");
        // On the slot itself, or on the device in it: older firmware does the latter.
        if (found.PowerOff.Any(p => p == slot || p.StartsWith(slot + ".", StringComparison.Ordinal))) return FirmwareHint.LooksSupported;
        // Only a firmware that never uses _PR3, and that loads no further tables later, is a clear no.
        return found.Devices.Contains(slot) && found.PowerOff.Count == 0 && !found.LoadsMore ? FirmwareHint.LooksUnsupported : FirmwareHint.Unknown;
    }

    /// <summary>ACPI(_SB_)#ACPI(PC00)#ACPI(RP11) becomes _SB_.PC00.RP11. Null for other kinds of paths.</summary>
    public static string? AcpiPath(string location)
    {
        var names = new List<string>();
        foreach (var part in location.Split('#'))
        {
            if (part.Length != 10 || !part.StartsWith("ACPI(", StringComparison.Ordinal) || part[9] != ')') return null;
            names.Add(part.Substring(5, 4));
        }
        return string.Join(".", names);
    }

    private static bool IsTable(byte[] t, string signature) =>
        t.Length > HeaderLength && Encoding.ASCII.GetString(t, 0, 4) == signature && BitConverter.ToInt32(t, 4) == t.Length;

    private sealed class Findings
    {
        public readonly HashSet<string> Devices = new(StringComparer.Ordinal);
        /// <summary>Scopes that declare _PR3.</summary>
        public readonly HashSet<string> PowerOff = new(StringComparer.Ordinal);
        public bool LoadsMore;
    }

    /// <summary>
    /// Follows scopes and devices, and reads everything between them byte by byte. The bytes of a definition can also turn
    /// up by chance in other data, which is why a scope needs a valid length and valid names.
    /// </summary>
    private sealed class Walker
    {
        private readonly byte[] _t;
        private readonly Findings _found;
        public Walker(byte[] table, Findings found) => (_t, _found) = (table, found);

        public void Walk(int from, int to, string scope)
        {
            for (var i = from; i < to; i++)
            {
                var device = _t[i] == 0x5B && i + 1 < to && _t[i + 1] == 0x82;                 // DeviceOp
                if (device || _t[i] == 0x10)                                                   // ScopeOp
                {
                    var at = i + (device ? 2 : 1);
                    if (Length(at, to, out var end, out var name) && Name(name, end, scope, out var path, out var body))
                    {
                        if (device) _found.Devices.Add(path);
                        Walk(body, end, path);
                        i = end - 1;
                        continue;
                    }
                }
                // Method(_PR3 or Name(_PR3, also with a path in front. The letters alone are not enough: _SB_.PR30 contains them as well.
                if (_t[i] == 0x08) AddPowerOff(i + 1, to, scope);
                if (_t[i] == 0x14 && Length(i + 1, to, out var last, out var method)) AddPowerOff(method, last, scope);
                if (_t[i] == 0x5B && i + 1 < to && (_t[i + 1] == 0x20 || _t[i + 1] == 0x1F)) _found.LoadsMore = true;      // LoadOp, LoadTableOp
            }
        }

        private void AddPowerOff(int at, int to, string scope)
        {
            if (!Name(at, to, scope, out var path, out var next) || next - at < 4 || !path.EndsWith("_PR3", StringComparison.Ordinal)) return;
            _found.PowerOff.Add(path.Length > 4 ? path.Substring(0, path.Length - 5) : "");
        }

        /// <summary>PkgLength: the first byte says how many more follow. The length counts from itself.</summary>
        private bool Length(int at, int to, out int end, out int next)
        {
            end = next = 0;
            if (at >= to) return false;
            var more = _t[at] >> 6;
            if (at + more >= to || more > 0 && (_t[at] & 0x30) != 0) return false;
            var length = more == 0 ? _t[at] & 0x3F : _t[at] & 0x0F;
            for (var i = 0; i < more; i++) length |= _t[at + 1 + i] << (4 + 8 * i);
            (next, end) = (at + 1 + more, at + length);
            return end > next && end <= to;
        }

        private bool Name(int at, int to, string scope, out string path, out int next)
        {
            path = scope;
            next = at;
            if (at < to && _t[at] == (byte)'\\') { path = ""; at++; }
            else
                while (at < to && _t[at] == (byte)'^')
                {
                    var dot = path.LastIndexOf('.');
                    path = dot < 0 ? "" : path.Substring(0, dot);
                    at++;
                }
            if (at >= to) return false;
            var count = 1;
            if (_t[at] == 0x2E) { count = 2; at++; }                                          // DualNamePrefix
            else if (_t[at] == 0x2F) { if (at + 1 >= to) return false; count = _t[at + 1]; at += 2; }
            else if (_t[at] == 0x00) { next = at + 1; return true; }                          // Scope(\)
            if (count == 0 || at + 4 * count > to) return false;
            for (var n = 0; n < count; n++, at += 4)
            {
                for (var c = 0; c < 4; c++)
                    if (!((char)_t[at + c] is >= 'A' and <= 'Z' or '_' || c > 0 && (char)_t[at + c] is >= '0' and <= '9')) return false;
                path = (path == "" ? "" : path + ".") + Encoding.ASCII.GetString(_t, at, 4);
            }
            next = at;
            return true;
        }
    }
}
