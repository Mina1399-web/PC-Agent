#requires -Version 7.0
Set-StrictMode -Version Latest
$script:UnsignedBetaMaximumPayloadBytes = [long]2147483648
$script:UnsignedBetaMaximumManifestBytes = [long](4MB)
$script:UnsignedBetaMaximumArchiveEntries = 12000
$script:UnsignedBetaMaximumArchiveBytes = $script:UnsignedBetaMaximumPayloadBytes + $script:UnsignedBetaMaximumManifestBytes + ([long]$script:UnsignedBetaMaximumArchiveEntries * 4096)
$script:UnsignedBetaMaximumPathLength = 240

# Explicit disjoint public 1.2.27, DEV 1.2.20 and internal-only historical/private versions.
function Assert-UnsignedBetaPackageVersion {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Version, [switch]$InternalLocal, [switch]$OfflineDevVm)
    if($InternalLocal -and $OfflineDevVm){throw 'beta_version_invalid'}
    $allowed=if($InternalLocal){@('1.2.20','1.2.21','1.2.22','1.2.23','1.2.24','1.2.25','1.2.26')}elseif($OfflineDevVm){@('1.2.20')}else{@('1.2.27')}
    if($Version -cnotin $allowed){throw 'beta_version_invalid'}
}

function Assert-UnsignedBetaActivationTools {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Version, [Parameter(Mandatory)][string[]]$ManifestPaths, [switch]$InternalLocal, [switch]$OfflineDevVm)
    Assert-UnsignedBetaPackageVersion -Version $Version -InternalLocal:$InternalLocal -OfflineDevVm:$OfflineDevVm
    if ($OfflineDevVm -or ($InternalLocal -and $Version -cnotin @('1.2.22','1.2.23','1.2.24','1.2.25','1.2.26'))) { return }
    foreach ($requiredTool in @('tools/Install-UnsignedBeta.ps1','tools/Test-UnsignedBeta.ps1','tools/UnsignedBetaValidation.psm1','tools/Test-Installer.ps1')) {
        if (@($ManifestPaths | Where-Object { $_ -ceq $requiredTool }).Count -ne 1) { throw 'beta_activation_tool_missing' }
    }
}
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
    param([Parameter(Mandatory)][string]$PackageRoot, [Parameter(Mandatory)][string[]]$ManifestPaths, [Parameter(Mandatory)][string]$ExpectedSourceCommit, [switch]$InternalLocal)
    $names = @($ManifestPaths | Where-Object { $_ -match '^docs/legal/dependency-inventory-.*\.json$' })
    $requiredName = 'docs/legal/dependency-inventory-' + $ExpectedSourceCommit.Substring(0,12) + '.json'
    if ($names.Count -ne 1 -or $names[0] -cne $requiredName) { throw 'beta_inventory_membership_invalid' }
    $path = Join-Path ([IO.Path]::GetFullPath($PackageRoot)) $names[0]
    $bytes = Read-UnsignedBetaManifestBytes -LiteralPath $path -MaximumBytes 4MB
    try { $inventory = [Text.UTF8Encoding]::new($false,$true).GetString($bytes) | ConvertFrom-Json -AsHashtable -Depth 16 }
    catch { throw 'beta_inventory_invalid' }
    if ($inventory -isnot [Collections.IDictionary] -or $inventory.sourceCommit -cne $ExpectedSourceCommit) { throw 'beta_inventory_source_mismatch' }
    foreach ($section in @('packages','runtimePacks')) {
        if (-not $inventory.Contains($section)) { continue }
        foreach ($record in @($inventory[$section])) {
            if ($record -isnot [Collections.IDictionary]) { throw 'beta_inventory_invalid' }
            if (-not $record.Contains('sdkRedistEvidence') -and $record['licenseEvidence'] -cne 'microsoft_sdk_redist_internal_local') { continue }
            if (-not $InternalLocal) { throw 'beta_inventory_internal_sdk_evidence_forbidden' }
            if ($section -cne 'runtimePacks' -or $record['id'] -cne 'Microsoft.Windows.SDK.NET.Ref' -or $record['version'] -cne '10.0.19041.57' -or $record['nuspecSha256'] -cne 'AB5229D56BC17BE4F78440C326AA8376F0577C5121A7C0B5A70B7D2819C6CD9A' -or $record['licenseEvidence'] -cne 'microsoft_sdk_redist_internal_local' -or $record['licenseUrl'] -cne 'https://aka.ms/WinSDKLicenseURL' -or $record['sdkRedistEvidence'] -isnot [Collections.IDictionary]) { throw 'beta_inventory_internal_sdk_evidence_invalid' }
            $evidence = $record['sdkRedistEvidence']
            if ($evidence['scope'] -cne 'internal-local-development-only' -or $evidence['publicDistributionReview'] -cne 'required' -or $evidence['supplierRedistUrl'] -cne 'https://learn.microsoft.com/en-us/legal/windows-sdk/redist' -or $evidence['supplierLicenseDocumentSha256'] -cne 'DD07EB178E00C6BBA4148457FC00FF77CD4887EB521D504186FE59C9EC8BBE62' -or @($evidence['files']).Count -ne 2) { throw 'beta_inventory_internal_sdk_evidence_invalid' }
            $expected = [ordered]@{'Microsoft.Windows.SDK.NET.dll'='0EC371D93798852E36461C8ADDDBEADCE0F963A04752F0B64E54FE19C1C834A7';'WinRT.Runtime.dll'='BCF3A14E8712A90837FC5C0D8C8A24696AF2BD7F74E9767597EC81EDEDFB23DB'}
            foreach ($name in $expected.Keys) {
                $relative = 'Desktop/' + $name
                $rows = @($evidence['files'] | Where-Object { $_ -is [Collections.IDictionary] -and $_['packagePath'] -ceq ('lib/net8.0/' + $name) -and $_['payloadPath'] -ceq $relative -and $_['sha256'] -ceq $expected[$name] })
                if ($rows.Count -ne 1 -or $relative -cnotin $ManifestPaths -or -not (Test-Path -LiteralPath (Join-Path $PackageRoot $relative) -PathType Leaf) -or (Get-FileHash -LiteralPath (Join-Path $PackageRoot $relative) -Algorithm SHA256).Hash -cne $expected[$name]) { throw 'beta_inventory_internal_sdk_evidence_invalid' }
            }
        }
    }
    return $names[0]
}

