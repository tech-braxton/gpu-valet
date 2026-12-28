param([ValidateSet('Local','StandIn')][string]$Mode = 'Local')
if ($env:GITHUB_ACTIONS -cne 'true') { throw 'Disposable GitHub runner required' }
. "$PSScriptRoot\Devices.ps1"
. "$PSScriptRoot\..\..\build\Signing.ps1"
$path = "$env:RUNNER_TEMP\driver-fixture"
Copy-Item artifacts\packages\dummy $path -Recurse
$inf = "$path\GpuValetPark.inf"
$cat = "$path\GpuValetPark.cat"
Assert-True (!(Select-String -LiteralPath $inf -SimpleMatch -Pattern 'PCI\' -Quiet)) 'no PCI matches'
try {
    # Only one route needs the long idle test. Avoid burning private PR minutes waiting for boot.
    $idle = $Mode -eq 'Local' -and $env:GITHUB_EVENT_NAME -eq 'workflow_dispatch'
    if ($idle) {
        $up = ((Get-Date) - (Get-CimInstance Win32_OperatingSystem).LastBootUpTime).TotalSeconds
        if ($up -lt 330) { Start-Sleep -Seconds ([Math]::Ceiling(330 - $up)) }
    }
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
    if ($idle) {
        $gpu = @($pair.Values)[0]
        $count = '{595893f7-ff11-4ef7-8ef0-6e0cecacd73a} 3'
        foreach ($delay in 4,20,20) {
            Start-Sleep $delay
            $power = [byte[]](Get-Property $gpu DEVPKEY_Device_PowerData)
            Assert-True ([BitConverter]::ToUInt32($power,4) -eq 4) 'dummy in D3'
            Assert-True ((Get-Property $gpu $count) -eq [int]($delay -eq 20)) 'one extra cycle'
        }
    }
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
