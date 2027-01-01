#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$ExpectedSourceCommit,
    [Parameter(Mandatory)][string]$ExpectedSourceTree,
    [Parameter(Mandatory)][string]$ExpectedManifestSha256,
    [string]$ArchivePath,
    [switch]$OfflineDevVm,
    [switch]$InternalLocal,
    [string]$ExpectedVersion
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'UnsignedBetaValidation.psm1') -Force
try {
    if ($OfflineDevVm -and $InternalLocal) { throw 'beta_validation_mode_conflict' }
    if(-not $PSBoundParameters.ContainsKey('ExpectedVersion')){$ExpectedVersion=if($OfflineDevVm -or $InternalLocal){'1.2.20'}else{'1.2.26'}}
    Assert-UnsignedBetaPackageVersion -Version $ExpectedVersion -InternalLocal:$InternalLocal -OfflineDevVm:$OfflineDevVm
    foreach ($hash in @($ExpectedSourceCommit, $ExpectedSourceTree)) { if ($hash -cnotmatch '^[a-f0-9]{40}$') { throw 'beta_expected_source_invalid' } }
    if ($ExpectedManifestSha256 -cnotmatch '^[a-fA-F0-9]{64}$') { throw 'beta_expected_manifest_hash_invalid' }
    $root = [IO.Path]::GetFullPath($PackagePath).TrimEnd('\', '/')
    $manifestPath = Join-Path $root 'manifest.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw 'beta_manifest_missing' }
    $bytes = Read-UnsignedBetaManifestBytes -LiteralPath $manifestPath
    $manifestHasher=[Security.Cryptography.SHA256]::Create()
    try{$actualManifestSha=[Convert]::ToHexString($manifestHasher.ComputeHash($bytes))}finally{$manifestHasher.Dispose()}
    if ($actualManifestSha -cne $ExpectedManifestSha256.ToUpperInvariant()) { throw 'beta_manifest_hash_mismatch' }
    $documentOptions=[System.Text.Json.JsonDocumentOptions]::new();$documentOptions.MaxDepth=16;$documentOptions.AllowTrailingCommas=$false;$documentOptions.CommentHandling=[System.Text.Json.JsonCommentHandling]::Disallow
    $document = [System.Text.Json.JsonDocument]::Parse([ReadOnlyMemory[byte]]::new($bytes),$documentOptions)
    function Assert-UniqueBetaJsonProperties([System.Text.Json.JsonElement]$Element) {
        if ($Element.ValueKind -eq [System.Text.Json.JsonValueKind]::Object) {
            $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($property in $Element.EnumerateObject()) {
                if (-not $names.Add($property.Name)) { throw 'beta_manifest_duplicate_property' }
                Assert-UniqueBetaJsonProperties $property.Value
            }
        } elseif ($Element.ValueKind -eq [System.Text.Json.JsonValueKind]::Array) {
            foreach ($child in $Element.EnumerateArray()) { Assert-UniqueBetaJsonProperties $child }
        }
    }
    Assert-UniqueBetaJsonProperties $document.RootElement
    $json = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json -AsHashtable
    $document.Dispose()
    if ($OfflineDevVm) {
        $expectedKeys = @('format','channel','signed','prerelease','version','buildMode','sourceCommit','sourceTree','sdkVersion','dependencyInventorySha256','nugetAllowlistSha256','nugetSourcePackageCount','nugetRestoredPackageCount','toolPins','files')
        if (@($json.Keys | Sort-Object) -join '|' -cne (@($expectedKeys | Sort-Object) -join '|') -or
            $json.format -ne 2 -or $json.channel -cne 'unsigned-beta' -or $json.signed -ne $false -or $json.prerelease -ne $true -or
            $json.version -cne '1.2.20' -or $json.buildMode -cne 'offline-dev-vm' -or
            $json.sourceCommit -cne $ExpectedSourceCommit -or $json.sourceTree -cne $ExpectedSourceTree -or
            $json.sdkVersion -notmatch '^10\.0\.[0-9]+$' -or $json.dependencyInventorySha256 -cnotmatch '^[A-Fa-f0-9]{64}$' -or
            $json.nugetAllowlistSha256 -cnotmatch '^[A-Fa-f0-9]{64}$' -or
            ($json.nugetSourcePackageCount -isnot [int] -and $json.nugetSourcePackageCount -isnot [long]) -or $json.nugetSourcePackageCount -lt 1 -or
            ($json.nugetRestoredPackageCount -isnot [int] -and $json.nugetRestoredPackageCount -isnot [long]) -or $json.nugetRestoredPackageCount -lt 1 -or $json.nugetRestoredPackageCount -gt $json.nugetSourcePackageCount -or
            $json.toolPins -isnot [Collections.IDictionary]) { throw 'beta_manifest_identity_invalid' }
        $pinsPath = Join-Path $PSScriptRoot 'signing/SubmissionInputs.psd1'
        if (-not (Test-Path -LiteralPath $pinsPath -PathType Leaf)) { throw 'beta_manifest_tool_pins_missing' }
        $pins = Import-PowerShellDataFile $pinsPath
        $toolPins = $json.toolPins
        $expectedToolPinKeys = @('wixVersion','wixToolPackage','wixSdkPackage','wixUtilExtensionPackage','dtfPackageSfxCaSha256','dtfWindowsInstallerSha256','dtfPackageNugetHashes','wixSourceCommit','wixSourceSha256')
        if (@($toolPins.Keys | Sort-Object) -join '|' -cne (@($expectedToolPinKeys | Sort-Object) -join '|')) { throw 'beta_manifest_tool_pins_invalid' }
        if ($toolPins.wixVersion -cne $pins.WixVersion -or
            $toolPins.dtfPackageSfxCaSha256 -cne $pins.SfxCaSha256 -or
            $toolPins.dtfWindowsInstallerSha256 -cne $pins.DtfAssemblySha256 -or
            $toolPins.wixSourceCommit -cne $pins.WixSourceCommit -or
            $toolPins.wixSourceSha256 -cne $pins.WixSourceSha256) { throw 'beta_manifest_tool_pins_invalid' }
        foreach ($spec in @(
            @{ Manifest = $toolPins.wixToolPackage; Pin = $pins.WixToolPackage },
            @{ Manifest = $toolPins.wixSdkPackage; Pin = $pins.WixSdkPackage },
            @{ Manifest = $toolPins.wixUtilExtensionPackage; Pin = $pins.WixUtilExtensionPackage }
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
        $expectedDtfPins = @($pins.DtfPackages | ForEach-Object { $_.Id + '|' + $_.Version + '|' + $_.Sha256 } | Sort-Object) -join "`n"
        $manifestDtfPins = @($toolPins.dtfPackageNugetHashes)
        foreach ($dtfPin in $manifestDtfPins) {
            if ($dtfPin -isnot [Collections.IDictionary] -or (@($dtfPin.Keys | Sort-Object) -join '|') -cne 'id|sha256|version') { throw 'beta_manifest_tool_pins_invalid' }
        }
        $actualDtfPins = @($manifestDtfPins | ForEach-Object { $_.id + '|' + $_.version + '|' + $_.sha256 } | Sort-Object) -join "`n"
        if ($actualDtfPins -cne $expectedDtfPins) { throw 'beta_manifest_tool_pins_invalid' }
        $inventoryName = 'dependency-inventory-' + $ExpectedSourceCommit.Substring(0,12) + '.json'
        $inventoryPath = Join-Path $root ('docs/legal/' + $inventoryName)
        if (-not (Test-Path -LiteralPath $inventoryPath -PathType Leaf) -or
            (Get-FileHash -LiteralPath $inventoryPath -Algorithm SHA256).Hash -cne $json.dependencyInventorySha256.ToUpperInvariant()) {
            throw 'beta_manifest_dependency_inventory_hash_invalid'
        }
        $allowlistPath = Join-Path $root 'tools/signing/OfflineNuGetAllowlist.json'
        if (-not (Test-Path -LiteralPath $allowlistPath -PathType Leaf) -or
            (Get-FileHash -LiteralPath $allowlistPath -Algorithm SHA256).Hash -cne $json.nugetAllowlistSha256.ToUpperInvariant()) {
            throw 'beta_manifest_nuget_allowlist_hash_invalid'
        }
    } elseif ($InternalLocal) {
        $expectedKeys = @('format','channel','distribution','signed','prerelease','version','buildMode','sourceCommit','sourceTree','sdkVersion','dependencyInventorySha256','nugetHashProvider','nugetAllowlistSha256','nugetSourcePackageCount','nugetRestoredPackageCount','toolPins','files')
        if (@($json.Keys | Sort-Object) -join '|' -cne (@($expectedKeys | Sort-Object) -join '|') -or
            $json.format -ne 3 -or $json.channel -cne 'internal-unsigned-prebeta' -or $json.distribution -cne 'local-only' -or $json.buildMode -cne 'internal-local-offline' -or
            $json.signed -isnot [bool] -or $json.signed -ne $false -or $json.prerelease -isnot [bool] -or $json.prerelease -ne $true -or $json.version -cne $ExpectedVersion -or
            $json.sourceCommit -cne $ExpectedSourceCommit -or $json.sourceTree -cne $ExpectedSourceTree -or
            $json.sdkVersion -cne '10.0.401' -or $json.dependencyInventorySha256 -notmatch '^[A-F0-9]{64}$' -or
            $json.nugetAllowlistSha256 -notmatch '^[A-F0-9]{64}$' -or
            ($json.nugetSourcePackageCount -isnot [int] -and $json.nugetSourcePackageCount -isnot [long]) -or
            ($json.nugetRestoredPackageCount -isnot [int] -and $json.nugetRestoredPackageCount -isnot [long]) -or
            $json.nugetSourcePackageCount -lt 1 -or $json.nugetRestoredPackageCount -lt 1 -or $json.nugetRestoredPackageCount -gt $json.nugetSourcePackageCount -or
            $json.nugetHashProvider -isnot [Collections.IDictionary] -or $json.toolPins -isnot [Collections.IDictionary]) { throw 'beta_manifest_internal_identity_invalid' }
        $allowlistPath = Join-Path $root 'tools/signing/OfflineNuGetAllowlist.json'
        if (-not (Test-Path -LiteralPath $allowlistPath -PathType Leaf) -or
            (Get-FileHash -LiteralPath $allowlistPath -Algorithm SHA256).Hash -cne $json.nugetAllowlistSha256.ToUpperInvariant()) { throw 'beta_manifest_nuget_allowlist_hash_invalid' }
    } else {
        $expectedKeys = @('format','channel','signed','prerelease','version','repository','sourceRef','sourceCommit','sourceTree','workflow','workflowRunId','workflowRunAttempt','files')
        if (@($json.Keys | Sort-Object) -join '|' -cne (@($expectedKeys | Sort-Object) -join '|') -or
            $json.format -ne 1 -or $json.channel -cne 'unsigned-beta' -or $json.signed -ne $false -or $json.prerelease -ne $true -or
            $json.version -cne '1.2.26' -or $json.repository -cne 'Mina1399-web/PC-Agent' -or $json.sourceRef -cne 'refs/heads/main' -or
            $json.sourceCommit -cne $ExpectedSourceCommit -or $json.sourceTree -cne $ExpectedSourceTree -or
            $json.workflow -cne 'HostAgent unsigned beta package' -or $json.workflowRunId -notmatch '^\d+$' -or $json.workflowRunAttempt -notmatch '^\d+$') { throw 'beta_manifest_identity_invalid' }
    }
    $expected = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    [long]$totalPayloadLength = 0
    $archiveLimits = Get-UnsignedBetaArchiveLimits
    [long]$maximumPayloadLength = $archiveLimits.MaximumPayloadBytes
    foreach ($row in $json.files) {
        if ($row.Keys.Count -ne 3 -or $row.path -isnot [string]) { throw 'beta_manifest_file_invalid' }
        $null = Assert-UnsignedBetaManifestPath -Name $row.path
        if ($row.path -cnotmatch '^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$' -or $row.path -match '(^|/)\.\.?(/|$)' -or
            $row.path -ieq 'manifest.json' -or ($row.length -isnot [int] -and $row.length -isnot [long]) -or $row.sha256 -isnot [string] -or
            $row.length -lt 0 -or $row.length -gt $maximumPayloadLength -or $row.sha256 -cnotmatch '^[A-Fa-f0-9]{64}$') { throw 'beta_manifest_file_invalid' }
        $fileLength = [long]$row.length
        if ($totalPayloadLength -gt ($maximumPayloadLength - $fileLength)) { throw 'beta_manifest_total_size_invalid' }
        $totalPayloadLength += $fileLength
        $expected.Add($row.path, $row)
    }
    if ($expected.Count -lt 5 -or $expected.Count -gt 12000) { throw 'beta_manifest_file_count_invalid' }
    $treeItems = @(Get-ChildItem -LiteralPath $root -Recurse -Force)
    if ($treeItems.Count -gt 12000 -or @($treeItems | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw 'beta_payload_tree_invalid' }
    foreach ($directory in @($treeItems | Where-Object { $_.PSIsContainer })) {
        $relativeDirectory = [IO.Path]::GetRelativePath($root, $directory.FullName).Replace('\', '/')
        if (-not (@($expected.Keys | Where-Object { $_.StartsWith($relativeDirectory + '/', [StringComparison]::OrdinalIgnoreCase) }).Count)) { throw 'beta_payload_directory_unexpected' }
    }
    $items = @($treeItems | Where-Object { -not $_.PSIsContainer })
    if ($items.Count -ne $expected.Count + 1) { throw 'beta_payload_membership_mismatch' }
    foreach ($file in $items) {
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'beta_payload_reparse_point' }
        $relative = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\', '/')
        if ($relative -ceq 'manifest.json') { continue }
        if (-not $expected.ContainsKey($relative) -or $file.Length -ne $expected[$relative].length -or (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -cne $expected[$relative].sha256.ToUpperInvariant()) { throw 'beta_payload_hash_mismatch' }
        if ($relative -match '(^|/)(signing-input|\.git|bin|obj|secrets|docs/(signing|verification|plans|specs|security)|docs/releases)(/|$)' -or $file.Extension -match '^\.(pfx|key|pem|evtx|etl|trx|pdb)$') { throw 'beta_forbidden_payload' }
    }
    $null = Assert-UnsignedBetaDependencyInventory -PackageRoot $root -ManifestPaths ([string[]]$expected.Keys) -ExpectedSourceCommit $ExpectedSourceCommit -InternalLocal:$InternalLocal
    if ($InternalLocal) {
        $referencePins = Import-PowerShellDataFile (Join-Path $PSScriptRoot 'signing/SubmissionInputs.psd1')
        $referenceAllowlistPath = Join-Path $PSScriptRoot 'signing/OfflineNuGetAllowlist.json'
        $referenceAllowlist = Get-Content -LiteralPath $referenceAllowlistPath -Raw | ConvertFrom-Json -AsHashtable
        $referenceAllowlistSha256 = (Get-FileHash -LiteralPath $referenceAllowlistPath -Algorithm SHA256).Hash
        $null = Assert-UnsignedBetaInternalProvenance -PackageRoot $root -Manifest $json -ManifestPaths ([string[]]$expected.Keys) `
            -ExpectedSourceCommit $ExpectedSourceCommit -ExpectedToolPins $referencePins -ExpectedAllowlist $referenceAllowlist `
            -ExpectedAllowlistSha256 $referenceAllowlistSha256
    }
    foreach ($required in @('HostAgent.msi','README-FIRST.txt','LICENSE','manifest.json','docs/operations/unsigned-beta.md','docs/operations/privacy.md','docs/legal/distribution-components-2026-10-25.md','docs/legal/dependencies.md','Service/HostAgent.Service.exe','Helper/HostAgent.Helper.exe','Cli/HostAgent.Cli.exe','Desktop/HostAgent.Desktop.exe')) {
        if ($required -ceq 'manifest.json') { continue }
        if (-not $expected.ContainsKey($required)) { throw 'beta_required_file_missing' }
    }
    Assert-UnsignedBetaActivationTools -Version $ExpectedVersion -ManifestPaths ([string[]]$expected.Keys) -InternalLocal:$InternalLocal -OfflineDevVm:$OfflineDevVm
    if (@($expected.Keys | Where-Object { $_ -match '^docs/legal/wix-source-[a-f0-9]{40}\.zip$' }).Count -ne 1) { throw 'beta_wix_source_missing' }
    $readme = Get-Content -LiteralPath (Join-Path $root 'README-FIRST.txt') -Raw
    if ($InternalLocal) {
        if ($readme -cnotmatch ('(?m)^Host Agent ' + [regex]::Escape($ExpectedVersion) + ' — INTERNAL UNSIGNED PREBETA\r?$') -or $readme -notmatch 'not approved for public distribution' -or
            $readme -notmatch 'Do not bypass Windows protections' -or $readme -notmatch 'HOSTAGENT_INSTALL_ACK=YES') { throw 'beta_disclosure_invalid' }
    } elseif ($readme -notmatch ([regex]::Escape($ExpectedVersion) + ' beta') -or $readme -notmatch 'UNSIGNED PRE-RELEASE' -or $readme -notmatch 'Do not disable or bypass Windows protections' -or $readme -notmatch 'HOSTAGENT_INSTALL_ACK=YES') { throw 'beta_disclosure_invalid' }
    if ((Get-AuthenticodeSignature -LiteralPath (Join-Path $root 'HostAgent.msi')).Status -ne 'NotSigned') { throw 'beta_unsigned_state_invalid' }
    $inspection = (& (Join-Path $PSScriptRoot 'Test-Installer.ps1') -PackagePath $root -ArtifactOnly -UnsignedBeta | Out-String) | ConvertFrom-Json
    if (-not $inspection.valid -or $inspection.devVmGuard -or $inspection.devVmIdentityStatus -cne 'NOTRUN' -or -not $inspection.unsignedBeta -or
        $inspection.productCode -notmatch '^\{[A-F0-9-]{36}\}$' -or $inspection.upgradeCode -cne '{E839C131-FD8D-45AA-927E-A2364BD39AE2}' -or
        $inspection.productVersion -cne $json.version) { throw 'beta_installer_tables_invalid' }
    $installedPayload = @($json.files | Where-Object { $_.path -ceq 'LICENSE' -or $_.path -cmatch '^(Service|Helper|Cli|Desktop|docs)/' } | ForEach-Object { $_.path })
    $actualInstalled = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($path in $inspection.installedPaths) { if (-not $actualInstalled.Add($path)) { throw 'beta_installer_payload_mismatch' } }
    if (-not $actualInstalled.SetEquals([string[]]$installedPayload)) { throw 'beta_installer_payload_mismatch' }
    if ($ArchivePath) {
        $fullArchivePath = [IO.Path]::GetFullPath($ArchivePath)
        $archiveStream = $null
        $archive = $null
        try {
            $archiveStream = [IO.File]::Open($fullArchivePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
            Assert-UnsignedBetaArchiveSize -Length $archiveStream.Length
            $declaredEntryCount = Read-UnsignedBetaArchiveEntryCountFromStream -Stream $archiveStream
            $archiveStream.Position = 0
            $archive = [IO.Compression.ZipArchive]::new($archiveStream, [IO.Compression.ZipArchiveMode]::Read, $true)
            if ($archive.Entries.Count -ne $declaredEntryCount) { throw 'beta_archive_invalid' }
            $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            $seenFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($entry in $archive.Entries) {
                $entryPath = Assert-UnsignedBetaArchiveEntry -Name $entry.FullName -ExpectedPaths ([string[]]@($expected.Keys) + 'manifest.json')
                if (-not $seen.Add($entry.FullName)) { throw 'beta_archive_duplicate' }
                if ($entryPath.IsDirectory) { continue }
                if (($entry.ExternalAttributes -shr 16 -band 0xF000) -eq 0xA000) { throw 'beta_archive_reparse_point' }
                if (-not $seenFiles.Add($entryPath.Path)) { throw 'beta_archive_duplicate' }
                if ($entryPath.Path -ceq 'manifest.json') { $wantedLength = $bytes.Length; $wantedHash = $ExpectedManifestSha256.ToUpperInvariant() }
                else { $wantedLength = $expected[$entryPath.Path].length; $wantedHash = $expected[$entryPath.Path].sha256.ToUpperInvariant() }
                if ($entry.Length -ne $wantedLength) { throw 'beta_archive_length_mismatch' }
                $stream = $entry.Open(); $sha = [Security.Cryptography.SHA256]::Create()
                try { $actualHash = [Convert]::ToHexString($sha.ComputeHash($stream)) } finally { $sha.Dispose(); $stream.Dispose() }
                if ($actualHash -cne $wantedHash) { throw 'beta_archive_hash_mismatch' }
            }
            if ($seenFiles.Count -ne $expected.Count + 1) { throw 'beta_archive_membership_invalid' }
        } finally {
            if ($null -ne $archive) { $archive.Dispose() }
            if ($null -ne $archiveStream) { $archiveStream.Dispose() }
        }
    }
    $resultChannel = if ($InternalLocal) { 'internal-unsigned-prebeta' } else { 'unsigned-beta' }
    $result = [ordered]@{ status='PASS'; channel=$resultChannel; distribution=$(if($InternalLocal){'local-only'}else{'workflow-artifact'}); version=$json.version; sourceCommit=$json.sourceCommit; sourceTree=$json.sourceTree; productCode=$inspection.productCode; upgradeCode=$inspection.upgradeCode; productVersion=$inspection.productVersion; files=$expected.Count; manifestSha256=$ExpectedManifestSha256.ToUpperInvariant(); archiveChecked=[bool]$ArchivePath; installerExecuted=$false }
    if ($OfflineDevVm) { $result.buildMode = 'offline-dev-vm' }
    $result | ConvertTo-Json -Compress
    exit 0
} catch {
    $code = [string]$_.Exception.Message
    if ($code -notmatch '^beta_[a-z_]+$') { $code = 'beta_artifact_validation_failed' }
    [Console]::Error.WriteLine($code)
    exit 1
}
