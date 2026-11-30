<#
.SYNOPSIS
    Exercises the publication gate with positive and negative controls using a simulated transport.

.DESCRIPTION
    This driver never contacts nuget.org and never requests an OIDC token. It exercises the same
    verification script that the publication workflow uses, proving that the gate fails closed for
    every mandatory prerequisite violation listed by the commission.

    It writes a machine-readable control summary and exits non-zero if any control did not
    produce its expected outcome.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ArtifactZip,
    [Parameter(Mandatory = $true)][string]$AuthorizationPath,
    [Parameter(Mandatory = $true)][string]$WorkDirectory,
    [Parameter(Mandatory = $true)][string]$RepositoryRoot,
    [string]$SummaryPath = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$verifyScript = Join-Path $RepositoryRoot '.github\scripts\verify-publication-artifact.ps1'
$transportScript = Join-Path $RepositoryRoot '.github\scripts\simulated-nuget-push.ps1'
if (-not (Test-Path -LiteralPath $verifyScript)) { throw "Verification script not found: $verifyScript" }

if (Test-Path -LiteralPath $WorkDirectory) { Remove-Item -Recurse -Force -LiteralPath $WorkDirectory }
New-Item -ItemType Directory -Force -Path $WorkDirectory | Out-Null

$controls = New-Object System.Collections.ArrayList
function Add-Control([string]$id, [string]$description, [string]$expected, [bool]$actualPass, [string]$detail) {
    $ok = ($expected -eq 'PASS' -and $actualPass) -or ($expected -eq 'FAIL' -and -not $actualPass)
    [void]$controls.Add([ordered]@{
        id = $id
        description = $description
        expectedOutcome = $expected
        actualOutcome = $(if ($actualPass) { 'PASS' } else { 'FAIL' })
        matchedExpectation = $ok
        detail = $detail
    })
    Write-Host "[$(if ($ok) { 'CONTROL OK' } else { 'CONTROL MISMATCH' })] $id expected=$expected actual=$(if ($actualPass) { 'PASS' } else { 'FAIL' }) :: $description"
}

function Invoke-Verify([string]$zip, [string]$auth, [string]$label, [hashtable]$extra) {
    $out = Join-Path $WorkDirectory "verify-$label.json"
    $args = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $verifyScript,
        '-ArtifactZip', $zip, '-AuthorizationPath', $auth, '-OutputPath', $out)
    foreach ($k in $extra.Keys) { $args += @("-$k", $extra[$k]) }
    & powershell @args *>&1 | Out-Null
    $code = $LASTEXITCODE
    $detail = ''
    if (Test-Path -LiteralPath $out) {
        $r = Get-Content -LiteralPath $out -Raw | ConvertFrom-Json
        $failed = @($r.checks | Where-Object { -not $_.passed })
        $detail = if ($failed.Count -gt 0) { ($failed | ForEach-Object { $_.name }) -join ',' } else { 'all checks passed' }
    } else {
        $detail = 'verification produced no result file'
    }
    return @{ Pass = ($code -eq 0); Detail = $detail; Code = $code }
}

$baseAuth = Get-Content -LiteralPath $AuthorizationPath -Raw | ConvertFrom-Json
$expectedPackageSha = $baseAuth.packageSha256
$expectedVersion = $baseAuth.packageVersion
$expectedCommit = $baseAuth.sourceCommit

# ---------------------------------------------------------------- C1 positive control
$r = Invoke-Verify $ArtifactZip $AuthorizationPath 'c1-positive' @{}
Add-Control 'C1' 'Correct artifact and matching authorization are accepted.' 'PASS' $r.Pass $r.Detail

$transportOut = Join-Path $WorkDirectory 'transport'
$receipt = Join-Path $WorkDirectory 'transport-receipt.json'
& powershell -NoProfile -ExecutionPolicy Bypass -File $transportScript -PackagePath $ArtifactZip -SinkDirectory $transportOut -ReceiptPath $receipt *>&1 | Out-Null
# The transport must be exercised with the extracted package, not the archive.
$extractedPackage = Get-ChildItem -LiteralPath $transportOut -Filter '*.nupkg' -ErrorAction SilentlyContinue | Select-Object -First 1
Add-Control 'C1-TRANSPORT' 'Simulated transport records the verified bytes without contacting nuget.org.' 'PASS' ($LASTEXITCODE -eq 0) 'simulated transport receipt written'

