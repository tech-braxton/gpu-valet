# Requires the VS 2022 WDK integration. Run from a clean checkout.
$ErrorActionPreference = 'Stop'
$kit = "${env:ProgramFiles(x86)}\Windows Kits\10"
$ver = '10.0.26100.0'
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -property installationPath
& "$vs\MSBuild\Current\Bin\amd64\MSBuild.exe" driver\GpuValetPark.vcxproj /t:Rebuild /p:Configuration=Release /p:Platform=x64 /m /v:minimal
if ($LASTEXITCODE) { throw 'WDK build failed' }

$real = New-Item -ItemType Directory artifacts\packages\real
$dummy = New-Item -ItemType Directory artifacts\packages\dummy
foreach ($name in 'GpuValetPark.dll', 'GpuValetPark.inf') {
    Copy-Item (Get-ChildItem driver\x64 -Recurse -Filter $name | Select-Object -First 1).FullName $real
}
$dump = (Get-ChildItem "$vs\VC\Tools\MSVC\*\bin\Hostx64\x64\dumpbin.exe" | Sort-Object FullName | Select-Object -Last 1).FullName
$deps = & $dump /nologo /dependents "$real\GpuValetPark.dll"
$deps
if ($LASTEXITCODE -or !$deps -or $deps -match 'VCRUNTIME|MSVCP|MSVCR\d|ucrtbased|CONCRT|VCOMP') {
    throw 'Cannot confirm static Visual C++ runtime'
}
if (!(Select-String "$env:windir\INF\machine.inf" -Pattern '^\[PciD3ColdSupported\.HW\]' -Quiet)) {
    throw 'Missing inbox D3cold section'
}

Copy-Item "$real\GpuValetPark.dll" $dummy
$lines = Get-Content "$real\GpuValetPark.inf"
foreach ($suffix in '&CC_0300','&CC_0302','&CC_0403','') {
    if (!($lines -match (',\s*PCI\\VEN_10DE' + $suffix + '\s*$'))) { throw "Missing NVIDIA match $suffix" }
}
$lines -replace 'PCI\\VEN_10DE','ROOT\GpuValetTest' | Set-Content "$dummy\GpuValetPark.inf" -Encoding ascii
foreach ($path in $real,$dummy) {
    & "$kit\Tools\$ver\x64\infverif.exe" /v /w "$path\GpuValetPark.inf"
    if ($LASTEXITCODE) { throw "InfVerif failed for $path" }
    & "$kit\bin\$ver\x86\inf2cat.exe" "/driver:$path" /os:10_CO_X64,10_NI_X64,10_GE_X64
    if ($LASTEXITCODE -or !(Test-Path "$path\GpuValetPark.cat")) { throw "Inf2Cat failed for $path" }
}
