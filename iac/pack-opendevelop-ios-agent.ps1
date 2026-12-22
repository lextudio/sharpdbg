#!/usr/bin/env pwsh
#
# Packs the debug agent OpenDevelop puts into iOS apps on physical devices as LeXtudio.SharpDbg.IosAgent.
# NativeAOT for iOS links with Xcode's tools, so this runs on macOS only. It needs no iOS workload.
#
# The package has the layout of LeXtudio.SharpDbg.AndroidAgent:
#   agent/libSharpDbg.IosAgent.dylib   the agent, unsigned (the app's build signs it), and the runtime's notices
#   spdx/assets/ios-arm64/...          the restore graph, for OpenDevelop's SPDX collector
#   spdx/packages/<id>/<version>/...   the nuspec and license of each package in it
#
# Usage:
#   ./iac/pack-opendevelop-ios-agent.ps1 -Version 1.0.0-lextudio.local
#
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$DotNet = 'dotnet',
    # Defaults to artifacts/packages, the folder the publishing workflow uploads.
    [string]$OutputDirectory = ''
)

$ErrorActionPreference = 'Stop'
if (-not $IsMacOS) { throw 'The iOS debug agent can only be built on macOS with Xcode.' }

$root = Split-Path -Parent $PSScriptRoot
$rid = 'ios-arm64'
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'artifacts/packages' }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path

