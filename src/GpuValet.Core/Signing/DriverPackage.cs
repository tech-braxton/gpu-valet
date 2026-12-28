using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using GpuValet.Contracts;

namespace GpuValet.Core.Signing;

/// <summary>The hashes this version was built with, see contracts/build-and-test.md, section 1.</summary>
internal sealed class Pins
{
    public Pins(SigningRoute route, string inf, string dll, string catalog) => (Route, Inf, Dll, Catalog) = (route, inf, dll, catalog);
    public SigningRoute Route { get; }
    public string Inf { get; }
    public string Dll { get; }
    public string Catalog { get; }
    public static Pins OfThisBuild => new(DriverPins.Route, DriverPins.Inf, DriverPins.Dll, DriverPins.Catalog);
}

/// <summary>Signs a catalog with a key that exists only for that moment.</summary>
internal interface ILocalSigner
{
    /// <summary>Returns the certificate, without a key. Throws if it cannot show that the key is gone.</summary>
    byte[] Sign(string catalogPath, Action keyMade);
    void RemoveLeftoverKey();
}

/// <summary>
/// The driver package on its way from the program folder to Windows. It is copied to our own folder, where only SYSTEM and
/// administrators can write, and checked there, so that nobody can swap a file between the check and its use.
/// </summary>
internal sealed class DriverPackage : IDriverPackage
{
    private const string HashFile = "catalog.sha256";
    private readonly string _installed, _copy, _signed;
    private readonly Pins _pins;
    private readonly ILocalSigner _signer;
    private readonly IPoints _points;
    private readonly ILog _log;

    /// <param name="installed">{app}\driver</param>
    public DriverPackage(string installed, string dataFolder, Pins pins, ILocalSigner signer, IPoints points, ILog log) =>
        (_installed, _copy, _signed, _pins, _signer, _points, _log) =
        (installed, CopyIn(dataFolder), Path.Combine(dataFolder, "signed"), pins, signer, points, log);

    public static string CopyIn(string dataFolder) => Path.Combine(dataFolder, "driver");

    public SigningRoute Route => _pins.Route;

    private IEnumerable<(string Name, string Hash)> Files => new[] { (Names.DriverInf, _pins.Inf), (Names.DriverDll, _pins.Dll), (Names.DriverCatalog, _pins.Catalog) };

    public bool FilesMatch() => _pins.Route != SigningRoute.Test && Files.All(f => Matches(Path.Combine(_installed, f.Name), f.Hash));

    public ReadyPackage Prepare()
    {
        if (_pins.Route == SigningRoute.Test) throw new Refused(Refusal.SignatureProblem, "This build has no driver");
        try { return _pins.Route == SigningRoute.PublicCertificate ? Public() : Local(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        { throw new Refused(Refusal.SignatureProblem, "The driver package could not be prepared: " + e.Message); }
    }

    /// <summary>Route A: signed when it was built. Its publisher is only read after the hash of the catalog has been checked.</summary>
    private ReadyPackage Public()
    {
        CopyChecked(_copy);
        var publisher = Publisher(Path.Combine(_copy, Names.DriverCatalog)) ?? throw new Refused(Refusal.SignatureProblem, "The catalog is not signed");
        return new ReadyPackage(_copy, publisher.RawData, publisher.Thumbprint, new[] { "TrustedPublisher" });
    }

    /// <summary>Route B: signed once on this PC, and used again after that.</summary>
    private ReadyPackage Local()
    {
        if (Reusable() is { } kept) return Ready(kept);
        CopyChecked(_signed);
        _log.Write("Signing the driver package on this PC");
        var catalog = Path.Combine(_signed, Names.DriverCatalog);
        var certificate = new X509Certificate2(_signer.Sign(catalog, () => _points.Reached(Points.KeyMade)));
        if (Publisher(catalog)?.Thumbprint != certificate.Thumbprint) throw new Refused(Refusal.SignatureProblem, "The catalog did not get our signature");
        SafeFile.Write(Path.Combine(_signed, HashFile), HashOf(catalog));      // last: without it, the package is made again
        return Ready(certificate);
    }

    private ReadyPackage Ready(X509Certificate2 certificate) => new(_signed, certificate.RawData, certificate.Thumbprint, new[] { "Root", "TrustedPublisher" });

    private X509Certificate2? Reusable()
    {
        var catalog = Path.Combine(_signed, Names.DriverCatalog);
        var hash = SafeFile.Read(Path.Combine(_signed, HashFile));
        if (hash == null || !Matches(Path.Combine(_signed, Names.DriverInf), _pins.Inf) || !Matches(Path.Combine(_signed, Names.DriverDll), _pins.Dll) || !Matches(catalog, hash)) return null;
        var publisher = Publisher(catalog);
        // No timestamp, so the signature counts for as long as the certificate does.
        return publisher != null && publisher.Subject == Names.LocalCertificateSubject && publisher.NotBefore < DateTime.Now && publisher.NotAfter > DateTime.Now.AddDays(1) ? publisher : null;
    }

    private void CopyChecked(string folder)
    {
        if (Directory.Exists(folder)) Windows.DataFolder.DeleteTree(new DirectoryInfo(folder));
        Directory.CreateDirectory(folder);
        foreach (var (name, hash) in Files)
        {
            var copy = Path.Combine(folder, name);
            File.Copy(Path.Combine(_installed, name), copy);
            if (!Matches(copy, hash)) throw new Refused(Refusal.SignatureProblem, name + " is not the file this version was built with");
        }
    }

    public void RemoveLeftoverKey() => _signer.RemoveLeftoverKey();

    /// <summary>Who signed a catalog, going by the signature inside it. Says nothing about trust.</summary>
    public static X509Certificate2? Publisher(string catalog)
    {
        try
        {
            var message = new SignedCms();
            message.Decode(File.ReadAllBytes(catalog));
            return message.SignerInfos.Count == 1 ? message.SignerInfos[0].Certificate : null;
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool Matches(string path, string hash)
    {
        try { return hash.Length == 64 && string.Equals(HashOf(path), hash, StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public static string HashOf(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "");
    }
}
