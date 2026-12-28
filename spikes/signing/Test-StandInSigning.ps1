#Requires -Version 5.1
<#
  Phase 0. Runs on a GitHub Windows runner only. Which signatures and trust settings let Windows install the parked driver
  without asking? Uses certificates made here, in place of real ones, on a dummy device. Reports facts; only the checks that
  the whole plan rests on can fail the job.
#>
param([Parameter(Mandatory)][string]$Package)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This test installs drivers and certificates. It is meant for a throw-away CI machine only.' }
$work = Join-Path $env:RUNNER_TEMP 'signing'; $null = New-Item -ItemType Directory $work -Force
$signtool = (Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" | Sort-Object FullName | Select-Object -Last 1).FullName
if (-not $signtool) { throw 'signtool.exe not found' }
$tsa = 'http://timestamp.acs.microsoft.com'      # the timestamp server of Artifact Signing

Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
public static class Dev {
    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwnd, string hardwareId, string inf, uint flags, out bool reboot);
    // INSTALLFLAG_FORCE | INSTALLFLAG_NONINTERACTIVE: a prompt becomes an error.
    public static uint Install(string hardwareId, string inf) {
        bool reboot;
        return UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hardwareId, inf, 5, out reboot) ? 0 : unchecked((uint)Marshal.GetLastWin32Error());
    }
    [StructLayout(LayoutKind.Sequential)] struct Data { public int Size; public Guid Class; public uint Inst; public IntPtr Reserved; }
    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid cls, IntPtr hwnd);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid cls, string desc, IntPtr hwnd, uint flags, ref Data d);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref Data d, uint prop, byte[] buf, uint size);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref Data d);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref Data d, StringBuilder id, int size, IntPtr needed);
    public static string Create(string[] hardwareIds, string[] compatibleIds) {
        Guid cls = new Guid("4d36e97d-e325-11ce-bfc1-08002be10318");
        IntPtr set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        Data d = new Data(); d.Size = Marshal.SizeOf(typeof(Data));
        byte[] ids = Encoding.Unicode.GetBytes(string.Join("\0", hardwareIds) + "\0\0");
        byte[] more = Encoding.Unicode.GetBytes(string.Join("\0", compatibleIds) + "\0\0");
        StringBuilder id = new StringBuilder(300);
        if (!SetupDiCreateDeviceInfoW(set, "GPUVALETTEST", ref cls, null, IntPtr.Zero, 1, ref d) ||
            !SetupDiSetDeviceRegistryPropertyW(set, ref d, 1, ids, (uint)ids.Length) ||
            !SetupDiSetDeviceRegistryPropertyW(set, ref d, 2, more, (uint)more.Length) ||
            !SetupDiCallClassInstaller(0x19, set, ref d) ||
            !SetupDiGetDeviceInstanceIdW(set, ref d, id, id.Capacity, IntPtr.Zero)) throw new Win32Exception();
        return id.ToString();
    }
}
'@

# ---- certificates
function Edit-Store([string]$Name, $Cert, [switch]$Remove) {
    $public = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 (, $Cert.RawData)
    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store $Name, 'LocalMachine'
    $store.Open('ReadWrite')
    try { if ($Remove) { $store.Remove($public) } else { $store.Add($public) } } finally { $store.Close() }
}
$common = @{ KeyAlgorithm = 'RSA'; KeyLength = 3072; HashAlgorithm = 'SHA256'; CertStoreLocation = 'Cert:\LocalMachine\My' }
function New-Authority([string]$Name) {
    # Root and intermediate, as a public certificate authority has.
    $root = New-SelfSignedCertificate @common -Type Custom -Subject "CN=GV test root $Name" -KeyUsage CertSign, CRLSign -TextExtension '2.5.29.19={critical}{text}ca=true' -NotAfter (Get-Date).AddDays(30)
    $mid = New-SelfSignedCertificate @common -Type Custom -Subject "CN=GV test issuer $Name" -Signer $root -KeyUsage CertSign, CRLSign -TextExtension '2.5.29.19={critical}{text}ca=true&pathlength=0' -NotAfter (Get-Date).AddDays(29)
    Edit-Store Root $root
    $file = Join-Path $work "issuer-$Name.cer"; $null = Export-Certificate -Cert $mid -FilePath $file
    [pscustomobject]@{ Root = $root; Mid = $mid; MidFile = $file }
}
function New-Leaf($Authority, [string]$Name, [datetime]$NotAfter = (Get-Date).AddDays(3)) {
    New-SelfSignedCertificate @common -Type CodeSigningCert -Subject "CN=GV test publisher $Name" -Signer $Authority.Mid -NotAfter $NotAfter
}
function New-SignedPackage([string]$Name, $Leaf, [string]$IssuerFile, [switch]$NoTimestamp) {
    $folder = Join-Path $work "pkg-$Name"; Copy-Item $Package $folder -Recurse
    $a = @('sign', '/q', '/sm', '/s', 'My', '/sha1', $Leaf.Thumbprint, '/fd', 'sha256')
    if ($IssuerFile) { $a += '/ac', $IssuerFile }
    if (-not $NoTimestamp) { $a += '/tr', $tsa, '/td', 'sha256' }
    foreach ($try in 1..3) { & $signtool @a "$folder\GpuValetPark.cat" | Out-Host; if ($LASTEXITCODE -eq 0) { return $folder }; Start-Sleep -Seconds 3 }
    throw "signing $Name failed"
}

