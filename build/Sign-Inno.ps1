# Inno starts a fresh process for each EXE, including its embedded uninstaller.
param([Parameter(Mandatory)][string]$Path)
if ($env:GITHUB_ACTIONS -cne 'true') { throw 'Signing is restricted to CI' }
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Signing.ps1"
$config = $env:GPUVALET_INNO_SIGN | ConvertFrom-Json
if ($config.mode -notin 'Azure','StandIn' -or !$config.options) { throw 'Missing Inno signing configuration' }
if ($config.mode -eq 'Azure' -and $env:GITHUB_JOB -ne 'sign') { throw 'Protected job required' }
$signOptions = $config.options
Protect-File $Path $config.mode
