<#
.SYNOPSIS
    Creates package-referenced copies of the repository's existing test projects.

.DESCRIPTION
    The repository's test projects reference the library through a ProjectReference. To qualify
    the exact publication package rather than the in-tree project, this script copies the test
    sources verbatim and replaces the ProjectReference with a PackageReference resolved from an
    isolated local feed.

    The script never edits the original test sources. It reports a SHA-256 manifest of every
    copied source file so the qualification evidence can prove that the executed test code is
    byte-identical to the repository's accepted test code and that no test was modified,
    disabled or quarantined.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$RepositoryRoot,
    [Parameter(Mandatory = $true)][string]$DestinationRoot,
    [Parameter(Mandatory = $true)][string]$PackageVersion,
    [string]$ProjectFilter = 'BoltSharp.Tests|BoltSharp.DriverInteropTests|BoltSharp.DriverIntegrationTests|BoltSharp.IntegrationTests',
    [string]$ManifestPath = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Resolve both roots to absolute paths. The relative-path computation below
# ($file.FullName.Substring($sourceDir.Length + 1)) is only correct when $sourceDir is
# absolute; the workflows invoke this script with -RepositoryRoot ., so a relative root
# must be resolved first or every copied file lands at a wrong relative path.
$RepositoryRoot = (Resolve-Path -LiteralPath $RepositoryRoot).ProviderPath
if (-not [IO.Path]::IsPathRooted($DestinationRoot)) {
    $DestinationRoot = [IO.Path]::GetFullPath((Join-Path (Get-Location).Path $DestinationRoot))
}

$projects = @($ProjectFilter -split '\|' | Where-Object { $_ })
$copied = New-Object System.Collections.ArrayList
$rewritten = New-Object System.Collections.ArrayList

# The copied test projects take their TargetFramework (and the shared compiler settings) from
# the repository-root Directory.Build.props. The harness lives outside the repository, so
# without this copy MSBuild finds no Directory.Build.props above the copied projects and the
# build fails with NETSDK1241 (TargetFramework is empty). Copy it verbatim to the harness root
# and record it in the manifest like any other copied file.
$buildProps = Join-Path $RepositoryRoot 'Directory.Build.props'
if (-not (Test-Path -LiteralPath $buildProps)) { throw "Directory.Build.props not found: $buildProps" }
New-Item -ItemType Directory -Force -Path $DestinationRoot | Out-Null
$buildPropsTarget = Join-Path $DestinationRoot 'Directory.Build.props'
Copy-Item -LiteralPath $buildProps -Destination $buildPropsTarget -Force
[void]$copied.Add([ordered]@{
    project = '(root)'
    relativePath = 'Directory.Build.props'
    sourceSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $buildProps).Hash.ToLowerInvariant()
    copySha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $buildPropsTarget).Hash.ToLowerInvariant()
})

foreach ($name in $projects) {
    $sourceDir = Join-Path $RepositoryRoot "tests\$name"
    if (-not (Test-Path -LiteralPath $sourceDir)) { throw "Test project not found: $sourceDir" }
    $destDir = Join-Path $DestinationRoot $name
    if (Test-Path -LiteralPath $destDir) { Remove-Item -Recurse -Force -LiteralPath $destDir }
    New-Item -ItemType Directory -Force -Path $destDir | Out-Null

    $files = @(Get-ChildItem -LiteralPath $sourceDir -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' -and $_.Extension -in @('.cs', '.csproj') })
    foreach ($file in $files) {
        $rel = $file.FullName.Substring($sourceDir.Length + 1)
        $target = Join-Path $destDir $rel
        $targetDir = Split-Path -Parent $target
        if (-not (Test-Path -LiteralPath $targetDir)) { New-Item -ItemType Directory -Force -Path $targetDir | Out-Null }
        Copy-Item -LiteralPath $file.FullName -Destination $target -Force
        [void]$copied.Add([ordered]@{
            project = $name
            relativePath = $rel.Replace('\', '/')
            sourceSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash.ToLowerInvariant()
            copySha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $target).Hash.ToLowerInvariant()
        })
    }

    $csproj = Join-Path $destDir "$name.csproj"
    $text = Get-Content -LiteralPath $csproj -Raw
    $pattern = '(?s)<ItemGroup>\s*<ProjectReference Include="\.\.\\\.\.\\src\\BoltSharp\\BoltSharp\.csproj" />\s*</ItemGroup>'
    $replacement = @"
<ItemGroup>
    <!--
      Publication delta qualification: package reference instead of project reference, so the
      exact accepted publication package is executed. The test sources are copied verbatim.
    -->
    <PackageReference Include="BoltSharp" Version="$PackageVersion" />
  </ItemGroup>
"@
    $newText = [regex]::Replace($text, $pattern, $replacement)
    if ($newText -eq $text) { throw "Could not rewrite the ProjectReference in $csproj" }
    Set-Content -LiteralPath $csproj -Value $newText -Encoding utf8 -NoNewline
    [void]$rewritten.Add([ordered]@{ project = $name; csproj = "$name.csproj"; reference = 'PackageReference'; packageVersion = $PackageVersion })
}

$manifest = [ordered]@{
    repositoryRoot = $RepositoryRoot
    destinationRoot = $DestinationRoot
    packageVersion = $PackageVersion
    copiedFileCount = $copied.Count
    copiedFiles = @($copied)
    rewrittenProjects = @($rewritten)
    allCopiesByteIdentical = (@($copied | Where-Object { $_.sourceSha256 -ne $_.copySha256 }).Count -eq 0)
}
if ($ManifestPath) {
    $dir = Split-Path -Parent $ManifestPath
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ManifestPath -Encoding utf8
}
$manifest | ConvertTo-Json -Depth 6 | Write-Host
if (-not $manifest.allCopiesByteIdentical) { throw 'A copied test file was not byte-identical to its source.' }
exit 0
