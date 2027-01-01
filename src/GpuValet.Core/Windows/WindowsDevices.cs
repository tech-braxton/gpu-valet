using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using GpuValet.Contracts;

namespace GpuValet.Core.Windows;

/// <summary>
/// Asks Windows' configuration manager directly. Answers what Get-PnpDevice and Get-PnpDeviceProperty answer, but in well
/// under a millisecond instead of about a second. Changes nothing and wakes nothing.
/// </summary>
internal class WindowsDevices : IDevices
{
    private const string DeviceSet = "a45c254e-df1c-4efd-8020-67d146a850e0", TreeSet = "4340a6c5-93fa-4706-972c-7b648008a5a7",
        DriverSet = "a8b865dd-2e3d-4094-ad97-e593a70c75d6";
    private static readonly Native.PropertyKey
        NameKey = new("b725f130-47ef-101a-a5f1-02608c9eebac", 10),
        HardwareIdsKey = new(DeviceSet, 3), CompatibleIdsKey = new(DeviceSet, 4), ServiceKey = new(DeviceSet, 6), PowerDataKey = new(DeviceSet, 32),
        LocationPathsKey = new(DeviceSet, 37), ParentKey = new(TreeSet, 8), DriverVersionKey = new(DriverSet, 3), InfKey = new(DriverSet, 5),
        StackKey = new("540b947e-8b40-45bc-a8a2-6a0b894cbda2", 14), FirmwareNameKey = new("540b947e-8b40-45bc-a8a2-6a0b894cbda2", 10),
        IdleStatusKey = new(Names.DriverPropertySet, Names.DriverPropertyIdleStatus), CyclesKey = new(Names.DriverPropertySet, Names.DriverPropertyCycleCount);
    private const string MonitorClass = "{4d36e96e-e325-11ce-bfc1-08002be10318}";

    public virtual IReadOnlyList<string> NvidiaDevices() => List("PCI").Where(id => id.StartsWith(@"PCI\VEN_10DE&", StringComparison.OrdinalIgnoreCase)).ToList();
    public virtual IReadOnlyList<string> Monitors() => List(MonitorClass);

    /// <summary>Present devices of an enumerator, such as PCI, or of a setup class: its GUID, in braces.</summary>
    protected static IReadOnlyList<string> List(string filter)
    {
        var flags = 0x100u | (filter.StartsWith("{", StringComparison.Ordinal) ? 0x200u : 1u);
        uint error = 0;
        for (var attempt = 0; attempt < 5; attempt++)      // a device may arrive between the two calls
        {
            if ((error = Native.CM_Get_Device_ID_List_SizeW(out var length, filter, flags)) != 0) break;
            var ids = new byte[length * 2];
            if ((error = Native.CM_Get_Device_ID_ListW(filter, ids, length, flags)) == Native.BufferSmall) continue;
            if (error != 0) break;
            return Encoding.Unicode.GetString(ids).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }
        throw new Refused(Refusal.Failed, $"Windows did not list its devices (error {error})");
    }

    public DeviceInfo? Read(string id)
    {
        if (string.IsNullOrEmpty(id) || Native.CM_Locate_DevNodeW(out var node, id, Native.LocatePhantom) != 0) return null;
        var d = new DeviceInfo
        {
            Id = id, Name = Text(node, NameKey), HardwareIds = AllHardwareIds(id, Texts(node, HardwareIdsKey)), Parent = Text(node, ParentKey), Service = Text(node, ServiceKey),
            Inf = Text(node, InfKey), DriverVersion = Text(node, DriverVersionKey), Stack = Texts(node, StackKey), LocationPaths = Texts(node, LocationPathsKey),
            IdleStatus = Number(node, IdleStatusKey), Cycles = Number(node, CyclesKey),
        };
        var name = new StringBuilder(201);
        if (Native.CM_Get_Device_IDW(node, name, 201, 0) == 0) d.Id = name.ToString();      // as Windows writes it
        if (Native.CM_Locate_DevNodeW(out _, id, 0) == 0 && Native.CM_Get_DevNode_Status(out var status, out _, node, 0) == 0)
        {
            d.Health = (status & 0x400) != 0 ? DeviceHealth.Error : DeviceHealth.Ok;      // DN_HAS_PROBLEM
            d.Starting = (status & 0x408) == 0;                                          // nor DN_STARTED
            d.NeedsRestart = (status & 0x100) != 0;                                       // DN_NEED_RESTART
        }
        return d;
    }

    /// <summary>The power state that Windows last gave the device (CM_POWER_DATA).</summary>
    public virtual int PowerState(string id)
    {
        if (string.IsNullOrEmpty(id) || Native.CM_Locate_DevNodeW(out var node, id, 0) != 0) return -1;
        var data = Get(node, PowerDataKey, out _);
        if (data == null || data.Length < 8) return -1;
        var state = BitConverter.ToInt32(data, 4);
        return state is >= 1 and <= 4 ? state - 1 : -1;
    }

    public string TraceName(string id) => Native.CM_Locate_DevNodeW(out var node, id, Native.LocatePhantom) == 0 && Text(node, FirmwareNameKey) is { Length: > 0 } name ? name : id;

    protected virtual IReadOnlyList<string> AllHardwareIds(string id, IReadOnlyList<string> hardwareIds) => hardwareIds;
    protected static IReadOnlyList<string> CompatibleIds(string id) =>
        Native.CM_Locate_DevNodeW(out var node, id, Native.LocatePhantom) == 0 ? Texts(node, CompatibleIdsKey) : Array.Empty<string>();

    private static byte[]? Get(uint node, Native.PropertyKey key, out uint type)
    {
        uint size = 1024, error;
        byte[] data;
        do { data = new byte[size]; error = Native.CM_Get_DevNode_PropertyW(node, ref key, out type, data, ref size, 0); } while (error == Native.BufferSmall);
        if (error != 0) return null;
        Array.Resize(ref data, (int)size);
        return data;
    }

    private static string Text(uint node, Native.PropertyKey key) =>
        Get(node, key, out var type) is { } data && type == 0x12 ? Encoding.Unicode.GetString(data).TrimEnd('\0') : "";
    private static IReadOnlyList<string> Texts(uint node, Native.PropertyKey key) =>
        Get(node, key, out var type) is { } data && type == 0x2012
            ? Encoding.Unicode.GetString(data).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
    /// <summary>Number, or NTSTATUS.</summary>
    private static uint? Number(uint node, Native.PropertyKey key) =>
        Get(node, key, out var type) is { Length: >= 4 } data && type is 0x07 or 0x18 ? BitConverter.ToUInt32(data, 0) : null;
}
