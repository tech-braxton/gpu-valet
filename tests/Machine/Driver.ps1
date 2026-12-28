param([ValidateSet('Local','StandIn')][string]$Mode = 'Local')
if ($env:GITHUB_ACTIONS -cne 'true') { throw 'Disposable GitHub runner required' }
. "$PSScriptRoot\Devices.ps1"
. "$PSScriptRoot\..\..\build\Signing.ps1"
$path = (Resolve-Path artifacts\packages\dummy).Path
$inf = "$path\GpuValetPark.inf"
$cat = "$path\GpuValetPark.cat"
Assert-True (!(Select-String -LiteralPath $inf -SimpleMatch -Pattern 'PCI\' -Quiet)) 'no PCI matches'
try {
    New-Pair
    Assert-True ([Dev]::Install(@($pair.Keys)[0], $inf) -ne 0) 'unsigned package refused'
    Assert-Drivers
    Initialize-Signer $Mode
    if ($Mode -eq 'Local') {
        $leaf = New-TestCertificate local
        $root = $leaf
        & $signTool sign /sm /s My /sha1 $leaf.Thumbprint /fd SHA256 $cat
        if ($LASTEXITCODE) { throw 'Fixture signing failed' }
    } else { Protect-File $cat $Mode }
    Clear-TestKeys
    if ($Mode -eq 'Local') { Set-TestTrust Root $root }
    Set-TestTrust TrustedPublisher $leaf
    foreach ($hw in $pair.Keys) {
        $rc = [Dev]::Install($hw,$inf)
        Assert-True ($rc -eq 0) "install $hw ($rc)"
    }
    Set-TestTrust TrustedPublisher $leaf -Remove
    if ($Mode -eq 'Local') { Set-TestTrust Root $root -Remove }
    foreach ($id in $pair.Values) {
        & $pnp /restart-device $id
        if ($LASTEXITCODE) { throw 'Device restart failed' }
    }
    Start-Sleep 2
    Assert-Drivers -Parked
    foreach ($oem in Get-ParkedPackages) {
        & $pnp /delete-driver $oem /uninstall /force
        if ($LASTEXITCODE) { throw 'Package removal failed' }
    }
    foreach ($hw in $pair.Keys) { $null = [Dev]::Install($hw,"$env:windir\INF\umbus.inf") }
    Assert-Drivers
} finally {
    if ($leaf) { Set-TestTrust TrustedPublisher $leaf -Remove }
    if ($root) { Set-TestTrust Root $root -Remove }
    Clear-TestKeys
    Remove-Pair
}