# ---- the device
$hardwareId = 'ROOT\GpuValetSigningTest'
$device = [Dev]::Create(@($hardwareId, 'root\umbus'), @('ROOT\GpuValetTest&CC_0300', 'ROOT\GpuValetTest'))
function Get-Prop([string]$Key) { try { (Get-PnpDeviceProperty -InstanceId $device -KeyName $Key -ErrorAction Stop).Data } catch { $null } }
function Get-OurPackages { @(Get-ChildItem "$env:windir\INF\oem*.inf" | Where-Object { Select-String -LiteralPath $_.FullName -Pattern '^\s*CatalogFile\s*=\s*GpuValetPark\.cat' -Quiet } | ForEach-Object Name) }
function Test-Runs { (Get-Prop 'DEVPKEY_Device_Service') -eq 'WUDFRd' -and (Get-PnpDevice -InstanceId $device).Status -eq 'OK' -and (Get-Prop '{595893f7-ff11-4ef7-8ef0-6e0cecacd73a} 2') -eq 0 }
function Remove-OurDriver {
    foreach ($inf in Get-OurPackages) { & pnputil.exe /delete-driver $inf /uninstall /force | Out-Null }
    if (@(Get-OurPackages).Count) { throw 'cleaning up failed' }
    $rc = [Dev]::Install($hardwareId, "$env:windir\INF\umbus.inf")
    if ((Get-Prop 'DEVPKEY_Device_DriverInfPath') -ne 'umbus.inf') { throw ('the dummy did not get its own driver back (0x{0:X8})' -f $rc) }
}
Remove-OurDriver

