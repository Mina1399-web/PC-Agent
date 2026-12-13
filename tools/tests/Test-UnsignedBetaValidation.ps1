#requires -Version 7.0
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$module = Join-Path $PSScriptRoot '../UnsignedBetaValidation.psm1'
Import-Module $module -Force
$passed = 0
$temp = Join-Path ([IO.Path]::GetTempPath()) ('HostAgent-UnsignedBetaValidation-' + [guid]::NewGuid().ToString('N'))
function Assert-Validation([bool]$Condition, [string]$Code) { if (-not $Condition) { throw ('unsigned_beta_validation_test:' + $Code) } }
function Assert-ValidationFailure([scriptblock]$Action, [string]$Expected) {
    try { & $Action | Out-Null } catch { if ($_.Exception.Message -ceq $Expected) { return }; throw }
    throw ('unsigned_beta_validation_test:expected_' + $Expected)
}
function Pass([string]$Name) { $script:passed++; Write-Output ('PASS ' + $Name) }
try {
    $null = [IO.Directory]::CreateDirectory($temp)
    $manifestPath = Join-Path $temp 'manifest.json'
    [IO.File]::WriteAllText($manifestPath, '{}', [Text.UTF8Encoding]::new($false))
    $manifestBytes = Read-UnsignedBetaManifestBytes -LiteralPath $manifestPath
    Assert-Validation ([Text.Encoding]::UTF8.GetString($manifestBytes) -ceq '{}') 'manifest_read_exact'
    Pass 'Reads a small manifest from a bounded stream'

    [IO.File]::WriteAllBytes($manifestPath, [byte[]]::new((4MB + 1)))
    Assert-ValidationFailure { Read-UnsignedBetaManifestBytes -LiteralPath $manifestPath } 'beta_manifest_size_limit'
    Pass 'Rejects oversized manifest before allocating its content buffer'

    [IO.File]::WriteAllBytes($manifestPath, [byte[]]::new(1))
    Assert-ValidationFailure { Read-UnsignedBetaManifestBytes -LiteralPath $manifestPath } 'beta_manifest_invalid'
    Pass 'Rejects a truncated manifest'

    $limits = Get-UnsignedBetaArchiveLimits
    Assert-ValidationFailure { Assert-UnsignedBetaArchiveSize -Length ($limits.MaximumArchiveBytes + 1) } 'beta_archive_size_limit'
    Pass 'Rejects an archive exceeding the combined payload and format-overhead limit'

    $tooManyEntriesPath = Join-Path $temp 'too-many-entries.zip'
    $eocd = [byte[]]::new(22)
    [byte[]]$eocdSignature = 0x50,0x4b,0x05,0x06
    [Array]::Copy($eocdSignature, 0, $eocd, 0, 4)
    [Array]::Copy([BitConverter]::GetBytes([uint16]12001), 0, $eocd, 8, 2)
    [Array]::Copy([BitConverter]::GetBytes([uint16]12001), 0, $eocd, 10, 2)
    [IO.File]::WriteAllBytes($tooManyEntriesPath, $eocd)
    Assert-ValidationFailure { Get-UnsignedBetaArchiveEntryCount -LiteralPath $tooManyEntriesPath } 'beta_archive_entry_count_limit'
    Pass 'Rejects an archive with too many entries before ZipArchive opens it'

    $validArchivePath = Join-Path $temp 'one-entry.zip'
    $validArchiveStream = [IO.File]::Open($validArchivePath, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $validArchive = [IO.Compression.ZipArchive]::new($validArchiveStream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try { $null = $validArchive.CreateEntry('payload.txt') } finally { $validArchive.Dispose() }
    } finally { $validArchiveStream.Dispose() }
    Assert-Validation ((Get-UnsignedBetaArchiveEntryCount -LiteralPath $validArchivePath) -eq 1) 'valid_archive_count'
    Pass 'Reads the entry count from a valid ZIP end-of-central-directory record'

    $longNameArchivePath = Join-Path $temp 'long-name.zip'
    $longNameArchiveStream = [IO.File]::Open($longNameArchivePath, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $longNameArchive = [IO.Compression.ZipArchive]::new($longNameArchiveStream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try { $null = $longNameArchive.CreateEntry(('a' * ($limits.MaximumPathLength + 1))) } finally { $longNameArchive.Dispose() }
    } finally { $longNameArchiveStream.Dispose() }
    Assert-ValidationFailure { Get-UnsignedBetaArchiveEntryCount -LiteralPath $longNameArchivePath } 'beta_archive_path_invalid'
    Pass 'Rejects an overlong ZIP filename during central-directory preflight'

    $expected = [string[]]@('manifest.json','docs/legal/dependencies.md','Desktop/HostAgent.Desktop.exe')
    $valid = Assert-UnsignedBetaArchiveEntry -Name 'docs/' -ExpectedPaths $expected
    Assert-Validation ($valid.IsDirectory -and $valid.Path -ceq 'docs') 'valid_directory'
    $validFile = Assert-UnsignedBetaArchiveEntry -Name 'Desktop/HostAgent.Desktop.exe' -ExpectedPaths $expected
    Assert-Validation (-not $validFile.IsDirectory -and $validFile.Path -ceq 'Desktop/HostAgent.Desktop.exe') 'valid_file'
    Pass 'Accepts canonical expected file and parent directory entries'

    foreach ($bad in @('../escape.txt','docs/../../escape.txt','/absolute.txt','C:/drive.txt','Desktop\bad.exe','docs//empty.txt','docs/./dependencies.md',"docs/`nname.md")) {
        Assert-ValidationFailure { Assert-UnsignedBetaArchiveEntry -Name $bad -ExpectedPaths $expected } 'beta_archive_path_invalid'
    }
    Pass 'Rejects traversal, absolute, drive-qualified, backslash, empty, dot and control paths'

    Assert-ValidationFailure { Assert-UnsignedBetaArchiveEntry -Name 'unlisted/' -ExpectedPaths $expected } 'beta_archive_directory_unexpected'
    Assert-ValidationFailure { Assert-UnsignedBetaArchiveEntry -Name 'docs/legal/other.md' -ExpectedPaths $expected } 'beta_archive_membership_invalid'
    Assert-ValidationFailure { Assert-UnsignedBetaManifestPath -Name ('a' * ($limits.MaximumPathLength + 1)) } 'beta_manifest_file_invalid'
    Pass 'Applies the same bounded path length to manifest entries as ZIP entries'
    Pass 'Rejects unexpected directories and files'

    $commit = 'a' * 40
    $inventoryPath = Join-Path $temp ('docs/legal/dependency-inventory-' + $commit.Substring(0,12) + '.json')
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($inventoryPath))
    [IO.File]::WriteAllText($inventoryPath, ('{"sourceCommit":"' + $commit + '"}'), [Text.UTF8Encoding]::new($false))
    $inventoryPaths = [string[]]@('docs/legal/dependencies.md',('docs/legal/dependency-inventory-' + $commit.Substring(0,12) + '.json'))
    $resolvedInventory = Assert-UnsignedBetaDependencyInventory -PackageRoot $temp -ManifestPaths $inventoryPaths -ExpectedSourceCommit $commit
    Assert-Validation ($resolvedInventory -ceq ('docs/legal/dependency-inventory-' + $commit.Substring(0,12) + '.json')) 'inventory_exact'
    Pass 'Accepts exactly one generated dependency inventory bound to the reviewed source'

    Assert-ValidationFailure { Assert-UnsignedBetaDependencyInventory -PackageRoot $temp -ManifestPaths ([string[]]@('docs/legal/dependencies.md','docs/legal/dependency-inventory.json')) -ExpectedSourceCommit $commit } 'beta_inventory_membership_invalid'
    Assert-ValidationFailure { Assert-UnsignedBetaDependencyInventory -PackageRoot $temp -ManifestPaths ([string[]]@('docs/legal/dependency-inventory-2026-10-25.json','docs/legal/dependency-inventory-other.json')) -ExpectedSourceCommit $commit } 'beta_inventory_membership_invalid'
    Assert-ValidationFailure { Assert-UnsignedBetaDependencyInventory -PackageRoot $temp -ManifestPaths $inventoryPaths -ExpectedSourceCommit (('a' * 12) + ('b' * 28)) } 'beta_inventory_source_mismatch'
    Pass 'Rejects stale/duplicate inventory or a dependency list from a different source commit'
    Write-Output ('UnsignedBetaValidationTests=' + $passed)
    exit 0
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
} finally {
    if (Test-Path -LiteralPath $temp -PathType Container) {
        $resolved = [IO.Path]::GetFullPath($temp)
        $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/')
        if ([IO.Path]::GetDirectoryName($resolved) -ceq $tempRoot -and [IO.Path]::GetFileName($resolved) -cmatch '^HostAgent-UnsignedBetaValidation-[a-f0-9]{32}$') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
