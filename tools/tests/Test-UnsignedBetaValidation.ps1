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
    Assert-UnsignedBetaPackageVersion -Version '1.2.27'
    Assert-UnsignedBetaPackageVersion -Version '1.2.20' -OfflineDevVm
    Assert-UnsignedBetaPackageVersion -Version '1.2.20' -InternalLocal
    Assert-UnsignedBetaPackageVersion -Version '1.2.21' -InternalLocal
    Assert-UnsignedBetaPackageVersion -Version '1.2.22' -InternalLocal
    Assert-UnsignedBetaPackageVersion -Version '1.2.23' -InternalLocal
    Assert-UnsignedBetaPackageVersion -Version '1.2.24' -InternalLocal
    Assert-UnsignedBetaPackageVersion -Version '1.2.25' -InternalLocal
    Assert-UnsignedBetaPackageVersion -Version '1.2.26' -InternalLocal
    foreach($version in '1.2.20','1.2.21','1.2.22','1.2.23','1.2.24','1.2.25','1.2.26') {Assert-ValidationFailure {Assert-UnsignedBetaPackageVersion -Version $version} 'beta_version_invalid'}
    foreach($version in '1.2.21','1.2.22','1.2.23','1.2.24','1.2.25','1.2.26','1.2.27') {Assert-ValidationFailure {Assert-UnsignedBetaPackageVersion -Version $version -OfflineDevVm} 'beta_version_invalid'}
    Assert-ValidationFailure {Assert-UnsignedBetaPackageVersion -Version '1.2.27' -InternalLocal} 'beta_version_invalid'
    Assert-ValidationFailure {Assert-UnsignedBetaPackageVersion -Version '1.2.20' -InternalLocal -OfflineDevVm} 'beta_version_invalid'
    foreach ($invalid in @('1.2.19','1.2.28','1.2.20.1','1.2.21.0','1.2.22.0','1.2.021','1.2.022','1.2.23 ','1.2.023','1.2.24 ','1.2.024','1.2.25 ','1.2.025','1.2.26 ','1.2.026','1.2.27 ','1.2.027')) {
        Assert-ValidationFailure { Assert-UnsignedBetaPackageVersion -Version $invalid -InternalLocal } 'beta_version_invalid'
        Assert-ValidationFailure { Assert-UnsignedBetaPackageVersion -Version $invalid -OfflineDevVm } 'beta_version_invalid'
        Assert-ValidationFailure { Assert-UnsignedBetaPackageVersion -Version $invalid } 'beta_version_invalid'
    }
    Pass 'Explicit separate public 1.2.27, internal 1.2.26 and DEV 1.2.20 version pins'
    $requiredTools=@('tools/Install-UnsignedBeta.ps1','tools/Test-UnsignedBeta.ps1','tools/UnsignedBetaValidation.psm1','tools/Test-Installer.ps1')
    Assert-UnsignedBetaActivationTools -Version '1.2.27' -ManifestPaths $requiredTools
    Assert-UnsignedBetaActivationTools -Version '1.2.22' -InternalLocal -ManifestPaths $requiredTools
    Assert-UnsignedBetaActivationTools -Version '1.2.23' -InternalLocal -ManifestPaths $requiredTools
    Assert-UnsignedBetaActivationTools -Version '1.2.24' -InternalLocal -ManifestPaths $requiredTools
    Assert-UnsignedBetaActivationTools -Version '1.2.25' -InternalLocal -ManifestPaths $requiredTools
    Assert-UnsignedBetaActivationTools -Version '1.2.26' -InternalLocal -ManifestPaths $requiredTools
    foreach($required in $requiredTools){
        $missing=@($requiredTools | Where-Object {$_ -cne $required})
        Assert-ValidationFailure {Assert-UnsignedBetaActivationTools -Version '1.2.27' -ManifestPaths $missing} 'beta_activation_tool_missing'
        Assert-ValidationFailure {Assert-UnsignedBetaActivationTools -Version '1.2.22' -InternalLocal -ManifestPaths $missing} 'beta_activation_tool_missing'
        Assert-ValidationFailure {Assert-UnsignedBetaActivationTools -Version '1.2.23' -InternalLocal -ManifestPaths $missing} 'beta_activation_tool_missing'
        Assert-ValidationFailure {Assert-UnsignedBetaActivationTools -Version '1.2.24' -InternalLocal -ManifestPaths $missing} 'beta_activation_tool_missing'
        Assert-ValidationFailure {Assert-UnsignedBetaActivationTools -Version '1.2.25' -InternalLocal -ManifestPaths $missing} 'beta_activation_tool_missing'
        Assert-ValidationFailure {Assert-UnsignedBetaActivationTools -Version '1.2.26' -InternalLocal -ManifestPaths $missing} 'beta_activation_tool_missing'
    }
    $wrongCase=@('tools/install-UnsignedBeta.ps1')+@($requiredTools|Select-Object -Skip 1)
    Assert-ValidationFailure {Assert-UnsignedBetaActivationTools -Version '1.2.27' -ManifestPaths $wrongCase} 'beta_activation_tool_missing'
    Assert-UnsignedBetaActivationTools -Version '1.2.20' -OfflineDevVm -ManifestPaths @('HostAgent.msi')
    Assert-UnsignedBetaActivationTools -Version '1.2.20' -InternalLocal -ManifestPaths @('HostAgent.msi')
    Assert-UnsignedBetaActivationTools -Version '1.2.21' -InternalLocal -ManifestPaths @('HostAgent.msi')
    Pass 'Activation tools required for public 1.2.27 and internal 1.2.22/1.2.23/1.2.24/1.2.25/1.2.26, exact case and full set'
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
    $localEvidence = @{sourceCommit=$commit;runtimePacks=@(@{id='Microsoft.Windows.SDK.NET.Ref';licenseEvidence='microsoft_sdk_redist_internal_local';sdkRedistEvidence=@{scope='internal-local-development-only'}})} | ConvertTo-Json -Depth 6
    [IO.File]::WriteAllText($inventoryPath,$localEvidence,[Text.UTF8Encoding]::new($false))
    Assert-ValidationFailure { Assert-UnsignedBetaDependencyInventory -PackageRoot $temp -ManifestPaths $inventoryPaths -ExpectedSourceCommit $commit } 'beta_inventory_internal_sdk_evidence_forbidden'
    Assert-ValidationFailure { Assert-UnsignedBetaDependencyInventory -PackageRoot $temp -ManifestPaths $inventoryPaths -ExpectedSourceCommit $commit -InternalLocal } 'beta_inventory_internal_sdk_evidence_invalid'
    [IO.File]::WriteAllText($inventoryPath, ('{"sourceCommit":"' + $commit + '"}'), [Text.UTF8Encoding]::new($false))
    Pass 'Public validation refuses internal-only SDK license evidence and internal validation rejects incomplete evidence'

    Assert-ValidationFailure { Assert-UnsignedBetaDependencyInventory -PackageRoot $temp -ManifestPaths ([string[]]@('docs/legal/dependencies.md','docs/legal/dependency-inventory.json')) -ExpectedSourceCommit $commit } 'beta_inventory_membership_invalid'
    Assert-ValidationFailure { Assert-UnsignedBetaDependencyInventory -PackageRoot $temp -ManifestPaths ([string[]]@('docs/legal/dependency-inventory-2026-10-25.json','docs/legal/dependency-inventory-other.json')) -ExpectedSourceCommit $commit } 'beta_inventory_membership_invalid'
    Assert-ValidationFailure { Assert-UnsignedBetaDependencyInventory -PackageRoot $temp -ManifestPaths $inventoryPaths -ExpectedSourceCommit (('a' * 12) + ('b' * 28)) } 'beta_inventory_source_mismatch'
    Pass 'Rejects stale/duplicate inventory or a dependency list from a different source commit'

    $internalRoot = Join-Path $temp 'internal-provenance'
    $internalSigning = Join-Path $internalRoot 'tools/signing'
    $internalLegal = Join-Path $internalRoot 'docs/legal'
    $null = [IO.Directory]::CreateDirectory($internalSigning)
    $null = [IO.Directory]::CreateDirectory($internalLegal)
    $testAllowlist = [ordered]@{
        format = 2; feed = 'https://api.nuget.org/v3/index.json'
        hashProvider = [ordered]@{
            implementation = 'NuGet.Packaging.PackageArchiveReader.GetContentHash'; sdkVersion = '10.0.401'
            assemblies = @([ordered]@{ file = 'NuGet.Common.dll'; assemblyVersion = '7.9.0.0'; sha256 = ('A' * 64) })
        }
    }
    $internalAllowlistPath = Join-Path $internalSigning 'OfflineNuGetAllowlist.json'
    [IO.File]::WriteAllText($internalAllowlistPath, ($testAllowlist | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    $testToolPins = @{
        WixVersion = '5.0.2'
        WixToolPackage = @{ Id = 'wix'; Version = '5.0.2'; Sha256 = ('B' * 64); Assets = @(@{ Path = 'tools/wix.exe'; Sha256 = ('C' * 64) }) }
        WixSdkPackage = @{ Id = 'wixtoolset.sdk'; Version = '5.0.2'; Sha256 = ('D' * 64); Assets = @(@{ Path = 'Sdk/Sdk.props'; Sha256 = ('E' * 64) }) }
        WixUtilExtensionPackage = @{ Id = 'wixtoolset.util.wixext'; Version = '5.0.2'; Sha256 = ('F' * 64); Assets = @(@{ Path = 'wixext5/util.dll'; Sha256 = ('1' * 64) }) }
        SfxCaSha256 = ('2' * 64); DtfAssemblySha256 = ('3' * 64)
        DtfPackages = @(@{ Id = 'dtf'; Version = '5.0.2'; Sha256 = ('4' * 64) })
        WixSourceCommit = ('5' * 40); WixSourceSha256 = ('6' * 64)
    }
    $manifestToolPins = [ordered]@{
        wixVersion = $testToolPins.WixVersion
        wixToolPackage = [ordered]@{ id = $testToolPins.WixToolPackage.Id; version = $testToolPins.WixToolPackage.Version; packageSha256 = $testToolPins.WixToolPackage.Sha256; assets = @([ordered]@{ path = $testToolPins.WixToolPackage.Assets[0].Path; sha256 = $testToolPins.WixToolPackage.Assets[0].Sha256 }) }
        wixSdkPackage = [ordered]@{ id = $testToolPins.WixSdkPackage.Id; version = $testToolPins.WixSdkPackage.Version; packageSha256 = $testToolPins.WixSdkPackage.Sha256; assets = @([ordered]@{ path = $testToolPins.WixSdkPackage.Assets[0].Path; sha256 = $testToolPins.WixSdkPackage.Assets[0].Sha256 }) }
        wixUtilExtensionPackage = [ordered]@{ id = $testToolPins.WixUtilExtensionPackage.Id; version = $testToolPins.WixUtilExtensionPackage.Version; packageSha256 = $testToolPins.WixUtilExtensionPackage.Sha256; assets = @([ordered]@{ path = $testToolPins.WixUtilExtensionPackage.Assets[0].Path; sha256 = $testToolPins.WixUtilExtensionPackage.Assets[0].Sha256 }) }
        dtfPackageSfxCaSha256 = $testToolPins.SfxCaSha256; dtfWindowsInstallerSha256 = $testToolPins.DtfAssemblySha256
        dtfPackageNugetHashes = @([ordered]@{ id = $testToolPins.DtfPackages[0].Id; version = $testToolPins.DtfPackages[0].Version; sha256 = $testToolPins.DtfPackages[0].Sha256 })
        wixSourceCommit = $testToolPins.WixSourceCommit; wixSourceSha256 = $testToolPins.WixSourceSha256
    }
    $internalCommit = 'a' * 40
    $internalInventoryName = 'dependency-inventory-' + $internalCommit.Substring(0,12) + '.json'
    $internalInventoryPath = Join-Path $internalLegal $internalInventoryName
    [IO.File]::WriteAllText($internalInventoryPath, ('{"sourceCommit":"' + $internalCommit + '"}'), [Text.UTF8Encoding]::new($false))
    $internalManifest = [ordered]@{
        sdkVersion = '10.0.401'; dependencyInventorySha256 = (Get-FileHash -LiteralPath $internalInventoryPath -Algorithm SHA256).Hash
        nugetAllowlistSha256 = (Get-FileHash -LiteralPath $internalAllowlistPath -Algorithm SHA256).Hash
        nugetHashProvider = $testAllowlist.hashProvider; toolPins = $manifestToolPins
    }
    $internalPaths = [string[]]@('tools/signing/OfflineNuGetAllowlist.json',('docs/legal/' + $internalInventoryName))
    $internalProof = Assert-UnsignedBetaInternalProvenance -PackageRoot $internalRoot -Manifest $internalManifest -ManifestPaths $internalPaths `
        -ExpectedSourceCommit $internalCommit -ExpectedToolPins $testToolPins -ExpectedAllowlist $testAllowlist `
        -ExpectedAllowlistSha256 $internalManifest.nugetAllowlistSha256
    Assert-Validation ($internalProof.ToolPinsValidated -and $internalProof.NuGetHashProviderValidated -and $internalProof.DependencyInventoryValidated) 'internal_provenance_matches_pinned_inputs_and_payload'
    Pass 'Binds internal tool/provider evidence and inventory hash to the actual included inputs'

    $badInternalPins = ConvertFrom-Json -AsHashtable -InputObject ($manifestToolPins | ConvertTo-Json -Depth 8)
    $badInternalPins.wixToolPackage.packageSha256 = 'F' * 64
    $badInternalManifest = ConvertFrom-Json -AsHashtable -InputObject ($internalManifest | ConvertTo-Json -Depth 12)
    $badInternalManifest.toolPins = $badInternalPins
    Assert-ValidationFailure { Assert-UnsignedBetaInternalProvenance -PackageRoot $internalRoot -Manifest $badInternalManifest -ManifestPaths $internalPaths -ExpectedSourceCommit $internalCommit -ExpectedToolPins $testToolPins -ExpectedAllowlist $testAllowlist -ExpectedAllowlistSha256 $internalManifest.nugetAllowlistSha256 } 'beta_manifest_tool_pins_invalid'
    Pass 'Rejects altered internal WiX pin evidence'

    $badProvider = ConvertFrom-Json -AsHashtable -InputObject ($testAllowlist.hashProvider | ConvertTo-Json -Depth 8)
    $badProvider.assemblies[0].sha256 = 'F' * 64
    $badProviderManifest = ConvertFrom-Json -AsHashtable -InputObject ($internalManifest | ConvertTo-Json -Depth 12)
    $badProviderManifest.nugetHashProvider = $badProvider
    Assert-ValidationFailure { Assert-UnsignedBetaInternalProvenance -PackageRoot $internalRoot -Manifest $badProviderManifest -ManifestPaths $internalPaths -ExpectedSourceCommit $internalCommit -ExpectedToolPins $testToolPins -ExpectedAllowlist $testAllowlist -ExpectedAllowlistSha256 $internalManifest.nugetAllowlistSha256 } 'beta_manifest_nuget_hash_provider_invalid'
    Pass 'Rejects altered SDK hash-provider assembly evidence'

    $badInventoryManifest = ConvertFrom-Json -AsHashtable -InputObject ($internalManifest | ConvertTo-Json -Depth 12)
    $badInventoryManifest.dependencyInventorySha256 = 'F' * 64
    Assert-ValidationFailure { Assert-UnsignedBetaInternalProvenance -PackageRoot $internalRoot -Manifest $badInventoryManifest -ManifestPaths $internalPaths -ExpectedSourceCommit $internalCommit -ExpectedToolPins $testToolPins -ExpectedAllowlist $testAllowlist -ExpectedAllowlistSha256 $internalManifest.nugetAllowlistSha256 } 'beta_manifest_dependency_inventory_hash_invalid'
    Pass 'Rejects a dependency inventory digest that does not match the included inventory'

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
