# Builds a route B installer on this PC, for when GitHub's machines cannot be used. It is a test build, never a release.
# It reads and writes files only: no certificates, services or drivers are touched. The driver itself is not built here.
# Give it the unchanged driver folder of an earlier GitHub build, such as C:\Program Files\GPU Valet\driver.
param([Parameter(Mandatory)][string]$Driver, [string]$Out = 'artifacts\local')
$ErrorActionPreference = 'Stop'
Set-Location "$PSScriptRoot\.."
if (@(Get-ChildItem $Driver -Force).Count -ne 3) { throw 'Expected the INF, DLL and catalog, and nothing else' }

# Those files have to be the ones that GitHub pinned in the program beside them.
$pinned = "$(Split-Path $Driver)\GpuValet.Core.dll"
$check = "param(`$dll,`$dir) `$ProgressPreference='SilentlyContinue'; `$t=[Reflection.Assembly]::LoadFrom(`$dll).GetType('GpuValet.Core.DriverPins',`$true)
foreach (`$n in @{Inf='inf';Dll='dll';Catalog='cat'}.GetEnumerator()) { if (`$t.GetField(`$n.Key).GetRawConstantValue() -cne (Get-FileHash ""`$dir\GpuValetPark.`$(`$n.Value)"").Hash) { exit 1 } }"
# In its own process, as the build below has another file with the same name.
$p = [ScriptBlock]::Create($check)
powershell -NoProfile -Command $p -args $pinned, $Driver
if ($LASTEXITCODE) { throw 'These are not the driver files of that build' }

$iscc = "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" | Where-Object { Test-Path $_ } | Select-Object -First 1
if (!$iscc) { throw 'Install Inno Setup 6 first' }
if (Test-Path $Out) { throw "$Out exists already" }
$Out = (New-Item -ItemType Directory $Out).FullName
$payload = (New-Item -ItemType Directory "$Out\payload").FullName
Copy-Item $Driver "$payload\driver" -Recurse
& "$PSScriptRoot\Pins.ps1" "$payload\driver" LocalCertificate "$Out\DriverPins.cs"

foreach ($project in 'App','Service','Cli') {
    $dir = "src\GpuValet.$project"
    dotnet build $dir -c Release --no-incremental "-p:GpuValetPins=$Out\DriverPins.cs" -p:GpuValetMachineTest=false
    if ($LASTEXITCODE) { throw "$project build failed" }
    foreach ($file in Get-ChildItem "$dir\bin\Release\net48\*" -Include *.exe,*.exe.config,*.dll) {
        if ($file.Name -notmatch '^(?:(GpuValet|GpuValetService|valetctl)\.exe(\.config)?|GpuValet\.(Core|Contracts)\.dll)$') { throw "Unexpected runtime component: $file" }
        Copy-Item $file.FullName $payload -Force
    }
}
& "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /warnaserror /platform:x64 /optimize+ /r:System.ServiceProcess.dll "/out:$payload\SetupControl.exe" installer\SetupControl.cs
if ($LASTEXITCODE) { throw 'Setup helper build failed' }
powershell -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot\Verify.ps1" $payload LocalCertificate
if ($LASTEXITCODE) { throw 'Verification failed' }
Copy-Item LICENSE "$payload\LICENSE.txt"

$version = ([xml](Get-Content -Raw Directory.Build.props)).Project.PropertyGroup.Version
& $iscc /Qp "/O$Out" "/DPayload=$payload" "/DProductVersion=$version" installer\GpuValet.iss
if ($LASTEXITCODE) { throw 'Inno Setup failed' }
$changed = if (git status --porcelain) { ', with changes that are not committed' }
"Built on a PC, commit $(git rev-parse HEAD)$changed", "SHA-256 $((Get-FileHash "$Out\GpuValetSetup.exe").Hash)" | Tee-Object "$Out\Build.txt"
