param([Parameter(Mandatory)][string]$Setup, [Parameter(Mandatory)][string]$Route)
if ($env:GITHUB_ACTIONS -cne 'true') { throw 'Disposable GitHub runner required' }
. "$PSScriptRoot\Devices.ps1"
Add-Type -Path "$PSScriptRoot\AccessProbe.cs"
$app = "$env:ProgramFiles\GPU Valet"
$data = "$env:ProgramData\GpuValet"
$hooks = "$data\machine-test"
$cli = "$app\valetctl.exe"
$runKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$local = $Route -eq 'LocalCertificate'
$publisher = if ($local) { 'CN=GPU Valet local driver (this PC only)' } else { 'CN=GV test publisher' }

function Wait-Until([string]$Description, [scriptblock]$Check, [int]$Seconds = 90) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if (& $Check) { Write-Host "PASS $Description"; return }
        Start-Sleep -Milliseconds 300
    } while ($timer.Elapsed.TotalSeconds -lt $Seconds)
    throw "Timeout: $Description"
}
function Get-Keys {
    foreach ($dir in 'Keys','RSA\MachineKeys') {
        Get-ChildItem "$env:ProgramData\Microsoft\Crypto\$dir" -Force -File | ForEach-Object FullName
    }
}
function Get-Trust {
    Get-ChildItem Cert:\LocalMachine\Root,Cert:\LocalMachine\TrustedPublisher |
        Where-Object Subject -eq $publisher | ForEach-Object PSParentPath
}
function Get-Inventory {
    Get-Service -Name '*GpuValet*' | ForEach-Object Name
    Get-ScheduledTask | Where-Object { $_.TaskName -match 'GPU ?Valet' -or $_.Actions.Execute -match 'GPU ?Valet' } |
        ForEach-Object TaskName
    Get-ParkedPackages
    Get-ChildItem Cert:\LocalMachine\My,Cert:\LocalMachine\Root,Cert:\LocalMachine\TrustedPublisher,Cert:\LocalMachine\CA |
        Where-Object Subject -eq $publisher | ForEach-Object Thumbprint
    Get-Keys
    foreach ($path in $app,$data,"$env:ProgramData\Microsoft\Windows\Start Menu\Programs\GPU Valet.lnk",
        'HKLM:\SYSTEM\CurrentControlSet\Services\GpuValet',
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{335a6f4a-0429-49f0-8395-c5279423b59f}_is1') {
        if (Test-Path -LiteralPath $path) { $path }
    }
    (Get-ItemProperty $runKey).GpuValet
    foreach ($id in $pair.Values) {
        $device = "HKLM:\SYSTEM\CurrentControlSet\Enum\$id"
        foreach ($item in @(Get-Item $device) + @(Get-ChildItem $device -Recurse -ErrorAction SilentlyContinue)) {
            if ($item.Property -contains 'D3ColdSupported') { "$($item.Name)=$($item.GetValue('D3ColdSupported'))" }
        }
    }
}
function Assert-Clean {
    Assert-Drivers
    $now = @(Get-Inventory | Sort-Object)
    $diff = Compare-Object $baseline $now
    if ($diff) { $diff | Out-Host; throw 'Inventory changed after removal' }
    Write-Host 'PASS uninstall inventory'
}
function Invoke-Setup([switch]$Remove, [switch]$Fail) {
    $file = if ($Remove) { "$app\unins000.exe" } else { $Setup }
    $options = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG="' + "$env:RUNNER_TEMP\setup.log" + '"'
    if (!$Remove) { $options += ' /TASKS=startup' }
    $proc = Start-Process -FilePath $file -ArgumentList $options -PassThru -Wait
    Assert-True (($proc.ExitCode -eq 0) -ne $Fail.IsPresent) "setup remove=$Remove expected failure=$Fail exit=$($proc.ExitCode)"
}
function Invoke-Cli([string[]]$Arguments, [int[]]$Codes = @(0)) {
    $json = & $cli @Arguments --json
    $rc = $LASTEXITCODE
    $response = $json | ConvertFrom-Json
    if ($rc -notin $Codes -or $response.exitCode -ne $rc) { throw "valetctl $Arguments ($rc) $json" }
    $response
}
function Wait-State($State) {
    Wait-Until "service ready in $State" {
        try {
            $status = (Invoke-Cli status).data
            $status.state -eq $State -and $status.operation -eq 'None' -and
                $status.signing -eq $Route -and $status.serviceVersion -like '*-machinetest'
        } catch { $false }
    }
    Assert-True (!(Get-Trust)) 'publisher no longer trusted'
}
function Assert-Normal {
    Wait-State Normal
    Assert-Drivers
    Assert-True (!(Test-Path "$data\state.json")) 'journal removed'
}
function Install-TestBuild {
    Invoke-Setup
    Assert-Normal
    Assert-True ((Get-ItemProperty $runKey).GpuValet -eq ('"' + $app + '\GpuValet.exe" --tray')) 'optional startup'
    $null = New-Item $hooks -ItemType Directory -Force
}
function Test-Access {
    $name = 'ValetProbe'
    $pw = [Guid]::NewGuid().ToString('N') + 'aB1!'
    $account = New-LocalUser -Name $name -Password (ConvertTo-SecureString $pw -AsPlainText -Force)
    try {
        if ($account.SID -notin (Get-LocalGroupMember -SID 'S-1-5-32-545').SID) {
            Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $account
        }
        [AccessProbe]::Check($name,$pw,@($app,"$app\driver",$data))
    } finally { Remove-LocalUser -Name $name }
    Write-Host 'PASS ordinary user denied writes to service, registry and folders'
}
function Test-Altered($Extension) {
    $path = "$app\driver\GpuValetPark.$Extension"
    $bytes = [IO.File]::ReadAllBytes($path)
    $before = @(Get-Keys)
    # This point must never be reached with corrupt input. A pause leaves evidence
    # even if subsequent rollback erases every key and catalog.
    $point = if ($local) { 'key-made' } else { 'trust-added' }
    $null = New-Item "$hooks\pause-at-$point" -ItemType File
    try {
        [IO.File]::AppendAllText($path,'x')
        Start-Sleep 6
        $r = Invoke-Cli @('trial','--accept','1') @(1,3)
        Assert-True ($r.refusal -eq 'SignatureProblem') "reject altered $Extension"
        Assert-True (!(Test-Path "$hooks\reached-$point")) "rejected before $point"
        Assert-Normal
        Assert-True (!(Compare-Object $before @(Get-Keys))) 'no new persisted key'
        Assert-True (!(Get-ChildItem $data -Recurse -Filter '*.cat' | Where-Object {
            (Get-AuthenticodeSignature $_.FullName).SignerCertificate.Subject -eq 'CN=GPU Valet local driver (this PC only)'
        })) 'nothing signed locally'
    } finally {
        [IO.File]::WriteAllBytes($path,$bytes)
        Remove-Item "$hooks\pause-at-$point"
    }
}
function Invoke-Trial {
    Start-Sleep 6
    $r = Invoke-Cli @('trial','--accept','1')
    Assert-True ($r.data.trialPassed) 'accelerated trial passed'
    Assert-Normal
}
function Invoke-Park {
    Start-Sleep 6
    $null = Invoke-Cli park
    Wait-State Parked
    Assert-Drivers -Parked
    $state = Get-Content "$data\state.json" -Raw | ConvertFrom-Json
    Assert-True (($state.devices.kind -join ',') -eq 'Audio,Gpu' -and $state.keepParked) 'journal order'
    if ($local) {
        $signed = @(Get-ChildItem $data -Recurse -Filter '*.cat' | Where-Object {
            (Get-AuthenticodeSignature $_.FullName).SignerCertificate.Subject -eq $publisher
        })
        Assert-True ($signed.Count -eq 1) 'one locally signed catalog'
        $hash = (Get-FileHash $signed[0].FullName).Hash
        if ($script:catalogHash) { Assert-True ($script:catalogHash -eq $hash) 'same signed catalog reused' }
        $script:catalogHash = $hash
    }
}
function Stop-At($Point, $Command, $Expected) {
    Start-Sleep 6
    $pause = "$hooks\pause-at-$Point"
    $reached = "$hooks\reached-$Point"
    if (Test-Path $reached) { Remove-Item $reached }
    $null = New-Item $pause -ItemType File
    try {
        $null = Invoke-Cli @($Command,'--no-wait')
        Wait-Until "reached $Point" { Test-Path $reached }
        if ($Point -eq 'trust-added') {
            $trust = @(Get-Trust)
            Assert-True ($trust -match 'TrustedPublisher$') 'trusted during swap'
            Assert-True ([bool]($trust -match 'Root$') -eq $local) 'local root only on route B'
            Assert-True (!(Compare-Object $initialKeys @(Get-Keys))) 'private key already gone'
        }
        $service = Get-CimInstance Win32_Service -Filter "Name='GpuValet'"
        $old = $service.ProcessId
        Assert-True ($old -gt 0 -and (Get-Process -Id $old).Path -eq "$app\GpuValetService.exe") 'target service PID'
        Stop-Process -Id $old -Force
    } finally { Remove-Item $pause }
    Wait-Until 'SCM restarted service' {
        $new = (Get-CimInstance Win32_Service -Filter "Name='GpuValet'").ProcessId
        $new -gt 0 -and $new -ne $old
    }
    if ($Expected -eq 'Normal') { Assert-Normal } else { Wait-State Parked; Assert-Drivers -Parked }
}
function Test-BlockedSetup([switch]$Remove) {
    Invoke-Park
    $null = New-Item "$hooks\fail-at-restore-started" -ItemType File
    try {
        Invoke-Setup -Remove:$Remove -Fail
        Assert-True ((Get-Service GpuValet) -and (Test-Path $cli) -and (Test-Path "$app\unins000.exe")) 'recovery retained'
    } finally { Remove-Item "$hooks\fail-at-restore-started" }
    $null = Invoke-Cli recover
    Assert-Normal
}

