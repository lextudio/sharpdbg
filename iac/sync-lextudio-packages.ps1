#!/usr/bin/env pwsh
#
# Downloads the lextudio packages this repository uses from GitHub Packages into lextudio-feed, a source of nuget.config.
# GitHub Packages asks for a credential even for a public package, so it is not a source itself: a restore would fail for
# everyone without one. The credential is GITHUB_TOKEN, or else the one of the GitHub CLI (gh auth refresh -s read:packages).
#
# Usage:
#   ./iac/sync-lextudio-packages.ps1
#
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$id = 'LeXtudio.Diagnostics.Runtime'
[xml]$project = Get-Content -LiteralPath (Join-Path $root 'src/SharpDbg.Application/SharpDbg.Application.csproj') -Raw
$version = $project.SelectSingleNode("//PackageReference[@Include='$id']").Version
if (-not $version) { throw "SharpDbg.Application.csproj does not reference $id." }

$destination = Join-Path $root "lextudio-feed/$id.$version.nupkg"
if (Test-Path -LiteralPath $destination) {
    Write-Host "Already present: $id $version"
    return
}

$token = $env:GITHUB_TOKEN
if (-not $token) { $token = & gh auth token --hostname github.com }
if (-not $token) { throw 'Set GITHUB_TOKEN, or sign in with gh auth login, to read GitHub Packages.' }
$credential = [pscredential]::new('x-access-token', (ConvertTo-SecureString $token -AsPlainText -Force))

$name = $id.ToLowerInvariant()
$partial = "$destination.partial"
try {
    Invoke-WebRequest "https://nuget.pkg.github.com/lextudio/download/$name/$version/$name.$version.nupkg" -Authentication Basic -Credential $credential -OutFile $partial -MaximumRetryCount 3 -RetryIntervalSec 2
    # An incomplete file is not a readable ZIP
    [IO.Compression.ZipFile]::OpenRead($partial).Dispose()
    Move-Item -LiteralPath $partial -Destination $destination
} finally {
    Remove-Item -LiteralPath $partial -Force -ErrorAction SilentlyContinue
}
Write-Host "Downloaded: $id $version"
