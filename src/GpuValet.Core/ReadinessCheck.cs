using System;
using System.Collections.Generic;
using System.Linq;
using GpuValet.Contracts;

namespace GpuValet.Core;

/// <summary>Everything that is in the way of parking or the trial. Changes nothing.</summary>
internal sealed class ReadinessCheck
{
    /// <summary>Windows may turn on energy saver at 30%, which would spoil the comparison.</summary>
    public const int MinBatteryPercent = 40;

    private readonly World _w;
    public ReadinessCheck(World world) => _w = world;

    /// <param name="mayAskGpu">False while something is running: asking wakes the GPU and would spoil a measurement. That can change meanwhile.</param>
    public Readiness Run(Func<bool>? mayAskGpu = null)
    {
        var items = new List<ReadinessItem>();
        void Add(ReadinessCode code, Severity severity, string? subject = null) => items.Add(new ReadinessItem(code, severity, subject));
        void Blocks(ReadinessCode code, string? subject = null) => Add(code, Severity.BlocksParking, subject);

        if (!_w.Pc.IsSupportedWindows()) Blocks(ReadinessCode.UnsupportedWindows);
        if (!_w.Pc.IsLaptop()) Blocks(ReadinessCode.NotLaptop);
        if (_w.Pc.BladeEcoActive()) Blocks(ReadinessCode.OtherAppActive);      // the GPU may not even be there then
        var all = Card.ReadAll(_w.Devices);
        var gpus = all.Count(d => Card.KindOf(d) == DeviceKind.Gpu);
        if (gpus == 0) Blocks(ReadinessCode.NoNvidiaGpu);
        if (gpus > 1) Blocks(ReadinessCode.SeveralNvidiaGpus);
        if (_w.Pc.SmartAppControlOn()) Blocks(ReadinessCode.SmartAppControlOn);
        if (!_w.Package.FilesMatch()) Blocks(ReadinessCode.DriverFilesChanged);

        var card = Card.From(all);
        if (card == null) return new Readiness(FirmwareHint.Unknown, items);

        if (_w.Pc.NeedsNvidiaDriver && !string.Equals(card.Gpu.Service, "nvlddmkm", StringComparison.OrdinalIgnoreCase)) Blocks(ReadinessCode.NotNvidiaDriver);
        foreach (var f in card.Functions)
        {
            if (f.Health != DeviceHealth.Ok) Blocks(ReadinessCode.DeviceNotWorking, f.Name);
            else if (f.NeedsRestart) Add(ReadinessCode.RestartPending, f.IsWrongUntilRestart ? Severity.BlocksParking : Severity.Notice, f.Name);
            if (!_w.Drivers.IsStored(f.Inf)) Blocks(ReadinessCode.OriginalPackageMissing, f.Name);
            if (Card.KindOf(f) == DeviceKind.Usb) Add(ReadinessCode.UsbControllerOnGpu, Severity.Notice, f.Name);
        }
        foreach (var name in ScreensOn(_w.Devices, card.Gpu.Id)) Blocks(ReadinessCode.DisplayOnGpu, name);

        bool MayAsk() => mayAskGpu?.Invoke() != false;
        if (MayAsk())
        {
            var users = new GpuUserList(_w).Read(card.Gpu.Id, MayAsk)?.Users;
            if (users == null) { if (MayAsk()) Blocks(ReadinessCode.GpuUsersUnknown); }
            else foreach (var name in users.Where(u => !u.System).Select(u => u.Name).Distinct(StringComparer.OrdinalIgnoreCase)) Blocks(ReadinessCode.AppsUsingGpu, name);
        }

        if (_w.Pc.RestartPending()) Add(ReadinessCode.RestartPending, Severity.Notice);
        if (_w.Clock.Seconds < Limits.JustStartedSeconds) Add(ReadinessCode.JustStarted, Severity.BlocksTrial);
        if (_w.Pc.TaskManagerRunning()) Add(ReadinessCode.TaskManagerOpen, Severity.BlocksTrial);      // it can crash when the GPU disappears
        var battery = _w.Pc.Battery();
        if (battery == null) Add(ReadinessCode.BatteryUnreadable, Severity.BlocksTrial);
        else
        {
            if (battery.OnCharger) Add(ReadinessCode.OnCharger, Severity.BlocksTrial);
            if (battery.Percent < MinBatteryPercent) Add(ReadinessCode.BatteryLow, Severity.BlocksTrial);
        }
        if (_w.Trial.Load()?.Passed(card.Gpu.HardwareIds[0], _w.Pc.BiosVersion()) != true) Add(ReadinessCode.TrialNeeded, Severity.Notice);
        return new Readiness(_w.Pc.Firmware(card.Gpu, _w.Devices.Read(card.SlotId)), items);
    }

