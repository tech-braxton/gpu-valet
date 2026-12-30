using System;
using System.Collections.Generic;
using System.Linq;
using GpuValet.Contracts;

namespace GpuValet.Core;

/// <summary>
/// The NVIDIA GPU, and everything else on its card: audio, on some laptops also a USB-C controller. The slot can only lose
/// its power once all of them sleep.
/// </summary>
internal sealed class Card
{
    private Card(DeviceInfo gpu, string slotId, IReadOnlyList<DeviceInfo> functions) => (Gpu, SlotId, Functions) = (gpu, slotId, functions);

    public DeviceInfo Gpu { get; }
    public string SlotId { get; }
    /// <summary>In the order they are parked, the GPU last.</summary>
    public IReadOnlyList<DeviceInfo> Functions { get; }

    public static DeviceKind KindOf(DeviceInfo d) => DeviceIds.Kind(DeviceIds.PciClass(d.HardwareIds));

    /// <summary>Every present NVIDIA device. Throws if Windows leaves one half-described: it would keep its driver, and the slot its power.</summary>
    public static IReadOnlyList<DeviceInfo> ReadAll(IDevices devices)
    {
        var all = new List<DeviceInfo>();
        foreach (var id in devices.NvidiaDevices())
        {
            var d = devices.Read(id);
            if (d == null || d.HardwareIds.Count == 0 || d.HardwareIds[0] == "" || d.Parent == "")
                throw new Refused(Refusal.Failed, "Windows did not say enough about " + DeviceIds.Short(id));
            all.Add(d);
        }
        return all;
    }

    /// <summary>Null if there is not exactly one GPU.</summary>
    public static Card? From(IReadOnlyList<DeviceInfo> all)
    {
        var gpus = all.Where(d => KindOf(d) == DeviceKind.Gpu).ToList();
        if (gpus.Count != 1) return null;
        var gpu = gpus[0];
        var others = all.Where(d => d != gpu && string.Equals(d.Parent, gpu.Parent, StringComparison.OrdinalIgnoreCase));
        return new Card(gpu, gpu.Parent, others.Concat(new[] { gpu }).ToList());
    }

    public static Card? Find(IDevices devices) => From(ReadAll(devices));

    /// <summary>What to save before parking.</summary>
    public IReadOnlyList<ParkDevice> ToSave(IDrivers drivers) => Functions.Select(f =>
    {
        var d3cold = drivers.D3coldKeys(f.Id);
        return new ParkDevice
        {
            Id = f.Id, HardwareId = f.HardwareIds[0], Kind = KindOf(f), Inf = f.Inf, Service = f.Service, D3cold = d3cold, D3coldOff = d3cold.Where(drivers.IsD3coldOff).ToList(),
        };
    }).ToList();
}