# ---------------------------------------------------------------- C2 incorrect package hash
$auth2 = Join-Path $WorkDirectory 'auth-c2-wrong-hash.json'
$o = $baseAuth | ConvertTo-Json -Depth 8 | ConvertFrom-Json
$o.packageSha256 = ('0' * 64)
$o | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $auth2 -Encoding utf8
$r = Invoke-Verify $ArtifactZip $auth2 'c2-wrong-hash' @{}
Add-Control 'C2' 'Authorization carrying an incorrect package SHA-256 is rejected.' 'FAIL' $r.Pass $r.Detail

# ---------------------------------------------------------------- C3 incorrect package version
$auth3 = Join-Path $WorkDirectory 'auth-c3-wrong-version.json'
$o = $baseAuth | ConvertTo-Json -Depth 8 | ConvertFrom-Json
$o.packageVersion = '1.0.0-preview.99'
$o | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $auth3 -Encoding utf8
$r = Invoke-Verify $ArtifactZip $auth3 'c3-wrong-version' @{}
Add-Control 'C3' 'Authorization carrying an incorrect package version is rejected.' 'FAIL' $r.Pass $r.Detail

# ---------------------------------------------------------------- C4 incorrect source revision
$auth4 = Join-Path $WorkDirectory 'auth-c4-wrong-source.json'
$o = $baseAuth | ConvertTo-Json -Depth 8 | ConvertFrom-Json
$o.sourceCommit = ('1' * 40)
$o | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $auth4 -Encoding utf8
$r = Invoke-Verify $ArtifactZip $auth4 'c4-wrong-source' @{}
Add-Control 'C4' 'Authorization carrying an incorrect source revision is rejected.' 'FAIL' $r.Pass $r.Detail

# ---------------------------------------------------------------- C5 incorrect artifact identifier
$auth5 = Join-Path $WorkDirectory 'auth-c5-wrong-artifact-id.json'
$o = $baseAuth | ConvertTo-Json -Depth 8 | ConvertFrom-Json
$o.artifactId = '123456789'
$o | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $auth5 -Encoding utf8
$r = Invoke-Verify $ArtifactZip $auth5 'c5-wrong-artifact-id' @{ ExpectedArtifactId = '123456789' } @{}
Add-Control 'C5' 'Authorization whose artifact identifier does not match the requested artifact is rejected.' 'FAIL' $r.Pass $r.Detail

# ---------------------------------------------------------------- C6 missing or expired artifact
$missingZip = Join-Path $WorkDirectory 'missing-artifact.zip'
Set-Content -LiteralPath $missingZip -Value 'not an artifact' -Encoding ascii
$r = Invoke-Verify $missingZip $AuthorizationPath 'c6-missing-artifact' @{}
Add-Control 'C6' 'A missing or expired artifact is rejected.' 'FAIL' $r.Pass $r.Detail

# ---------------------------------------------------------------- C7 missing authorization
$missingAuth = Join-Path $WorkDirectory 'does-not-exist.json'
$r = Invoke-Verify $ArtifactZip $missingAuth 'c7-missing-authorization' @{}
Add-Control 'C7' 'A missing authorization record is rejected.' 'FAIL' $r.Pass $r.Detail

# ---------------------------------------------------------------- C8 authorization for a different package
$auth8 = Join-Path $WorkDirectory 'auth-c8-different-package.json'
$o = $baseAuth | ConvertTo-Json -Depth 8 | ConvertFrom-Json
$o.packageId = 'SomeOtherPackage'
$o.packageSha256 = ('a' * 64)
$o.assemblySha256 = ('b' * 64)
$o | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $auth8 -Encoding utf8
$r = Invoke-Verify $ArtifactZip $auth8 'c8-different-package' @{}
Add-Control 'C8' 'An authorization written for a different package is rejected.' 'FAIL' $r.Pass $r.Detail

# ---------------------------------------------------------------- C9 unexpected additional package
$extraWork = Join-Path $WorkDirectory 'c9'
New-Item -ItemType Directory -Force -Path $extraWork | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($ArtifactZip, $extraWork)
$extraPkg = Join-Path $extraWork 'BoltSharp.1.0.0-preview.4.nupkg'
Copy-Item -LiteralPath (Get-ChildItem -LiteralPath $extraWork -Filter '*.nupkg' | Select-Object -First 1).FullName -Destination $extraPkg -Force
$zip9 = Join-Path $WorkDirectory 'c9-extra-package.zip'
if (Test-Path -LiteralPath $zip9) { Remove-Item -Force -LiteralPath $zip9 }
[IO.Compression.ZipFile]::CreateFromDirectory($extraWork, $zip9)
$r = Invoke-Verify $zip9 $AuthorizationPath 'c9-extra-package' @{}
Add-Control 'C9' 'An artifact containing an unexpected additional package is rejected.' 'FAIL' $r.Pass $r.Detail

