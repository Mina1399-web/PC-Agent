#requires -Version 7.0
<#
.SYNOPSIS
Builds an unsigned 1.2.20 package in the approved DEV VM, or in a distinct local-only prebeta mode.
.DESCRIPTION
The default FullBuild path verifies the real DEV VM identity, exact clean source commit/tree, pinned installer inputs, local NuGet feed, and a pre-existing ACL-restricted output root. InternalLocal is a separate owner-controlled MinaPC path under a protected local profile directory; it retains exact-source/CI, SDK, NuGet allowlist/content-hash, WiX/DTF and MSI validation but emits a local-only receipt and never uploads or publishes. RestoreOnly verifies the same VM/source and pinned NuGet restore inputs, then exits before WiX or package generation. No mode installs or executes the MSI or signs files.
.PARAMETER OutputRoot
Existing local fixed-volume directory, owned by the current VM account, with a protected DACL granting FullControl only to that account, SYSTEM, and BUILTIN\Administrators.
.PARAMETER PackagePath
FullBuild: new direct child of OutputRoot. Its leaf name must be HostAgent-<label>. RestoreOnly: the package directory is not created; the typed restore receipt is written beside this proposed path.
.PARAMETER OfflineNuGetSource
Existing local plain directory containing only approved .nupkg files. Every package identity, version, SHA-256 and NuGet content hash must match the source-pinned allowlist; restore uses an empty isolated cache and a single local source.
.PARAMETER WixToolPackagePath
Local WiX CLI NuGet package pinned by version, package SHA-256, executable SHA-256 and CLI assembly SHA-256.
.PARAMETER WixSdkPackagePath
Local WiX SDK NuGet package pinned by version, package SHA-256 and SDK target asset hashes.
.PARAMETER WixUtilExtensionPackagePath
Local WiX Util extension NuGet package pinned by version, package SHA-256 and extension assembly SHA-256.
.PARAMETER ExpectedSourceCommit
Exact reviewed Git commit expected for this build.
.PARAMETER ExpectedSourceTree
Exact Git tree for ExpectedSourceCommit.
.PARAMETER RestoreOnly
Run the pinned offline restore and verify its assets, without building or creating package artifacts.
.PARAMETER InternalLocal
Build the pinned unsigned package into a new child of the protected current-user local prebeta directory. The VM-only identity check is not used in this explicit local mode; all dependency and installer checks remain.
#>
[CmdletBinding(DefaultParameterSetName = 'FullBuild')]
param(
    [Parameter(Mandatory, ParameterSetName = 'FullBuild')]
    [Parameter(Mandatory, ParameterSetName = 'RestoreOnly')]
    [Parameter(Mandatory, ParameterSetName = 'InternalLocal')]
    [string]$PackagePath,
    [Parameter(Mandatory, ParameterSetName = 'FullBuild')]
    [Parameter(Mandatory, ParameterSetName = 'RestoreOnly')]
    [Parameter(Mandatory, ParameterSetName = 'InternalLocal')]
    [string]$OutputRoot,
    [Parameter(Mandatory, ParameterSetName = 'FullBuild')][Parameter(Mandatory, ParameterSetName = 'InternalLocal')][string]$WixToolPackagePath,
    [Parameter(Mandatory, ParameterSetName = 'FullBuild')][Parameter(Mandatory, ParameterSetName = 'InternalLocal')][string]$WixSdkPackagePath,
    [Parameter(Mandatory, ParameterSetName = 'FullBuild')][Parameter(Mandatory, ParameterSetName = 'InternalLocal')][string]$WixUtilExtensionPackagePath,
    [Parameter(Mandatory, ParameterSetName = 'FullBuild')][Parameter(Mandatory, ParameterSetName = 'InternalLocal')][string]$DtfRoot,
    [Parameter(Mandatory, ParameterSetName = 'FullBuild')][Parameter(Mandatory, ParameterSetName = 'InternalLocal')][string]$WixSourceArchive,
    [Parameter(Mandatory, ParameterSetName = 'FullBuild')]
    [Parameter(Mandatory, ParameterSetName = 'RestoreOnly')]
    [Parameter(Mandatory, ParameterSetName = 'InternalLocal')]
    [string]$OfflineNuGetSource,
    [Parameter(Mandatory, ParameterSetName = 'FullBuild')]
    [Parameter(Mandatory, ParameterSetName = 'RestoreOnly')]
    [Parameter(Mandatory, ParameterSetName = 'InternalLocal')]
    [string]$ExpectedSourceCommit,
    [Parameter(Mandatory, ParameterSetName = 'FullBuild')]
    [Parameter(Mandatory, ParameterSetName = 'RestoreOnly')]
    [Parameter(Mandatory, ParameterSetName = 'InternalLocal')]
    [string]$ExpectedSourceTree,
    [Parameter(Mandatory, ParameterSetName = 'RestoreOnly')]
    [switch]$RestoreOnly,
    [Parameter(Mandatory, ParameterSetName = 'InternalLocal')]
    [switch]$InternalLocal,
    [string]$Version = '1.2.20'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'signing/OfflineUnsignedBeta.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'UnsignedBetaValidation.psm1') -Force

function Get-OfflineSourceState {
    param([Parameter(Mandatory)][string]$SourceRoot)
    $commit = (& git -C $SourceRoot rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'beta_offline_source_identity_invalid' }
    $tree = (& git -C $SourceRoot rev-parse 'HEAD^{tree}').Trim()
    if ($LASTEXITCODE -ne 0) { throw 'beta_offline_source_identity_invalid' }
    $status = (& git -C $SourceRoot status --porcelain --untracked-files=all) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw 'beta_offline_source_identity_invalid' }
    return [pscustomobject]@{ Commit = $commit; Tree = $tree; Status = $status }
}

