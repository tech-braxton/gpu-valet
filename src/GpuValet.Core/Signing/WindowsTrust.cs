using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using GpuValet.Contracts;
using GpuValet.Core.Windows;

namespace GpuValet.Core.Signing;

/// <summary>The PC's certificate stores. Trust in us lasts only for the moment of a swap.</summary>
internal sealed class WindowsTrust : ITrust
{
    private readonly string? _package;
    /// <param name="dataFolder">Null if it may hold files of somebody else.</param>
    public WindowsTrust(string? dataFolder) => _package = dataFolder == null ? null : Path.Combine(DriverPackage.CopyIn(dataFolder), Names.DriverCatalog);

    private static T In<T>(string name, OpenFlags how, Func<X509Certificate2Collection, X509Store, T> work)
    {
        using var store = new X509Store(name, StoreLocation.LocalMachine);
        store.Open(how | OpenFlags.OpenExistingOnly);
        return work(store.Certificates, store);
    }

    public bool Contains(TrustEntry e) => In(e.Store, OpenFlags.ReadOnly, (all, _) => all.Find(X509FindType.FindByThumbprint, e.Thumbprint, validOnly: false).Count > 0);

    public void Add(string store, byte[] certificate) => In(store, OpenFlags.ReadWrite, (_, s) => { s.Add(new X509Certificate2(certificate)); return true; });

    public void Remove(TrustEntry e) => In(e.Store, OpenFlags.ReadWrite, (all, s) =>
    {
        foreach (var c in all.Find(X509FindType.FindByThumbprint, e.Thumbprint, validOnly: false)) s.Remove(c);
        return true;
    });

    public IReadOnlyList<TrustEntry> FindOurs(bool stateLost)
    {
        var ours = new List<TrustEntry>();
        foreach (var name in new[] { "Root", "TrustedPublisher" })
            ours.AddRange(In(name, OpenFlags.ReadOnly, (all, _) => all.Cast<X509Certificate2>().Where(c => c.Subject == Names.LocalCertificateSubject)
                .Select(c => new TrustEntry(name, c.Thumbprint)).ToList()));
        if (stateLost && _package != null && DriverPackage.Publisher(_package) is { } publisher)
        {
            var entry = new TrustEntry("TrustedPublisher", publisher.Thumbprint);
            if (Contains(entry)) ours.Add(entry);
        }
        return ours;
    }

    public bool WaitUntilTrusted(string catalogPath, double seconds)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!IsTrusted(catalogPath))
        {
            if (clock.Elapsed.TotalSeconds >= seconds) return false;
            Thread.Sleep(250);
        }
        return true;
    }

    /// <summary>Without the network: no check for revocation, and nothing is downloaded.</summary>
    internal static bool IsTrusted(string path)
    {
        var file = new Native.WinTrustFile { Path = path };
        var at = Marshal.AllocHGlobal(file.Size);
        try
        {
            Marshal.StructureToPtr(file, at, false);
            // WTD_UI_NONE, WTD_REVOKE_NONE, WTD_CHOICE_FILE, WTD_CACHE_ONLY_URL_RETRIEVAL
            var data = new Native.WinTrustData { UiChoice = 2, RevocationChecks = 0, UnionChoice = 1, File = at, ProviderFlags = 0x1000 };
            return Native.WinVerifyTrust(new IntPtr(-1), new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"), data) == 0;      // WINTRUST_ACTION_GENERIC_VERIFY_V2
        }
        finally
        {
            Marshal.DestroyStructure(at, typeof(Native.WinTrustFile));
            Marshal.FreeHGlobal(at);
        }
    }
}