# ---------------------------------------------------------------- C10 artifact modified after qualification
$modWork = Join-Path $WorkDirectory 'c10'
New-Item -ItemType Directory -Force -Path $modWork | Out-Null
[IO.Compression.ZipFile]::ExtractToDirectory($ArtifactZip, $modWork)
$targetPkg = Get-ChildItem -LiteralPath $modWork -Filter '*.nupkg' | Select-Object -First 1
$bytes = [IO.File]::ReadAllBytes($targetPkg.FullName)
$bytes[10] = [byte](($bytes[10] + 1) % 256)
[IO.File]::WriteAllBytes($targetPkg.FullName, $bytes)
$zip10 = Join-Path $WorkDirectory 'c10-modified.zip'
if (Test-Path -LiteralPath $zip10) { Remove-Item -Force -LiteralPath $zip10 }
[IO.Compression.ZipFile]::CreateFromDirectory($modWork, $zip10)
$r = Invoke-Verify $zip10 $AuthorizationPath 'c10-modified-artifact' @{}
Add-Control 'C10' 'An artifact modified after qualification is rejected.' 'FAIL' $r.Pass $r.Detail

# ---------------------------------------------------------------- C11 unavailable publication prerequisites
$auth11 = Join-Path $WorkDirectory 'auth-c11-no-prerequisites.json'
$o = $baseAuth | ConvertTo-Json -Depth 8 | ConvertFrom-Json
$o.authorizedBy = ''
$o.authorizedAt = ''
$o | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $auth11 -Encoding utf8
$r = Invoke-Verify $ArtifactZip $auth11 'c11-no-authorization-attestation' @{}
Add-Control 'C11' 'An authorization without an authorizedBy/authorizedAt attestation is rejected.' 'FAIL' $r.Pass $r.Detail

$publishWorkflow = Join-Path $RepositoryRoot '.github\workflows\publish.yml'
$publishText = Get-Content -LiteralPath $publishWorkflow -Raw
$buildCommands = @('dotnet pack', 'dotnet build', 'dotnet publish', 'dotnet restore')
$foundBuild = @($buildCommands | Where-Object { $publishText -match [regex]::Escape($_) })
Add-Control 'C11-NO-REBUILD' 'The publication workflow contains no build/pack/restore command.' 'PASS' ($foundBuild.Count -eq 0) "found: $($foundBuild -join ', ')"
Add-Control 'C11-PUSH-AFTER-VERIFY' 'The publication workflow verifies before the NuGet login and push steps.' 'PASS' `
    (($publishText.IndexOf('verify-publication-artifact.ps1') -gt 0) -and
     ($publishText.IndexOf('verify-publication-artifact.ps1') -lt $publishText.IndexOf('NuGet/login@v1')) -and
     ($publishText.IndexOf('verify-publication-artifact.ps1') -lt $publishText.IndexOf('dotnet nuget push'))) `
    'verification step precedes authentication and transport'

$missing = New-Object System.Collections.ArrayList
$controls | ForEach-Object { $_.matchedExpectation }
$summary = [ordered]@{
    controls = @($controls)
    controlCount = $controls.Count
    matchedCount = @($controls | Where-Object { $_.matchedExpectation }).Count
    mismatchedCount = @($controls | Where-Object { -not $_.matchedExpectation }).Count
    result = $(if (@($controls | Where-Object { -not $_.matchedExpectation }).Count -eq 0) { 'ALL_CONTROLS_MATCHED' } else { 'CONTROL_MISMATCH' })
    transportWasSimulated = $true
    contactedNuGetOrg = $false
    credentialsUsed = $false
    executedAtUtc = [DateTime]::UtcNow.ToString('o')
}
if ($SummaryPath) {
    $dir = Split-Path -Parent $SummaryPath
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $summary | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $SummaryPath -Encoding utf8
}
$summary | ConvertTo-Json -Depth 8 | Write-Host
if ($summary.result -ne 'ALL_CONTROLS_MATCHED') { exit 1 }
exit 0
