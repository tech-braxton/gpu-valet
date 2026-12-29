using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace GpuValet.Core.Windows;

/// <summary>service.log. Written by the service and by valetctl recover. A log that cannot be written never stops the work.</summary>
internal sealed class FileLog : ILog
{
    private const long MaxBytes = 512 * 1024;
    private readonly string _path;
    private readonly object _gate = new();
    public FileLog(string folder) => _path = Path.Combine(folder, "service.log");

    public void Write(string text)
    {
        var line = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff'Z  '", CultureInfo.InvariantCulture) + text.Replace("\r", "").Replace("\n", " / ") + "\r\n";
        lock (_gate)
            try
            {
                if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes) Shorten();
                using var f = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                var bytes = Encoding.UTF8.GetBytes(line);
                f.Write(bytes, 0, bytes.Length);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Shorten()
    {
        var lines = File.ReadAllLines(_path);
        SafeFile.Write(_path, string.Join("\r\n", lines.Skip(lines.Length / 2)) + "\r\n");
    }

    /// <summary>The newest lines, oldest first.</summary>
    public static string[] Tail(string folder, int lines)
    {
        try
        {
            using var f = new FileStream(Path.Combine(folder, "service.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(f, Encoding.UTF8);
            var all = r.ReadToEnd().Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            return all.Skip(Math.Max(0, all.Length - lines)).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }
}

/// <summary>For when service.log cannot be used. It shows up in the diagnostics.</summary>
internal sealed class MemoryLog : ILog
{
    private readonly System.Collections.Generic.Queue<string> _lines = new();
    public void Write(string text)
    {
        lock (_lines)
        {
            _lines.Enqueue(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff'Z  '", CultureInfo.InvariantCulture) + text);
            if (_lines.Count > 1500) _lines.Dequeue();
        }
    }
    public string[] Lines { get { lock (_lines) return _lines.ToArray(); } }
}
