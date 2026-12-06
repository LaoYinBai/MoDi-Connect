#Requires -Version 7.0
<#
.SYNOPSIS
    Builds a self-contained Windows x64 community distribution directory from the public source repository.
.DESCRIPTION
    Standalone community-edition packager that does not depend on any private repositories.
    Stages MoDi.Desktop, verified MoDi.Protocol 0.1.1 legal notices, root LICENSE and THIRD-PARTY-NOTICES.md,
    optional application-private USB ADB runtime, and emits release-manifest.json with SHA-256 digests.
#>
[CmdletBinding()]
param(
    [string]$RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutputRoot = (Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path 'artifacts\community-package'),
    [string]$AdbRuntimeRoot = ''
)

$ErrorActionPreference = 'Stop'
$RepositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)

$versionInfo = & (Join-Path $RepositoryRoot 'scripts\version.ps1') show -RepositoryRoot $RepositoryRoot -Json | ConvertFrom-Json
$productVersion = [string]$versionInfo.version
$buildNumber = [long]$versionInfo.build

Write-Host "== 1. Verify pinned protocol binaries ==" -ForegroundColor Cyan
& (Join-Path $RepositoryRoot 'scripts\protocol\Verify-ProtocolArtifacts.ps1') -RepositoryRoot $RepositoryRoot
if ($LASTEXITCODE -ne 0) { throw 'Verify-ProtocolArtifacts.ps1 failed.' }

Write-Host "== 2. Publish MoDi.Desktop (Community, self-contained) ==" -ForegroundColor Cyan
$projectPath = Join-Path $RepositoryRoot 'windows\MoDi.Desktop\MoDi.Desktop.csproj'
$publishDir = Join-Path $RepositoryRoot "artifacts\publish-community\$productVersion-build$buildNumber\$Runtime"
if (Test-Path -LiteralPath $publishDir) { Remove-Item -LiteralPath $publishDir -Recurse -Force }
& dotnet publish $projectPath -c $Configuration -r $Runtime --self-contained true -o $publishDir --nologo -p:DebugSymbols=false -p:DebugType=None
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

if (Test-Path -LiteralPath $OutputRoot) { Remove-Item -LiteralPath $OutputRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $OutputRoot | Out-Null
Copy-Item -Path (Join-Path $publishDir '*') -Destination $OutputRoot -Recurse -Force
Get-ChildItem -LiteralPath $OutputRoot -Recurse -File -Filter '*.pdb' | Remove-Item -Force

$legalDir = Join-Path $OutputRoot 'Licenses\MoDi.Protocol'
New-Item -ItemType Directory -Force -Path $legalDir | Out-Null
foreach ($name in @(
    'BINARY-REDISTRIBUTION-GRANT.txt',
    'LICENSE-PROTOCOL-BINARY.txt',
    'MODI-PROTOCOL-BINARY-LINKING-EXCEPTION-1.0.txt',
    'THIRD-PARTY-NOTICES.md',
    'protocol-artifacts.v1.json'
)) {
    Copy-Item -LiteralPath (Join-Path $RepositoryRoot "third_party\modi-protocol\$name") -Destination (Join-Path $legalDir $name) -Force
}
Copy-Item -LiteralPath (Join-Path $RepositoryRoot 'LICENSE') -Destination (Join-Path $OutputRoot 'LICENSE.txt') -Force
Copy-Item -LiteralPath (Join-Path $RepositoryRoot 'THIRD-PARTY-NOTICES.md') -Destination (Join-Path $OutputRoot 'THIRD-PARTY-NOTICES.md') -Force

if (-not [string]::IsNullOrWhiteSpace($AdbRuntimeRoot)) {
    $adbSource = [IO.Path]::GetFullPath($AdbRuntimeRoot)
    $adbTarget = Join-Path $OutputRoot 'tools\adb'
    New-Item -ItemType Directory -Force -Path $adbTarget | Out-Null
    foreach ($required in @('adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll')) {
        $candidate = Join-Path $adbSource $required
        if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            throw "Missing required ADB runtime file in ${adbSource}: $required"
        }
        Copy-Item -LiteralPath $candidate -Destination (Join-Path $adbTarget $required) -Force
    }
    $notice = Join-Path $adbSource 'NOTICE.txt'
    if (Test-Path -LiteralPath $notice -PathType Leaf) {
        Copy-Item -LiteralPath $notice -Destination (Join-Path $adbTarget 'NOTICE.txt') -Force
    }
}

$commitSha = (& git -C $RepositoryRoot rev-parse HEAD 2>$null | Select-Object -First 1)
if (-not $commitSha) { $commitSha = 'unknown' }
$fileHashes = @(Get-ChildItem -LiteralPath $OutputRoot -Recurse -File | Sort-Object FullName | ForEach-Object {
    [ordered]@{
        path = $_.FullName.Substring($OutputRoot.Length).TrimStart('\', '/').Replace('\', '/')
        size = $_.Length
        sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
})
$manifest = [ordered]@{
    schemaVersion = 1
    edition = 'community'
    version = $productVersion
    versionCode = $buildNumber
    commitSha = $commitSha.Trim().ToLowerInvariant()
    fileCount = $fileHashes.Count
    files = $fileHashes
}
$manifestJson = $manifest | ConvertTo-Json -Depth 5
[IO.File]::WriteAllText((Join-Path $OutputRoot 'release-manifest.json'), $manifestJson, [Text.UTF8Encoding]::new($false))
Write-Host "Community package staged cleanly: $OutputRoot (files=$($fileHashes.Count))"
