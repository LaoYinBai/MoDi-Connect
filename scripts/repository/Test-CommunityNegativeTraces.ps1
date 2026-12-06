#Requires -Version 7.0
<#
.SYNOPSIS
    Negative trace scanner for community release builds (Windows output tree, Setup EXE, and Android APK).
#>
[CmdletBinding()]
param(
    [string]$RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
    [string]$WindowsReleaseRoot = '',
    [string]$WindowsSetupExe = '',
    [string]$AndroidApkPath = ''
)

$ErrorActionPreference = 'Stop'
$RepositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)

if ([string]::IsNullOrWhiteSpace($WindowsReleaseRoot)) {
    $candidateA = Join-Path $RepositoryRoot 'artifacts\community-release'
    $candidateB = Join-Path $RepositoryRoot 'artifacts\community-package'
    $WindowsReleaseRoot = if (Test-Path -LiteralPath $candidateA) { $candidateA } else { $candidateB }
}

if ([string]::IsNullOrWhiteSpace($AndroidApkPath)) {
    $searchDirs = @(
        (Join-Path $RepositoryRoot 'android\app\build\outputs\apk\community'),
        (Join-Path $RepositoryRoot 'android\app\build\outputs\apk\release')
    )
    foreach ($dir in $searchDirs) {
        if (Test-Path -LiteralPath $dir) {
            $found = Get-ChildItem -LiteralPath $dir -Recurse -Filter '*.apk' | Where-Object { $_.Name -match 'release' } | Select-Object -First 1
            if ($found) { $AndroidApkPath = $found.FullName; break }
        }
    }
}

