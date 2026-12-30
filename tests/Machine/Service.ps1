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
function Get-PowerKey($Hardware) {
    "HKLM:\SYSTEM\CurrentControlSet\Enum\$($pair[$Hardware])\Device Parameters\e5b3b5ac-9725-4f78-963f-03dfb1d828c7"
}
function Assert-PowerSetting($Gpu, $Audio) {
    foreach ($want in @('ROOT\GpuValetDummy0300',$Gpu),@('ROOT\GpuValetDummy0403',$Audio)) {
        $now = (Get-ItemProperty (Get-PowerKey $want[0]) -ErrorAction SilentlyContinue).D3ColdSupported
        Assert-True ($now -eq $want[1]) "D3ColdSupported of $($want[0]) is '$($want[1])'"
    }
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
    Assert-PowerSetting 0 $null
    Assert-True (!(Test-Path "$data\state.json")) 'journal removed'
}
function Install-TestBuild {
    Invoke-Setup
    if (!$local) {
        $signature = Get-AuthenticodeSignature -LiteralPath "$app\unins000.exe"
        $setupSigner = (Get-AuthenticodeSignature -LiteralPath $Setup).SignerCertificate
        Assert-True ($signature.Status -eq 'Valid' -and $signature.TimeStamperCertificate -and
            $signature.SignerCertificate.Thumbprint -eq $setupSigner.Thumbprint) 'timestamped uninstaller signed by Setup publisher'
    }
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
        $r = Invoke-Cli @('trial','--accept','2') @(1,3)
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
    $r = Invoke-Cli @('trial','--accept','2')
    Assert-True ($r.data.trialPassed) 'accelerated trial passed'
    Assert-Normal
}
function Invoke-Park {
    Start-Sleep 6
    $null = Invoke-Cli park
    Wait-State Parked
    Assert-Drivers -Parked
    Assert-PowerSetting 1 1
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
        $arguments = @($Command,'--no-wait')
        if ($Command -eq 'trial') { $arguments += '--accept','2' }
        $null = Invoke-Cli $arguments
        Wait-Until "reached $Point" { Test-Path $reached }
        if ($Command -eq 'trial') {
            $journal = Get-Content "$data\state.json" -Raw | ConvertFrom-Json
            Assert-True ($journal.keepParked -eq $false) 'trial recovery is armed'
        }
        if ($Point -eq 'key-made') { Assert-True ([bool](Compare-Object $initialKeys @(Get-Keys))) 'the signing key is there now' }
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

function Test-Repair {
    $original = (Get-FileHash $cli).Hash
    Invoke-Park
    Remove-Item -LiteralPath $cli,"$app\GpuValet.exe"
    Invoke-Setup -Remove -Fail
    Assert-True (Select-String -Path "$env:RUNNER_TEMP\setup.log" -SimpleMatch -Pattern 'Run the installer again' -Quiet) 'uninstall explains repair'
    Assert-True ((Get-Service GpuValet).Status -eq 'Running' -and (Test-Path "$app\unins000.exe")) 'damaged install retained'
    Assert-Drivers -Parked
    Install-TestBuild
    Assert-True ((Get-FileHash $cli).Hash -eq $original -and (Test-Path "$app\GpuValet.exe")) 'restored missing programs'

    # The installed tool cannot start, then starts but reports failure. Only the
    # recovery tool extracted by Setup can obtain a successful result in either case.
    [IO.File]::WriteAllText($cli,'damaged executable')
    Install-TestBuild
    Assert-True ((Get-FileHash $cli).Hash -eq $original) 'replaced invalid executable'
    $failedCli = "$env:RUNNER_TEMP\FailedCli.exe"
    Add-Type -TypeDefinition 'public class FailedCli { public static int Main() { return 1; } }' -OutputAssembly $failedCli -OutputType ConsoleApplication
    Copy-Item $failedCli $cli -Force
    Install-TestBuild
    Assert-True ((Get-FileHash $cli).Hash -eq $original) 'repaired CLI after exit code 1'

    # The same for the app, which setup asks to close first. Text cannot start; the other one ends as a crash does.
    $originalApp = (Get-FileHash "$app\GpuValet.exe").Hash
    [IO.File]::WriteAllText("$app\GpuValet.exe",'damaged executable')
    Install-TestBuild
    Assert-True ((Get-FileHash "$app\GpuValet.exe").Hash -eq $originalApp) 'replaced app that cannot start'
    $crashing = "$env:RUNNER_TEMP\Crashing.exe"
    Add-Type -TypeDefinition 'public class Crashing { public static int Main() { return -532462766; } }' -OutputAssembly $crashing -OutputType ConsoleApplication
    Copy-Item $crashing "$app\GpuValet.exe" -Force
    Install-TestBuild
    Assert-True ((Get-FileHash "$app\GpuValet.exe").Hash -eq $originalApp) 'replaced app that crashes'
}

function Test-ServiceThatCannotStart {
    # Without this variable the service of a machine-test build refuses to start.
    [Environment]::SetEnvironmentVariable('GPUVALET_MACHINE_TEST',$null,'Machine')
    try { Invoke-Setup -Fail }
    finally { [Environment]::SetEnvironmentVariable('GPUVALET_MACHINE_TEST','1','Machine') }
    Assert-True (Select-String -Path "$env:RUNNER_TEMP\setup.log" -SimpleMatch -Pattern 'Could not start GPU Valet' -Quiet) 'setup says that the service did not start'
    Assert-True (!(Get-Service GpuValet -ErrorAction SilentlyContinue)) 'no half-installed service'
}

function Start-TrayForSetup($Action) {
    if (![Environment]::UserInteractive -or [GpuValetProbe.TrayProbe]::FindWindow('Shell_TrayWnd',$null) -eq [IntPtr]::Zero) {
        $reason = "Skipped $Action with tray app. This session has no interactive Windows taskbar."
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $reason
        Write-Warning $reason
        return
    }
    $process = Start-Process -FilePath "$app\GpuValet.exe" -ArgumentList '--tray' -PassThru
    Wait-Until "tray app ready for $Action" {
        if ($process.HasExited) { throw 'Tray app exited during startup' }
        $mutex = $null
        if (![Threading.Mutex]::TryOpenExisting('Local\GpuValet.App.v1',[ref]$mutex)) { return $false }
        $mutex.Dispose()
        $exitEvent = $null
        if (![Threading.EventWaitHandle]::TryOpenExisting('Local\GpuValet.App.Exit.v1',[ref]$exitEvent)) { return $false }
        $exitEvent.Dispose()
        return $true
    } 15
    return $process
}

function Assert-TrayClosed($Process) {
    if ($Process) {
        Assert-True ($Process.WaitForExit(10000) -and $Process.ExitCode -eq 0) 'setup closed the tray app cleanly'
        $Process.Dispose()
    }
}

# What the service itself says, for when a check has failed. Never hides that failure.
function Show-Evidence {
    try {
        Write-Host '--- service.log'
        Get-Content "$data\service.log" -Tail 200 -Encoding UTF8 -ErrorAction SilentlyContinue | Out-Host
        Write-Host '--- valetctl status'
        & $cli status --json | Out-Host
        Write-Host '--- machine-test'
        Get-ChildItem $hooks -ErrorAction SilentlyContinue | ForEach-Object Name | Out-Host
        foreach ($name in 'state.json','trial.json') {
            if (Test-Path "$data\$name") { Write-Host "--- $name"; Get-Content "$data\$name" -Raw | Out-Host }
        }
    } catch { Write-Host "No more evidence: $_" }
}

Add-Type -Name TrayProbe -Namespace GpuValetProbe -MemberDefinition '
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern System.IntPtr FindWindow(string className, string title);'
[Environment]::SetEnvironmentVariable('GPUVALET_MACHINE_TEST','1','Machine')
$env:GPUVALET_MACHINE_TEST = '1'
try {
    New-Pair
    # Somebody turned the deepest sleep off for the GPU. Our INF turns it on, and afterwards it has to be off again.
    $null = New-Item (Get-PowerKey 'ROOT\GpuValetDummy0300') -Force
    $null = New-ItemProperty (Get-PowerKey 'ROOT\GpuValetDummy0300') D3ColdSupported -Value 0 -PropertyType DWord
    $baseline = @(Get-Inventory | Sort-Object)
    Test-ServiceThatCannotStart
    Install-TestBuild
    Test-Access
    foreach ($ext in 'dll','inf','cat') { Test-Altered $ext }
    # Until then the service refuses a trial (JustStarted). 5 more seconds, as it counts with another clock.
    $up = ((Get-Date) - (Get-CimInstance Win32_OperatingSystem).LastBootUpTime).TotalSeconds
    $wait = [Math]::Max(0, [Math]::Ceiling(335 - $up))
    Write-Host "Windows has been on for $([int]$up) s. Waiting $wait s"
    Start-Sleep -Seconds $wait
    $initialKeys = @(Get-Keys)
    if ($local) {
        # Before anything else is signed: later switches use the signed package again, and make no key.
        Stop-At key-made trial Normal
        Assert-True (!(Compare-Object $initialKeys @(Get-Keys))) 'a crash leaves no signing key'
    }
    $null = New-Item "$hooks\slot-stays-awake" -ItemType File
    try {
        Start-Sleep 6
        $bad = Invoke-Cli @('trial','--accept','2') @(8)
        Assert-True ($bad.data.verdict -eq 'DoesNotWork') 'awake slot fails trial'
        Assert-Normal
    } finally { Remove-Item "$hooks\slot-stays-awake" }
    Stop-At trust-added trial Normal
    Stop-At parked trial Normal
    Invoke-Trial
    Assert-True (!(Compare-Object $initialKeys @(Get-Keys))) 'no signing key after trial'
    Invoke-Park
    Start-Sleep 6
    $null = Invoke-Cli back
    Assert-Normal
    Stop-At trust-added park Normal
    Stop-At first-swapped park Normal
    Stop-At all-swapped park Normal
    Stop-At parked park Parked
    Stop-At restore-started back Normal
    Invoke-Park
    Stop-At gpu-restored back Normal
    Invoke-Park
    Stop-At package-removed back Normal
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
    Test-Repair
    $script:catalogHash = $null
    Invoke-Trial
    Invoke-Park
    $tray = Start-TrayForSetup upgrade
    Install-TestBuild
    Assert-TrayClosed $tray
    $script:catalogHash = $null
    Invoke-Trial
    Invoke-Park
    $tray = Start-TrayForSetup uninstall
    Invoke-Setup -Remove
    Assert-TrayClosed $tray
    Assert-Clean
} catch {
    Show-Evidence
    throw
} finally {
    [Environment]::SetEnvironmentVariable('GPUVALET_MACHINE_TEST',$null,'Machine')
    Remove-Pair
}
