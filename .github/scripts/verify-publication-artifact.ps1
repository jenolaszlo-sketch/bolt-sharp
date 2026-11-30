<#
.SYNOPSIS
    Verifies a candidate publication artifact against an owner authorization record.

.DESCRIPTION
    This script is the single fail-closed gate used by both the publication workflow and the
    publication gate qualification workflow. It never builds, repacks or modifies the artifact.
    It only reads.

    Every mandatory check is evaluated and reported. The script exits non-zero if any mandatory
    check fails, so the calling workflow stops before any credential is requested or any
    transport is attempted.

    The primary release invariant enforced here is:
        the package submitted to NuGet must be byte-identical to the exact artifact accepted
        for publication.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ArtifactZip,
    [Parameter(Mandatory = $true)][string]$AuthorizationPath,
    [string]$ExpectedPackageSha256 = '',
    [string]$ExpectedVersion = '',
    [string]$ExpectedSourceCommit = '',
    [string]$ExpectedReleaseTag = '',
    [string]$ExpectedCombinedFingerprint = '',
    [string]$ExpectedArtifactId = '',
    [string]$ExpectedArtifactRunId = '',
    [string]$ExtractRoot = '',
    [string]$OutputPath = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$checks = New-Object System.Collections.ArrayList
function Add-Check([string]$name, [bool]$passed, [string]$detail) {
    [void]$checks.Add([ordered]@{ name = $name; passed = $passed; detail = $detail })
    $status = if ($passed) { 'PASS' } else { 'FAIL' }
    Write-Host "[$status] $name :: $detail"
}
function Fail([string]$name, [string]$detail) { Add-Check $name $false $detail; Finish }
function Finish {
    $failed = @($checks | Where-Object { -not $_.passed })
    $result = [ordered]@{
        artifactZip = $ArtifactZip
        authorizationPath = $AuthorizationPath
        checkedAtUtc = [DateTime]::UtcNow.ToString('o')
        checks = @($checks)
        checkCount = $checks.Count
        failedCount = $failed.Count
        result = if ($failed.Count -eq 0) { 'VERIFIED' } else { 'FAILED' }
    }
    if ($OutputPath) {
        $dir = Split-Path -Parent $OutputPath
        if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
        $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutputPath -Encoding utf8
    }
    $result | ConvertTo-Json -Depth 8 | Write-Host
    if ($failed.Count -eq 0) { exit 0 } else { exit 1 }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem

# ---------------------------------------------------------------- authorization record
if (-not (Test-Path -LiteralPath $AuthorizationPath -PathType Leaf)) {
    Fail 'authorization-present' "Authorization record not found at '$AuthorizationPath'."
}
$authorization = Get-Content -LiteralPath $AuthorizationPath -Raw | ConvertFrom-Json

$requiredFields = @(
    'schema', 'packageId', 'packageVersion', 'packageSha256', 'packageSize',
    'assemblySha256', 'assemblySize', 'artifactRunId', 'artifactId',
    'sourceCommit', 'sourceTree', 'releaseTag', 'authorizedBy', 'authorizedAt'
)
$missing = @($requiredFields | Where-Object { -not $authorization.PSObject.Properties.Name.Contains($_) -or -not $authorization.$_ })
if ($missing.Count -gt 0) { Fail 'authorization-fields' "Authorization record is missing: $($missing -join ', ')." }
Add-Check 'authorization-fields' $true "All required fields present ($($requiredFields.Count))."

if ($authorization.schema -ne 'boltsharp.publication.authorization/v1') {
    Fail 'authorization-schema' "Unexpected authorization schema '$($authorization.schema)'."
}
Add-Check 'authorization-schema' $true "schema=$($authorization.schema)"

if ([string]::IsNullOrWhiteSpace($authorization.authorizedBy) -or [string]::IsNullOrWhiteSpace($authorization.authorizedAt)) {
    Fail 'authorization-attested' 'authorizedBy/authorizedAt must both be present.'
}
Add-Check 'authorization-attested' $true "authorizedBy=$($authorization.authorizedBy) authorizedAt=$($authorization.authorizedAt)"

# The attestation timestamp must be a parseable date-time, not merely a non-empty string.
$attestedAt = [DateTime]::MinValue
$attestationParses = [DateTime]::TryParse(
    [string]$authorization.authorizedAt,
    [Globalization.CultureInfo]::InvariantCulture,
    [Globalization.DateTimeStyles]::RoundtripKind,
    [ref]$attestedAt)
if (-not $attestationParses) {
    Fail 'authorization-attested-timestamp' "authorizedAt is not a valid timestamp: '$($authorization.authorizedAt)'."
}
Add-Check 'authorization-attested-timestamp' $true "authorizedAt=$($authorization.authorizedAt)"

# ---------------------------------------------------------------- artifact archive
if (-not (Test-Path -LiteralPath $ArtifactZip -PathType Leaf)) {
    Fail 'artifact-present' "Artifact archive not found at '$ArtifactZip'."
}
$work = if ($ExtractRoot) { $ExtractRoot } else { Join-Path ([IO.Path]::GetTempPath()) ("pubverify-" + [Guid]::NewGuid().ToString('N')) }
if (Test-Path -LiteralPath $work) { Remove-Item -Recurse -Force -LiteralPath $work }
New-Item -ItemType Directory -Force -Path $work | Out-Null
try {
    [IO.Compression.ZipFile]::ExtractToDirectory($ArtifactZip, $work)
} catch {
    Fail 'artifact-extractable' "Artifact archive could not be extracted: $($_.Exception.Message)"
}

$artifactFiles = @(Get-ChildItem -LiteralPath $work -Recurse -File -Force)
$artifactNames = @($artifactFiles | ForEach-Object { $_.FullName.Substring($work.Length + 1).Replace('\', '/') })
$nupkgs = @($artifactFiles | Where-Object { $_.Extension -eq '.nupkg' })
$snupkgs = @($artifactFiles | Where-Object { $_.Extension -eq '.snupkg' })
$provenanceFiles = @($artifactFiles | Where-Object { $_.Name -eq 'provenance.json' })

Add-Check 'artifact-single-package' ($nupkgs.Count -eq 1) "nupkg count=$($nupkgs.Count) (expected exactly 1)"
if ($nupkgs.Count -ne 1) { Fail 'artifact-single-package' "Expected exactly one nupkg; found $($nupkgs.Count): $($nupkgs.Name -join ', ')." }
Add-Check 'artifact-no-symbol-package' ($snupkgs.Count -eq 0) "snupkg count=$($snupkgs.Count) (publication scope is nupkg only)"
if ($snupkgs.Count -ne 0) { Fail 'artifact-no-symbol-package' 'A symbol package was present in the artifact.' }
Add-Check 'artifact-provenance-present' ($provenanceFiles.Count -eq 1) "provenance.json count=$($provenanceFiles.Count)"
if ($provenanceFiles.Count -ne 1) { Fail 'artifact-provenance-present' 'Exactly one provenance.json is required.' }

$allowedNames = @('provenance.json', 'assembly-fingerprint.json')
foreach ($n in $nupkgs) { $allowedNames += $n.Name }
$unexpected = @($artifactNames | Where-Object { $allowedNames -notcontains $_ })
Add-Check 'artifact-no-unexpected-files' ($unexpected.Count -eq 0) "unexpected files: $($unexpected -join ', ')"
if ($unexpected.Count -ne 0) { Fail 'artifact-no-unexpected-files' "Artifact contains unexpected files: $($unexpected -join ', ')." }

# ---------------------------------------------------------------- package digest
$packagePath = $nupkgs[0].FullName
$packageHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $packagePath).Hash.ToLowerInvariant()
$packageSize = (Get-Item -LiteralPath $packagePath).Length

Add-Check 'package-digest-matches-authorization' ($packageHash -eq $authorization.packageSha256.ToLowerInvariant()) "actual=$packageHash authorized=$($authorization.packageSha256)"
if ($packageHash -ne $authorization.packageSha256.ToLowerInvariant()) { Fail 'package-digest-matches-authorization' 'Package SHA-256 does not match the authorized digest.' }

Add-Check 'package-size-matches-authorization' ([int64]$packageSize -eq [int64]$authorization.packageSize) "actual=$packageSize authorized=$($authorization.packageSize)"
if ([int64]$packageSize -ne [int64]$authorization.packageSize) { Fail 'package-size-matches-authorization' 'Package size does not match the authorized size.' }

if ($ExpectedPackageSha256) {
    Add-Check 'package-digest-matches-expected' ($packageHash -eq $ExpectedPackageSha256.ToLowerInvariant()) "actual=$packageHash expected=$ExpectedPackageSha256"
    if ($packageHash -ne $ExpectedPackageSha256.ToLowerInvariant()) { Fail 'package-digest-matches-expected' 'Package SHA-256 does not match the expected digest.' }
}

# ---------------------------------------------------------------- package identity
$expectedFileName = "$($authorization.packageId).$($authorization.packageVersion).nupkg"
Add-Check 'package-filename-matches-authorization' ($nupkgs[0].Name -eq $expectedFileName) "actual=$($nupkgs[0].Name) expected=$expectedFileName"
if ($nupkgs[0].Name -ne $expectedFileName) { Fail 'package-filename-matches-authorization' 'Package filename does not match the authorized identity.' }

$pkgExtract = Join-Path $work '_pkg'
New-Item -ItemType Directory -Force -Path $pkgExtract | Out-Null
[IO.Compression.ZipFile]::ExtractToDirectory($packagePath, $pkgExtract)
# -Force is required on Linux: the package's _rels/.rels entry is a dotfile there and would
# otherwise be skipped as hidden, failing the exact entry inventory.
$pkgEntries = @(Get-ChildItem -LiteralPath $pkgExtract -Recurse -File -Force | ForEach-Object { $_.FullName.Substring($pkgExtract.Length + 1).Replace('\', '/') } | Sort-Object)

$requiredEntries = @(
    '_rels/.rels', 'BoltSharp.nuspec', 'LICENSE', 'README.md',
    'lib/net8.0/BoltSharp.dll', '[Content_Types].xml',
    'package/services/metadata/core-properties/nuget.psmdcp'
)
$missingEntries = @($requiredEntries | Where-Object { $pkgEntries -notcontains $_ })
$extraEntries = @($pkgEntries | Where-Object { $requiredEntries -notcontains $_ })
Add-Check 'package-entry-inventory-exact' ($missingEntries.Count -eq 0 -and $extraEntries.Count -eq 0) "entries=$($pkgEntries.Count) missing=$($missingEntries -join ',') extra=$($extraEntries -join ',')"
if ($missingEntries.Count -gt 0 -or $extraEntries.Count -gt 0) { Fail 'package-entry-inventory-exact' 'Package entry inventory is not exactly the expected seven entries.' }

$nuspecPath = Join-Path $pkgExtract 'BoltSharp.nuspec'
if (-not (Test-Path -LiteralPath $nuspecPath)) { Fail 'package-nuspec-present' 'BoltSharp.nuspec is missing.' }
[xml]$nuspec = Get-Content -LiteralPath $nuspecPath -Raw

$nuspecId = [string]$nuspec.package.metadata.id
$nuspecVersion = [string]$nuspec.package.metadata.version
$nuspecRepo = $nuspec.package.metadata.repository
$nuspecCommit = [string]$nuspecRepo.commit
# Read the branch through the Attributes indexer: on Windows PowerShell 5.1 under
# Set-StrictMode -Version Latest, reading an absent .branch property directly throws
# PropertyNotFoundStrict, which would defeat the detached-HEAD handling below.
$branchAttr = $nuspecRepo.Attributes['branch']
$nuspecBranch = if ($null -eq $branchAttr) { '' } else { [string]$branchAttr.Value }
$nuspecLicense = [string]$nuspec.package.metadata.license.'#text'
$nuspecReadme = [string]$nuspec.package.metadata.readme
$nuspecDeps = [string]$nuspec.package.metadata.dependencies.OuterXml

Add-Check 'nuspec-id' ($nuspecId -eq $authorization.packageId) "actual=$nuspecId"
if ($nuspecId -ne $authorization.packageId) { Fail 'nuspec-id' 'Nuspec package id mismatch.' }
Add-Check 'nuspec-version' ($nuspecVersion -eq $authorization.packageVersion) "actual=$nuspecVersion expected=$($authorization.packageVersion)"
if ($nuspecVersion -ne $authorization.packageVersion) { Fail 'nuspec-version' 'Nuspec version mismatch.' }
if ($ExpectedVersion) {
    Add-Check 'nuspec-version-matches-expected' ($nuspecVersion -eq $ExpectedVersion) "actual=$nuspecVersion expected=$ExpectedVersion"
    if ($nuspecVersion -ne $ExpectedVersion) { Fail 'nuspec-version-matches-expected' 'Nuspec version does not match the expected version.' }
}
Add-Check 'nuspec-repository-commit' ($nuspecCommit -eq $authorization.sourceCommit) "actual=$nuspecCommit expected=$($authorization.sourceCommit)"
if ($nuspecCommit -ne $authorization.sourceCommit) { Fail 'nuspec-repository-commit' 'Nuspec repository commit does not match the authorized source revision.' }
if ($ExpectedSourceCommit) {
    Add-Check 'nuspec-repository-commit-matches-expected' ($nuspecCommit -eq $ExpectedSourceCommit) "actual=$nuspecCommit expected=$ExpectedSourceCommit"
    if ($nuspecCommit -ne $ExpectedSourceCommit) { Fail 'nuspec-repository-commit-matches-expected' 'Nuspec repository commit does not match the expected source revision.' }
}
if ($authorization.sourceBranch) {
    # The build checkout is a detached HEAD at the frozen revision, so the SDK emits a nuspec
    # repository element that carries the commit but no branch attribute. The commit is the
    # authoritative binding; the branch may therefore be absent, but when it is present it must
    # equal the branch recorded in the authorization record.
    $branchAccepted = ([string]::IsNullOrWhiteSpace($nuspecBranch)) -or ($nuspecBranch -eq $authorization.sourceBranch)
    Add-Check 'nuspec-repository-branch' $branchAccepted "actual='$nuspecBranch' expected='$($authorization.sourceBranch)' (absent is accepted for a detached frozen-revision checkout)"
    if (-not $branchAccepted) { Fail 'nuspec-repository-branch' 'Nuspec repository branch does not match the authorization record.' }
}
Add-Check 'nuspec-license' ($nuspecLicense -eq 'Apache-2.0') "actual=$nuspecLicense"
if ($nuspecLicense -ne 'Apache-2.0') { Fail 'nuspec-license' 'License expression is not Apache-2.0.' }
Add-Check 'nuspec-readme' ($nuspecReadme -eq 'README.md') "actual=$nuspecReadme"
if ($nuspecReadme -ne 'README.md') { Fail 'nuspec-readme' 'README metadata is missing or unexpected.' }
Add-Check 'nuspec-no-dependencies' ($nuspecDeps -match '<group\s+targetFramework="net8\.0"\s*/>') "dependencies=$nuspecDeps"
if ($nuspecDeps -notmatch '<group\s+targetFramework="net8\.0"\s*/>') { Fail 'nuspec-no-dependencies' 'Dependency group is not the expected empty net8.0 group.' }

# ---------------------------------------------------------------- packaged assembly
$assemblyPath = Join-Path $pkgExtract 'lib\net8.0\BoltSharp.dll'
$assemblyHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $assemblyPath).Hash.ToLowerInvariant()
$assemblySize = (Get-Item -LiteralPath $assemblyPath).Length
Add-Check 'assembly-digest-matches-authorization' ($assemblyHash -eq $authorization.assemblySha256.ToLowerInvariant()) "actual=$assemblyHash authorized=$($authorization.assemblySha256)"
if ($assemblyHash -ne $authorization.assemblySha256.ToLowerInvariant()) { Fail 'assembly-digest-matches-authorization' 'Packaged assembly SHA-256 does not match the authorized digest.' }
Add-Check 'assembly-size-matches-authorization' ([int64]$assemblySize -eq [int64]$authorization.assemblySize) "actual=$assemblySize authorized=$($authorization.assemblySize)"
if ([int64]$assemblySize -ne [int64]$authorization.assemblySize) { Fail 'assembly-size-matches-authorization' 'Packaged assembly size does not match the authorized size.' }

# The source revision is additionally bound inside the managed assembly through
# AssemblyInformationalVersion ("<version>+<commit>"). The attribute string is stored as
# UTF-16 in the metadata heap, so it can be confirmed without loading the assembly.
$expectedInfoVersion = "$($authorization.packageVersion)+$($authorization.sourceCommit)"
$assemblyBytes = [IO.File]::ReadAllBytes($assemblyPath)
$needle = [Text.Encoding]::Unicode.GetBytes($expectedInfoVersion)
$found = $false
for ($i = 0; $i -le $assemblyBytes.Length - $needle.Length; $i++) {
    $match = $true
    for ($j = 0; $j -lt $needle.Length; $j++) { if ($assemblyBytes[$i + $j] -ne $needle[$j]) { $match = $false; break } }
    if ($match) { $found = $true; break }
}
Add-Check 'assembly-informational-version-binds-source' $found "expected UTF-16 '$expectedInfoVersion' present in the packaged assembly"
if (-not $found) { Fail 'assembly-informational-version-binds-source' 'The packaged assembly does not carry the authorized version+commit informational version.' }

# ---------------------------------------------------------------- provenance cross-check
$provenance = Get-Content -LiteralPath $provenanceFiles[0].FullName -Raw | ConvertFrom-Json
$provChecks = @(
    @{ n = 'provenance-source-commit'; a = $provenance.sourceCommit; e = $authorization.sourceCommit },
    @{ n = 'provenance-source-tree'; a = $provenance.sourceTree; e = $authorization.sourceTree },
    @{ n = 'provenance-package-sha256'; a = $provenance.packageSha256; e = $authorization.packageSha256 },
    @{ n = 'provenance-assembly-sha256'; a = $provenance.assemblySha256; e = $authorization.assemblySha256 },
    @{ n = 'provenance-artifact-run-id'; a = "$($provenance.artifactRunId)"; e = "$($authorization.artifactRunId)" },
    @{ n = 'provenance-release-tag'; a = $provenance.releaseTag; e = $authorization.releaseTag }
)
foreach ($pc in $provChecks) {
    $ok = ("$($pc.a)" -eq "$($pc.e)")
    Add-Check $pc.n $ok "actual=$($pc.a) expected=$($pc.e)"
    if (-not $ok) { Fail $pc.n 'Artifact provenance does not match the authorization record.' }
}
if ($ExpectedArtifactId) {
    Add-Check 'artifact-id-matches-expected' ("$($authorization.artifactId)" -eq $ExpectedArtifactId) "authorized=$($authorization.artifactId) expected=$ExpectedArtifactId"
    if ("$($authorization.artifactId)" -ne $ExpectedArtifactId) { Fail 'artifact-id-matches-expected' 'Authorized artifact id does not match the requested artifact id.' }
}
if ($ExpectedArtifactRunId) {
    Add-Check 'artifact-run-id-matches-expected' ("$($authorization.artifactRunId)" -eq $ExpectedArtifactRunId) "authorized=$($authorization.artifactRunId) expected=$ExpectedArtifactRunId"
    if ("$($authorization.artifactRunId)" -ne $ExpectedArtifactRunId) { Fail 'artifact-run-id-matches-expected' 'Authorized artifact run id does not match the requested run id.' }
}
if ($authorization.buildSdkVersion) {
    Add-Check 'provenance-build-sdk' ("$($provenance.buildSdkVersion)" -eq "$($authorization.buildSdkVersion)") "actual=$($provenance.buildSdkVersion) expected=$($authorization.buildSdkVersion)"
    if ("$($provenance.buildSdkVersion)" -ne "$($authorization.buildSdkVersion)") { Fail 'provenance-build-sdk' 'Build SDK version does not match the authorization record.' }
}

# ---------------------------------------------------------------- authorization binding
if ($ExpectedReleaseTag) {
    Add-Check 'authorization-release-tag' ($authorization.releaseTag -eq $ExpectedReleaseTag) "actual=$($authorization.releaseTag) expected=$ExpectedReleaseTag"
    if ($authorization.releaseTag -ne $ExpectedReleaseTag) { Fail 'authorization-release-tag' 'Authorization release tag does not match the requested release tag.' }
    $tagVersion = $ExpectedReleaseTag.TrimStart('v')
    Add-Check 'authorization-tag-version-matches-package' ($tagVersion -eq $authorization.packageVersion) "tagVersion=$tagVersion packageVersion=$($authorization.packageVersion)"
    if ($tagVersion -ne $authorization.packageVersion) { Fail 'authorization-tag-version-matches-package' 'Release tag version does not match the authorized package version.' }
}
if ($ExpectedCombinedFingerprint -and $authorization.PSObject.Properties.Name.Contains('combinedFingerprintSha256')) {
    $ok = ($authorization.combinedFingerprintSha256.ToLowerInvariant() -eq $ExpectedCombinedFingerprint.ToLowerInvariant())
    Add-Check 'authorization-fingerprint-matches-expected' $ok "authorized=$($authorization.combinedFingerprintSha256) expected=$ExpectedCombinedFingerprint"
    if (-not $ok) { Fail 'authorization-fingerprint-matches-expected' 'Authorized combined fingerprint does not match the expected fingerprint.' }
    if ($provenance.PSObject.Properties.Name.Contains('combinedFingerprintSha256')) {
        $ok2 = ($provenance.combinedFingerprintSha256.ToLowerInvariant() -eq $authorization.combinedFingerprintSha256.ToLowerInvariant())
        Add-Check 'provenance-fingerprint-matches-authorization' $ok2 "provenance=$($provenance.combinedFingerprintSha256) authorized=$($authorization.combinedFingerprintSha256)"
        if (-not $ok2) { Fail 'provenance-fingerprint-matches-authorization' 'Artifact fingerprint does not match the authorized fingerprint.' }
    }
    # The fingerprint receipt produced by the preparation workflow is a third independent copy of
    # the identity and must agree with the authorization record as well.
    $fingerprintFiles = @($artifactFiles | Where-Object { $_.Name -eq 'assembly-fingerprint.json' })
    if ($fingerprintFiles.Count -eq 1) {
        $receipt = Get-Content -LiteralPath $fingerprintFiles[0].FullName -Raw | ConvertFrom-Json
        $ok3 = ("$($receipt.combinedSha256)".ToLowerInvariant() -eq $authorization.combinedFingerprintSha256.ToLowerInvariant())
        Add-Check 'fingerprint-receipt-matches-authorization' $ok3 "receipt=$($receipt.combinedSha256) authorized=$($authorization.combinedFingerprintSha256)"
        if (-not $ok3) { Fail 'fingerprint-receipt-matches-authorization' 'The artifact fingerprint receipt does not match the authorized fingerprint.' }
        $ok4 = ("$($receipt.sha256)".ToLowerInvariant() -eq $authorization.assemblySha256.ToLowerInvariant())
        Add-Check 'fingerprint-receipt-assembly-digest-matches-authorization' $ok4 "receipt=$($receipt.sha256) authorized=$($authorization.assemblySha256)"
        if (-not $ok4) { Fail 'fingerprint-receipt-assembly-digest-matches-authorization' 'The artifact fingerprint receipt assembly digest does not match the authorized digest.' }
    }
}

Finish
