#requires -Version 7.0
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$workflowPath = Join-Path $root '.github/workflows/unsigned-beta.yml'
$builderPath = Join-Path $root 'tools/Build-UnsignedBeta.ps1'
$offlineBuilderPath = Join-Path $root 'tools/Build-UnsignedBetaOffline.ps1'
$internalBuilderPath = Join-Path $root 'tools/InternalUnsignedBeta.psm1'
$validatorPath = Join-Path $root 'tools/Test-UnsignedBeta.ps1'
$validationModulePath = Join-Path $root 'tools/UnsignedBetaValidation.psm1'
$validationTestsPath = Join-Path $PSScriptRoot 'Test-UnsignedBetaValidation.ps1'
$reviewWorkflowPath = Join-Path $root '.github/workflows/review-build.yml'
$sourcePath = Join-Path $root 'tools/installer/New-InstallerSource.ps1'
$installerCheckPath = Join-Path $root 'tools/Test-Installer.ps1'
    $guidePath = Join-Path $root 'docs/operations/unsigned-beta.md'
    $releaseDraftPath = Join-Path $root 'docs/releases/1.2.27-beta.1-draft.md'
$passed = 0
function Assert-Beta([bool]$Condition, [string]$Code) { if (-not $Condition) { throw ('unsigned_beta_guard:' + $Code) } }
function Pass-Beta([string]$Name) { $script:passed++; Write-Output ('PASS ' + $Name) }
try {
    foreach ($path in @($workflowPath,$builderPath,$offlineBuilderPath,$internalBuilderPath,$validatorPath,$validationModulePath,$validationTestsPath,$reviewWorkflowPath,(Join-Path $root 'tools/Test-UnsignedBetaChecks.ps1'),$sourcePath,$installerCheckPath,$guidePath,$releaseDraftPath)) {
        Assert-Beta (Test-Path -LiteralPath $path -PathType Leaf) ('missing_' + [IO.Path]::GetFileName($path))
        if ($path.EndsWith('.ps1') -or $path.EndsWith('.psm1')) {
            $tokens = $null; $errors = $null
            [Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors) | Out-Null
            Assert-Beta ($errors.Count -eq 0) ('powershell_parse_' + [IO.Path]::GetFileName($path))
        }
    }
    Pass-Beta 'PowerShell source parses and workflow files exist'

    [xml]$runtimeProps = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw
    $sharedRuntimeNodes = @($runtimeProps.SelectNodes('/Project/PropertyGroup/RuntimeFrameworkVersion'))
    Assert-Beta ($sharedRuntimeNodes.Count -eq 1) 'shared_runtime_pin_unique'
    $sharedRuntime = [string]$sharedRuntimeNodes[0].InnerText
    [xml]$incidentTests = Get-Content -LiteralPath (Join-Path $root 'tests/HostAgent.IncidentReportCenter.Tests/HostAgent.IncidentReportCenter.Tests.csproj') -Raw
    Assert-Beta ($incidentTests.SelectNodes('/Project/PropertyGroup/RuntimeFrameworkVersion').Count -eq 0) 'incident_test_inherits_shared_runtime_pin'
    $offlineAllowlist = Get-Content -LiteralPath (Join-Path $root 'tools/signing/OfflineNuGetAllowlist.json') -Raw | ConvertFrom-Json
    foreach ($runtimeId in @('microsoft.netcore.app.runtime.win-x64','microsoft.windowsdesktop.app.runtime.win-x64','microsoft.aspnetcore.app.runtime.win-x64','microsoft.netcore.app.host.win-x64')) {
        $runtimePins = @($offlineAllowlist.packages | Where-Object { $_.id -ieq $runtimeId -and $_.version -ceq $sharedRuntime })
        Assert-Beta ($runtimePins.Count -eq 1) ('shared_runtime_pin_in_offline_allowlist_' + $runtimeId)
    }
    Pass-Beta 'Incident tests inherit the shared runtime and its pinned offline packs'

    $internal = Get-Content -LiteralPath $internalBuilderPath -Raw
    foreach ($term in @('HostAgent.InternalPrebeta','DriveType]::Fixed','GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)','SetAccessRuleProtection($true, $false)','GetAccessRules','beta_internal_output_acl_invalid')) { Assert-Beta ($internal.Contains($term,[StringComparison]::Ordinal)) ('internal_private_output_' + $term) }
    $safeParent = Join-Path ([IO.Path]::GetTempPath()) ('HostAgent-InternalBeta-Guard-' + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $safeParent
    try {
        Import-Module $internalBuilderPath -Force
        $privateRoot = Get-InternalUnsignedBetaRoot -LocalAppDataPath $safeParent
        $expectedRoot = Join-Path $safeParent 'HostAgent.InternalPrebeta'
        Assert-Beta ($privateRoot -ceq $expectedRoot) 'internal_output_is_fixed_local_root'
        $privateAcl = [IO.FileSystemAclExtensions]::GetAccessControl([IO.DirectoryInfo]::new($privateRoot))
        $privateOwner = $privateAcl.GetOwner([Security.Principal.SecurityIdentifier])
        $privateRules = @($privateAcl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]))
        $allowedSids = @([Security.Principal.WindowsIdentity]::GetCurrent().User.Value,'S-1-5-18','S-1-5-32-544')
        $observedSids = @($privateRules | ForEach-Object { $_.IdentityReference.Value } | Sort-Object)
        Assert-Beta ($privateOwner -eq [Security.Principal.WindowsIdentity]::GetCurrent().User -and $privateAcl.AreAccessRulesProtected -and $privateRules.Count -eq 3 -and (@($observedSids) -join '|') -ceq (@($allowedSids | Sort-Object) -join '|')) 'internal_output_acl_is_private'
        $gateResult = New-InternalUnsignedBetaGateResult -Commit ('a' * 40) -Tree ('b' * 40) -MainRef ('a' * 40)
        Assert-Beta ($gateResult.artifactUpload -is [bool] -and -not $gateResult.artifactUpload -and $gateResult.releasePublication -is [bool] -and -not $gateResult.releasePublication -and -not $gateResult.artifactBuilt) 'internal_gate_result_is_typed_local_only'
        $accepted = Assert-InternalUnsignedBetaOutputPath -Path (Join-Path $privateRoot 'candidate') -SourceRoot $root -LocalAppDataPath $safeParent
        Assert-Beta ($accepted -ceq (Join-Path $privateRoot 'candidate')) 'internal_output_child_accepted'
        $outsideRejected = $false
        try { Assert-InternalUnsignedBetaOutputPath -Path (Join-Path $safeParent 'outside') -SourceRoot $root -LocalAppDataPath $safeParent | Out-Null } catch { $outsideRejected = $_.Exception.Message -ceq 'beta_internal_output_path_invalid' }
        Assert-Beta $outsideRejected 'internal_output_outside_root_rejected'
    } finally {
        if (Test-Path -LiteralPath $safeParent) { Remove-Item -LiteralPath $safeParent -Recurse -Force }
        Remove-Module InternalUnsignedBeta -ErrorAction SilentlyContinue
    }
    Pass-Beta 'Internal local output is fixed under a private current-user ACL and rejects an outside path'

    $workflow = Get-Content -LiteralPath $workflowPath -Raw
    Assert-Beta ($workflow -match '(?m)^  workflow_dispatch:\s*$' -and $workflow -notmatch '(?m)^  (push|pull_request|release|schedule):') 'manual_only_trigger'
    Assert-Beta ($workflow -match "github\.ref == 'refs/heads/main'" -and $workflow -match "BETA_VERSION: '1\.2\.27'") 'fixed_main_beta_identity'
    Assert-Beta ($workflow -match 'checks: read' -and $workflow -match 'contents: read' -and $workflow -match 'actions: read' -and $workflow -match "environment:\s*\r?\n\s+name: unsigned-beta-artifact" -and $workflow -notmatch '(?im)^\s+(contents|checks|actions|id-token):\s*write') 'least_privilege_workflow'
    Assert-Beta ($workflow -notmatch '(?i)signpath|authenticode|softprops/action-gh-release|gh release create|contents: write|id-token: write') 'no_signing_or_release_publish'
    Assert-Beta ($workflow -match 'Test-UnsignedBetaChecks\.ps1' -and $workflow -match 'Build-UnsignedBeta\.ps1' -and $workflow -match 'retention-days: 30') 'source_checks_and_retained_artifact'
    Pass-Beta 'Workflow is manual-only, main-bound, protected-environment gated and cannot publish a release'

    $reviewWorkflow = Get-Content -LiteralPath $reviewWorkflowPath -Raw
    Assert-Beta ($reviewWorkflow -notmatch 'SUBMISSION_VERSION|Build-SubmissionPreview\.ps1|SubmissionPreview|HostAgent-1\.2\.19-submission-preview') 'legacy_1_2_19_package_frozen'
    Assert-Beta ($reviewWorkflow -match 'Submission and release-channel regression checks' -and $reviewWorkflow -match 'Test-UnsignedBetaValidation\.ps1' -and $reviewWorkflow -match 'Test-UnsignedBetaGuards\.ps1') 'review_ci_retains_regression_coverage'
    Pass-Beta 'Generic main CI no longer packages or publishes a 1.2.19 artifact'

    $checks = Get-Content -LiteralPath (Join-Path $root 'tools/Test-UnsignedBetaChecks.ps1') -Raw
    foreach ($term in @('workflow_dispatch','refs/heads/main','windows-review','Analyze (actions)','Analyze (csharp)','Analyze (python)','ls-remote','unsigned-beta-artifact','can_admins_bypass','deployment-branch-policies','head_branch','main','Mina1399-web')) { Assert-Beta ($checks.Contains($term,[StringComparison]::Ordinal)) ('required_exact_main_check_' + $term) }
    Assert-Beta ($checks -match '\[switch\]\$InternalLocal' -and $checks -match "MachineName -cne 'MINAPC'" -and $checks -match 'Get-Command gh' -and $checks -match 'auth token --hostname github.com' -and $checks -match 'beta_gate_internal_local_on_hosted' -and $checks -match 'beta_gate_internal_main_branch_required' -and $checks -match 'New-InternalUnsignedBetaGateResult') 'internal_local_preflight_requires_minapc_and_authenticated_exact_main'
    $builder = Get-Content -LiteralPath $builderPath -Raw
    $restoreIndex = $builder.IndexOf("& dotnet restore (Join-Path `$source 'HostAgent.sln')", [StringComparison]::Ordinal)
    $publishIndex = $builder.IndexOf("Build-Review.ps1", [StringComparison]::Ordinal)
    $inventoryIndex = $builder.IndexOf("New-SigningDependencyInventory.ps1", [StringComparison]::Ordinal)
    Assert-Beta ($restoreIndex -ge 0 -and $publishIndex -gt $restoreIndex -and $inventoryIndex -gt $publishIndex) 'builder_restores_all_projects_before_dependency_inventory'
    foreach ($term in @("'1.2.27'",'refs/heads/main','GITHUB_SHA','HEAD^{tree}','UnsignedBeta','channel = ''unsigned-beta''','signed = $false','prerelease = $true','zipSha256','installerExecuted = $false')) { Assert-Beta ($builder.Contains($term,[StringComparison]::Ordinal)) ('builder_' + $term) }
    Assert-Beta ($builder -notmatch '(?i)signpath|authenticode-sign|signing-input|Get-AuthenticodeSignature|Start-Process|msiexec') 'builder_has_no_signing_or_install'
    Assert-Beta ($builder -match "'privacy.md', 'unsigned-beta.md'" -and $builder -match 'docs/legal' -and $builder -match '\$legalFiles = @\(' -and $builder -match 'dependency-inventory-') 'builder_uses_bounded_user_and_legal_docs'
    Pass-Beta 'Builder binds exact source/tree and emits a separate unsigned-beta receipt without running installer'

    $offlineBuilder = Get-Content -LiteralPath $offlineBuilderPath -Raw
    Assert-Beta ($offlineBuilder -match "ParameterSetName = 'InternalLocal'" -and $offlineBuilder -match '\[switch\]\$InternalLocal' -and $offlineBuilder -match 'Get-InternalUnsignedBetaRoot' -and $offlineBuilder -match 'Assert-OfflinePackagePath') 'internal_local_channel_is_explicit_and_private_path_bound'
    Assert-Beta ($offlineBuilder -match "MachineName -cne 'MINAPC'" -and $offlineBuilder -match 'Test-UnsignedBetaChecks\.ps1' -and $offlineBuilder -match 'Copy-OfflineNuGetSourceSnapshot' -and $offlineBuilder -match 'Assert-OfflineRestoredPackages' -and $offlineBuilder -match '--source \$verifiedNugetSource' -and $offlineBuilder -match '--no-restore') 'internal_channel_uses_pinned_offline_restore_and_publish'
    Assert-Beta ($offlineBuilder -match "channel = 'internal-unsigned-prebeta'" -and $offlineBuilder -match "distribution = 'local-only'" -and $offlineBuilder -match '\$packageValidation\.productCode' -and $offlineBuilder -match '\$packageValidation\.upgradeCode' -and $offlineBuilder -match '\$packageValidation\.productVersion') 'internal_receipt_binds_local_scope_and_msi_identity'
    Assert-Beta ($offlineBuilder -match 'Get-OfflineDevVmEvidence' -and $offlineBuilder -match 'else \{\s*\$vm = Get-OfflineDevVmEvidence' -and $offlineBuilder -notmatch '(?i)upload-artifact|gh release create|New-Release') 'internal_mode_skips_only_vm_identity_without_publication_path'
    Pass-Beta 'Internal mode reuses pinned offline dependency validation and keeps normal offline VM gate as default'

    $validator = Get-Content -LiteralPath $validatorPath -Raw
    foreach ($term in @("'unsigned-beta'",'ExpectedSourceCommit','ExpectedSourceTree','ExpectedManifestSha256','Get-AuthenticodeSignature','-UnsignedBeta','archive_membership','docs/(signing|verification|plans|specs|security)','installerExecuted=$false','beta_payload_directory_unexpected','beta_manifest_total_size_invalid')) { Assert-Beta ($validator.Contains($term,[StringComparison]::Ordinal)) ('validator_' + $term) }
    $archiveCountIndex = $validator.IndexOf('Read-UnsignedBetaArchiveEntryCountFromStream', [StringComparison]::Ordinal)
    $archiveOpenIndex = $validator.IndexOf('ZipArchive]::new($archiveStream', [StringComparison]::Ordinal)
    Assert-Beta ($archiveCountIndex -ge 0 -and $archiveOpenIndex -gt $archiveCountIndex) 'validator_preflights_archive_size_and_entry_count_before_open'
    Assert-Beta ($validator -notmatch '(?i)Start-Process|msiexec|signpath|authenticode-sign') 'validator_has_no_install_or_signing'
    Pass-Beta 'Validator rejects channel/source/hash/install-table mismatch and only inspects MSI'
    Assert-Beta ($validator -match '\[switch\]\$InternalLocal' -and $validator -match "internal-unsigned-prebeta" -and $validator -match "distribution -cne 'local-only'" -and $validator -match 'beta_validation_mode_conflict') 'validator_separates_internal_local_manifest'
    Pass-Beta 'Validator distinguishes local-only internal manifests from hosted artifacts'
    Assert-Beta ($offlineBuilder.Contains('Assert-UnsignedBetaPackageVersion -Version $Version -InternalLocal:$InternalLocal -OfflineDevVm:(-not $InternalLocal)',[StringComparison]::Ordinal) -and
        $offlineBuilder.Contains('$validatorArgs.ExpectedVersion = $Version',[StringComparison]::Ordinal) -and
        $validator.Contains('Assert-UnsignedBetaPackageVersion -Version $ExpectedVersion -InternalLocal:$InternalLocal -OfflineDevVm:$OfflineDevVm',[StringComparison]::Ordinal) -and
        $validator.Contains('$json.version -cne $ExpectedVersion',[StringComparison]::Ordinal) -and
        $validator.Contains('[regex]::Escape($ExpectedVersion)',[StringComparison]::Ordinal) -and
        $validator.Contains('$inspection.productVersion -cne $json.version',[StringComparison]::Ordinal)) 'internal_version_bound_to_manifest_readme_and_actual_msi'
    Pass-Beta 'Private patch version is explicitly bound through builder, receipt validator, README and MSI identity'

    Assert-Beta ($builder.Contains("'tools/Install-UnsignedBeta.ps1'",[StringComparison]::Ordinal) -and $offlineBuilder.Contains("if (`$InternalLocal -and `$Version -cin @('1.2.22','1.2.23','1.2.24','1.2.25','1.2.26')) { Copy-Item",[StringComparison]::Ordinal) -and $validator.Contains('Assert-UnsignedBetaActivationTools -Version $ExpectedVersion',[StringComparison]::Ordinal)) 'activation_wrapper_packaged_and_required_in_current_modes'
    Pass-Beta 'Activation wrapper packaged only in new public and private channels, required by validator'
    $validationModule = Get-Content -LiteralPath $validationModulePath -Raw
    Assert-Beta ($validator.Contains('Assert-UnsignedBetaInternalProvenance',[StringComparison]::Ordinal) -and $validationModule.Contains('Assert-UnsignedBetaInternalProvenance',[StringComparison]::Ordinal)) 'internal_validator_binds_tool_provider_and_inventory_evidence'
    foreach ($term in @('stream.Length -gt $MaximumBytes','beta_manifest_size_limit','Assert-UnsignedBetaArchiveEntry','beta_archive_path_invalid','beta_archive_directory_unexpected','Assert-UnsignedBetaDependencyInventory','beta_inventory_source_mismatch','beta_inventory_membership_invalid')) { Assert-Beta ($validationModule.Contains($term,[StringComparison]::Ordinal)) ('validation_module_' + $term) }
    foreach ($term in @('UnsignedBetaMaximumArchiveBytes','UnsignedBetaMaximumArchiveEntries','UnsignedBetaMaximumPathLength','Assert-UnsignedBetaManifestPath','Get-UnsignedBetaArchiveEntryCount','Assert-UnsignedBetaCentralDirectoryBounded','nameLength -gt $script:UnsignedBetaMaximumPathLength')) { Assert-Beta ($validationModule.Contains($term,[StringComparison]::Ordinal)) ('validation_module_bounded_archive_' + $term) }
    Pass-Beta 'Archive path length, central-directory metadata and entry-count bounds are checked before ZipArchive construction'

    $source = Get-Content -LiteralPath $sourcePath -Raw
    $installerCheck = Get-Content -LiteralPath $installerCheckPath -Raw
    Assert-Beta ($installerCheck -match 'release_installer_identity_invalid' -and $installerCheck -match "Property.*UpgradeCode" -and $installerCheck -match 'SELECT DISTINCT .UpgradeCode. FROM .Upgrade.' -and $installerCheck -match 'foreach\(\$upgradeRow in \$upgradeTableRows\)' -and $installerCheck -match 'productCode=\$productCodeText' -and $installerCheck -match 'upgradeCode=\$upgradeCodeText' -and $installerCheck -match 'productVersion=\$productVersionText') 'artifact_inspection_reports_and_crosschecks_actual_product_identity'
    Assert-Beta ($source -match "'UnsignedBeta'" -and $source -match 'HOSTAGENT_INSTALL_ACK' -and $source -match 'UNSIGNED PRE-RELEASE BETA') 'installer_beta_acknowledgement'
    Assert-Beta ($installerCheck -match '\[switch\]\$UnsignedBeta' -and $installerCheck -match 'release_installer_beta_requires_artifact_only') 'installer_validation_is_artifact_only'
    Assert-Beta (Test-Path -LiteralPath (Join-Path $root '.github/ISSUE_TEMPLATE/hostagent-beta-feedback.yml') -PathType Leaf) 'feedback_form_exists'
    $guide = Get-Content -LiteralPath $guidePath -Raw
    Assert-Beta ($guide -match 'Install-UnsignedBeta\.ps1.*-AcknowledgeBeta' -and $guide -match 'Do not disable protections') 'tester_install_and_no_bypass_instructions'
    Assert-Beta ($guide -match 'official release page and installer identity say' -and $guide -match 'may show only version `1\.2\.27`') 'tester_guide_uses_external_beta_provenance'
    $historicalInventory = Get-Content -LiteralPath (Join-Path $root 'docs/legal/distribution-components-2026-10-25.md') -Raw
    Assert-Beta ($historicalInventory -match 'Historical snapshot only' -and $historicalInventory -match 'dependency-inventory-<source-commit-prefix>\.json') 'historical_dependency_versions_not_misrepresented_as_current'
    Pass-Beta 'Tester instructions distinguish beta provenance from product version and label the old dependency graph historical'
    $draft = Get-Content -LiteralPath $releaseDraftPath -Raw
    Assert-Beta ($draft -match 'Draft only' -and $draft -match '<exact ZIP SHA-256>' -and $draft -match '<Populate from exact post-merge CI') 'release_page_requires_verified_values'
    Pass-Beta 'Beta installer retains UAC/acknowledgement gates and feedback intake exists'
    Write-Output ('UnsignedBetaGuardTests=' + $passed)
    exit 0
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