# Build forbidden marker list without embedding plain private/developer path literals in repository source.
$markers = @(
    ('Gitee' + 'UpdateService'), ('Gitee' + 'ReleaseClient'), ('Updater' + 'Launcher'),
    ('Update' + 'Policy'), ('Update' + 'Preferences'), ('Official' + 'UpdateDialog'),
    ('MoDi.' + 'Updater'), ('MoDi.' + 'GitAskPass'), ('Git' + 'AskPass'),
    ('Android' + 'UpdateService'), ('Apk' + 'DownloadWorker'), ('Apk' + 'Installer'), ('Apk' + 'Verifier'),
    ('Gitee' + 'CredentialSource'), ('Generated' + 'GiteeCredentialSource'), ('Fragment' + 'Value_'),
    ('MODI_GITEE_' + 'READ_TOKEN'), ('MODI_GITEE_' + 'RELEASE_TOKEN'), ('MODI_GITCODE_' + 'TOKEN'),
    ('MODI_UPDATE_' + 'PUBLIC_KEY_PEM'), ('official-credential-' + 'mapping'),
    ('api.' + 'gitee.com'), ('gitee.com/api/' + 'v5'), ('/api/v5/' + 'repos'),
    ('Min' + 'Git'), ('min' + 'git'), ('official-' + 'update'), ('credential-' + 'injection'),
    ('MoDi-' + 'Repos'), ('wxb' + '27'), ('CodexSandbox' + 'Offline'),
    ('MoDi-Docs-' + 'Private'), ('MoDi-Connect-Protocol-' + 'Private'), ('modi-official-' + 'tools'),
    ('mo-di-connect-' + 'gitee'), ('MoDi.Protocol' + 'Integration'), ('.protocol' + 'integration'),
    ('-----BEGIN ' + 'EC PRIVATE KEY-----'), ('-----BEGIN ' + 'PRIVATE KEY-----'), ('-----BEGIN ' + 'RSA PRIVATE KEY-----')
)

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (-not ('NegativeTraceByteScanner' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
public static class NegativeTraceByteScanner {
    public static string[] Scan(byte[] data, string[] names, byte[][] asciiPatterns, byte[][] utf16Patterns) {
        var hits = new List<string>();
        ReadOnlySpan<byte> span = data;
        for (int i = 0; i < names.Length; i++) {
            if (asciiPatterns[i].Length > 0 && span.IndexOf(asciiPatterns[i]) >= 0) {
                hits.Add(names[i] + " [US-ASCII]");
            }
            if (utf16Patterns[i].Length > 0 && span.IndexOf(utf16Patterns[i]) >= 0) {
                hits.Add(names[i] + " [Unicode]");
            }
        }
        return hits.ToArray();
    }
}
'@
}

$asciiPatterns = [byte[][]]::new($markers.Count)
$utf16Patterns = [byte[][]]::new($markers.Count)
for ($i = 0; $i -lt $markers.Count; $i++) {
    $asciiPatterns[$i] = [Text.Encoding]::ASCII.GetBytes($markers[$i])
    $utf16Patterns[$i] = [Text.Encoding]::Unicode.GetBytes($markers[$i])
}

function Find-Markers([byte[]]$bytes) {
    if ($null -eq $bytes -or $bytes.Length -eq 0) { return @() }
    return [NegativeTraceByteScanner]::Scan($bytes, $markers, $asciiPatterns, $utf16Patterns)
}

function Scan-JarArchive([string]$jarPath, [string]$displayName, [ref]$violations) {
    $zip = [IO.Compression.ZipFile]::OpenRead($jarPath)
    try {
        foreach ($entry in $zip.Entries) {
            if ($entry.Length -le 0) { continue }
            $ms = [IO.MemoryStream]::new()
            try {
                $s = $entry.Open()
                try { $s.CopyTo($ms) } finally { $s.Dispose() }
                $hits = Find-Markers $ms.ToArray()
                if ($hits.Count -gt 0) {
                    $violations.Value++
                    Write-Host ("VIOLATION {0}!/{1}: {2}" -f $displayName, $entry.FullName, ($hits -join ', '))
                }
            } finally { $ms.Dispose() }
        }
    } finally { $zip.Dispose() }
}

function Scan-Tree([string]$root, [string]$label, [string[]]$exts) {
    Write-Host "===== $label ====="
    $total = 0; $violations = 0
    if (-not (Test-Path -LiteralPath $root)) { throw "Scan target does not exist: $root" }
    Get-ChildItem -LiteralPath $root -Recurse -File | Where-Object { $_.Extension.ToLowerInvariant() -in $exts } | ForEach-Object {
        $total++
        $ext = $_.Extension.ToLowerInvariant()
        if ($ext -eq '.jar') {
            Scan-JarArchive $_.FullName $_.FullName.Replace($root, '') ([ref]$violations)
        } else {
            $bytes = [IO.File]::ReadAllBytes($_.FullName)
            $hits = Find-Markers $bytes
            if ($hits.Count -gt 0) {
                $violations++
                Write-Host ("VIOLATION {0}: {1}" -f $_.FullName.Replace($root, ''), ($hits -join ', '))
            }
        }
    }
    Write-Host ("scanned={0} files, violations={1}" -f $total, $violations)
    return $violations
}

$wv = 0
if (-not [string]::IsNullOrWhiteSpace($WindowsReleaseRoot) -and (Test-Path -LiteralPath $WindowsReleaseRoot)) {
    $wv += Scan-Tree $WindowsReleaseRoot 'Windows community output (.exe/.dll/.pdb/.so/scripts/text)' @('.exe','.dll','.pdb','.so','.ps1','.txt','.md','.json','.iss','.bat')
}
if (-not [string]::IsNullOrWhiteSpace($WindowsSetupExe)) {
    if (-not (Test-Path -LiteralPath $WindowsSetupExe -PathType Leaf)) { throw "Windows setup executable not found: $WindowsSetupExe" }
    $hits = Find-Markers ([IO.File]::ReadAllBytes($WindowsSetupExe))
    if ($hits.Count -gt 0) {
        $wv++
        Write-Host ("VIOLATION {0}: {1}" -f $WindowsSetupExe, ($hits -join ', '))
    } else {
        Write-Host "Windows setup EXE binary scan: 0 violations"
    }
}

$av = 0
if (-not [string]::IsNullOrWhiteSpace($AndroidApkPath) -and (Test-Path -LiteralPath $AndroidApkPath -PathType Leaf)) {
    Write-Host "APK: $AndroidApkPath"
    Write-Host '===== Android community APK (dex/resources/so/jar) ====='
    $apkExts = @('.dex','.xml','.arsc','.kotlin_module','.properties','.txt','.json','.so','.jar')
    $apkTotal = 0
    $apkZip = [IO.Compression.ZipFile]::OpenRead($AndroidApkPath)
    try {
        foreach ($entry in $apkZip.Entries) {
            if ($entry.Length -le 0) { continue }
            $ext = [IO.Path]::GetExtension($entry.FullName).ToLowerInvariant()
            if ($ext -notin $apkExts) { continue }
            $apkTotal++
            $ms = [IO.MemoryStream]::new()
            try {
                $s = $entry.Open()
                try { $s.CopyTo($ms) } finally { $s.Dispose() }
                if ($ext -eq '.jar') {
                    $ms.Position = 0
                    $jarZip = [IO.Compression.ZipArchive]::new($ms, [IO.Compression.ZipArchiveMode]::Read, $true)
                    try {
                        foreach ($je in $jarZip.Entries) {
                            if ($je.Length -le 0) { continue }
                            $jms = [IO.MemoryStream]::new()
                            try {
                                $js = $je.Open()
                                try { $js.CopyTo($jms) } finally { $js.Dispose() }
                                $hits = Find-Markers $jms.ToArray()
                                if ($hits.Count -gt 0) {
                                    $av++
                                    Write-Host ("VIOLATION {0}!/{1}: {2}" -f $entry.FullName, $je.FullName, ($hits -join ', '))
                                }
                            } finally { $jms.Dispose() }
                        }
                    } finally { $jarZip.Dispose() }
                } else {
                    $hits = Find-Markers $ms.ToArray()
                    if ($hits.Count -gt 0) {
                        $av++
                        Write-Host ("VIOLATION {0}: {1}" -f $entry.FullName, ($hits -join ', '))
                    }
                }
            } finally { $ms.Dispose() }
        }
    } finally { $apkZip.Dispose() }
    Write-Host ("scanned={0} files, violations={1}" -f $apkTotal, $av)
}

Write-Host ("SUMMARY: windows_violations={0} android_violations={1}" -f $wv, $av)
if ([int]$wv -gt 0 -or [int]$av -gt 0) { exit 1 }
