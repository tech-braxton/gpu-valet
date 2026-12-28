using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace GpuValet.Core;

internal enum DeviceKind { Gpu, Audio, Usb, Other }

/// <summary>Checks on every device ID, INF name and registry key before it is used, wherever it came from.</summary>
internal static class DeviceIds
{
#if MACHINE_TEST
    // Dummy devices: ROOT\GPUVALETTEST\0000
    private static readonly Regex Instance = Pattern(@"^ROOT\\[0-9A-Za-z_]{1,64}\\[0-9]{4}\z");
    private static readonly Regex Hardware = Pattern(@"^ROOT\\[0-9A-Za-z_&]{1,128}\z");
#else
    private static readonly Regex Instance = Pattern(@"^PCI\\VEN_10DE&DEV_[0-9A-F]{4}(&[0-9A-Z]{1,8}_[0-9A-F]{1,16}){0,4}\\[0-9A-Z&_.\-]{1,100}\z");
    private static readonly Regex Hardware = Pattern(@"^PCI\\VEN_10DE&DEV_[0-9A-F]{4}(&[0-9A-Z]{1,8}_[0-9A-F]{1,16}){0,4}\z");
#endif
    private static readonly Regex PublishedInf = Pattern(@"^oem[0-9]{1,6}\.inf\z");
    private static readonly Regex PlainInf = Pattern(@"^[0-9A-Z][0-9A-Z_\-]{0,63}\.inf\z");
    private static readonly Regex ServiceName = Pattern(@"^[0-9A-Z_.\-]{1,80}\z");
    private static readonly Regex Class = Pattern(@"&CC_([0-9A-F]{4})\z");
    private static readonly Regex KeyBelow = Pattern(@"^(\\(?!\.{1,2}(\\|\z))[^\\/\x00-\x1f]{1,255}){0,8}\z");
    private static readonly Regex Hex = Pattern(@"^[0-9A-F]{40}\z");

    private const string EnumKey = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Enum\";

    private static Regex Pattern(string text) => new(text, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static bool IsInstanceId(string? id) => id != null && Instance.IsMatch(id);
    public static bool IsHardwareId(string? id) => id != null && Hardware.IsMatch(id);
    public static bool IsPublishedInf(string? inf) => inf != null && PublishedInf.IsMatch(inf);
    public static bool IsInf(string? inf) => inf != null && (PublishedInf.IsMatch(inf) || PlainInf.IsMatch(inf));
    public static bool IsServiceName(string? name) => name != null && ServiceName.IsMatch(name);
    public static bool IsThumbprint(string? text) => text != null && Hex.IsMatch(text);

    /// <summary>The key where Windows keeps a device's own settings, as a full name.</summary>
    public static string ParametersKey(string id) => EnumKey + id + @"\Device Parameters";
    public static bool IsKeyOf(string id, string? key)
    {
        var root = ParametersKey(id);
        return key != null && IsInstanceId(id) && key.StartsWith(root, StringComparison.OrdinalIgnoreCase) && KeyBelow.IsMatch(key.Substring(root.Length));
    }

    public static bool IsSettingsKey(string key) =>
        key.StartsWith(EnumKey, StringComparison.OrdinalIgnoreCase) && key.IndexOf(@"\Device Parameters", StringComparison.OrdinalIgnoreCase) > 0 && !key.Contains("..");

    /// <summary>PCI class and subclass: 0300 or 0302 is a GPU, 0403 audio, 0C03 USB. Empty if unknown.</summary>
    public static string PciClass(IEnumerable<string> hardwareIds)
    {
        foreach (var id in hardwareIds)
        {
            var m = Class.Match(id);
            if (m.Success) return m.Groups[1].Value.ToUpperInvariant();
        }
        return "";
    }

    public static DeviceKind Kind(string pciClass) =>
        pciClass.StartsWith("03", StringComparison.Ordinal) ? DeviceKind.Gpu
        : pciClass == "0403" ? DeviceKind.Audio
        : pciClass.StartsWith("0C", StringComparison.Ordinal) ? DeviceKind.Usb
        : DeviceKind.Other;

    /// <summary>For logs and diagnostics: without the last part, which is different on every PC.</summary>
    public static string Short(string id)
    {
        var last = id.LastIndexOf('\\');
        return last > id.IndexOf('\\') ? id.Substring(0, last) : id;
    }
}
