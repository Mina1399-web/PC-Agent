#requires -Version 7.0
Set-StrictMode -Version Latest
$script:UnsignedBetaMaximumPayloadBytes = [long]2147483648
$script:UnsignedBetaMaximumManifestBytes = [long](4MB)
$script:UnsignedBetaMaximumArchiveEntries = 12000
$script:UnsignedBetaMaximumArchiveBytes = $script:UnsignedBetaMaximumPayloadBytes + $script:UnsignedBetaMaximumManifestBytes + ([long]$script:UnsignedBetaMaximumArchiveEntries * 4096)
$script:UnsignedBetaMaximumPathLength = 240

function Get-UnsignedBetaArchiveLimits {
    [CmdletBinding()]
    param()
    return [pscustomobject]@{
        MaximumPayloadBytes = $script:UnsignedBetaMaximumPayloadBytes
        MaximumManifestBytes = $script:UnsignedBetaMaximumManifestBytes
        MaximumArchiveBytes = $script:UnsignedBetaMaximumArchiveBytes
        MaximumArchiveEntries = $script:UnsignedBetaMaximumArchiveEntries
        MaximumPathLength = $script:UnsignedBetaMaximumPathLength
    }
}

function Assert-UnsignedBetaManifestPath {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Name)
    if ([string]::IsNullOrWhiteSpace($Name) -or $Name.Length -gt $script:UnsignedBetaMaximumPathLength -or
        $Name.Contains('\') -or $Name.StartsWith('/') -or $Name -match '^[A-Za-z]:' -or
        $Name -match '[\x00-\x1f]' -or $Name -cnotmatch '^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$' -or
        $Name -match '(^|/)\.\.?(/|$)') { throw 'beta_manifest_file_invalid' }
    return $Name
}

function Assert-UnsignedBetaArchiveSize {
    [CmdletBinding()]
    param([Parameter(Mandatory)][long]$Length)
    if ($Length -gt $script:UnsignedBetaMaximumArchiveBytes) { throw 'beta_archive_size_limit' }
    if ($Length -lt 22) { throw 'beta_archive_invalid' }
}

function Get-UnsignedBetaArchiveEntryCount {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath)
    $stream = $null
    try {
        $fullPath = [IO.Path]::GetFullPath($LiteralPath)
        $stream = [IO.File]::Open($fullPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        return Read-UnsignedBetaArchiveEntryCountFromStream -Stream $stream
    } catch {
        if ($_.Exception.Message -match '^beta_archive_[a-z_]+$') { throw }
        throw 'beta_archive_invalid'
    } finally {
        if ($null -ne $stream) { $stream.Dispose() }
    }
}

function Assert-UnsignedBetaCentralDirectoryBounded {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][IO.Stream]$Stream,
        [Parameter(Mandatory)][long]$Offset,
        [Parameter(Mandatory)][long]$Size,
        [Parameter(Mandatory)][long]$EntryCount,
        [Parameter(Mandatory)][long]$EndOffset
    )
    $centralEnd = $Offset + $Size
    if ($Offset -lt 0 -or $Size -lt 0 -or $centralEnd -ne $EndOffset) { throw 'beta_archive_invalid' }
    $header = [byte[]]::new(46)
    $nameBytes = [byte[]]::new($script:UnsignedBetaMaximumPathLength)
    $Stream.Position = $Offset
    for ($entryIndex = 0; $entryIndex -lt $EntryCount; $entryIndex++) {
        if (($Stream.Position + $header.Length) -gt $centralEnd) { throw 'beta_archive_invalid' }
        $readTotal = 0
        while ($readTotal -lt $header.Length) {
            $read = $Stream.Read($header, $readTotal, $header.Length - $readTotal)
            if ($read -le 0) { throw 'beta_archive_invalid' }
            $readTotal += $read
        }
        if ([BitConverter]::ToUInt32($header, 0) -ne 0x02014B50) { throw 'beta_archive_invalid' }
        $nameLength = [int][BitConverter]::ToUInt16($header, 28)
        $extraLength = [int][BitConverter]::ToUInt16($header, 30)
        $commentLength = [int][BitConverter]::ToUInt16($header, 32)
        if ($nameLength -lt 1 -or $nameLength -gt $script:UnsignedBetaMaximumPathLength) { throw 'beta_archive_path_invalid' }
        if (($nameLength + $extraLength + $commentLength) -gt 4096) { throw 'beta_archive_metadata_limit' }
        if ([BitConverter]::ToUInt16($header, 34) -ne 0 -or [BitConverter]::ToUInt32($header, 20) -eq [uint32]::MaxValue -or
            [BitConverter]::ToUInt32($header, 24) -eq [uint32]::MaxValue -or [BitConverter]::ToUInt32($header, 42) -eq [uint32]::MaxValue) { throw 'beta_archive_invalid' }
        $variableLength = $nameLength + $extraLength + $commentLength
        if (($Stream.Position + $variableLength) -gt $centralEnd) { throw 'beta_archive_invalid' }
        $nameRead = 0
        while ($nameRead -lt $nameLength) {
            $read = $Stream.Read($nameBytes, $nameRead, $nameLength - $nameRead)
            if ($read -le 0) { throw 'beta_archive_invalid' }
            $nameRead += $read
        }
        for ($byteIndex = 0; $byteIndex -lt $nameLength; $byteIndex++) {
            if ($nameBytes[$byteIndex] -gt 0x7F) { throw 'beta_archive_path_invalid' }
        }
        $Stream.Position += $extraLength + $commentLength
    }
    if ($Stream.Position -ne $centralEnd) { throw 'beta_archive_invalid' }
}

