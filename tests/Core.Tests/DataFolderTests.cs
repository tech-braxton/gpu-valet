using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using GpuValet.Contracts;
using GpuValet.Core.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

/// <summary>
/// The service cleans its data folder as SYSTEM. Whatever an ordinary user left there, nothing outside may change. These run in
/// a temporary folder without administrator rights: this user plays the part of SYSTEM, and names that begin with "planted"
/// count as somebody else's. The last test uses the real rules, and needs an administrator.
/// </summary>
[TestClass]
public class DataFolderTests
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "GpuValetTest-" + Guid.NewGuid().ToString("N"));
    private string Data => Path.Combine(_work, "data");
    private string Outside => Path.Combine(_work, "outside");
    private string Precious => Path.Combine(Outside, "precious.txt");
    private string _before = "";
    private static readonly SecurityIdentifier Everybody = new(WellKnownSidType.WorldSid, null);

    [TestInitialize]
    public void Make()
    {
        Directory.CreateDirectory(Path.Combine(Outside, "sub"));
        File.WriteAllText(Precious, "x");
        File.WriteAllText(Path.Combine(Outside, "sub", "deep.txt"), "y");
        File.SetAttributes(Precious, FileAttributes.ReadOnly | FileAttributes.Archive);
        _before = Snapshot(Outside);
    }

    [TestCleanup]
    public void Remove()
    {
        // Links first, so that nothing here is ever followed either.
        File.SetAttributes(Precious, FileAttributes.Normal);
        DataFolder.DeleteOwn(_work);
    }

    /// <summary>Names, contents, attributes, owners and permissions.</summary>
    private static string Snapshot(string folder) => string.Join("\n", new[] { folder }.Concat(Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories)).OrderBy(p => p, StringComparer.Ordinal).Select(p =>
    {
        const AccessControlSections what = AccessControlSections.Owner | AccessControlSections.Access;
        var folderHere = Directory.Exists(p);
        return $"{p}|{File.GetAttributes(p)}|{(folderHere ? "" : File.ReadAllText(p))}|{(folderHere ? Directory.GetAccessControl(p, what).GetSecurityDescriptorSddlForm(what) : File.GetAccessControl(p, what).GetSecurityDescriptorSddlForm(what))}";
    }));
    private void OutsideIsUntouched() => Assert.AreEqual(_before, Snapshot(Outside));

    private static void Cmd(string command)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Native.System32("cmd.exe"), "/c " + command) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.AreEqual(0, p.ExitCode, command);
    }
    private static void Junction(string link, string to) => Cmd($"mklink /J \"{link}\" \"{to}\"");
    private static void HardLink(string link, string to) => Cmd($"mklink /H \"{link}\" \"{to}\"");

    private static string Me { get { using var me = WindowsIdentity.GetCurrent(); return me.User!.Value; } }
    private static bool OursHere(string name, SecurityIdentifier who) =>
        !name.StartsWith("planted", StringComparison.Ordinal) && (who.Value == Me || who.Value is "S-1-5-18" or "S-1-5-32-544");
    private DataFolder Secure(Func<string, SecurityIdentifier, bool>? isOurs = null) => new DataFolder(Data, Me, $"(A;OICI;FA;;;{Me})", isOurs ?? OursHere).Secure();
    private string InData(string name) => Path.Combine(Data, name);
    private string[] Names => Directory.GetFileSystemEntries(Data).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
    private string[] Aside => Directory.GetFileSystemEntries(_work, "data.not-ours-*");

    [TestMethod]
    public void ANewFolderHasItsPermissionsFromTheStart()
    {
        var folder = Secure();
        Assert.IsTrue(folder.Usable && folder.Problem == null && folder.CanUse("state.json"));
        var rules = Directory.GetAccessControl(Data);
        Assert.IsTrue(rules.AreAccessRulesProtected);
        var users = rules.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Single(r => r.IdentityReference.Value == "S-1-5-32-545");
        Assert.AreEqual(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, users.FileSystemRights);
        Assert.AreEqual(0, folder.Notes.Count);

        // What is ours stays, on every later start.
        File.WriteAllText(InData("state.json"), "s");
        Directory.CreateDirectory(InData("signed"));
        File.WriteAllText(Path.Combine(InData("signed"), "a"), "a");
        Assert.AreEqual(0, Secure().Notes.Count);
        Assert.AreEqual("s", File.ReadAllText(InData("state.json")));
        Assert.IsTrue(File.Exists(Path.Combine(InData("signed"), "a")));
    }

    [TestMethod]
    public void ADataFolderThatIsAJunction()
    {
        Junction(Data, Outside);
        Assert.IsTrue(File.Exists(InData("precious.txt")));
        var folder = Secure();
        Assert.IsTrue(folder.Usable && folder.Problem == null);
        Assert.AreEqual(0, Names.Length);
        Assert.AreEqual((FileAttributes)0, File.GetAttributes(Data) & FileAttributes.ReparsePoint);
        OutsideIsUntouched();
    }

    [TestMethod]
    public void AFolderThatSomebodyElseMadeIsMovedAsideUnopened()
    {
        Directory.CreateDirectory(Data);
        File.WriteAllText(InData("state.json"), "planted");
        Junction(InData("link"), Outside);
        var asked = 0;
        var folder = Secure((name, who) => asked++ > 0 && OursHere(name, who));      // only the first folder is somebody else's
        Assert.IsTrue(folder.Usable && folder.Problem == null);
        Assert.AreEqual(0, Names.Length);
        Assert.AreEqual("planted", File.ReadAllText(Path.Combine(Aside.Single(), "state.json")));
        Assert.IsTrue(File.Exists(Path.Combine(Aside.Single(), "link", "precious.txt")), "not even looked at");
        OutsideIsUntouched();
    }

    [TestMethod]
    public void AFolderThatOthersCanChangeIsMovedAsideAsWell()
    {
        Directory.CreateDirectory(Data);
        var rules = Directory.GetAccessControl(Data);
        rules.AddAccessRule(new FileSystemAccessRule(Everybody, FileSystemRights.CreateFiles, InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
        Directory.SetAccessControl(Data, rules);
        File.WriteAllText(InData("state.json"), "perhaps planted");
        Assert.IsNull(Secure().Problem);
        Assert.AreEqual((0, 1), (Names.Length, Aside.Length));
    }

    [TestMethod]
    public void AFileInPlaceOfTheFolder()
    {
        File.WriteAllText(Data, "x");
        Assert.IsNull(Secure().Problem);
        Assert.AreEqual(0, Names.Length);
        Assert.AreEqual("x", File.ReadAllText(Aside.Single()));
    }

    [TestMethod]
    public void LinksInTheFolderNeverLeadOutside()
    {
        Secure();
        File.WriteAllText(InData("ours"), "x");
        Junction(InData("junction"), Outside);
        Junction(InData("planted-junction"), Outside);
        HardLink(InData("hardlink"), Precious);              // counts as ours by its owner, and still only the link may go
        HardLink(InData("planted-hardlink"), Precious);
        Directory.CreateDirectory(InData("signed"));         // and one level down
        Junction(Path.Combine(InData("signed"), "junction"), Path.Combine(Outside, "sub"));
        HardLink(Path.Combine(InData("signed"), "hardlink"), Path.Combine(Outside, "sub", "deep.txt"));
        // Permissions that would be spread to every child, if the folder were changed in the usual way.
        var folder = Secure();
        Assert.IsNull(folder.Problem, string.Join("\n", folder.Notes));
        CollectionAssert.AreEqual(new[] { "ours", "signed" }, Names);
        Assert.AreEqual(0, Directory.GetFileSystemEntries(InData("signed")).Length);
        OutsideIsUntouched();
    }

    [TestMethod]
    public void PlantedFilesGoAndPlantedFoldersAreNotEntered()
    {
        Secure();
        File.WriteAllText(InData("planted.txt"), "x");
        File.SetAttributes(InData("planted.txt"), FileAttributes.ReadOnly);
        Directory.CreateDirectory(Path.Combine(InData("planted-folder"), "in"));
        Junction(Path.Combine(InData("planted-folder"), "in", "link"), Outside);
        File.WriteAllText(InData("ours"), "x");
        var rules = File.GetAccessControl(InData("ours"));
        rules.AddAccessRule(new FileSystemAccessRule(Everybody, FileSystemRights.FullControl, AccessControlType.Allow));
        File.SetAccessControl(InData("ours"), rules);

        Assert.IsNull(Secure().Problem);
        Assert.AreEqual("ours", string.Join(",", Names));
        Assert.IsFalse(File.GetAccessControl(InData("ours")).GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r => r.IdentityReference.Equals(Everybody)));
        Assert.IsTrue(File.Exists(Path.Combine(Aside.Single(), "in", "link", "precious.txt")));
        OutsideIsUntouched();
    }

    /// <summary>Users may read the folder, so anybody can have a file of ours open. That is no reason to distrust it.</summary>
    [TestMethod]
    public void AnOpenFileOfOursIsStillOurs()
    {
        Secure();
        File.WriteAllText(InData("state.json"), "s");
        File.WriteAllText(InData("service.log"), "l");
        foreach (var share in new[] { FileShare.None, FileShare.ReadWrite })
            foreach (var name in new[] { "state.json", "service.log" })
                using (new FileStream(InData(name), FileMode.Open, FileAccess.Read, share))
                {
                    var folder = Secure();
                    Assert.IsNull(folder.Problem, $"{name}, {share}: " + string.Join("\n", folder.Notes));
                    Assert.IsTrue(folder.CanUse(name));
                }
        // A terminal whose current folder it is holds it in the same way.
        var before = Environment.CurrentDirectory;
        Environment.CurrentDirectory = Data;
        try { Assert.IsTrue(Secure() is { Problem: null, Usable: true }); }
        finally { Environment.CurrentDirectory = before; }
        Assert.AreEqual("s", File.ReadAllText(InData("state.json")));
    }

    /// <summary>Whoever can read the saved state can hold it, and then we can neither read nor replace it. An earlier version let users do that.</summary>
    [TestMethod]
    public void OrdinaryUsersCannotOpenTheStateFiles()
    {
        Secure();
        bool UsersMayRead(string name) => File.GetAccessControl(InData(name)).GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r => r.IdentityReference.Value == "S-1-5-32-545");
        var states = new[] { "state.json", "stuck.json", "trial.json", "pause.json" };
        foreach (var name in states.Concat(new[] { "service.log" }))
        {
            File.WriteAllText(InData(name), "x");
            Assert.IsTrue(UsersMayRead(name), "as an earlier version left it");
        }
        // Also while one of them is being held.
        using (new FileStream(InData("trial.json"), FileMode.Open, FileAccess.Read, FileShare.None)) Assert.IsNull(Secure().Problem);
        foreach (var name in states) Assert.IsFalse(UsersMayRead(name), name);
        Assert.IsTrue(UsersMayRead("service.log"), "the log is for everybody");
        Assert.AreEqual("x", File.ReadAllText(InData("state.json")));
    }

    [TestMethod]
    public void AStateThatIsHeldForAMomentIsNotLost()
    {
        Secure();
        var w = new FakeWindows();
        var file = new StateFile(Data, new ListLog());
        var v = new Valet(new World(w, w, w, w, file, w, w, w, w, w, w), w, "", x => DiagnosticsReport.Build(x, new NoReport()), work => work());
        v.Start();
        v.Must(Command.Park, ServiceState.Parked);
        w.Seen.Clear();
        using (new FileStream(InData("state.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            v.Poll();
        }
        Assert.AreEqual(ServiceState.Parked, v.GetStatus().State);
        v.Poll();
        Assert.IsTrue(w.IsParked);
        Assert.AreEqual(0, w.Seen.Count, "no driver was touched");
        v.Must(Command.BringBack, ServiceState.Normal);
        Assert.IsFalse(File.Exists(InData("state.json")));
    }

    [TestMethod]
    public void WhatCannotBeCleanedStopsParkingAndNotBringingBack()
    {
        // Somebody planted a saved state and holds on to it.
        Secure();
        File.WriteAllText(InData("ours"), "x");
        DataFolder folder;
        using (new FileStream(InData("planted-state"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            folder = Secure();
            Assert.IsNotNull(folder.Problem);
            Assert.IsTrue(folder.CanUse("state.json"), "that one is not affected");
            Assert.IsFalse(folder.CanUse("planted-state"));
        }
        // The folder itself cannot be moved, because of an open file in it.
        using (new FileStream(InData("ours"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            folder = Secure((_, _) => false);
            Assert.IsNotNull(folder.Problem);
            Assert.IsFalse(folder.Usable || folder.CanUse("state.json") || folder.CanUse("service.log"));
        }

        var w = new FakeWindows();
        World Broken() => new(w, w, w, w, new NoFiles(), w, new NoFiles(), w, w, w, w) { Problem = folder.Problem };
        Valet Start() { var v = new Valet(Broken(), w, "", x => DiagnosticsReport.Build(x, new NoReport()), work => work()); v.Start(); return v; }
        var valet = Start();
        Assert.AreEqual(Refusal.Failed, valet.Do(Command.Park));
        Assert.AreEqual(Refusal.Failed, valet.Do(Command.StartTrial));
        Assert.AreEqual(0, w.Events.Count);
        StringAssert.Contains(Diagnostics.From(valet.Handle(new Request(1, Command.GetDiagnostics)).Data!).Sections[0].Value, folder.Problem!, "it says so");

        // It was parked before that happened: the next start brings the GPU back without the saved state.
        w = Helpers.Parked();
        w.StateText = null;
        w.Devs[FakeWindows.Gpu].D3cold.Clear();
        valet = Start();
        Assert.AreEqual(ServiceState.Normal, valet.GetStatus().State, string.Join("\n", w.Lines));
        w.IsClean();
        Assert.AreEqual(0, Recovery.Run(Broken(), w));
    }

    private sealed class NoReport : IReportSource
    {
        public IReadOnlyList<KeyValuePair<string, string>> Facts() => Array.Empty<KeyValuePair<string, string>>();
        public IReadOnlyList<string> Private() => Array.Empty<string>();
        public IReadOnlyList<string> Log() => Array.Empty<string>();
        public IReadOnlyList<string> SetupLog() => Array.Empty<string>();
    }

    [TestMethod]
    public void DeletingOurOwnFolderDoesNotFollowLinks()
    {
        var own = Path.Combine(_work, "own");
        Directory.CreateDirectory(Path.Combine(own, "a", "b"));
        File.WriteAllText(Path.Combine(own, "a", "f"), "x");
        Junction(Path.Combine(own, "a", "junction"), Outside);
        HardLink(Path.Combine(own, "a", "b", "hardlink"), Precious);
        DataFolder.DeleteOwn(own);
        DataFolder.DeleteOwn(own);      // not there is fine
        Assert.IsFalse(Directory.Exists(own));
        OutsideIsUntouched();
    }

    /// <summary>The real rules: owner Administrators, and symbolic links, which an ordinary user cannot make.</summary>
    [TestMethod]
    public void WithTheRealRules()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") Assert.Inconclusive("Runs on a GitHub runner only");
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var me = new SecurityIdentifier(Me);
        void Give(string file, SecurityIdentifier owner) { var s = File.GetAccessControl(file); s.SetOwner(owner); File.SetAccessControl(file, s); }
        DataFolder Real() => new DataFolder(Data).Secure();

        // Made by a person, even if that is an administrator.
        Directory.CreateDirectory(Data);
        var mine = new DirectorySecurity();
        mine.SetOwner(me);
        Directory.SetAccessControl(Data, mine);
        Assert.IsNull(Real().Problem);
        Assert.AreEqual(1, Aside.Length);
        Assert.AreEqual(admins, Directory.GetAccessControl(Data).GetOwner(typeof(SecurityIdentifier)));

        File.WriteAllText(InData("ours"), "x");
        Give(InData("ours"), admins);
        File.WriteAllText(InData("theirs"), "x");
        Give(InData("theirs"), me);
        Cmd($"mklink \"{InData("state.json")}\" \"{Precious}\"");
        Cmd($"mklink /D \"{InData("driver")}\" \"{Outside}\"");
        var folder = Real();
        Assert.IsNull(folder.Problem, string.Join("\n", folder.Notes));
        Assert.AreEqual("ours", string.Join(",", Names));

        // What valetctl recover saves as a person still counts as ours.
        var state = new StateFile(Data, new ListLog());
        state.Save(new SavedState { BootId = "x", Devices = Helpers.Parked().State().Devices });
        CollectionAssert.AreEquivalent(new[] { "S-1-5-18", admins.Value }, File.GetAccessControl(InData("state.json")).GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Select(r => r.IdentityReference.Value).ToArray(), "ordinary users cannot even read it");
        Assert.AreEqual(0, Real().Notes.Count);
        Assert.AreEqual(StateKind.Good, state.Load().Kind);

        DataFolder.DeleteOwn(Data);
        Cmd($"mklink /D \"{Data}\" \"{Outside}\"");
        Assert.IsNull(Real().Problem);
        Assert.AreEqual(0, Names.Length);
        OutsideIsUntouched();
    }
}