$work = $null
$nugetSnapshot = $null
$preserveLockedWork = $false
$stage = 'offline_preflight'
$priorDotnetTelemetry = $env:DOTNET_CLI_TELEMETRY_OPTOUT
$priorDotnetNoLogo = $env:DOTNET_NOLOGO
$priorDotnetFirstRun = $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE
try {
    $source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\', '/')
    Assert-UnsignedBetaPackageVersion -Version $Version -InternalLocal:$InternalLocal -OfflineDevVm:(-not $InternalLocal)
    if ($env:GITHUB_ACTIONS -or $env:RUNNER_ENVIRONMENT) { throw 'beta_offline_github_environment_forbidden' }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

    $currentSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $sourceState = Get-OfflineSourceState -SourceRoot $source
    $commit = $sourceState.Commit
    $tree = $sourceState.Tree
    Assert-OfflineSourceIdentity -ExpectedCommit $ExpectedSourceCommit -ExpectedTree $ExpectedSourceTree -ActualCommit $commit -ActualTree $tree -Status $sourceState.Status

    $vm = $null
    if ($InternalLocal) {
        if (-not [OperatingSystem]::IsWindows() -or [Environment]::MachineName -cne 'MINAPC' -or $env:GITHUB_ACTIONS -ceq 'true' -or -not [string]::IsNullOrWhiteSpace($env:RUNNER_ENVIRONMENT) -or
            (& git -C $source branch --show-current).Trim() -cne 'main') { throw 'beta_internal_context_invalid' }
        Import-Module (Join-Path $PSScriptRoot 'InternalUnsignedBeta.psm1') -Force
        $internalRoot = Get-InternalUnsignedBetaRoot
        if ([IO.Path]::GetFullPath($OutputRoot).TrimEnd('\', '/') -cne $internalRoot.TrimEnd('\', '/')) { throw 'beta_internal_output_path_invalid' }
        & (Join-Path $PSScriptRoot 'Test-UnsignedBetaChecks.ps1') -Repository $source -Commit $commit -InternalLocal
        if ($LASTEXITCODE -ne 0) { throw 'beta_internal_source_checks_failed' }
    } else {
        $vm = Get-OfflineDevVmEvidence
    }

    Assert-OfflineRestrictedDirectory -LiteralPath $OutputRoot -CurrentSid $currentSid -RequireProtectedDacl
    Assert-OfflinePackagePath -PackagePath $PackagePath -OutputRoot $OutputRoot -SourcePath $source
    $pins = $null
    if (-not $RestoreOnly) { $pins = Import-PowerShellDataFile (Join-Path $PSScriptRoot 'signing/SubmissionInputs.psd1') }
    $nugetAllowlistPath = Join-Path $PSScriptRoot 'signing/OfflineNuGetAllowlist.json'
    $nugetAllowlist = Get-Content -LiteralPath $nugetAllowlistPath -Raw | ConvertFrom-Json -AsHashtable
    $nugetAllowlistSha = (Get-FileHash -LiteralPath $nugetAllowlistPath -Algorithm SHA256).Hash
    $dotnetCommand = Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1
    $dotnetPath = [IO.Path]::GetFullPath($dotnetCommand.Source)
    $dotnetRoot = [IO.Path]::GetDirectoryName($dotnetPath)
    $dotnetVersion = (& $dotnetPath --version).Trim()
    if ($LASTEXITCODE -ne 0 -or $dotnetVersion -cne [string]$nugetAllowlist.hashProvider.sdkVersion) { throw 'beta_offline_sdk_invalid' }
    $nugetHashProvider = Get-OfflineNuGetHashProvider -DotNetRoot $dotnetRoot -DotNetVersion $dotnetVersion -Allowlist $nugetAllowlist
    $nugetSourceInventory = Assert-OfflineNuGetSource -LiteralPath $OfflineNuGetSource -Allowlist $nugetAllowlist -HashProvider $nugetHashProvider
    $restoreOnlyReceiptPath = [IO.Path]::GetFullPath($PackagePath) + '-restore-only-receipt.json'
    if ($RestoreOnly) {
        Assert-OfflinePlainPath -LiteralPath $restoreOnlyReceiptPath -AllowMissingLeaf
        if (Test-Path -LiteralPath $restoreOnlyReceiptPath) { throw 'beta_offline_restore_receipt_exists' }
    }
    $toolPins = $null
    if (-not $RestoreOnly) {
        $toolPins = Assert-OfflinePinnedDependencies -WixToolPackagePath $WixToolPackagePath -WixSdkPackagePath $WixSdkPackagePath -WixUtilExtensionPackagePath $WixUtilExtensionPackagePath -DtfRoot $DtfRoot -WixSourceArchive $WixSourceArchive -Pins $pins
    }
    $wixRuntime = $null
    if (-not $RestoreOnly) {
        $dotnetRuntimeOutput = @(& $dotnetPath --list-runtimes 2>&1)
        if ($LASTEXITCODE -ne 0) { throw 'beta_offline_wix_runtime_invalid' }
        $wixRuntime = ConvertTo-OfflineWixRuntimeEvidence -DotNetRoot $dotnetRoot -RuntimeOutput $dotnetRuntimeOutput
    }

    $layout = Get-OfflineWorkLayout -OutputRoot $OutputRoot
    $work = $layout.Work
    $null = New-Item -ItemType Directory -Path $work
    Assert-OfflineRestrictedDirectory -LiteralPath $work -CurrentSid $currentSid
    $nugetPackages = $layout.NuGetPackages
    $null = New-Item -ItemType Directory -Path $nugetPackages
    Assert-OfflineRestrictedDirectory -LiteralPath $nugetPackages -CurrentSid $currentSid
    $nugetSnapshot = Copy-OfflineNuGetSourceSnapshot -SourcePath $OfflineNuGetSource -SnapshotPath (Join-Path $work 'verified-nuget-feed') -Allowlist $nugetAllowlist -HashProvider $nugetHashProvider -CurrentSid $currentSid
    $verifiedNugetSource = $nugetSnapshot.Path
    $nugetSnapshot.Lease.VerifyLockedSnapshot()
    $verifiedNugetInventory = $nugetSnapshot.Inventory
    $originalPackages = @($nugetSourceInventory.Packages | ForEach-Object { ([string]$_.id).ToLowerInvariant() + '/' + [string]$_.version + '/' + [string]$_.archiveSha256 + '/' + [string]$_.archiveSha512 + '/' + [string]$_.nugetContentHash } | Sort-Object)
    $verifiedPackages = @($verifiedNugetInventory.Packages | ForEach-Object { ([string]$_.id).ToLowerInvariant() + '/' + [string]$_.version + '/' + [string]$_.archiveSha256 + '/' + [string]$_.archiveSha512 + '/' + [string]$_.nugetContentHash } | Sort-Object)
    if ($nugetSourceInventory.FileCount -ne $verifiedNugetInventory.FileCount -or
        [string]::Join("`n", $originalPackages) -cne [string]::Join("`n", $verifiedPackages)) { throw 'beta_offline_nuget_snapshot_mismatch' }
    $nugetSourceInventory = $verifiedNugetInventory
    if (-not $RestoreOnly) {
        $wixToolRoot = Join-Path $work 'wix-tool'
        $wixSdkRoot = Join-Path $work 'wix-sdk'
        $wixUtilRoot = Join-Path $work 'wix-util'
        foreach ($directory in @($wixToolRoot, $wixSdkRoot, $wixUtilRoot)) { $null = New-Item -ItemType Directory -Path $directory }
        [IO.Compression.ZipFile]::ExtractToDirectory($WixToolPackagePath, $wixToolRoot)
        [IO.Compression.ZipFile]::ExtractToDirectory($WixSdkPackagePath, $wixSdkRoot)
        [IO.Compression.ZipFile]::ExtractToDirectory($WixUtilExtensionPackagePath, $wixUtilRoot)
        $wixPath = Join-Path $wixToolRoot 'tools/net6.0/any/wix.exe'
        $wixExecutablePin = @($pins.WixToolPackage.Assets | Where-Object Path -CEQ 'tools/net6.0/any/wix.exe')
        $wixExtensionPin = @($pins.WixUtilExtensionPackage.Assets | Where-Object Path -CEQ 'wixext5/WixToolset.Util.wixext.dll')
        if ($wixExecutablePin.Count -ne 1 -or $wixExtensionPin.Count -ne 1) { throw 'beta_offline_wix_asset_pin_invalid' }
        $wixUtilExtensionPath = Join-Path $wixUtilRoot $wixExtensionPin[0].Path.Replace('/', [IO.Path]::DirectorySeparatorChar)
        foreach ($spec in @(@{ Root = $wixToolRoot; Pin = $pins.WixToolPackage }, @{ Root = $wixSdkRoot; Pin = $pins.WixSdkPackage }, @{ Root = $wixUtilRoot; Pin = $pins.WixUtilExtensionPackage })) {
            foreach ($asset in $spec.Pin.Assets) {
                $assetPath = Join-Path $spec.Root ($asset.Path.Replace('/', [IO.Path]::DirectorySeparatorChar))
                if (-not (Test-Path -LiteralPath $assetPath -PathType Leaf) -or (Get-FileHash -LiteralPath $assetPath -Algorithm SHA256).Hash -cne $asset.Sha256) { throw 'beta_dependency_asset_hash_mismatch' }
            }
        }
        $versionResult = Invoke-OfflineWixProcess -DotNetRoot $wixRuntime.DotNetRoot -Invocation {
            $output = @(& $wixPath --version 2>&1)
            $exitCode = $LASTEXITCODE
            [pscustomobject]@{ Output = $output; ExitCode = $exitCode }
        }
        $null = Assert-OfflineWixVersion -Output $versionResult.Output -ExitCode $versionResult.ExitCode -Pins $pins
    }
    $restoreConfig = Join-Path $work 'NuGet.Config'
    $escapedSource = [Security.SecurityElement]::Escape($verifiedNugetSource)
    $config = '<?xml version="1.0" encoding="utf-8"?><configuration><packageSources><clear/><add key="offline" value="' + $escapedSource + '" /></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>'
    [IO.File]::WriteAllText($restoreConfig, $config, [Text.UTF8Encoding]::new($false))

    $stage = 'offline_restore'
    $restoreSourceInventory = Assert-OfflineNuGetSource -LiteralPath $verifiedNugetSource -Allowlist $nugetAllowlist -HashProvider $nugetHashProvider
    $restorePackages = @($restoreSourceInventory.Packages | ForEach-Object { ([string]$_.id).ToLowerInvariant() + '/' + [string]$_.version + '/' + [string]$_.archiveSha256 + '/' + [string]$_.archiveSha512 + '/' + [string]$_.nugetContentHash } | Sort-Object)
    $snapshotPackages = @($verifiedNugetInventory.Packages | ForEach-Object { ([string]$_.id).ToLowerInvariant() + '/' + [string]$_.version + '/' + [string]$_.archiveSha256 + '/' + [string]$_.archiveSha512 + '/' + [string]$_.nugetContentHash } | Sort-Object)
    if ($restoreSourceInventory.FileCount -ne $verifiedNugetInventory.FileCount -or
        [string]::Join("`n", $restorePackages) -cne [string]::Join("`n", $snapshotPackages)) { throw 'beta_offline_nuget_snapshot_mismatch' }
    & $dotnetPath restore (Join-Path $source 'HostAgent.sln') --nologo --verbosity minimal --force --runtime win-x64 -p:SelfContained=true --packages $nugetPackages --source $verifiedNugetSource --configfile $restoreConfig
    if ($LASTEXITCODE -ne 0) { throw 'beta_offline_restore_failed' }
    $restoreInventory = Assert-OfflineRestoredPackages -SourceRoot $source -PackageCache $nugetPackages -Allowlist $nugetAllowlist -HashProvider $nugetHashProvider
    $nugetSnapshot.Lease.VerifyLockedSnapshot()
    $nugetSnapshot.Lease.RestoreOriginalSecurity()

    if ($RestoreOnly) {
        $stage = 'offline_restore_only_verification'
        if (-not $nugetSnapshot.Lease.SecurityRestored -or $nugetSnapshot.Lease.FullyLockedAndVerified) { throw 'beta_offline_nuget_snapshot_restore_state_invalid' }
        $restoredSnapshotInventory = Assert-OfflineNuGetSource -LiteralPath $verifiedNugetSource -Allowlist $nugetAllowlist -HashProvider $nugetHashProvider
        $restoredSnapshotPackages = @($restoredSnapshotInventory.Packages | ForEach-Object { ([string]$_.id).ToLowerInvariant() + '/' + [string]$_.version + '/' + [string]$_.archiveSha256 + '/' + [string]$_.archiveSha512 + '/' + [string]$_.nugetContentHash } | Sort-Object)
        if ($restoredSnapshotInventory.FileCount -ne $verifiedNugetInventory.FileCount -or
            [string]::Join("`n", $restoredSnapshotPackages) -cne [string]::Join("`n", $verifiedPackages)) { throw 'beta_offline_nuget_snapshot_mismatch' }
        $stage = 'restore_only_receipt'
        $null = Assert-OfflineSourceIdentityStable -ExpectedCommit $commit -ExpectedTree $tree -IdentityReader { Get-OfflineSourceState -SourceRoot $source }
        Assert-OfflinePlainPath -LiteralPath $restoreOnlyReceiptPath -AllowMissingLeaf
        if (Test-Path -LiteralPath $restoreOnlyReceiptPath) { throw 'beta_offline_restore_receipt_exists' }
        $restoreReceipt = [ordered]@{
            format = 1; receiptType = 'HostAgent.OfflineRestoreOnly'; status = 'OFFLINE_RESTORE_ONLY_SUCCEEDED'; buildMode = 'offline-restore-only'
            version = $Version; sourceCommit = $commit; sourceTree = $tree; sdkVersion = $dotnetVersion
            verifiedVm = [ordered]@{ computerName = $vm.ComputerName; model = $vm.Model; productUuid = $vm.ProductUuid; guestServiceStatus = $vm.VBoxServiceStatus; elevated = [bool]$vm.IsAdministrator }
            nugetAllowlistSha256 = $nugetAllowlistSha
            nugetHashProvider = $nugetHashProvider.Evidence
            nugetSourcePackageCount = [int]$nugetSourceInventory.PackageCount; nugetRestoredPackageCount = [int]$restoreInventory.PackageCount
            nugetSnapshotPackagesSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes([string]::Join("`n", $verifiedPackages))))
            restoredPackageKeys = @($restoreInventory.PackageKeys)
            restoreCompleted = $true; restoredAssetsAndPackageHashesVerified = $true; snapshotDescriptorRestored = [bool]$nugetSnapshot.Lease.SecurityRestored
            publishExecuted = $false; packageDirectoryCreated = $false; wixInvoked = $false; msiCreated = $false; zipCreated = $false
            installerExecuted = $false; uploaded = $false; released = $false; signedArtifact = $false
        }
        $restoreReceiptBytes = [Text.UTF8Encoding]::new($false).GetBytes(($restoreReceipt | ConvertTo-Json -Depth 6))
        $restoreReceiptStream = [IO.FileStream]::new($restoreOnlyReceiptPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $restoreReceiptStream.Write($restoreReceiptBytes, 0, $restoreReceiptBytes.Length); $restoreReceiptStream.Flush($true) }
        finally { $restoreReceiptStream.Dispose() }
        Assert-OfflinePlainPath -LiteralPath $restoreOnlyReceiptPath
        $receiptSha = (Get-FileHash -LiteralPath $restoreOnlyReceiptPath -Algorithm SHA256).Hash
        [ordered]@{ status = $restoreReceipt.status; receiptType = $restoreReceipt.receiptType; buildMode = $restoreReceipt.buildMode; sourceCommit = $commit; sourceTree = $tree; sdkVersion = $dotnetVersion; nugetHashProvider = $nugetHashProvider.Evidence; nugetAllowlistSha256 = $nugetAllowlistSha; nugetSourcePackageCount = $restoreReceipt.nugetSourcePackageCount; nugetRestoredPackageCount = $restoreReceipt.nugetRestoredPackageCount; restoredPackageKeys = $restoreReceipt.restoredPackageKeys; snapshotDescriptorRestored = $restoreReceipt.snapshotDescriptorRestored; receiptPath = $restoreOnlyReceiptPath; receiptSha256 = $receiptSha; publishExecuted = $false; wixInvoked = $false; msiCreated = $false; zipCreated = $false } | ConvertTo-Json -Compress
        return
    }

    $stage = 'publish'
    $payload = Join-Path $work 'release-payload'
    $null = New-Item -ItemType Directory -Path $payload
    foreach ($project in @('Service', 'Helper', 'Cli', 'Desktop')) {
        & dotnet publish (Join-Path $source "src/HostAgent.$project/HostAgent.$project.csproj") --configuration Release --runtime win-x64 --self-contained true -m:1 --no-restore -p:UseSharedCompilation=false -p:DebugType=None -p:DebugSymbols=false -p:Version=$Version -p:IncludeSourceRevisionInInformationalVersion=false --output (Join-Path $payload $project)
        if ($LASTEXITCODE -ne 0) { throw 'beta_offline_publish_failed' }
    }
    & (Join-Path $PSScriptRoot 'installer/Set-ServiceEventMessages.ps1') -ServicePublishDirectory (Join-Path $payload 'Service')
    Copy-Item -LiteralPath (Join-Path $source 'LICENSE') -Destination (Join-Path $payload 'LICENSE')

    $null = New-Item -ItemType Directory -Path $PackagePath
    Assert-OfflineRestrictedDirectory -LiteralPath $PackagePath -CurrentSid $currentSid
    foreach ($name in @('Service', 'Helper', 'Cli', 'Desktop', 'LICENSE')) {
        Copy-Item -LiteralPath (Join-Path $payload $name) -Destination $PackagePath -Recurse
    }
    $betaDocs = Join-Path $PackagePath 'docs'
    $null = New-Item -ItemType Directory -Path (Join-Path $betaDocs 'operations')
    $null = New-Item -ItemType Directory -Path (Join-Path $betaDocs 'legal')
    foreach ($name in @('privacy.md', 'unsigned-beta.md')) {
        Copy-Item -LiteralPath (Join-Path $source ('docs/operations/' + $name)) -Destination (Join-Path $betaDocs 'operations')
    }
    $legalFiles = @('wix-5.0.2-LICENSE.txt','windowsdesktop-runtime-10.0.12-LICENSE.txt','sqlitepclraw-2.1.12-LICENSE.txt','efcore-10.0.12-LICENSE.txt','dotnet-runtime-10.0.12-THIRD-PARTY-NOTICES.txt','dotnet-runtime-10.0.12-LICENSE.txt','distribution-components-2026-10-25.md','dependencies.md')
    foreach ($name in $legalFiles) {
        $legalSource = Join-Path $source ('docs/legal/' + $name)
        if (-not (Test-Path -LiteralPath $legalSource -PathType Leaf)) { throw 'beta_legal_notice_missing' }
        Copy-Item -LiteralPath $legalSource -Destination (Join-Path $betaDocs 'legal')
    }
    $sourceArchiveName = 'wix-source-' + $pins.WixSourceCommit + '.zip'
    Copy-Item -LiteralPath $WixSourceArchive -Destination (Join-Path $betaDocs ('legal/' + $sourceArchiveName))

    $stage = 'dependency_inventory'
    $inventoryName = 'dependency-inventory-' + $commit.Substring(0,12) + '.json'
    $inventoryPath = Join-Path $PackagePath ('docs/legal/' + $inventoryName)
    $inventory = & (Join-Path $PSScriptRoot 'New-SigningDependencyInventory.ps1') -SourcePath $source -SourceCommit $commit -PackagePath $PackagePath -OutputPath $inventoryPath -InternalLocal:$InternalLocal
    if ($inventory.status -cne 'written') { throw 'beta_inventory_failed' }

    $stage = 'custom_action'
    . (Join-Path $PSScriptRoot 'installer/Build-InstallerAction.ps1')
    . (Join-Path $PSScriptRoot 'installer/New-InstallerSource.ps1')
    $action = Build-HostAgentInstallerAction -WorkDirectory $work -DtfRoot $DtfRoot -Version $Version
    $stage = 'msi'
    $xml = New-HostAgentInstallerSource -PackageRoot $PackagePath -Version $Version -EmbeddedActionPath $action.EmbeddedPath -Channel UnsignedBeta
    $wxs = Join-Path $work 'Product.wxs'
    [IO.File]::WriteAllText($wxs, $xml, [Text.UTF8Encoding]::new($false))
    $wixBuildResult = Invoke-OfflineWixProcess -DotNetRoot $wixRuntime.DotNetRoot -Invocation {
        $output = @(& $wixPath build $wxs -arch x64 -ext $wixUtilExtensionPath -pdbtype none -out (Join-Path $PackagePath 'HostAgent.msi') 2>&1)
        $exitCode = $LASTEXITCODE
        [pscustomobject]@{ Output = $output; ExitCode = $exitCode }
    }
    foreach ($line in $wixBuildResult.Output) { Write-Output $line }
    if ($wixBuildResult.ExitCode -ne 0) { throw 'beta_msi_build_failed' }

    $tools = Join-Path $PackagePath 'tools'
    $null = New-Item -ItemType Directory -Path $tools
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Test-UnsignedBeta.ps1') -Destination $tools
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'UnsignedBetaValidation.psm1') -Destination $tools
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Test-Installer.ps1') -Destination $tools
    if ($InternalLocal -and $Version -cin @('1.2.22','1.2.23','1.2.24','1.2.25','1.2.26')) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-UnsignedBeta.ps1') -Destination $tools }
    $pinFolder = Join-Path $tools 'signing'
    $null = New-Item -ItemType Directory -Path $pinFolder
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'signing/SubmissionInputs.psd1') -Destination $pinFolder
    Copy-Item -LiteralPath $nugetAllowlistPath -Destination $pinFolder
    $readme = if ($InternalLocal) { @"
Host Agent $Version — INTERNAL UNSIGNED PREBETA

This package is for owner-controlled local validation only. It is not approved for public distribution or redistribution. It is unsigned; do not bypass Windows protections, security policy, Smart App Control, Defender, Code Integrity or UAC. If Windows blocks it, stop and preserve the block evidence.

Verify this receipt and all package hashes before use. Installation is per-machine and requires ordinary Windows Installer/UAC authorization and the existing explicit HOSTAGENT_INSTALL_ACK=YES acknowledgement. Neither this local build channel nor its receipt authorizes installation.

Source commit: $commit
Source tree:  $tree
Build mode:   internal-local-offline
$(if ($Version -cin @('1.2.22','1.2.23','1.2.24','1.2.25','1.2.26')) { 'Use only the verified tools/Install-UnsignedBeta.ps1 wrapper with -InternalLocal, not direct MSI execution.' })
"@ } else { @"
Host Agent 1.2.20 beta — UNSIGNED PRE-RELEASE

This is an experimental volunteer-test build. It is not a stable release and has not been digitally signed. Windows may show an unknown-publisher warning or block the application. Do not disable or bypass Windows protections, security policy, Smart App Control, Defender, Code Integrity or UAC. If Windows blocks it, stop and use the feedback link on the official release page.

Before installation, verify the external SHA-256 receipt and read docs/operations/unsigned-beta.md and docs/operations/privacy.md. Installation is per-machine and uses the ordinary Windows Installer/UAC authorization flow. The installer requires the explicit HOSTAGENT_INSTALL_ACK=YES acknowledgement described in the testing guide; this does not grant administrator rights or bypass Windows authorization.

Source commit: $commit
Source tree:  $tree
Build mode:   offline-dev-vm

This local artifact has not been published or approved for installation. Treat the adjacent receipt as local source/artifact evidence only.
"@ }
    [IO.File]::WriteAllText((Join-Path $PackagePath 'README-FIRST.txt'), $readme, [Text.UTF8Encoding]::new($false))

    $stage = 'manifest'
    $files = @(foreach ($file in Get-ChildItem -LiteralPath $PackagePath -File -Recurse | Sort-Object FullName) {
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'beta_reparse_point' }
        [ordered]@{ path = [IO.Path]::GetRelativePath($PackagePath, $file.FullName).Replace('\', '/'); length = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
    })
    $manifestPath = Join-Path $PackagePath 'manifest.json'
    if ($InternalLocal) {
        $manifest = [ordered]@{
            format = 3; channel = 'internal-unsigned-prebeta'; distribution = 'local-only'; signed = $false; prerelease = $true; version = $Version
            buildMode = 'internal-local-offline'; sourceCommit = $commit; sourceTree = $tree
            sdkVersion = $dotnetVersion; dependencyInventorySha256 = [string]$inventory.sha256
            nugetHashProvider = $nugetHashProvider.Evidence
            nugetAllowlistSha256 = $nugetAllowlistSha; nugetSourcePackageCount = [int]$nugetSourceInventory.PackageCount
            nugetRestoredPackageCount = [int]$restoreInventory.PackageCount; toolPins = $toolPins; files = $files
        } | ConvertTo-Json -Depth 8
    } else {
        $manifest = [ordered]@{
            format = 2; channel = 'unsigned-beta'; signed = $false; prerelease = $true; version = $Version
            buildMode = 'offline-dev-vm'; sourceCommit = $commit; sourceTree = $tree
            sdkVersion = $dotnetVersion; dependencyInventorySha256 = [string]$inventory.sha256
            nugetHashProvider = $nugetHashProvider.Evidence
            nugetAllowlistSha256 = $nugetAllowlistSha; nugetSourcePackageCount = [int]$nugetSourceInventory.PackageCount
            nugetRestoredPackageCount = [int]$restoreInventory.PackageCount; toolPins = $toolPins; files = $files
        } | ConvertTo-Json -Depth 8
    }
    [IO.File]::WriteAllText($manifestPath, $manifest, [Text.UTF8Encoding]::new($false))
    $manifestSha = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash

    $stage = 'artifact_validation'
    $validatorArgs = @{ PackagePath = $PackagePath; ExpectedSourceCommit = $commit; ExpectedSourceTree = $tree; ExpectedManifestSha256 = $manifestSha }
    if ($InternalLocal) { $validatorArgs.InternalLocal = $true; $validatorArgs.ExpectedVersion = $Version } else { $validatorArgs.OfflineDevVm = $true }
    $packageValidationOutput = (& (Join-Path $PSScriptRoot 'Test-UnsignedBeta.ps1') @validatorArgs | Out-String)
    if ($LASTEXITCODE -ne 0) { throw 'beta_artifact_validation_failed' }
    $packageValidation = $packageValidationOutput | ConvertFrom-Json
    $stage = 'archive'
    [IO.Compression.ZipFile]::CreateFromDirectory($PackagePath, ($PackagePath + '.zip'), [IO.Compression.CompressionLevel]::Optimal, $false)
    $archiveValidatorArgs = $validatorArgs.Clone()
    $archiveValidatorArgs.ArchivePath = $PackagePath + '.zip'
    $archiveValidationOutput = (& (Join-Path $PSScriptRoot 'Test-UnsignedBeta.ps1') @archiveValidatorArgs | Out-String)
    if ($LASTEXITCODE -ne 0) { throw 'beta_archive_validation_failed' }
    $archiveValidation = $archiveValidationOutput | ConvertFrom-Json
    if ($archiveValidation.productCode -cne $packageValidation.productCode -or $archiveValidation.upgradeCode -cne $packageValidation.upgradeCode -or
        $archiveValidation.productVersion -cne $packageValidation.productVersion) { throw 'beta_archive_identity_mismatch' }

    $stage = 'receipt'
    if ($InternalLocal) {
        $receipt = [ordered]@{
            format = 3; status = 'INTERNAL_UNSIGNED_PREBETA_CANDIDATE'; channel = 'internal-unsigned-prebeta'; distribution = 'local-only'; buildMode = 'internal-local-offline'; signed = $false; prerelease = $true
            version = $Version; sourceCommit = $commit; sourceTree = $tree; sdkVersion = $dotnetVersion
            wixRuntime = [ordered]@{ dotnetRoot = $wixRuntime.DotNetRoot; framework = $wixRuntime.Framework; runtimeVersion = $wixRuntime.RuntimeVersion; rollForward = $wixRuntime.RollForward }
            dependencyInventorySha256 = [string]$inventory.sha256; nugetHashProvider = $nugetHashProvider.Evidence; nugetAllowlistSha256 = $nugetAllowlistSha
            nugetSourcePackageCount = [int]$nugetSourceInventory.PackageCount; nugetRestoredPackageCount = [int]$restoreInventory.PackageCount
            productCode = $packageValidation.productCode; upgradeCode = $packageValidation.upgradeCode; productVersion = $packageValidation.productVersion
            toolPins = $toolPins; manifestSha256 = $manifestSha
            msiSha256 = (Get-FileHash -LiteralPath (Join-Path $PackagePath 'HostAgent.msi') -Algorithm SHA256).Hash
            zipSha256 = (Get-FileHash -LiteralPath ($PackagePath + '.zip') -Algorithm SHA256).Hash
            installerExecuted = $false; uploaded = $false; released = $false; signedArtifact = $false
        }
    } else {
        $receipt = [ordered]@{
            format = 2; status = 'UNSIGNED_BETA_ARTIFACT_CANDIDATE'; channel = 'unsigned-beta'; buildMode = 'offline-dev-vm'; signed = $false; prerelease = $true
            version = $Version; sourceCommit = $commit; sourceTree = $tree; sdkVersion = $dotnetVersion
            wixRuntime = [ordered]@{ dotnetRoot = $wixRuntime.DotNetRoot; framework = $wixRuntime.Framework; runtimeVersion = $wixRuntime.RuntimeVersion; rollForward = $wixRuntime.RollForward }
            verifiedVm = [ordered]@{ computerName = $vm.ComputerName; model = $vm.Model; productUuid = $vm.ProductUuid; guestServiceStatus = $vm.VBoxServiceStatus; elevated = [bool]$vm.IsAdministrator }
            dependencyInventorySha256 = [string]$inventory.sha256; nugetHashProvider = $nugetHashProvider.Evidence; nugetAllowlistSha256 = $nugetAllowlistSha
            nugetSourcePackageCount = [int]$nugetSourceInventory.PackageCount; nugetRestoredPackageCount = [int]$restoreInventory.PackageCount; manifestSha256 = $manifestSha
            productCode = $packageValidation.productCode; upgradeCode = $packageValidation.upgradeCode; productVersion = $packageValidation.productVersion
            msiSha256 = (Get-FileHash -LiteralPath (Join-Path $PackagePath 'HostAgent.msi') -Algorithm SHA256).Hash
            zipSha256 = (Get-FileHash -LiteralPath ($PackagePath + '.zip') -Algorithm SHA256).Hash
            installerExecuted = $false; uploaded = $false; released = $false; signedArtifact = $false
        }
    }
    $receiptPath = $PackagePath + '-receipt.json'
    [IO.File]::WriteAllText($receiptPath, ($receipt | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
    $receiptSha = (Get-FileHash -LiteralPath $receiptPath -Algorithm SHA256).Hash
    $null = Assert-OfflineSourceIdentityStable -ExpectedCommit $commit -ExpectedTree $tree -IdentityReader { Get-OfflineSourceState -SourceRoot $source }
    $vmSummary = if ($InternalLocal) { $null } else { $receipt.verifiedVm }
    [ordered]@{ status = $receipt.status; channel = $receipt.channel; distribution = if ($InternalLocal) { 'local-only' } else { 'offline-dev-vm' }; buildMode = $receipt.buildMode; version = $Version; sourceCommit = $commit; sourceTree = $tree; productCode = $receipt.productCode; upgradeCode = $receipt.upgradeCode; productVersion = $receipt.productVersion; sdkVersion = $dotnetVersion; wixRuntime = $receipt.wixRuntime; verifiedVm = $vmSummary; dependencyInventorySha256 = $receipt.dependencyInventorySha256; nugetAllowlistSha256 = $receipt.nugetAllowlistSha256; nugetSourcePackageCount = $receipt.nugetSourcePackageCount; nugetRestoredPackageCount = $receipt.nugetRestoredPackageCount; manifestSha256 = $manifestSha; msiSha256 = $receipt.msiSha256; zipSha256 = $receipt.zipSha256; receiptPath = $receiptPath; receiptSha256 = $receiptSha; installerExecuted = $false; uploaded = $false; released = $false } | ConvertTo-Json -Compress
} catch {
    if ($_.Exception.GetType().FullName -ceq 'HostAgent.OfflineBuild.OfflineNuGetSnapshotException' -and
        $null -ne $_.Exception.Lease -and $_.Exception.Lease.RetainWork) { $preserveLockedWork = $true }
    $code = [string]$_.Exception.Message
    if ($code -notmatch '^(beta_|submission_)[a-z_]+$') { $code = 'beta_offline_build_failed' }
    [Console]::Error.WriteLine($code + ':stage=' + $stage)
    exit 1
} finally {
    if ($null -ne $nugetSnapshot -and $null -ne $nugetSnapshot.Lease -and $nugetSnapshot.Lease.RetainWork) { $preserveLockedWork = $true }
    if ($work -and (Test-Path -LiteralPath (Join-Path $work 'verified-nuget-feed')) -and
        ($null -eq $nugetSnapshot -or $null -eq $nugetSnapshot.Lease -or -not $nugetSnapshot.Lease.SecurityRestored)) { $preserveLockedWork = $true }
    if ($null -ne $nugetSnapshot -and $null -ne $nugetSnapshot.Lease) { $nugetSnapshot.Lease.Dispose() }
    if ($null -eq $priorDotnetTelemetry) { Remove-Item Env:DOTNET_CLI_TELEMETRY_OPTOUT -ErrorAction SilentlyContinue } else { $env:DOTNET_CLI_TELEMETRY_OPTOUT = $priorDotnetTelemetry }
    if ($null -eq $priorDotnetNoLogo) { Remove-Item Env:DOTNET_NOLOGO -ErrorAction SilentlyContinue } else { $env:DOTNET_NOLOGO = $priorDotnetNoLogo }
    if ($null -eq $priorDotnetFirstRun) { Remove-Item Env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE -ErrorAction SilentlyContinue } else { $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = $priorDotnetFirstRun }
    if ($work -and (Test-Path -LiteralPath $work) -and -not $preserveLockedWork -and
        -not (Test-Path -LiteralPath (Join-Path $work '.retain-verified-nuget-feed'))) {
        $fullWork = [IO.Path]::GetFullPath($work)
        if (Test-OfflineWorkCleanupPath -OutputRoot $OutputRoot -Work $fullWork) {
            Assert-OfflinePlainPath -LiteralPath $fullWork
            Remove-Item -LiteralPath $fullWork -Recurse -Force
        }
    }
}
