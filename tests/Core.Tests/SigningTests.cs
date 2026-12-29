using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using GpuValet.Contracts;
using GpuValet.Core.Signing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

/// <summary>
/// The way of the driver files from the program folder to an installation. Certificates are made in memory and put into no
/// store. The one test that makes a real key runs in CI only.
/// </summary>
[TestClass]
public class SigningTests
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "GpuValetTest-" + Guid.NewGuid().ToString("N"));
    private readonly ListLog _log = new();
    private string Installed => Path.Combine(_folder, "app");
    private string Data => Path.Combine(_folder, "data");
    private string Signed(string file) => Path.Combine(Data, "signed", file);

    [TestInitialize]
    public void Make()
    {
        Directory.CreateDirectory(Installed);
        Directory.CreateDirectory(Data);
        foreach (var n in new[] { Names.DriverInf, Names.DriverDll }) File.WriteAllText(Path.Combine(Installed, n), "content of " + n);
        File.WriteAllBytes(Path.Combine(Installed, Names.DriverCatalog), new byte[] { 1, 2, 3 });
    }
    [TestCleanup] public void Remove() => Directory.Delete(_folder, true);

    /// <summary>Writes a signed message, with a key in memory, in place of the catalog.</summary>
    private sealed class FakeSigner : ILocalSigner
    {
        public int Signed;
        public string Subject = Names.LocalCertificateSubject;
        public DateTimeOffset Until = DateTimeOffset.UtcNow.AddYears(2);
        public byte[] Sign(string path, Action keyMade)
        {
            Signed++;
            keyMade();
            var (message, certificate) = Message(Subject, Until);
            File.WriteAllBytes(path, message);
            return certificate;
        }
        public void RemoveLeftoverKey() { }
    }

    private static (byte[] Message, byte[] Certificate) Message(string subject, DateTimeOffset until)
    {
        using var key = new RSACng(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var c = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), until);
        var cms = new System.Security.Cryptography.Pkcs.SignedCms(new System.Security.Cryptography.Pkcs.ContentInfo(new byte[] { 9 }));
        cms.ComputeSignature(new System.Security.Cryptography.Pkcs.CmsSigner(System.Security.Cryptography.Pkcs.SubjectIdentifierType.IssuerAndSerialNumber, c)
            { IncludeOption = X509IncludeOption.EndCertOnly });
        return (cms.Encode(), c.Export(X509ContentType.Cert));
    }

    private Pins PinsNow(SigningRoute route) => new(route, Hash(Names.DriverInf), Hash(Names.DriverDll), Hash(Names.DriverCatalog));
    private string Hash(string name) => DriverPackage.HashOf(Path.Combine(Installed, name));
    private DriverPackage Package(Pins pins, ILocalSigner? signer = null) => new(Installed, Data, pins, signer ?? new FakeSigner(), new NoPoints(), _log);
    private static void Refused(Action work) => Assert.AreEqual(Refusal.SignatureProblem, Assert.ThrowsException<Refused>(work).Reason);

    [TestMethod]
    public void AnAlteredFileIsRefusedBeforeSigning()
    {
        foreach (var route in new[] { SigningRoute.LocalCertificate, SigningRoute.PublicCertificate })
            foreach (var name in new[] { Names.DriverInf, Names.DriverDll, Names.DriverCatalog })
            {
                var signer = new FakeSigner();
                var package = Package(PinsNow(route), signer);
                Assert.IsTrue(package.FilesMatch());
                var path = Path.Combine(Installed, name);
                var before = File.ReadAllBytes(path);
                File.WriteAllBytes(path, before.Concat(new byte[] { 0 }).ToArray());
                Assert.IsFalse(package.FilesMatch());
                Refused(() => package.Prepare());
                Assert.AreEqual(0, signer.Signed);
                File.Delete(path);
                Refused(() => package.Prepare());
                File.WriteAllBytes(path, before);
            }
    }

    [TestMethod]
    public void ABuildWithoutPinsHasNoDriver()
    {
        var package = Package(Pins.OfThisBuild);
        Assert.IsFalse(package.FilesMatch());
        Refused(() => package.Prepare());
    }

    [TestMethod]
    public void RouteASignsNothingAndTrustsOnlyThePublisher()
    {
        var (message, certificate) = Message("CN=Some publisher", DateTimeOffset.UtcNow.AddDays(3));
        File.WriteAllBytes(Path.Combine(Installed, Names.DriverCatalog), message);
        var signer = new FakeSigner();
        var ready = Package(PinsNow(SigningRoute.PublicCertificate), signer).Prepare();
        Assert.AreEqual("TrustedPublisher", string.Join(",", ready.Stores));
        CollectionAssert.AreEqual(certificate, ready.Certificate);
        Assert.AreEqual(0, signer.Signed);
        Assert.AreEqual(Path.Combine(Data, "driver"), ready.Folder, "never from the program folder");
        // Without a signature there is nobody to trust.
        File.WriteAllBytes(Path.Combine(Installed, Names.DriverCatalog), new byte[] { 1 });
        Refused(() => Package(PinsNow(SigningRoute.PublicCertificate)).Prepare());
    }

    [TestMethod]
    public void RouteBSignsOnceAndUsesThatAgain()
    {
        var signer = new FakeSigner();
        var package = Package(PinsNow(SigningRoute.LocalCertificate), signer);
        var one = package.Prepare();
        Assert.AreEqual("Root,TrustedPublisher", string.Join(",", one.Stores));
        var two = package.Prepare();
        Assert.AreEqual((1, one.Thumbprint, one.Folder), (signer.Signed, two.Thumbprint, two.Folder));
        Assert.AreEqual(DriverPackage.HashOf(Signed(Names.DriverCatalog)), File.ReadAllText(Signed("catalog.sha256")));

        // Any change, and it is made again from checked files.
        var times = 1;
        foreach (var name in new[] { Names.DriverInf, Names.DriverDll, Names.DriverCatalog, "catalog.sha256" })
        {
            File.AppendAllText(Signed(name), "x");
            package.Prepare();
            Assert.AreEqual(++times, signer.Signed, name);
            Assert.AreEqual(Hash(Names.DriverDll), DriverPackage.HashOf(Signed(Names.DriverDll)));
        }
        File.Delete(Signed("catalog.sha256"));      // cut off while signing
        package.Prepare();
        Assert.AreEqual(++times, signer.Signed);
        new DirectoryInfo(Path.Combine(Data, "signed")).GetFiles().Single(f => f.Name == Names.DriverDll);
    }

    [TestMethod]
    public void RouteBSignsAgainBeforeTheCertificateRunsOut()
    {
        var signer = new FakeSigner { Until = DateTimeOffset.UtcNow.AddHours(5) };
        var package = Package(PinsNow(SigningRoute.LocalCertificate), signer);
        package.Prepare();
        package.Prepare();
        Assert.AreEqual(2, signer.Signed);
        signer.Subject = "CN=Somebody else";
        package.Prepare();
        package.Prepare();
        Assert.AreEqual(4, signer.Signed, "only our own certificate counts");
    }

    [TestMethod]
    public void AnotherSignatureThanOursStops()
    {
        Refused(() => Package(PinsNow(SigningRoute.LocalCertificate), new Swapped()).Prepare());
    }
    private sealed class Swapped : ILocalSigner
    {
        public byte[] Sign(string path, Action keyMade)
        {
            File.WriteAllBytes(path, Message(Names.LocalCertificateSubject, DateTimeOffset.UtcNow.AddYears(1)).Message);
            return Message(Names.LocalCertificateSubject, DateTimeOffset.UtcNow.AddYears(1)).Certificate;
        }
        public void RemoveLeftoverKey() { }
    }

    /// <summary>Makes and deletes a key, so only on a machine that is thrown away. No certificate store is touched.</summary>
    [TestMethod]
    public void TheRealSignerSignsAndDestroysItsKey()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") Assert.Inconclusive("Runs on a GitHub runner only");
        foreach (var machineKey in new[] { true, false })
        {
            var name = "GpuValet.Test." + Guid.NewGuid().ToString("N");
            var signer = new LocalSigner(name, machineKey);
            bool Exists() => CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, machineKey ? CngKeyOpenOptions.MachineKey : CngKeyOpenOptions.UserKey);
            var catalog = Path.Combine(_folder, "test.cat");
            MakeCatalog(catalog);
            var made = false;
            var raw = signer.Sign(catalog, () => made = Exists());
            Assert.IsTrue(made, "the key is there while it signs");
            Assert.IsFalse(Exists(), "and gone after that");
            var certificate = new X509Certificate2(raw);
            Assert.AreEqual(certificate.Thumbprint, DriverPackage.Publisher(catalog)!.Thumbprint);
            Assert.IsFalse(certificate.HasPrivateKey);
            Assert.AreEqual(Names.LocalCertificateSubject, certificate.Subject);
            Assert.AreEqual(3072, certificate.GetRSAPublicKey().KeySize);
            var basic = certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single();
            Assert.IsTrue(basic.Critical && !basic.CertificateAuthority, "cannot issue others");
            Assert.AreEqual(X509KeyUsageFlags.DigitalSignature, certificate.Extensions.OfType<X509KeyUsageExtension>().Single().KeyUsages);
            Assert.AreEqual("1.3.6.1.5.5.7.3.3", certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>().Single().Value, "only code signing");

            // Cut off between the key and the signature.
            try { signer.Sign(catalog, () => throw new PowerCut()); } catch (PowerCut) { }
            Assert.IsFalse(Exists());
            // Not trusted by anybody, as no store was touched.
            Assert.IsFalse(Windows_IsTrusted(catalog));
        }
    }
    private static bool Windows_IsTrusted(string path) => WindowsTrust.IsTrusted(path);

    private void MakeCatalog(string path)
    {
        File.Delete(path);
        var start = new System.Diagnostics.ProcessStartInfo(Windows.Native.System32(@"WindowsPowerShell\v1.0\powershell.exe"),
            $"-NoProfile -Command New-FileCatalog -Path '{Installed}' -CatalogFilePath '{path}' -CatalogVersion 2") { UseShellExecute = false, RedirectStandardError = true };
        start.EnvironmentVariables.Remove("PSModulePath");      // inherited from a newer PowerShell, it hides the modules of this one
        using var p = System.Diagnostics.Process.Start(start)!;
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.IsTrue(File.Exists(path), "no catalog was made: " + error);
    }
}
