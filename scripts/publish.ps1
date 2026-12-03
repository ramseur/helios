# Builds the standard Helios release package: a self-contained folder (nothing to install) plus a zip and checksums.
# Usage:  pwsh scripts/publish.ps1 [-Runtime win-x64] [-Configuration Release]
# Output: release/ (recreated each run) with the zip, its checksum, RELEASE-NOTES.txt and START-HERE.txt (the unzipped folder is built in artifacts/stage).
param(
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release"
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content (Join-Path $repo "Directory.Build.props"))).Project.PropertyGroup.Version
$name = "helios-$version-$Runtime"
$releaseDir = Join-Path $repo "release"
$out = Join-Path $repo "artifacts/stage/$name" # the folder that gets zipped; only the zip and notes go in release/
if (Test-Path $releaseDir) { Remove-Item $releaseDir -Recurse -Force }
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $releaseDir | Out-Null

dotnet publish (Join-Path $repo "src/Helios.Host/Helios.Host.csproj") -c $Configuration -r $Runtime --self-contained true -o $out
if ($LASTEXITCODE -ne 0) { throw "publish failed" }

# The .NET runtime in this package is MIT-licensed and carries third-party notices of its own (zlib, Brotli and others). A self-contained
# publish does not copy them, so copy them from the runtime packs this build used, into licenses/dotnet. Fail rather than ship without them.
$runtimeConfig = Get-Content (Join-Path $out "Helios.Host.runtimeconfig.json") -Raw | ConvertFrom-Json
$noticeDir = Join-Path $out "licenses/dotnet"
New-Item -ItemType Directory -Force $noticeDir | Out-Null
$packs = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME ".nuget/packages" }
foreach ($framework in $runtimeConfig.runtimeOptions.includedFrameworks) {
    $pack = Join-Path $packs ("{0}.runtime.{1}/{2}" -f $framework.name.ToLowerInvariant(), $Runtime, $framework.version)
    $found = Get-ChildItem $pack -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^(LICENSE|THIRD-PARTY-NOTICES)' }
    if (-not $found) { throw "No license or third-party notices were found for $($framework.name) $($framework.version) in $pack." }
    foreach ($file in $found) { Copy-Item $file.FullName (Join-Path $noticeDir ("{0}-{1}" -f $framework.name, $file.Name)) }
}

# A friendlier program name than the project name.
$ext = if ($Runtime.StartsWith("win")) { ".exe" } else { "" }
Move-Item (Join-Path $out "Helios.Host$ext") (Join-Path $out "Helios$ext")
Copy-Item (Join-Path $repo "packaging/README.txt") (Join-Path $out "README.txt")
Get-ChildItem $out -Include *.pdb -Recurse | Remove-Item -Force
Remove-Item (Join-Path $out "appsettings.Development.json") -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $out "web.config") -Force -ErrorAction SilentlyContinue # for IIS; Helios runs on its own

# What changed and where to start, inside the folder and beside it.
Copy-Item (Join-Path $repo "packaging/START-HERE.txt") (Join-Path $out "START-HERE.txt")
$changelog = Get-Content (Join-Path $repo "CHANGELOG.md") -Raw
# The notes are this version's own section of the changelog; if it has none yet, whatever is under Unreleased.
$versionPattern = '(?s)## \[' + [regex]::Escape($version) + '\][^\r\n]*\r?\n(.*?)(?:\r?\n## \[|\z)'
$unreleased = if ($changelog -match $versionPattern) { $Matches[1].Trim() } elseif ($changelog -match '(?s)## \[Unreleased\]\s*(.*?)\r?\n## \[') { $Matches[1].Trim() } else { "" }
@("Helios $version - release notes", "", "Version 1.0.0 is the first public release.", "",
  "Known limits: apps run in your browser as WebAssembly (nothing is streamed); HTTPS is built in but has not yet been proven on a real second device or against Let's Encrypt itself, so keep Helios on a network you trust; Windows x64 is the only platform it has been run on; adding a provider from a GitHub project or a link, several apps at once, and saves on the host are not built yet.", "",
  "What is in this version", "-----------------------", $unreleased) -join "`n" | Set-Content (Join-Path $out "RELEASE-NOTES.txt") -Encoding utf8

# Which code this package was built from, so a zip can always be matched to a commit.
$commit = (git -C $repo rev-parse --short HEAD 2>$null)
$dirty = if (git -C $repo status --porcelain 2>$null) { " (plus uncommitted changes)" } else { "" }
"Helios $version, built $((Get-Date).ToString('yyyy-MM-dd HH:mm')) from commit $commit$dirty" | Set-Content (Join-Path $out "BUILD.txt") -Encoding ascii

# Checksums for every file, so a copy can be checked.
Push-Location $out
$lines = Get-ChildItem -Recurse -File | Where-Object { $_.Name -ne "SHA256SUMS" } | ForEach-Object {
    $rel = (Resolve-Path -Relative $_.FullName).TrimStart(".", "\", "/").Replace("\", "/")
    "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $rel"
}
# Plain LF line endings so sha256sum -c works on any system.
[System.IO.File]::WriteAllText((Join-Path $out "SHA256SUMS"), (($lines -join "`n") + "`n"), [System.Text.Encoding]::ASCII)
Pop-Location

$zip = Join-Path $releaseDir "$name.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
# ZipFile writes forward-slash paths; Compress-Archive in Windows PowerShell 5.1 writes backslashes, which other tools mishandle.
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($out, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $true)
[System.IO.File]::WriteAllText((Join-Path $releaseDir "$name.zip.sha256"), ("{0}  {1}`n" -f (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant(), "$name.zip"), [System.Text.Encoding]::ASCII)
Copy-Item (Join-Path $out "START-HERE.txt"), (Join-Path $out "RELEASE-NOTES.txt") $releaseDir
Write-Host "Built $zip ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB)"
