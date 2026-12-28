param(
    [Parameter(Mandatory)][ValidateSet('Azure','Local','StandIn')][string]$Mode,
    [switch]$Machine,
    [switch]$Smoke
)
if ($env:GITHUB_ACTIONS -cne 'true') { throw 'Run only in CI' }
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Signing.ps1"
$release = !$Machine -and !$Smoke
if ($release -and ($Mode -eq 'StandIn' -or $env:GITHUB_JOB -ne 'sign')) { throw 'Protected job required' }
if (!$release -and $Mode -eq 'Azure') { throw 'Never sign a test build with Azure' }
$placeholder = (Test-Path src\GpuValet.Service\Program.cs) -and
    (Select-String -Path src\GpuValet.Service\Program.cs -SimpleMatch -Pattern 'Placeholder from Phase 0' -Quiet)
if ($placeholder -and !$Smoke) { throw 'Service still a placeholder' }
if ($release -and (Test-Path src\GpuValet.App\Program.cs) -and
    (Select-String -Path src\GpuValet.App\Program.cs -SimpleMatch -Pattern 'Placeholder from Phase 0' -Quiet)) { throw 'App still a placeholder' }

$version = ([xml](Get-Content -Raw Directory.Build.props)).Project.PropertyGroup.Version
$route = if ($Mode -eq 'Local') { 'LocalCertificate' } else { 'PublicCertificate' }
$variant = if ($Machine) { 'dummy' } else { 'real' }
$out = (New-Item -ItemType Directory "artifacts\out-$variant").FullName
$payload = (New-Item -ItemType Directory "$out\payload").FullName
$driver = "$payload\driver"
Copy-Item "artifacts\packages\$variant" $driver -Recurse
if (@(Get-ChildItem $driver -Force).Count -ne 3) { throw 'Unexpected driver contents' }

try {
    Initialize-Signer $Mode
    Protect-File "$driver\GpuValetPark.cat" $Mode
    & "$PSScriptRoot\Pins.ps1" $driver $route "$out\DriverPins.cs"
    foreach ($project in 'App','Service','Cli') {
        $dir = "src\GpuValet.$project"
        dotnet build $dir -c Release --no-incremental "-p:GpuValetPins=$out\DriverPins.cs" "-p:GpuValetMachineTest=$($Machine.IsPresent.ToString().ToLowerInvariant())"
        if ($LASTEXITCODE) { throw "$project build failed" }
        $bin = "$dir\bin\Release\net48"
        foreach ($file in Get-ChildItem "$bin\*.exe","$bin\*.exe.config","$bin\*.dll") {
            if ($file.Name -notmatch '^(?:(GpuValet|GpuValetService|valetctl)\.exe(\.config)?|GpuValet\.(Core|Contracts)\.dll)$') {
                throw "Unexpected runtime component: $file"
            }
            Copy-Item $file.FullName $payload -Force
        }
    }
    foreach ($name in 'GpuValet.exe','GpuValetService.exe','valetctl.exe','GpuValet.Core.dll','GpuValet.Contracts.dll') {
        if (!(Test-Path "$payload\$name")) { throw "Missing $name" }
    }
    & "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /warnaserror /platform:x64 /optimize+ /r:System.ServiceProcess.dll "/out:$payload\SetupControl.exe" installer\SetupControl.cs
    if ($LASTEXITCODE) { throw 'Setup helper build failed' }
    foreach ($file in Get-ChildItem "$payload\*.exe","$payload\*.dll") { Protect-File $file.FullName $Mode }
    & "$PSScriptRoot\Verify.ps1" $payload $route -Machine:$Machine -Skeleton:$placeholder
    Copy-Item LICENSE "$payload\LICENSE.txt"
    $iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
    if (!(Test-Path $iscc)) { $iscc = (Get-Command ISCC.exe).Source }
    $compilerArgs = @('/Qp',"/O$out","/DPayload=$payload","/DProductVersion=$version")
    if ($Mode -ne 'Local') {
        # No credentials here. The child inherits the current user's signing context.
        $env:GPUVALET_INNO_SIGN = @{ mode = $Mode; options = $signOptions } | ConvertTo-Json -Compress
        $command = '$q{0}\powershell.exe$q -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $q{1}\Sign-Inno.ps1$q $f' -f $PSHOME,$PSScriptRoot
        $compilerArgs += '/DSignBuild',"/SGpuValetSign=$command"
    }
    try {
        & $iscc @compilerArgs installer\GpuValet.iss
        if ($LASTEXITCODE) { throw 'Inno Setup failed' }
    } finally { $env:GPUVALET_INNO_SIGN = $null }
    if ($Mode -ne 'Local') { Assert-Signed "$out\GpuValetSetup.exe" }
    Clear-TestKeys

    if ($Machine) {
        & "$PSScriptRoot\..\tests\Machine\Service.ps1" -Setup "$out\GpuValetSetup.exe" -Route $route
    } elseif ($release) {
        $dest = New-Item -ItemType Directory artifacts\release
        Copy-Item "$out\GpuValetSetup.exe" $dest
        @("GPU Valet $version x64", "Commit $env:GITHUB_SHA", "Signing $route", '') +
            @(Get-ChildItem $payload -Recurse -File | Sort-Object FullName | ForEach-Object {
                '{0}  {1}' -f (Get-FileHash $_.FullName).Hash, $_.FullName.Substring($payload.Length+1)
            }) | Set-Content "$dest\Contents.txt" -Encoding ascii
        Get-ChildItem $dest -File | ForEach-Object {
            '{0}  {1}' -f (Get-FileHash $_.FullName).Hash.ToLowerInvariant(), $_.Name
        } | Set-Content "$out\SHA256SUMS.txt" -Encoding ascii
        Copy-Item "$out\SHA256SUMS.txt" $dest
    }
} finally {
    if ($root) { Set-TestTrust Root $root -Remove }
    Clear-TestKeys
}
