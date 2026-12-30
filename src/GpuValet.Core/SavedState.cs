using System;
using System.Collections.Generic;
using System.Linq;

namespace GpuValet.Core;

internal enum Phase { Parking, Parked, BringingBack }

/// <summary>One device of the card, as it was before we changed anything.</summary>
internal sealed class ParkDevice
{
    public string Id = "";
    public string HardwareId = "";
    public DeviceKind Kind;
    /// <summary>Empty only if the saved state was lost.</summary>
    public string Inf = "";
    /// <summary>Empty if it had none.</summary>
    public string Service = "";
    /// <summary>Registry keys that had the power setting D3ColdSupported.</summary>
    public IReadOnlyList<string> D3cold = Array.Empty<string>();
    /// <summary>Those of them in which it was 0.</summary>
    public IReadOnlyList<string> D3coldOff = Array.Empty<string>();
}

/// <summary>contracts/saved-state.md. It is the only thing that is certain after a crash, so it is always written first.</summary>
internal sealed class SavedState
{
    public const int Format = 1;
    /// <summary>In place of a state that was gone: something was parked, and nobody has seen the GPU back yet. Reads as lost.</summary>
    public const string LostNote = "{\"format\":1,\"lost\":true}";
    private const int MaxDevices = 16;

    public Phase Phase;
    public bool KeepParked;
    /// <summary>The Windows start in which Phase last changed.</summary>
    public string BootId = "";
    /// <summary>A step ran out of time. In the same Windows start, nothing may be tried again.</summary>
    public bool Stuck;
    public DateTime Since;
    /// <summary>In the order they are parked, the GPU last.</summary>
    public IReadOnlyList<ParkDevice> Devices = Array.Empty<ParkDevice>();
    /// <summary>Certificates that we added to a store and have not removed yet.</summary>
    public List<TrustEntry> Trust = new();

    public string ToJson() => JsonObject.Write(new Dictionary<string, object?>
    {
        ["format"] = Format, ["phase"] = Phase.ToString(), ["keepParked"] = KeepParked, ["bootId"] = BootId, ["stuck"] = Stuck,
        ["since"] = Since.ToUniversalTime().ToString("o"),
        ["devices"] = Devices.Select(d => new Dictionary<string, object?>
        {
            ["id"] = d.Id, ["hardwareId"] = d.HardwareId, ["kind"] = d.Kind.ToString(), ["inf"] = d.Inf, ["service"] = d.Service,
            ["d3cold"] = d.D3cold.ToArray(), ["d3coldOff"] = d.D3coldOff.ToArray(),
        }).ToArray(),
        ["trust"] = Trust.Select(t => new Dictionary<string, object?> { ["store"] = t.Store, ["thumbprint"] = t.Thumbprint }).ToArray(),
    });

    /// <summary>Null for a newer format. Throws InvalidDataException if anything in it is not as it should be.</summary>
    public static SavedState? FromJson(string text)
    {
        var o = JsonObject.Parse(text);
        var format = o.Int("format");
        if (format > Format) return null;
        if (format != Format) throw JsonObject.Bad("format");
        if (o.Has("lost")) throw new System.IO.InvalidDataException("it was gone before, and the GPU has not been confirmed back since");
        var devices = o.Objects("devices");
        if (devices.Count is 0 or > MaxDevices) throw JsonObject.Bad("devices");
        var state = new SavedState
        {
            Phase = o.Enum<Phase>("phase"), KeepParked = o.Bool("keepParked"), BootId = o.Text("bootId"),
            Stuck = o.Has("stuck") && o.Bool("stuck"), Since = o.Time("since"), Devices = devices.Select(Device).ToList(),
            Trust = o.Has("trust") ? o.Objects("trust").Select(Trusted).ToList() : new(),
        };
        if (state.BootId.Length is 0 or > 64) throw JsonObject.Bad("bootId");
        if (state.Devices.Count(d => d.Kind == DeviceKind.Gpu) != 1 || state.Devices[state.Devices.Count - 1].Kind != DeviceKind.Gpu) throw JsonObject.Bad("not one GPU, last");
        if (state.Devices.Select(d => d.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != state.Devices.Count) throw JsonObject.Bad("a device is there twice");
        return state;
    }

    private static ParkDevice Device(JsonObject o)
    {
        var d = new ParkDevice
        {
            Id = o.Text("id"), HardwareId = o.Text("hardwareId"), Kind = o.Enum<DeviceKind>("kind"), Inf = o.Text("inf"), Service = o.Text("service"),
            D3cold = o.Texts("d3cold"), D3coldOff = o.Has("d3coldOff") ? o.Texts("d3coldOff") : Array.Empty<string>(),
        };
        if (!DeviceIds.IsInstanceId(d.Id)) throw JsonObject.Bad("id");
        if (!DeviceIds.IsHardwareId(d.HardwareId)) throw JsonObject.Bad("hardwareId");
        if (!DeviceIds.IsInf(d.Inf)) throw JsonObject.Bad("inf");      // a device without one is never parked
        if (d.Service != "" && !DeviceIds.IsServiceName(d.Service)) throw JsonObject.Bad("service");
        if (d.D3cold.Concat(d.D3coldOff).Any(k => !DeviceIds.IsKeyOf(d.Id, k))) throw JsonObject.Bad("d3cold");
        return d;
    }

    private static TrustEntry Trusted(JsonObject o)
    {
        var t = new TrustEntry(o.Text("store"), o.Text("thumbprint"));
        return t.Store is "Root" or "TrustedPublisher" && DeviceIds.IsThumbprint(t.Thumbprint) ? t : throw JsonObject.Bad("trust");
    }
}
