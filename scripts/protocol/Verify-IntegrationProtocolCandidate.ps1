#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CandidateRoot,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ManifestSha256,
    [switch]$VerifyJvmTestHost
)

$ErrorActionPreference = 'Stop'
$bundle = Join-Path $CandidateRoot 'candidate'
$manifestPath = Join-Path $bundle 'manifest.json'
if ((Get-FileHash -LiteralPath $manifestPath).Hash -ne $ManifestSha256) {
    throw 'Protocol integration manifest differs from the approved digest.'
}
$manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
if ($manifest.artifactVersion -cne '0.2.0-alpha.1' -or $manifest.sourceCommit -cnotmatch '^[0-9a-f]{40}$' -or
    $manifest.sourceTreeDirty -ne $false -or $manifest.apiVersion -ne 1 -or $manifest.abiVersion -ne 1 -or
    $manifest.wireAvailable -ne $false -or $manifest.releaseApproved -ne $false) {
    throw 'Unexpected local protocol integration manifest identity.'
}

$entries = @{}
foreach ($entry in $manifest.files) {
    $name = [string]$entry.file
    if ($name -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]*$' -or $entries.ContainsKey($name)) {
        throw 'Invalid or duplicate protocol integration artifact filename.'
    }
    $path = Join-Path $bundle $name
    if ((Get-Item -LiteralPath $path).Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $path).Hash -ne $entry.sha256) {
        throw "Incorrect protocol integration artifact: $name."
    }
    $entries.Add($name, $entry)
}
$vector = Join-Path $CandidateRoot 'lifecycle.json'
if ((Get-FileHash -LiteralPath $vector).Hash -ne $entries['lifecycle.json'].sha256) {
    throw 'Local lifecycle vector differs from its approved digest.'
}

if ($VerifyJvmTestHost) {
    foreach ($name in 'modi_protocol.dll', 'modi_protocol_jni.dll') {
        $entry = $entries[$name]
        $path = Join-Path $CandidateRoot "jvm/$name"
        if (!$entry -or (Get-Item -LiteralPath $path).Length -ne $entry.bytes -or
            (Get-FileHash -LiteralPath $path).Hash -ne $entry.sha256) {
            throw "Local JVM test host library differs from the approved artifact: $name."
        }
    }
}

$package = Join-Path $bundle "MoDi.Protocol.$($manifest.artifactVersion).nupkg"
$archive = [IO.Compression.ZipFile]::OpenRead($package)
try {
    foreach ($relative in 'lib/net10.0/MoDi.Protocol.dll', 'runtimes/win-x64/native/modi_protocol.dll') {
        $member = $archive.Entries | Where-Object FullName -CEQ $relative
        if (@($member).Count -ne 1) { throw "Incorrect NuGet entries for $relative." }
        $stream = $member.Open()
        try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
        finally { $stream.Dispose() }
        if ($relative.EndsWith('/modi_protocol.dll') -and $hash -ne $entries['modi_protocol.dll'].sha256) {
            throw 'NuGet native library differs from the standalone artifact.'
        }
        $extracted = Join-Path $CandidateRoot "nuget-extracted/$relative"
        if ((Get-FileHash -LiteralPath $extracted).Hash -ne $hash) {
            throw "Local extracted entry differs from the approved NuGet package: $relative."
        }
    }
} finally { $archive.Dispose() }

Write-Output "Protocol integration candidate verified: $($manifest.artifactVersion), $($manifest.sourceCommit)"
