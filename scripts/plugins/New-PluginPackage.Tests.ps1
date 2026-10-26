$packer = Join-Path $PSScriptRoot 'New-PluginPackage.ps1'
function New-TestManifest($path, $file = 'sample.dll') {
    @{schemaVersion=1; platform='windows-managed'; files=@(@{path=$file})} |
        ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path -Encoding utf8
}
Describe 'Offline plugin packaging boundaries' {
    BeforeEach {
        $folder = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $folder | Out-Null
        [IO.File]::WriteAllBytes((Join-Path $folder 'sample.dll'), [byte[]](1,2,3,4))
        $manifest = Join-Path $folder 'template.json'
        New-TestManifest $manifest
    }
    It 'captures exact declared bytes and produces deterministic package hashes' {
        [IO.File]::WriteAllText((Join-Path $folder 'unrelated.exe'), 'never package this')
        $one = Join-Path $folder 'one.zip'; $two = Join-Path $folder 'two.zip'
        & $packer $manifest $folder $one | Out-Null
        & $packer $manifest $folder $two | Out-Null
        (Get-FileHash $one).Hash | Should Be (Get-FileHash $two).Hash
        $zip = [IO.Compression.ZipFile]::OpenRead($one)
        try {
            @($zip.Entries).Count | Should Be 2
            $reader = [IO.StreamReader]::new($zip.GetEntry('plugin.json').Open())
            try { $claim = ($reader.ReadToEnd() | ConvertFrom-Json).files[0] } finally { $reader.Dispose() }
            $claim.size | Should Be 4
            $claim.sha256 | Should Be (Get-FileHash (Join-Path $folder 'sample.dll')).Hash
        } finally { $zip.Dispose() }
    }
    It 'refuses traversal before writing an output' {
        New-TestManifest $manifest '../sample.dll'
        $failure = $null
        try { & $packer $manifest $folder (Join-Path $folder 'bad.zip') } catch { $failure = $_.Exception.Message }
        $failure | Should Be 'Invalid or duplicate payload path/type'
        Test-Path (Join-Path $folder 'bad.zip') | Should Be $false
    }
    It 'refuses SDK duplication and executable scripts' {
        foreach ($name in @('MoDi.App.Contracts.dll','run.ps1','run.exe')) {
            New-TestManifest $manifest $name
            $failure = $null
            try { & $packer $manifest $folder (Join-Path $folder 'bad.zip') } catch { $failure = $_.Exception.Message }
            $failure | Should Be 'Invalid or duplicate payload path/type'
        }
    }
    It 'never replaces an existing package' {
        $target = Join-Path $folder 'existing.zip'
        [IO.File]::WriteAllText($target, 'preserve')
        $failure = $null
        try { & $packer $manifest $folder $target } catch { $failure = $_.Exception.Message }
        $failure | Should Be 'Output exists; never overwrite an immutable package'
        [IO.File]::ReadAllText($target) | Should Be 'preserve'
    }
}