    /// <summary>While parked there is only one question: is there still a way back? Never wakes the GPU.</summary>
    public Readiness RunWhileParked(SavedState? state)
    {
        var gpu = state?.Devices.LastOrDefault();
        var info = gpu == null ? null : _w.Devices.Read(gpu.Id);
        var firmware = info == null ? FirmwareHint.Unknown : _w.Pc.Firmware(info, _w.Devices.Read(info.Parent));
        return new Readiness(firmware, Missing(state).Select(d => new ReadinessItem(ReadinessCode.OriginalPackageMissing, Severity.BlocksParking, Name(d.Kind))).ToList());
    }

    /// <summary>Rule 17: devices whose original driver package is no longer on this PC.</summary>
    public IEnumerable<ParkDevice> Missing(SavedState? state) => state == null ? Enumerable.Empty<ParkDevice>() : state.Devices.Where(d => !_w.Drivers.IsStored(d.Inf));

    /// <summary>The first reason not to go on, or None.</summary>
    public static Refusal Blocking(Readiness readiness, bool forTrial)
    {
        var item = readiness.Items.FirstOrDefault(i => i.Severity == Severity.BlocksParking || forTrial && i.Severity == Severity.BlocksTrial);
        return item?.Code switch
        {
            null => Refusal.None,
            ReadinessCode.DisplayOnGpu => Refusal.DisplayAttached,
            ReadinessCode.AppsUsingGpu => Refusal.GpuInUse,
            ReadinessCode.OtherAppActive => Refusal.OtherAppActive,
            ReadinessCode.DriverFilesChanged => Refusal.SignatureProblem,
            _ => Refusal.NotReady,
        };
    }

    /// <summary>
    /// Rule 19, again: minutes can pass between the readiness check and the first change. Throws if a screen runs on the GPU by
    /// now, or if the card is not the one that was checked. Wakes nothing.
    /// </summary>
    public static void RefuseIfChanged(IDevices devices, Card card)
    {
        RefuseIfScreen(devices, card.Gpu.Id);
        static string Describe(Card? c) => c == null ? "" : string.Join("|", c.Functions.Select(f => $"{f.Id}|{f.Inf}|{f.Service}"));
        if (!string.Equals(Describe(Card.Find(devices)), Describe(card), StringComparison.OrdinalIgnoreCase))
            throw new Refused(Refusal.NotReady, "The NVIDIA GPU or its driver changed since the check");
    }

    public static void RefuseIfScreen(IDevices devices, string gpuId)
    {
        if (ScreensOn(devices, gpuId).Any()) throw new Refused(Refusal.DisplayAttached, "A screen runs on the GPU by now");
    }

    /// <summary>Monitors are children of the display adapter that drives them.</summary>
    private static IEnumerable<string> ScreensOn(IDevices devices, string gpuId) => devices.Monitors().Select(devices.Read)
        .Where(m => m != null && string.Equals(m.Parent, gpuId, StringComparison.OrdinalIgnoreCase)).Select(m => m!.Name);

    private static string Name(DeviceKind kind) => kind switch
    {
        DeviceKind.Gpu => "NVIDIA GPU", DeviceKind.Audio => "NVIDIA GPU audio", DeviceKind.Usb => "NVIDIA USB-C controller", _ => "NVIDIA GPU extra device",
    };
}

/// <summary>Programs that use the GPU. Only lists them; closing is up to the app and the user.</summary>
internal sealed class GpuUserList
{
    /// <summary>NVIDIA's driver cannot answer yet when the GPU has only just been brought back.</summary>
    internal const double AskFor = 10;
    /// <summary>Longer than <see cref="IPc.GpuUsers"/> repeats an answer.</summary>
    private const double AskEvery = 2.5;

    private readonly World _w;
    public GpuUserList(World world) => _w = world;

    /// <summary>A GPU that is powered down has no users, and asking would wake it. Null if the driver does not say: then there may be some.</summary>
    /// <param name="mayAsk">Looked at before each further try. Once it is false the answer is null.</param>
    public GpuUsers? Read(string gpuId, Func<bool>? mayAsk = null)
    {
        var start = _w.Clock.Seconds;
        while (true)
        {
            if (_w.Devices.PowerState(gpuId) > 0) return new GpuUsers(true, Array.Empty<GpuUser>());
            var users = _w.Pc.GpuUsers();
            if (users != null) return new GpuUsers(false, users);
            if (_w.Clock.Seconds - start + AskEvery > AskFor) break;
            _w.Clock.Sleep(AskEvery);
            if (mayAsk?.Invoke() == false) return null;
        }
        _w.Log.Write("The NVIDIA driver did not say which programs use the GPU");
        return null;
    }
}
