#requires -Version 7.0
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$workflowPath = Join-Path $root '.github/workflows/unsigned-beta.yml'
$builderPath = Join-Path $root 'tools/Build-UnsignedBeta.ps1'
$validatorPath = Join-Path $root 'tools/Test-UnsignedBeta.ps1'
$sourcePath = Join-Path $root 'tools/installer/New-InstallerSource.ps1'
$installerCheckPath = Join-Path $root 'tools/Test-Installer.ps1'
    $guidePath = Join-Path $root 'docs/operations/unsigned-beta.md'
    $releaseDraftPath = Join-Path $root 'docs/releases/1.2.20-beta.1-draft.md'
$passed = 0
function Assert-Beta([bool]$Condition, [string]$Code) { if (-not $Condition) { throw ('unsigned_beta_guard:' + $Code) } }
function Pass-Beta([string]$Name) { $script:passed++; Write-Output ('PASS ' + $Name) }
try {
    foreach ($path in @($workflowPath,$builderPath,$validatorPath,(Join-Path $root 'tools/Test-UnsignedBetaChecks.ps1'),$sourcePath,$installerCheckPath,$guidePath,$releaseDraftPath)) {
        Assert-Beta (Test-Path -LiteralPath $path -PathType Leaf) ('missing_' + [IO.Path]::GetFileName($path))
        if ($path.EndsWith('.ps1')) {
            $tokens = $null; $errors = $null
            [Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors) | Out-Null
            Assert-Beta ($errors.Count -eq 0) ('powershell_parse_' + [IO.Path]::GetFileName($path))
        }
    }
    Pass-Beta 'PowerShell source parses and workflow files exist'

    $workflow = Get-Content -LiteralPath $workflowPath -Raw
    Assert-Beta ($workflow -match '(?m)^  workflow_dispatch:\s*$' -and $workflow -notmatch '(?m)^  (push|pull_request|release|schedule):') 'manual_only_trigger'
    Assert-Beta ($workflow -match "github\.ref == 'refs/heads/main'" -and $workflow -match "BETA_VERSION: '1\.2\.20'") 'fixed_main_beta_identity'
    Assert-Beta ($workflow -match 'checks: read' -and $workflow -match 'contents: read' -and $workflow -notmatch '(?im)^\s+(contents|checks|actions|id-token):\s*write') 'least_privilege_workflow'
    Assert-Beta ($workflow -notmatch '(?i)signpath|authenticode|softprops/action-gh-release|gh release create|contents: write|id-token: write') 'no_signing_or_release_publish'
    Assert-Beta ($workflow -match 'Test-UnsignedBetaChecks\.ps1' -and $workflow -match 'Build-UnsignedBeta\.ps1' -and $workflow -match 'retention-days: 30') 'source_checks_and_retained_artifact'
    Pass-Beta 'Workflow is manual-only, main-bound, read-only and cannot publish a release'

    $checks = Get-Content -LiteralPath (Join-Path $root 'tools/Test-UnsignedBetaChecks.ps1') -Raw
    foreach ($term in @('workflow_dispatch','refs/heads/main','windows-review','Analyze (actions)','Analyze (csharp)','Analyze (python)','ls-remote')) { Assert-Beta ($checks.Contains($term,[StringComparison]::Ordinal)) ('required_exact_main_check_' + $term) }
    $builder = Get-Content -LiteralPath $builderPath -Raw
    foreach ($term in @("'1.2.20'",'refs/heads/main','GITHUB_SHA','HEAD^{tree}','UnsignedBeta','channel = ''unsigned-beta''','signed = $false','prerelease = $true','zipSha256','installerExecuted = $false')) { Assert-Beta ($builder.Contains($term,[StringComparison]::Ordinal)) ('builder_' + $term) }
    Assert-Beta ($builder -notmatch '(?i)signpath|authenticode-sign|signing-input|Get-AuthenticodeSignature|Start-Process|msiexec') 'builder_has_no_signing_or_install'
    Assert-Beta ($builder -match "'privacy.md', 'unsigned-beta.md'" -and $builder -match 'docs/legal') 'builder_uses_bounded_user_and_legal_docs'
    Pass-Beta 'Builder binds exact source/tree and emits a separate unsigned-beta receipt without running installer'

    $validator = Get-Content -LiteralPath $validatorPath -Raw
    foreach ($term in @("'unsigned-beta'",'ExpectedSourceCommit','ExpectedSourceTree','ExpectedManifestSha256','Get-AuthenticodeSignature','-UnsignedBeta','archive_membership','docs/(signing|verification|plans|specs|security)','installerExecuted=$false')) { Assert-Beta ($validator.Contains($term,[StringComparison]::Ordinal)) ('validator_' + $term) }
    Assert-Beta ($validator -notmatch '(?i)Start-Process|msiexec|signpath|authenticode-sign') 'validator_has_no_install_or_signing'
    Pass-Beta 'Validator rejects channel/source/hash/install-table mismatch and only inspects MSI'

    $source = Get-Content -LiteralPath $sourcePath -Raw
    $installerCheck = Get-Content -LiteralPath $installerCheckPath -Raw
    Assert-Beta ($source -match "'UnsignedBeta'" -and $source -match 'HOSTAGENT_INSTALL_ACK' -and $source -match 'UNSIGNED PRE-RELEASE BETA') 'installer_beta_acknowledgement'
    Assert-Beta ($installerCheck -match '\[switch\]\$UnsignedBeta' -and $installerCheck -match 'release_installer_beta_requires_artifact_only') 'installer_validation_is_artifact_only'
    Assert-Beta (Test-Path -LiteralPath (Join-Path $root '.github/ISSUE_TEMPLATE/hostagent-beta-feedback.yml') -PathType Leaf) 'feedback_form_exists'
    $guide = Get-Content -LiteralPath $guidePath -Raw
    Assert-Beta ($guide -match 'msiexec\.exe /i .*HOSTAGENT_INSTALL_ACK=YES /norestart' -and $guide -match 'Do not disable protections') 'tester_install_and_no_bypass_instructions'
    $draft = Get-Content -LiteralPath $releaseDraftPath -Raw
    Assert-Beta ($draft -match 'Draft only' -and $draft -match '<exact ZIP SHA-256>' -and $draft -match '<Populate from exact post-merge CI') 'release_page_requires_verified_values'
    Pass-Beta 'Beta installer retains UAC/acknowledgement gates and feedback intake exists'
    Write-Output ('UnsignedBetaGuardTests=' + $passed)
    exit 0
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