$scratch = Join-Path ([IO.Path]::GetTempPath()) ('sharpdbg-ios-agent-' + [guid]::NewGuid().ToString('N'))
try {
    $publish = Join-Path $scratch 'publish'
    $project = Join-Path $root 'src/SharpDbg.IosAgent/SharpDbg.IosAgent.csproj'
    & $DotNet publish $project -c Release -o $publish -tl:off
    if ($LASTEXITCODE -ne 0) { throw 'Publishing the iOS debug agent failed.' }
    $library = Join-Path $publish 'libSharpDbg.IosAgent.dylib'
    # LC_BUILD_VERSION platform 2 is iOS on a device; 7 would be the simulator
    $loadCommands = (& otool -l $library) -join "`n"
    if ($LASTEXITCODE -ne 0 -or (& lipo -archs $library).Trim() -ne 'arm64' -or $loadCommands -notmatch 'platform 2\b') {
        throw "The published library is not for arm64 iOS devices: $library"
    }

    $agentStage = Join-Path $scratch 'stage/agent'
    $spdxStage = Join-Path $scratch 'stage/spdx'
    $assetsStage = Join-Path $spdxStage "assets/$rid"
    New-Item -ItemType Directory -Path $agentStage, $assetsStage -Force | Out-Null
    Copy-Item -LiteralPath $library -Destination $agentStage

    $assetsSource = (& $DotNet msbuild $project '-getProperty:ProjectAssetsFile').Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Could not find the restore graph of the iOS debug agent.' }
    Copy-Item -LiteralPath $assetsSource -Destination (Join-Path $assetsStage 'project.assets.json')
    $assets = Get-Content -LiteralPath $assetsSource -Raw | ConvertFrom-Json
    $packageRoot = @($assets.packageFolders.PSObject.Properties.Name)[0]

    # The runtime linked into the agent is a downloaded pack, which the restore graph lists apart from its libraries
    $runtimeId = "Microsoft.NETCore.App.Runtime.NativeAOT.$rid"
    $download = @($assets.project.frameworks.PSObject.Properties.Value.downloadDependencies | Where-Object name -eq $runtimeId)[0]
    if (-not $download -or $download.version -notmatch '^\[([^,\]]+)') { throw "The restore graph does not name $runtimeId." }
    $runtimeVersion = $Matches[1]
    $runtimeAssets = Join-Path $assetsStage 'runtime-dotnet'
    New-Item -ItemType Directory -Path $runtimeAssets -Force | Out-Null
    @{ targets = @{ native = @{ "$runtimeId/$runtimeVersion" = @{ type = 'package' } } } } | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath (Join-Path $runtimeAssets 'project.assets.json') -Encoding utf8

    $runtimeDirectory = Join-Path $packageRoot "$($runtimeId.ToLowerInvariant())/$($runtimeVersion.ToLowerInvariant())"
    $notices = Join-Path $agentStage 'licenses/dotnet'
    New-Item -ItemType Directory -Path $notices -Force | Out-Null
    foreach ($notice in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') {
        Copy-Item -LiteralPath (Join-Path $runtimeDirectory $notice) -Destination $notices
    }

    $packages = @($assets.libraries.PSObject.Properties | Where-Object { $_.Value.type -eq 'package' } | ForEach-Object Name) + "$runtimeId/$runtimeVersion"
    foreach ($package in $packages) {
        $id, $packageVersion = $package -split '/', 2
        $directory = Join-Path $packageRoot "$($id.ToLowerInvariant())/$($packageVersion.ToLowerInvariant())"
        $nuspec = Get-ChildItem -LiteralPath $directory -Filter '*.nuspec' -File | Select-Object -First 1
        if (-not $nuspec) { throw "Missing NuGet metadata for $package." }
        $destination = Join-Path $spdxStage "packages/$($id.ToLowerInvariant())/$($packageVersion.ToLowerInvariant())"
        New-Item -ItemType Directory -Path $destination -Force | Out-Null
        # NuGet's pack task drops every .nuspec file, so OpenDevelop's collector looks for <id>.nuspec.xml
        Copy-Item -LiteralPath $nuspec.FullName -Destination (Join-Path $destination "$id.nuspec.xml")
        [xml]$metadata = Get-Content -LiteralPath $nuspec.FullName -Raw
        $license = $metadata.SelectSingleNode("//*[local-name()='license']")
        $licenseFile = if ($license -and $license.type -eq 'file') { $license.InnerText.Trim() } elseif ($id -eq $runtimeId) { 'LICENSE.TXT' } else { $null }
        if ($licenseFile) {
            $target = Join-Path $destination $licenseFile
            New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
            Copy-Item -LiteralPath (Join-Path $directory $licenseFile) -Destination $target
        }
    }

    # A project that only packs the staged tree
    $packProject = Join-Path $scratch 'pack.csproj'
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <IncludeBuildOutput>false</IncludeBuildOutput>
    <SuppressDependenciesWhenPacking>true</SuppressDependenciesWhenPacking>
    <EnableDefaultItems>false</EnableDefaultItems>
    <NoWarn>`$(NoWarn);NU5128</NoWarn>
    <PackageId>LeXtudio.SharpDbg.IosAgent</PackageId>
    <Version>$Version</Version>
    <Authors>lextudio</Authors>
    <Description>The SharpDbg NativeAOT debug agent for iOS and iPadOS devices (arm64), with the license and SBOM metadata OpenDevelop needs to redistribute it.</Description>
    <PackageLicenseFile>LICENSE.txt</PackageLicenseFile>
    <PackageReadmeFile>README.md</PackageReadmeFile>
    <RepositoryUrl>https://github.com/lextudio/sharpdbg</RepositoryUrl>
    <PackageProjectUrl>https://github.com/lextudio/sharpdbg</PackageProjectUrl>
  </PropertyGroup>
  <ItemGroup>
    <None Include="$agentStage/**" Pack="true" PackagePath="agent" />
    <None Include="$spdxStage/**" Pack="true" PackagePath="spdx" />
    <None Include="$(Join-Path $root 'LICENSE.txt')" Pack="true" PackagePath="" />
    <None Include="$(Join-Path $root 'README.md')" Pack="true" PackagePath="" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $packProject -Encoding utf8
    & $DotNet pack $packProject -c Release -o $OutputDirectory -tl:off
    if ($LASTEXITCODE -ne 0) { throw 'Packing LeXtudio.SharpDbg.IosAgent failed.' }
    Write-Host "Packed $(Join-Path $OutputDirectory "LeXtudio.SharpDbg.IosAgent.$Version.nupkg")"
} finally {
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue }
}