function Read-UnsignedBetaArchiveEntryCountFromStream {
    [CmdletBinding()]
    param([Parameter(Mandatory)][IO.Stream]$Stream)
    try {
        if (-not $Stream.CanRead -or -not $Stream.CanSeek) { throw 'beta_archive_invalid' }
        Assert-UnsignedBetaArchiveSize -Length $Stream.Length
        $tailLength = [int][Math]::Min($Stream.Length, 65557)
        $tail = [byte[]]::new($tailLength)
        $Stream.Position = $Stream.Length - $tailLength
        $offset = 0
        while ($offset -lt $tailLength) {
            $read = $Stream.Read($tail, $offset, $tailLength - $offset)
            if ($read -le 0) { throw 'beta_archive_invalid' }
            $offset += $read
        }
        $eocdIndex = -1
        for ($index = $tail.Length - 22; $index -ge 0; $index--) {
            if ($tail[$index] -ne 0x50 -or $tail[$index + 1] -ne 0x4b -or $tail[$index + 2] -ne 0x05 -or $tail[$index + 3] -ne 0x06) { continue }
            $commentLength = [BitConverter]::ToUInt16($tail, $index + 20)
            if (($index + 22 + $commentLength) -eq $tail.Length) { $eocdIndex = $index; break }
        }
        if ($eocdIndex -lt 0) { throw 'beta_archive_invalid' }
        if ([BitConverter]::ToUInt16($tail, $eocdIndex + 4) -ne 0 -or [BitConverter]::ToUInt16($tail, $eocdIndex + 6) -ne 0) { throw 'beta_archive_invalid' }
        $entriesOnDisk = [long][BitConverter]::ToUInt16($tail, $eocdIndex + 8)
        $entryCount = [long][BitConverter]::ToUInt16($tail, $eocdIndex + 10)
        if ($entriesOnDisk -ne $entryCount) { throw 'beta_archive_invalid' }
        if ($entryCount -gt $script:UnsignedBetaMaximumArchiveEntries) { throw 'beta_archive_entry_count_limit' }
        if ($entryCount -eq 0xFFFF -or [BitConverter]::ToUInt32($tail, $eocdIndex + 12) -eq [uint32]::MaxValue -or
            [BitConverter]::ToUInt32($tail, $eocdIndex + 16) -eq [uint32]::MaxValue) { throw 'beta_archive_invalid' }
        $centralSize = [long][BitConverter]::ToUInt32($tail, $eocdIndex + 12)
        $centralOffset = [long][BitConverter]::ToUInt32($tail, $eocdIndex + 16)
        $eocdAbsolute = $Stream.Length - $tailLength + $eocdIndex
        Assert-UnsignedBetaCentralDirectoryBounded -Stream $Stream -Offset $centralOffset -Size $centralSize -EntryCount $entryCount -EndOffset $eocdAbsolute
        return $entryCount
    } catch {
        if ($_.Exception.Message -match '^beta_archive_[a-z_]+$') { throw }
        throw 'beta_archive_invalid'
    }
}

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
    if ([string]::IsNullOrWhiteSpace($Name) -or $Name.Length -gt $script:UnsignedBetaMaximumPathLength -or $Name.Contains('\') -or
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

Export-ModuleMember -Function Read-UnsignedBetaManifestBytes, Assert-UnsignedBetaManifestPath, Assert-UnsignedBetaArchiveSize, Assert-UnsignedBetaCentralDirectoryBounded, Get-UnsignedBetaArchiveEntryCount, Read-UnsignedBetaArchiveEntryCountFromStream, Get-UnsignedBetaArchiveLimits, Assert-UnsignedBetaArchiveEntry, Assert-UnsignedBetaDependencyInventory
