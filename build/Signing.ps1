# Dot sourced by Package.ps1 and the driver-only test. No public credentials in test jobs.
if ($env:GITHUB_ACTIONS -cne 'true') { throw 'Signing is restricted to CI' }
$signTool = (Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" |
    Sort-Object FullName | Select-Object -Last 1).FullName
$keys = [Collections.Generic.List[object]]::new()

function Set-TestTrust($StoreName, $Certificate, [switch]$Remove) {
    $store = [Security.Cryptography.X509Certificates.X509Store]::new($StoreName, 'LocalMachine')
    $public = [Security.Cryptography.X509Certificates.X509Certificate2]::new($Certificate.RawData)
    $store.Open('ReadWrite')
    try {
        if ($Remove) { $store.Remove($public) } else { $store.Add($public) }
    } finally { $store.Close() }
}

function New-TestCertificate($Name, $Parent, [switch]$Authority) {
    $params = @{
        Subject = "CN=GV test $Name"
        KeyAlgorithm = 'RSA'
        KeyLength = 3072
        HashAlgorithm = 'SHA256'
        CertStoreLocation = 'Cert:\LocalMachine\My'
        KeyExportPolicy = 'NonExportable'
        NotAfter = (Get-Date).AddDays(3)
    }
    if ($Parent) { $params.Signer = $Parent; $params.NotAfter = $Parent.NotAfter.AddHours(-1) }
    if ($Authority) {
        $params.Type = 'Custom'
        $params.KeyUsage = 'CertSign','CRLSign'
        $params.TextExtension = '2.5.29.19={critical}{text}ca=true'
    } else {
        $params.Type = 'CodeSigningCert'
        $params.KeyUsage = 'DigitalSignature'
        $params.TextExtension = '2.5.29.19={text}ca=false'
    }
    $cert = New-SelfSignedCertificate @params
    $keys.Add($cert)
    $cert
}

function Clear-TestKeys {
    foreach ($cert in $keys) {
        Remove-Item "Cert:\LocalMachine\My\$($cert.Thumbprint)" -DeleteKey -Force
        Set-TestTrust CA $cert -Remove
    }
    $keys.Clear()
}

function Initialize-Signer($Mode) {
    switch ($Mode) {
        'Local' { return } # Route B ships unsigned. Only the consenting PC signs the catalog.
        'StandIn' {
            $script:root = New-TestCertificate root -Authority
            $mid = New-TestCertificate issuer $root -Authority
            $script:leaf = New-TestCertificate publisher $mid
            Set-TestTrust Root $root
            $issuer = "$env:RUNNER_TEMP\issuer.cer"
            $null = Export-Certificate -Cert $mid -FilePath $issuer
            $script:signOptions = '/sm','/s','My','/sha1',$leaf.Thumbprint,'/ac',$issuer
        }
        'Azure' {
            if ($env:GITHUB_EVENT_NAME -ne 'workflow_dispatch' -or $env:GITHUB_REF -ne 'refs/heads/main' -or
                $env:GITHUB_JOB -ne 'sign' -or $env:GV_ENDPOINT -notmatch '^https://[a-z0-9-]+\.codesigning\.azure\.net/?$' -or
                !$env:GV_ACCOUNT -or !$env:GV_PROFILE) { throw 'Missing protected signing configuration' }
            $client = "$env:RUNNER_TEMP\signing-client"
            $uri = 'https://api.nuget.org/v3-flatcontainer/microsoft.artifactsigning.client/1.0.151/microsoft.artifactsigning.client.1.0.151.nupkg'
            $expected = '35375A4BC4E1102DA729FC3D8D9925F774C3BAAE6B8B7FF6398D948CA9AB0D8A'
            Invoke-WebRequest -Uri $uri -UseBasicParsing -OutFile "$client.zip"
            if ((Get-FileHash "$client.zip" -Algorithm SHA256).Hash -cne $expected) {
                throw 'Artifact Signing archive checksum mismatch'
            }
            Expand-Archive -LiteralPath "$client.zip" -DestinationPath $client
            $lib = @(Get-ChildItem $client -Recurse -Filter Azure.CodeSigning.Dlib.dll | Where-Object DirectoryName -like '*\x64')
            if ($lib.Count -ne 1) { throw 'Expected one x64 signing library' }
            $metadata = "$client\metadata.json"
            @{
                Endpoint = $env:GV_ENDPOINT
                CodeSigningAccountName = $env:GV_ACCOUNT
                CertificateProfileName = $env:GV_PROFILE
                ExcludeCredentials = @('EnvironmentCredential','WorkloadIdentityCredential','ManagedIdentityCredential',
                    'SharedTokenCacheCredential','VisualStudioCredential','VisualStudioCodeCredential',
                    'AzurePowerShellCredential','AzureDeveloperCliCredential','InteractiveBrowserCredential')
            } | ConvertTo-Json | Set-Content $metadata -Encoding ascii
            $script:signOptions = '/dlib',$lib[0].FullName,'/dmdf',$metadata
        }
        default { throw 'Unknown signer' }
    }
}

function Protect-File($Path, $Mode) {
    if ($Mode -eq 'Local') { return }
    & $signTool sign /fd SHA256 /tr http://timestamp.acs.microsoft.com /td SHA256 @signOptions $Path
    if ($LASTEXITCODE) { throw "Signing failed for $Path" }
    Assert-Signed $Path
}

function Assert-Signed($Path) {
    & $signTool verify /pa /tw $Path
    $rc = $LASTEXITCODE
    $sig = Get-AuthenticodeSignature -LiteralPath $Path
    if ($rc -or $sig.Status -ne 'Valid' -or !$sig.TimeStamperCertificate) {
        throw "Invalid or missing timestamped signature on $Path"
    }
}
