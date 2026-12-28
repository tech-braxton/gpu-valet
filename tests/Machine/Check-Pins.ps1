# Pure build test. No signing or Windows configuration changes.
$ErrorActionPreference = 'Stop'
$test = (New-Item -ItemType Directory "artifacts\pins-$([guid]::NewGuid())").FullName
$driver = New-Item -ItemType Directory "$test\driver"
Copy-Item driver\GpuValetPark.inx "$driver\GpuValetPark.inf"
foreach ($ext in 'dll','cat') { Set-Content "$driver\GpuValetPark.$ext" 'synthetic' }
& ./build/Pins.ps1 $driver LocalCertificate "$test\pins.cs"
Set-Content "$test\GpuValet.Core.csproj" '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="..\..\src\GpuValet.Contracts\GpuValet.Contracts.csproj" /></ItemGroup></Project>'
dotnet build "$test\GpuValet.Core.csproj" -c Release
if ($LASTEXITCODE) { throw 'Pin fixture build failed' }
Copy-Item "$test\bin\Release\net48\*.dll" $test
& ./build/Verify.ps1 $test LocalCertificate
foreach ($ext in 'dll','inf','cat') {
    $file = "$driver\GpuValetPark.$ext"
    $original = [IO.File]::ReadAllBytes($file)
    try {
        [IO.File]::AppendAllText($file,'x')
        & ./build/Verify.ps1 $test LocalCertificate
        throw 'Accepted altered file'
    } catch {
        if ($_ -notmatch 'Incorrect compiled') { throw }
        Write-Host "PASS altered $ext fails pin verification"
    } finally { [IO.File]::WriteAllBytes($file,$original) }
}
foreach ($program in 'GpuValet.exe','GpuValetService.exe','valetctl.exe') {
    $path = "$test\$program"
    Set-Content $path -Value 'GpuValet.Fake.v1' -Encoding Unicode
    try {
        & ./build/Verify.ps1 $test LocalCertificate
        throw "Fake pipe missed in $program"
    } catch {
        if ($_ -notmatch 'Fake service reference') { throw }
        Write-Host "PASS rejected fake pipe in $program"
    } finally { Remove-Item -LiteralPath $path }
}
foreach ($marker in 'GPUVALET-MACHINE-TEST','-machinetest') {
    Set-Content "$test\Fake.exe" -Value $marker -Encoding Unicode
    try {
        & ./build/Verify.ps1 $test LocalCertificate
        throw 'Marker missed'
    } catch {
        if ($_ -notmatch 'Machine test code') { throw }
        Write-Host "PASS rejected $marker"
    }
}
