#requires -Version 7.0
Set-StrictMode -Version Latest

function Read-UnsignedBetaManifestBytes {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath, [long]$MaximumBytes = 4MB)
    $stream = $null
    try {
        $fullPath = [IO.Path]::GetFullPath($LiteralPath)
        $stream = [IO.File]::Open($fullPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        if ($stream.Length -gt $MaximumBytes) { throw 'beta_manifest_size_limit' }
        if ($stream.Length -lt 2) { throw 'beta_manifest_invalid' }
        $expectedLength = [int]$stream.Length
        $bytes = [byte[]]::new($expectedLength)
        $offset = 0
        while ($offset -lt $expectedLength) {
            $read = $stream.Read($bytes, $offset, $expectedLength - $offset)
            if ($read -le 0) { throw 'beta_manifest_read_failed' }
            $offset += $read
        }
        if ($stream.Length -ne $expectedLength) { throw 'beta_manifest_read_failed' }
        return ,$bytes
    } catch {
        if ($_.Exception.Message -match '^beta_manifest_[a-z_]+$') { throw }
        throw 'beta_manifest_read_failed'
    } finally {
        if ($null -ne $stream) { $stream.Dispose() }
    }
}

function Assert-UnsignedBetaArchiveEntry {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string[]]$ExpectedPaths)
    if ([string]::IsNullOrWhiteSpace($Name) -or $Name.Length -gt 240 -or $Name.Contains('\') -or
        $Name -match '^[A-Za-z]:' -or $Name.StartsWith('/') -or $Name -match '[\x00-\x1f]') { throw 'beta_archive_path_invalid' }
    $isDirectory = $Name.EndsWith('/', [StringComparison]::Ordinal)
    $path = if ($isDirectory) { $Name.Substring(0, $Name.Length - 1) } else { $Name }
    if ($path -cnotmatch '^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$' -or
        @($path.Split('/') | Where-Object { $_ -in '.', '..' }).Count -gt 0) { throw 'beta_archive_path_invalid' }
    if ($isDirectory) {
        if (-not (@($ExpectedPaths | Where-Object { $_.StartsWith($path + '/', [StringComparison]::OrdinalIgnoreCase) }).Count)) { throw 'beta_archive_directory_unexpected' }
    } elseif ($path -cnotin $ExpectedPaths) {
        throw 'beta_archive_membership_invalid'
    }
    return [pscustomobject]@{ Path=$path; IsDirectory=$isDirectory }
}

function Assert-UnsignedBetaDependencyInventory {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$PackageRoot, [Parameter(Mandatory)][string[]]$ManifestPaths, [Parameter(Mandatory)][string]$ExpectedSourceCommit)
    $names = @($ManifestPaths | Where-Object { $_ -match '^docs/legal/dependency-inventory-.*\.json$' })
    $requiredName = 'docs/legal/dependency-inventory-' + $ExpectedSourceCommit.Substring(0,12) + '.json'
    if ($names.Count -ne 1 -or $names[0] -cne $requiredName) { throw 'beta_inventory_membership_invalid' }
    $path = Join-Path ([IO.Path]::GetFullPath($PackageRoot)) $names[0]
    $bytes = Read-UnsignedBetaManifestBytes -LiteralPath $path -MaximumBytes 4MB
    try { $inventory = [Text.UTF8Encoding]::new($false,$true).GetString($bytes) | ConvertFrom-Json -AsHashtable -Depth 16 }
    catch { throw 'beta_inventory_invalid' }
    if ($inventory -isnot [Collections.IDictionary] -or $inventory.sourceCommit -cne $ExpectedSourceCommit) { throw 'beta_inventory_source_mismatch' }
    return $names[0]
}

Export-ModuleMember -Function Read-UnsignedBetaManifestBytes, Assert-UnsignedBetaArchiveEntry, Assert-UnsignedBetaDependencyInventory