$results = New-Object System.Collections.Generic.List[object]; $script:Failed = 0
function Add-Result([string]$Case, [bool]$Works, [string]$Detail, $MustBe = $null) {
    $bad = $null -ne $MustBe -and $Works -ne $MustBe
    if ($bad) { $script:Failed++ }
    $results.Add([pscustomobject]@{ Case = $Case; Installs = $(if ($Works) { 'yes' } else { 'no' }); Detail = $Detail; Check = $(if ($null -eq $MustBe) { '' } elseif ($bad) { 'FAILED' } else { 'ok' }) })
    Write-Host ('{0,-6} {1,-3} {2}  {3}' -f $(if ($bad) { 'FAILED' } else { '' }), $(if ($Works) { 'yes' } else { 'no' }), $Case, $Detail)
}
function Test-Install([string]$Case, [string]$Folder, $Trusted = @(), $MustBe = $null, [switch]$Keep) {
    foreach ($c in $Trusted) { Edit-Store TrustedPublisher $c }
    $sig = (Get-AuthenticodeSignature -LiteralPath "$Folder\GpuValetPark.cat").Status
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    $rc = [Dev]::Install($hardwareId, "$Folder\GpuValetPark.inf")
    $ms = $clock.ElapsedMilliseconds
    $works = $rc -eq 0 -and (Test-Runs)
    Add-Result $Case $works ('install 0x{0:X8} in {1} ms, signature {2}' -f $rc, $ms, $sig) $MustBe
    if (-not $Keep) { Remove-OurDriver; foreach ($c in $Trusted) { Edit-Store TrustedPublisher $c -Remove } }
}
function Restart-Device { $null = & pnputil.exe /restart-device "`"$device`""; Start-Sleep -Seconds 2 }

# ---- make everything first: the short-lived certificates run out while the other cases are tested
$ca = New-Authority 'A'
$good = New-Leaf $ca 'one'; $next = New-Leaf $ca 'one'      # same name, new key: what a renewed certificate looks like
$ends = (Get-Date).AddSeconds(75)
$short = New-Leaf $ca 'short' $ends
$pShortStamped = New-SignedPackage 'short-stamped' $short $ca.MidFile
$pShortPlain = New-SignedPackage 'short-plain' $short $ca.MidFile -NoTimestamp
if ((Get-Date) -ge $ends) { throw 'signing took too long: the short certificate had already run out' }
$pGood = New-SignedPackage 'good' $good $ca.MidFile
$pNext = New-SignedPackage 'next' $next $ca.MidFile
$pAltered = Join-Path $work 'pkg-altered'; Copy-Item $pGood $pAltered -Recurse
[IO.File]::AppendAllText("$pAltered\GpuValetPark.dll", 'x')
$self = New-SelfSignedCertificate @common -Subject 'CN=GV test local' -Type CodeSigningCert -KeyUsage DigitalSignature -KeyExportPolicy NonExportable -TextExtension '2.5.29.19={text}CA=false' -NotAfter (Get-Date).AddYears(2)
$pSelf = New-SignedPackage 'self' $self '' -NoTimestamp
# A user's PC has the root only, and no keys.
foreach ($c in $good, $next, $short, $self, $ca.Mid, $ca.Root) { Remove-Item "Cert:\LocalMachine\My\$($c.Thumbprint)" -DeleteKey -Force }
foreach ($c in $ca.Mid, $ca.Root, $self) { Edit-Store CA $c -Remove }

# ---- route A: a certificate from an authority that Windows trusts
Test-Install 'Unsigned' $Package @() $false
Test-Install 'A1 Trusted authority only' $pGood
Test-Install 'A2 + our certificate in Trusted Publishers' $pGood @($good) $true
Test-Install 'A3 Renewed certificate, only the old one in Trusted Publishers' $pNext @($good)
Test-Install 'A4 Altered DLL' $pAltered @($good) $false

Test-Install 'A5 Installed, then our certificate removed again' $pGood @($good) $true -Keep
Edit-Store TrustedPublisher $good -Remove
Restart-Device
Add-Result 'A5 ... still runs after the device restarts' (Test-Runs) 'nothing of ours in Trusted Publishers'
Remove-OurDriver

# ---- route B: this PC signs once
Edit-Store Root $self
Test-Install 'B1 Signed on this PC, trusted' $pSelf @($self) $true -Keep
Edit-Store TrustedPublisher $self -Remove; Edit-Store Root $self -Remove
Restart-Device
Add-Result 'B2 ... still runs with all trust removed, after the device restarts' (Test-Runs) 'certificate in no store'
Remove-OurDriver
Test-Install 'B3 Same package, trust removed' $pSelf @() $false
Edit-Store Root $self
Test-Install 'B4 Same package, trusted again, not signed again' $pSelf @($self) $true
Edit-Store Root $self -Remove

# ---- after the certificate has run out
$left = ($ends - (Get-Date)).TotalSeconds + 5; if ($left -gt 0) { Start-Sleep -Seconds $left }
Test-Install 'A6 Certificate has run out, signature is timestamped' $pShortStamped @($short) $true
Test-Install 'A7 Certificate has run out, no timestamp' $pShortPlain @($short)

$null = & pnputil.exe /remove-device "`"$device`""
$table = @('| Case | Installs and runs | Detail | Check |', '|---|---|---|---|') + @($results | ForEach-Object { "| $($_.Case) | $($_.Installs) | $($_.Detail) | $($_.Check) |" })
Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value ($table -join "`n") -Encoding UTF8
if ($script:Failed) { Write-Host "$script:Failed check(s) failed."; exit 1 }
exit 0
