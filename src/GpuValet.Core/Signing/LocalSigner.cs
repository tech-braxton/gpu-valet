using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using GpuValet.Contracts;
using GpuValet.Core.Windows;

namespace GpuValet.Core.Signing;

/// <summary>
/// Route B. The certificate can only sign code and cannot issue others. Its key cannot be exported, and is deleted right
/// after it has signed one catalog. The certificate itself is put into no store here.
/// </summary>
internal sealed class LocalSigner : ILocalSigner
{
    private static readonly CngProvider Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
    /// <summary>Always the same, so that one left behind by a crash is found.</summary>
    private readonly string _keyName;
    private readonly bool _machineKey;

    /// <param name="machineKey">False only in tests, which have no administrator rights.</param>
    public LocalSigner(string keyName = "GpuValet.LocalDriver", bool machineKey = true) => (_keyName, _machineKey) = (keyName, machineKey);

    public byte[] Sign(string catalogPath, Action keyMade)
    {
        RemoveLeftoverKey();
        byte[] certificate;
        try
        {
            using var key = MakeKey();
            keyMade();
            using var rsa = new RSACng(key);
            using var signing = MakeCertificate(rsa);
            SignFile(catalogPath, signing);
            certificate = signing.Export(X509ContentType.Cert);
        }
        finally { RemoveLeftoverKey(); }
        if (KeyExists()) throw new CryptographicException("The signing key could not be destroyed");
        return certificate;
    }

    private bool KeyExists() => CngKey.Exists(_keyName, Provider, _machineKey ? CngKeyOpenOptions.MachineKey : CngKeyOpenOptions.UserKey);

    public void RemoveLeftoverKey()
    {
        if (!KeyExists()) return;
        CngKey.Open(_keyName, Provider, _machineKey ? CngKeyOpenOptions.MachineKey : CngKeyOpenOptions.UserKey).Delete();
        if (KeyExists()) throw new CryptographicException("The signing key could not be destroyed");
    }

    private CngKey MakeKey()
    {
        var p = new CngKeyCreationParameters
        {
            Provider = Provider, ExportPolicy = CngExportPolicies.None, KeyUsage = CngKeyUsages.Signing,
            KeyCreationOptions = _machineKey ? CngKeyCreationOptions.MachineKey : CngKeyCreationOptions.None,
        };
        p.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(3072), CngPropertyOptions.None));
        return CngKey.Create(CngAlgorithm.Rsa, _keyName, p);
    }

    private static X509Certificate2 MakeCertificate(RSA key)
    {
        var request = new CertificateRequest(Names.LocalCertificateSubject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.3") }, critical: true));      // code signing
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
    }

    /// <summary>Windows' own signing function, which Set-AuthenticodeSignature uses as well.</summary>
    private static void SignFile(string path, X509Certificate2 certificate)
    {
        var more = new Native.DigitalSignExtendedInfo { Size = Marshal.SizeOf(typeof(Native.DigitalSignExtendedInfo)), HashAlgorithm = "2.16.840.1.101.3.4.2.1" };      // SHA-256
        var moreAt = Marshal.AllocHGlobal(more.Size);
        try
        {
            Marshal.StructureToPtr(more, moreAt, false);
            var info = new Native.DigitalSignInfo
            {
                Size = Marshal.SizeOf(typeof(Native.DigitalSignInfo)), SubjectChoice = 1, FileName = path, SigningCertChoice = 1,      // a file, a certificate
                SigningCert = certificate.Handle, SignExtInfo = moreAt,
            };
            const uint noUi = 1;
            if (!Native.CryptUIWizDigitalSign(noUi, IntPtr.Zero, null, ref info, out var context))
                throw new CryptographicException("Signing the catalog failed", new System.ComponentModel.Win32Exception());
            if (context != IntPtr.Zero) Native.CryptUIWizFreeDigitalSignContext(context);
        }
        finally
        {
            Marshal.DestroyStructure(moreAt, typeof(Native.DigitalSignExtendedInfo));
            Marshal.FreeHGlobal(moreAt);
            GC.KeepAlive(certificate);
        }
    }
}
