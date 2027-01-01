using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace GpuValet.App.SystemIntegration;

/// <summary>The name that people know a program by, and where it is, for its icon.</summary>
internal static class ProgramInfo
{
    private const uint QueryLimitedInformation = 0x1000;
    private const int LongestName = 60;

    /// <summary>Nulls if Windows does not say. The list then shows the name of the process.</summary>
    public static (string? Name, string? Path) Of(int processId)
    {
        try
        {
            var path = PathOf(processId);
            return path == null ? (null, null) : (Clean(FileVersionInfo.GetVersionInfo(path).FileDescription), path);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>A program can write anything there.</summary>
    internal static string? Clean(string? description)
    {
        if (description == null) return null;
        var text = new string(description.Select(c => char.IsControl(c) || char.IsWhiteSpace(c) ? ' ' : c)
            .Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        if (text.Length == 0) return null;
        return text.Length <= LongestName ? text : text.Substring(0, LongestName - 3).TrimEnd() + "...";
    }

    /// <summary>Process.MainModule is refused for a program that runs as administrator. This is not.</summary>
    private static string? PathOf(int processId)
    {
        var process = OpenProcess(QueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero) return null;
        try
        {
            var path = new StringBuilder(1024);
            var length = path.Capacity;
            return QueryFullProcessImageName(process, 0, path, ref length) ? path.ToString() : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
