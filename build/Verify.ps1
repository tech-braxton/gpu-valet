param([string]$Payload, [string]$Route, [switch]$Machine, [switch]$Skeleton)
$ErrorActionPreference = 'Stop'
$found = $false
foreach ($file in Get-ChildItem $Payload -File -Recurse | Where-Object Extension -in '.exe','.dll') {
    $bytes = [IO.File]::ReadAllBytes($file.FullName)
    # Match metadata and UTF-16 user strings, even when not word-aligned.
    $text = [Text.Encoding]::ASCII.GetString($bytes).Replace([string][char]0,'')
    if (!$Machine -and $file.Name -in 'GpuValet.exe','GpuValetService.exe','valetctl.exe' -and
        $text -match 'GpuValet\.Fake') { throw "Fake service reference in $file" }
    if ($text -match 'GPUVALET-MACHINE-TEST|-machinetest|GPUVALET_MACHINE_TEST|ROOT\\GpuValetTest') {
        if (!$Machine) { throw "Machine test code in $file" }
        if ($text -match 'GPUVALET-MACHINE-TEST') { $found = $true }
    }
}
if ($found -ne $Machine.IsPresent) { throw 'Missing machine test marker' }
$inf = Get-Content -Raw "$Payload\driver\GpuValetPark.inf"
if (($inf -match 'ROOT\\GpuValetTest') -ne $Machine.IsPresent -or
    ($inf -match 'PCI\\VEN_10DE') -eq $Machine.IsPresent) { throw 'Wrong hardware IDs' }
if ($Skeleton) { Write-Warning 'Phase 0 skeleton: no Engine pins to verify'; return }
$null = [Reflection.Assembly]::LoadFrom("$Payload\GpuValet.Contracts.dll")
$core = [Reflection.Assembly]::LoadFrom("$Payload\GpuValet.Core.dll")
$pins = $core.GetType('GpuValet.Core.DriverPins',$true)
$expected = @{
    Route = [int][Enum]::Parse([GpuValet.Contracts.SigningRoute], $Route)
    Inf = (Get-FileHash "$Payload\driver\GpuValetPark.inf").Hash
    Dll = (Get-FileHash "$Payload\driver\GpuValetPark.dll").Hash
    Catalog = (Get-FileHash "$Payload\driver\GpuValetPark.cat").Hash
}
foreach ($name in $expected.Keys) {
    if ($pins.GetField($name).GetRawConstantValue() -cne $expected[$name]) { throw "Incorrect compiled $name pin" }
}
Write-Host "Verified compiled $Route pins and machine marker policy"