function Assert-UnsignedBetaInternalProvenance {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$PackageRoot,
        [Parameter(Mandatory)][Collections.IDictionary]$Manifest,
        [Parameter(Mandatory)][string[]]$ManifestPaths,
        [Parameter(Mandatory)][string]$ExpectedSourceCommit,
        [Parameter(Mandatory)][Collections.IDictionary]$ExpectedToolPins,
        [Parameter(Mandatory)][Collections.IDictionary]$ExpectedAllowlist,
        [Parameter(Mandatory)][string]$ExpectedAllowlistSha256
    )

    $toolPins = $Manifest.toolPins
    $expectedToolPinKeys = @('wixVersion','wixToolPackage','wixSdkPackage','wixUtilExtensionPackage','dtfPackageSfxCaSha256','dtfWindowsInstallerSha256','dtfPackageNugetHashes','wixSourceCommit','wixSourceSha256')
    if ($toolPins -isnot [Collections.IDictionary] -or (@($toolPins.Keys | Sort-Object) -join '|') -cne (@($expectedToolPinKeys | Sort-Object) -join '|') -or
        $toolPins.wixVersion -cne $ExpectedToolPins.WixVersion -or
        $toolPins.dtfPackageSfxCaSha256 -cne $ExpectedToolPins.SfxCaSha256 -or
        $toolPins.dtfWindowsInstallerSha256 -cne $ExpectedToolPins.DtfAssemblySha256 -or
        $toolPins.wixSourceCommit -cne $ExpectedToolPins.WixSourceCommit -or
        $toolPins.wixSourceSha256 -cne $ExpectedToolPins.WixSourceSha256) { throw 'beta_manifest_tool_pins_invalid' }
    foreach ($spec in @(
        @{ Manifest = $toolPins.wixToolPackage; Pin = $ExpectedToolPins.WixToolPackage },
        @{ Manifest = $toolPins.wixSdkPackage; Pin = $ExpectedToolPins.WixSdkPackage },
        @{ Manifest = $toolPins.wixUtilExtensionPackage; Pin = $ExpectedToolPins.WixUtilExtensionPackage }
    )) {
        $actual = $spec.Manifest
        $expected = $spec.Pin
        if ($actual -isnot [Collections.IDictionary] -or (@($actual.Keys | Sort-Object) -join '|') -cne 'assets|id|packageSha256|version' -or
            $actual.id -cne $expected.Id -or $actual.version -cne $expected.Version -or $actual.packageSha256 -cne $expected.Sha256 -or
            @($actual.assets).Count -ne @($expected.Assets).Count) { throw 'beta_manifest_tool_pins_invalid' }
        $expectedAssets = @($expected.Assets | ForEach-Object { $_.Path + '|' + $_.Sha256 } | Sort-Object) -join "`n"
        $actualAssets = @($actual.assets | ForEach-Object {
            if ($_ -isnot [Collections.IDictionary] -or (@($_.Keys | Sort-Object) -join '|') -cne 'path|sha256') { throw 'beta_manifest_tool_pins_invalid' }
            $_.path + '|' + $_.sha256
        } | Sort-Object) -join "`n"
        if ($actualAssets -cne $expectedAssets) { throw 'beta_manifest_tool_pins_invalid' }
    }
    $expectedDtfPins = @($ExpectedToolPins.DtfPackages | ForEach-Object { $_.Id + '|' + $_.Version + '|' + $_.Sha256 } | Sort-Object) -join "`n"
    $manifestDtfPins = @($toolPins.dtfPackageNugetHashes)
    foreach ($dtfPin in $manifestDtfPins) {
        if ($dtfPin -isnot [Collections.IDictionary] -or (@($dtfPin.Keys | Sort-Object) -join '|') -cne 'id|sha256|version') { throw 'beta_manifest_tool_pins_invalid' }
    }
    $actualDtfPins = @($manifestDtfPins | ForEach-Object { $_.id + '|' + $_.version + '|' + $_.sha256 } | Sort-Object) -join "`n"
    if ($actualDtfPins -cne $expectedDtfPins) { throw 'beta_manifest_tool_pins_invalid' }

    $provider = $Manifest.nugetHashProvider
    $expectedProvider = $ExpectedAllowlist.hashProvider
    if ($provider -isnot [Collections.IDictionary] -or $expectedProvider -isnot [Collections.IDictionary] -or
        (@($provider.Keys | Sort-Object) -join '|') -cne 'assemblies|implementation|sdkVersion' -or
        $provider.implementation -cne $expectedProvider.implementation -or $provider.sdkVersion -cne $expectedProvider.sdkVersion -or
        $provider.sdkVersion -cne $Manifest.sdkVersion -or @($provider.assemblies).Count -ne @($expectedProvider.assemblies).Count) {
        throw 'beta_manifest_nuget_hash_provider_invalid'
    }
    foreach ($assembly in @($provider.assemblies)) {
        if ($assembly -isnot [Collections.IDictionary] -or (@($assembly.Keys | Sort-Object) -join '|') -cne 'assemblyVersion|file|sha256' -or
            $assembly.file -isnot [string] -or $assembly.assemblyVersion -isnot [string] -or $assembly.sha256 -cnotmatch '^[A-Fa-f0-9]{64}$') {
            throw 'beta_manifest_nuget_hash_provider_invalid'
        }
    }
    $expectedAssemblies = @($expectedProvider.assemblies | ForEach-Object { $_.file + '|' + $_.assemblyVersion + '|' + $_.sha256.ToUpperInvariant() } | Sort-Object) -join "`n"
    $actualAssemblies = @($provider.assemblies | ForEach-Object { $_.file + '|' + $_.assemblyVersion + '|' + $_.sha256.ToUpperInvariant() } | Sort-Object) -join "`n"
    if ($actualAssemblies -cne $expectedAssemblies) { throw 'beta_manifest_nuget_hash_provider_invalid' }

    $root = [IO.Path]::GetFullPath($PackageRoot)
    $allowlistPath = Join-Path $root 'tools/signing/OfflineNuGetAllowlist.json'
    if (-not (Test-Path -LiteralPath $allowlistPath -PathType Leaf) -or
        (Get-FileHash -LiteralPath $allowlistPath -Algorithm SHA256).Hash -cne $ExpectedAllowlistSha256.ToUpperInvariant() -or
        $Manifest.nugetAllowlistSha256 -cne $ExpectedAllowlistSha256.ToUpperInvariant()) { throw 'beta_manifest_nuget_allowlist_hash_invalid' }

    $inventoryName = 'docs/legal/dependency-inventory-' + $ExpectedSourceCommit.Substring(0,12) + '.json'
    $inventoryRows = @($ManifestPaths | Where-Object { $_ -match '^docs/legal/dependency-inventory-.*\.json$' })
    $inventoryPath = Join-Path $root $inventoryName
    if ($inventoryRows.Count -ne 1 -or $inventoryRows[0] -cne $inventoryName -or
        -not (Test-Path -LiteralPath $inventoryPath -PathType Leaf) -or
        (Get-FileHash -LiteralPath $inventoryPath -Algorithm SHA256).Hash -cne ([string]$Manifest.dependencyInventorySha256).ToUpperInvariant()) {
        throw 'beta_manifest_dependency_inventory_hash_invalid'
    }
    $null = Assert-UnsignedBetaDependencyInventory -PackageRoot $root -ManifestPaths $ManifestPaths -ExpectedSourceCommit $ExpectedSourceCommit -InternalLocal
    return [pscustomobject]@{ ToolPinsValidated = $true; NuGetHashProviderValidated = $true; DependencyInventoryValidated = $true }
}

Export-ModuleMember -Function Assert-UnsignedBetaActivationTools, Assert-UnsignedBetaPackageVersion, Read-UnsignedBetaManifestBytes, Assert-UnsignedBetaManifestPath, Assert-UnsignedBetaArchiveSize, Assert-UnsignedBetaCentralDirectoryBounded, Get-UnsignedBetaArchiveEntryCount, Read-UnsignedBetaArchiveEntryCountFromStream, Get-UnsignedBetaArchiveLimits, Assert-UnsignedBetaArchiveEntry, Assert-UnsignedBetaDependencyInventory, Assert-UnsignedBetaInternalProvenance