[Environment]::SetEnvironmentVariable('GPUVALET_MACHINE_TEST','1','Machine')
$env:GPUVALET_MACHINE_TEST = '1'
try {
    New-Pair
    $baseline = @(Get-Inventory | Sort-Object)
    Install-TestBuild
    Test-Access
    foreach ($ext in 'dll','inf','cat') { Test-Altered $ext }
    $initialKeys = @(Get-Keys)
    $null = New-Item "$hooks\slot-stays-awake" -ItemType File
    try {
        Start-Sleep 6
        $bad = Invoke-Cli @('trial','--accept','1') @(8)
        Assert-True ($bad.data.verdict -eq 'DoesNotWork') 'awake slot fails trial'
        Assert-Normal
    } finally { Remove-Item "$hooks\slot-stays-awake" }
    Invoke-Trial
    Assert-True (!(Compare-Object $initialKeys @(Get-Keys))) 'no signing key after trial'
    Invoke-Park
    Start-Sleep 6
    $null = Invoke-Cli back
    Assert-Normal
    Stop-At trust-added park Normal
    Stop-At first-swapped park Normal
    Stop-At parked park Parked
    Stop-At gpu-restored back Normal
    Invoke-Park
    Stop-Service GpuValet
    $null = Invoke-Cli recover
    Assert-Drivers
    Start-Service GpuValet
    Assert-Normal
    Invoke-Park
    $null = New-Item "$hooks\unclean-start" -ItemType File
    try {
        Restart-Service GpuValet
        Assert-Normal
    } finally { Remove-Item "$hooks\unclean-start" }
    Test-BlockedSetup
    Test-BlockedSetup -Remove
    Invoke-Park
    Install-TestBuild
    $script:catalogHash = $null
    Invoke-Trial
    Invoke-Park
    Invoke-Setup -Remove
    Assert-Clean
} finally {
    [Environment]::SetEnvironmentVariable('GPUVALET_MACHINE_TEST',$null,'Machine')
    Remove-Pair
}
