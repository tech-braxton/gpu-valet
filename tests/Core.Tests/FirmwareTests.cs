using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

[TestClass]
public class FirmwareTests
{
    // ---- a very small assembler for ACPI tables
    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] Name(string s) => Encoding.ASCII.GetBytes(s);
    private static byte[] Sized(byte[] op, byte[] body)
    {
        var n = body.Length + 1;
        var length = n < 0x40 ? new[] { (byte)n } : n + 1 < 0x1000 ? new[] { (byte)(0x40 | (n + 1) & 0xF), (byte)((n + 1) >> 4) } : new[] { (byte)(0x80 | (n + 2) & 0xF), (byte)((n + 2) >> 4), (byte)((n + 2) >> 12) };
        return Cat(op, length, body);
    }
    private static byte[] Scope(byte[] path, params byte[][] body) => Sized(new byte[] { 0x10 }, Cat(path, Cat(body)));
    private static byte[] Device(string name, params byte[][] body) => Sized(new byte[] { 0x5B, 0x82 }, Cat(Name(name), Cat(body)));
    private static byte[] Method(string name, params byte[][] body) => Sized(new byte[] { 0x14 }, Cat(Name(name), new byte[] { 0 }, Cat(body)));
    private static byte[] Value(string name) => Cat(new byte[] { 0x08 }, Name(name), new byte[] { 0x01 });
    private static byte[] Table(string signature, params byte[][] body)
    {
        var all = Cat(Name(signature), new byte[32], Cat(body));
        BitConverter.GetBytes(all.Length).CopyTo(all, 4);
        return all;
    }
    private static readonly byte[] SbPath = Cat(Name("\\"), Name("_SB_"));
    private static byte[] Path3(string a, string b, string c) => Cat(new byte[] { (byte)'\\', 0x2F, 3 }, Name(a), Name(b), Name(c));
    private static readonly byte[] Filler = Enumerable.Range(0, 300).Select(i => (byte)(i * 7 % 13 + 0x60)).ToArray();

    private static readonly string[] Slot = { "PCIROOT(0)#PCI(0100)", "ACPI(_SB_)#ACPI(PC00)#ACPI(RP11)" };
    private static FirmwareHint Check(params byte[][] tables) => FirmwareTables.Check(tables, Slot, false);
    private static byte[] Dsdt(params byte[][] inSlot) => Table("DSDT", Scope(SbPath, Device("PC00", Filler, Device("RP11", inSlot), Device("RP12", Method("_PS0")))));

    [TestMethod]
    public void ASlotWithAPowerSwitchLooksSupported()
    {
        Assert.AreEqual(FirmwareHint.LooksSupported, Check(Dsdt(Filler, Method("_PR3", Value("XXXX")))));
        Assert.AreEqual(FirmwareHint.LooksSupported, Check(Dsdt(Value("_PR3"))));
        // Added by another table, as most laptops do, on the slot or on the device in it.
        Assert.AreEqual(FirmwareHint.LooksSupported, Check(Dsdt(), Table("SSDT", Filler, Scope(Path3("_SB_", "PC00", "RP11"), Value("_PR3")))));
        Assert.AreEqual(FirmwareHint.LooksSupported, Check(Dsdt(), Table("SSDT", Scope(Path3("_SB_", "PC00", "RP11"), Device("PXSX", Method("_PR3"))))));
        Assert.AreEqual(FirmwareHint.LooksSupported, Check(Dsdt(), Table("SSDT", Scope(SbPath, Scope(Cat(new byte[] { 0x2E }, Name("PC00"), Name("RP11")), Method("_PR3"))))));
        // With its whole path in one name, and without a scope around it.
        var path = Cat(new byte[] { (byte)'\\', 0x2F, 4 }, Name("_SB_"), Name("PC00"), Name("RP11"), Name("_PR3"));
        Assert.AreEqual(FirmwareHint.LooksSupported, Check(Dsdt(), Table("SSDT", new byte[] { 0x08 }, path, new byte[] { 0x01 })));
        Assert.AreEqual(FirmwareHint.LooksSupported, Check(Dsdt(), Table("SSDT", Sized(new byte[] { 0x14 }, Cat(path, new byte[] { 0 })))));
    }

    [TestMethod]
    public void OnlyAFirmwareThatNeverUsesOneLooksUnsupported()
    {
        Assert.AreEqual(FirmwareHint.LooksUnsupported, Check(Dsdt(Method("_PS0")), Table("SSDT", Filler)));
        // Processors called PR30 to PR39 are no power switch.
        Assert.AreEqual(FirmwareHint.LooksUnsupported, Check(Dsdt(), Table("SSDT", Scope(Cat(new byte[] { (byte)'\\', 0x2E }, Name("_SB_"), Name("PR30")), Method("_PPC")))));
    }

    [TestMethod]
    public void InDoubtItIsUnknown()
    {
        Assert.AreEqual(FirmwareHint.Unknown, Check(Table("DSDT", Scope(SbPath, Device("PC00", Device("RP11"), Device("RP12", Method("_PR3")))))), "another slot has one");
        Assert.AreEqual(FirmwareHint.Unknown, Check(Table("DSDT", Scope(SbPath, Device("PC00")))), "the slot is not in the tables");
        Assert.AreEqual(FirmwareHint.Unknown, Check(Dsdt(new byte[] { 0x5B, 0x20 }, Name("XXXX"), Name("YYYY"))), "it loads more later");
        Assert.AreEqual(FirmwareHint.Unknown, Check(), "no tables");
        Assert.AreEqual(FirmwareHint.Unknown, Check(Table("SSDT", Filler)), "no main table");
        var cut = Dsdt(Method("_PR3")).Take(100).ToArray();
        Assert.AreEqual(FirmwareHint.Unknown, Check(cut), "cut off");
        Assert.AreEqual(FirmwareHint.Unknown, FirmwareTables.Check(new[] { Dsdt(Method("_PR3")) }, new[] { "PCIROOT(0)#PCI(0100)" }, false), "no ACPI path");
        Assert.AreEqual(FirmwareHint.Unknown, FirmwareTables.Check(new[] { Dsdt(Method("_PR3")) }, Slot, true), "somebody turned the deepest sleep off");
    }

    [TestMethod]
    public void RandomBytesDoNoHarm()
    {
        var random = new Random(1);
        for (var i = 0; i < 300; i++)
        {
            var noise = new byte[random.Next(2000)];
            random.NextBytes(noise);
            // Many scopes and lengths, to get deep into it.
            for (var j = 0; j < noise.Length; j++) if (noise[j] % 3 == 0) noise[j] = 0x10; else if (noise[j] % 7 == 0) noise[j] = (byte)'A';
            Check(Table("DSDT", noise));
        }
    }

    [TestMethod]
    public void ReadsTheProcessTableOfNvidiaSmi()
    {
        const string text = @"
|   0  NVIDIA GeForce RTX 5080 ...  WDDM  |   00000000:02:00.0 Off |                  N/A |
+-----------------------------------------------------------------------------------------+
| Processes:                                                                              |
|  GPU   GI   CI              PID   Type   Process name                        GPU Memory |
|        ID   ID                                                               Usage      |
|=========================================================================================|
|    0   N/A  N/A            4321    C+G   ...ce\Some Game\game.exe              N/A      |
|    0   N/A  N/A            4321    C+G   ...ce\Some Game\game.exe              N/A      |
|    0   N/A  N/A              12      G   C:\Windows\System32\dwm.exe           N/A      |
|    0   N/A  N/A            99999      C   python.exe                           N/A      |
+-----------------------------------------------------------------------------------------+";
        CollectionAssert.AreEqual(new[] { 4321, 12, 99999 }, Windows.SmiTable.Processes(text.Replace("\r", "")).ToArray());
        Assert.AreEqual(0, Windows.SmiTable.Processes("|  No running processes found |").Count);
        Assert.AreEqual(0, Windows.SmiTable.Processes("NVIDIA-SMI has failed").Count);
    }
}
