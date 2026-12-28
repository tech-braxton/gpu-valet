if ($env:GITHUB_ACTIONS -cne 'true') { throw 'Disposable GitHub runner required' }
$ErrorActionPreference = 'Stop'
Add-Type -Path "$PSScriptRoot\Dev.cs"
$pair = [ordered]@{}
$pnp = "$env:windir\System32\pnputil.exe"
$idleStatus = '{595893f7-ff11-4ef7-8ef0-6e0cecacd73a} 2'

function Assert-True($Condition, $Description) {
    if (!$Condition) { throw "FAILED $Description" }
    Write-Host "PASS $Description"
}
function Get-Property($Id, $Key) {
    (Get-PnpDeviceProperty -InstanceId $Id -KeyName $Key).Data
}
function Get-ParkedPackages {
    Get-ChildItem "$env:windir\INF\oem*.inf" | Where-Object {
        Select-String -LiteralPath $_.FullName -Pattern '^\s*CatalogFile\s*=\s*GpuValetPark\.cat' -Quiet
    } | ForEach-Object Name
}
function New-Pair {
    foreach ($class in '0300','0403') {
        $hw = "ROOT\GpuValetDummy$class"
        $id = [Dev]::Create(@($hw,"$hw&CC_$class",'root\umbus'),@("ROOT\GpuValetTest&CC_$class",'ROOT\GpuValetTest'))
        $pair[$hw] = $id
        $rc = [Dev]::Install($hw, "$env:windir\INF\umbus.inf")
        Assert-True ((Get-Property $id DEVPKEY_Device_DriverInfPath) -eq 'umbus.inf') "original $class ($rc)"
    }
}
function Assert-Drivers([switch]$Parked) {
    $packages = @(Get-ParkedPackages)
    Assert-True ($packages.Count -eq [int]$Parked.IsPresent) 'driver store count'
    foreach ($id in $pair.Values) {
        $inf = Get-Property $id DEVPKEY_Device_DriverInfPath
        Assert-True ((Get-PnpDevice -InstanceId $id).Status -eq 'OK') "$id is running"
        if ($Parked) {
            Assert-True ($inf -eq $packages[0] -and (Get-Property $id DEVPKEY_Device_Service) -eq 'WUDFRd' -and
                (Get-Property $id $idleStatus) -eq 0) "$id runs our driver and accepted idle settings"
        } else { Assert-True ($inf -eq 'umbus.inf') "$id restored" }
    }
}
function Remove-Pair {
    foreach ($id in $pair.Values) {
        & $pnp /remove-device $id
        if ($LASTEXITCODE) { throw 'Cannot remove dummy device' }
    }
}
