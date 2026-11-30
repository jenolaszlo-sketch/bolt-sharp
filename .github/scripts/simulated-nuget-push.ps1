<#
.SYNOPSIS
    Credential-free simulated NuGet transport used to exercise the publication gate.

.DESCRIPTION
    This script deliberately has NO production mode. It never contacts nuget.org and never
    accepts or reads an API key. It copies the verified package into a local sink directory and
    writes a transport receipt recording exactly which bytes would have been transported.

    It exists so that the publication path (verification -> authorization binding -> transport)
    can be exercised end to end without acquiring production credentials or OIDC tokens.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PackagePath,
    [Parameter(Mandatory = $true)][string]$SinkDirectory,
    [string]$ExpectedPackageSha256 = '',
    [string]$ExpectedVersion = '',
    [string]$ExpectedSourceCommit = '',
    [string]$ReceiptPath = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not (Test-Path -LiteralPath $PackagePath -PathType Leaf)) {
    throw "Package not found: $PackagePath"
}
if (-not (Test-Path -LiteralPath $SinkDirectory)) {
    New-Item -ItemType Directory -Force -Path $SinkDirectory | Out-Null
}

$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $PackagePath).Hash.ToLowerInvariant()
$size = (Get-Item -LiteralPath $PackagePath).Length

if ($ExpectedPackageSha256 -and $hash -ne $ExpectedPackageSha256.ToLowerInvariant()) {
    throw "Refusing simulated transport: package digest $hash does not match the authorized $ExpectedPackageSha256."
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($PackagePath)
try {
    $nuspecEntry = $zip.GetEntry('BoltSharp.nuspec')
    if (-not $nuspecEntry) { throw 'BoltSharp.nuspec is missing from the package.' }
    $reader = New-Object IO.StreamReader($nuspecEntry.Open())
    try { [xml]$nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
} finally {
    $zip.Dispose()
}

$version = [string]$nuspec.package.metadata.version
$commit = [string]$nuspec.package.metadata.repository.commit

if ($ExpectedVersion -and $version -ne $ExpectedVersion) {
    throw "Refusing simulated transport: package version $version does not match the authorized $ExpectedVersion."
}
if ($ExpectedSourceCommit -and $commit -ne $ExpectedSourceCommit) {
    throw "Refusing simulated transport: package source revision $commit does not match the authorized $ExpectedSourceCommit."
}

$target = Join-Path $SinkDirectory ([IO.Path]::GetFileName($PackagePath))
Copy-Item -LiteralPath $PackagePath -Destination $target -Force
$transportedHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $target).Hash.ToLowerInvariant()
if ($transportedHash -ne $hash) { throw 'Simulated transport altered the package bytes.' }

$receipt = [ordered]@{
    transport = 'simulated'
    contactedNuGetOrg = $false
    credentialsUsed = $false
    oidcTokenRequested = $false
    packageFileName = [IO.Path]::GetFileName($PackagePath)
    packageSha256 = $hash
    packageSize = $size
    packageVersion = $version
    sourceCommit = $commit
    transportedSha256 = $transportedHash
    sinkDirectory = (Resolve-Path -LiteralPath $SinkDirectory).Path
    transportedAtUtc = [DateTime]::UtcNow.ToString('o')
}
if ($ReceiptPath) {
    $dir = Split-Path -Parent $ReceiptPath
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $receipt | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $ReceiptPath -Encoding utf8
}
$receipt | ConvertTo-Json -Depth 4 | Write-Host
Write-Host 'SIMULATED TRANSPORT COMPLETE (no production transport performed).'
exit 0
