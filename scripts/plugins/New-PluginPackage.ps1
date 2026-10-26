[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ManifestPath,
    [Parameter(Mandatory)][string]$PayloadDirectory,
    [Parameter(Mandatory)][string]$OutputPath
)
$ErrorActionPreference = 'Stop'
# Offline packaging only. Never evaluates package scripts or downloads/installs dependencies.
$root = Get-Item -LiteralPath $PayloadDirectory
if (-not $root.PSIsContainer -or ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Plain payload directory required' }
$manifestFile = Get-Item -LiteralPath $ManifestPath
if ($manifestFile.Length -gt 262144) { throw 'Manifest exceeds budget' }
$manifest = Get-Content -LiteralPath $manifestFile.FullName -Raw | ConvertFrom-Json
if ($manifest.schemaVersion -ne 1 -or $manifest.platform -notin @('windows-managed','android-dex')) { throw 'Unsupported manifest' }
$allowed = if ($manifest.platform -eq 'windows-managed') { @('.dll','.json') } else { @('.jar','.json') }
$claims = @($manifest.files)
if ($claims.Count -lt 1 -or $claims.Count -gt 128) { throw 'Declare 1..128 payload files' }
$names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$payloads = [ordered]@{}
$total = 0L
foreach ($claim in $claims) {
    $name = [string]$claim.path
    # This starter packer intentionally supports flat inventories. Runtime admission also validates paths.
    if ($name -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z' -or $name.Contains('..') -or
        $name -in @('plugin.json','MoDi.App.Contracts.dll') -or -not $names.Add($name) -or
        [IO.Path]::GetExtension($name).ToLowerInvariant() -notin $allowed) { throw 'Invalid or duplicate payload path/type' }
    $file = Get-Item -LiteralPath (Join-Path $root.FullName $name)
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -gt 33554432) { throw 'Unsafe payload or size limit' }
    # Capture once: hashes and ZIP must describe the same bytes, even if a build changes the source later.
    $bytes = [IO.File]::ReadAllBytes($file.FullName)
    if ($bytes.LongLength -gt 33554432) { throw 'Captured file exceeds budget' }
    $total += $bytes.LongLength
    if ($total -gt 134217728) { throw 'Package exceeds budget' }
    $claim | Add-Member -Force NoteProperty size $bytes.LongLength
    $claim | Add-Member -Force NoteProperty sha256 ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)))
    $payloads[$name] = $bytes
}
$target = [IO.Path]::GetFullPath($OutputPath)
if ([IO.File]::Exists($target) -or [IO.Directory]::Exists($target)) { throw 'Output exists; never overwrite an immutable package' }
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
$temporary = $target + '.partial-' + [Guid]::NewGuid().ToString('N')
try {
    $stream = [IO.File]::Open($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            $entries = [ordered]@{ 'plugin.json' = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Depth 32)) }
            foreach ($name in @($payloads.Keys | Sort-Object -CaseSensitive)) { $entries[$name] = $payloads[$name] }
            foreach ($name in $entries.Keys) {
                $entry = $archive.CreateEntry($name)
                $entry.LastWriteTime = [DateTimeOffset]::new(1980,1,1,0,0,0,[TimeSpan]::Zero)
                $destination = $entry.Open()
                try { $destination.Write($entries[$name], 0, $entries[$name].Length) } finally { $destination.Dispose() }
            }
        } finally { $archive.Dispose() }
        $stream.Flush($true)
    } finally { $stream.Dispose() }
    [IO.File]::Move($temporary, $target)
} finally {
    # Exact file created by this invocation only; no directory cleanup or foreign files.
    if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
}
Get-FileHash -LiteralPath $target -Algorithm SHA256
