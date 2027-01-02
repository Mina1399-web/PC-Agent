#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$WixPath,
    [Parameter(Mandatory)][string]$DtfRoot,
    [Parameter(Mandatory)][string]$WixSourceArchive,
    [string]$Version = '1.2.27'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'signing/HostedSubmission.psm1') -Force

$stage = 'host'
try {
    $source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\', '/')
    if ($Version -cne '1.2.27') { throw 'beta_version_invalid' }
    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or
        $env:GITHUB_REF -cne 'refs/heads/main' -or
        $env:GITHUB_REPOSITORY -cne 'Mina1399-web/PC-Agent' -or
        $env:GITHUB_WORKFLOW -cne 'HostAgent unsigned beta package' -or
        $env:GITHUB_RUN_ID -cnotmatch '^\d+$' -or $env:GITHUB_RUN_ATTEMPT -cnotmatch '^\d+$' -or
        $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
        $env:RUNNER_OS -cne 'Windows') { throw 'beta_trusted_main_runner_required' }
    $commit = (& git -C $source rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $commit -cne $env:GITHUB_SHA -or (& git -C $source status --porcelain)) { throw 'beta_clean_source_required' }
    $tree = (& git -C $source rev-parse 'HEAD^{tree}').Trim()
    if ($LASTEXITCODE -ne 0 -or $tree -cnotmatch '^[a-f0-9]{40}$') { throw 'beta_source_tree_invalid' }
    $main = (& git -C $source ls-remote origin refs/heads/main).Split()[0]
    if ($LASTEXITCODE -ne 0 -or $main -cne $commit) { throw 'beta_main_moved' }

    foreach ($path in @($WixPath, $DtfRoot, $WixSourceArchive)) { Assert-SubmissionPlainPath $path }
    $pins = Import-PowerShellDataFile (Join-Path $PSScriptRoot 'signing/SubmissionInputs.psd1')
    $inputs = @{
        (Join-Path $DtfRoot 'wixtoolset.dtf.customaction/tools/x64/SfxCA.dll') = $pins.SfxCaSha256
        (Join-Path $DtfRoot 'wixtoolset.dtf.windowsinstaller/lib/net20/WixToolset.Dtf.WindowsInstaller.dll') = $pins.DtfAssemblySha256
        $WixSourceArchive = $pins.WixSourceSha256
    }
    foreach ($path in $inputs.Keys) { if ((Get-FileHash -LiteralPath $path).Hash -cne $inputs[$path]) { throw 'beta_dependency_hash_mismatch' } }

    $output = [IO.Path]::GetFullPath($PackagePath).TrimEnd('\', '/')
    if ($output -eq $source -or $output.StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase) -or
        (Test-Path -LiteralPath $output) -or (Test-Path -LiteralPath ($output + '.zip'))) { throw 'beta_output_path_invalid' }
    for ($cursor = Get-Item -LiteralPath ([IO.Path]::GetDirectoryName($output)); $null -ne $cursor; $cursor = $cursor.Parent) {
        if ($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'beta_output_path_invalid' }
    }

    $work = Join-Path ([IO.Path]::GetDirectoryName($output)) ('unsigned-beta-work-' + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $work
    # The dependency inventory intentionally covers both product and test projects.
    # Build-Review publishes only product projects, so populate test project assets on
    # clean hosted runners before inventory reads obj/project.assets.json.
    $stage = 'solution_restore'
    & dotnet restore (Join-Path $source 'HostAgent.sln') --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw 'beta_solution_restore_failed' }
    $stage = 'publish'
    $payload = Join-Path $work 'release-payload'
    & (Join-Path $PSScriptRoot 'Build-Review.ps1') -PackagePath $payload -Version $Version
    if ($LASTEXITCODE -ne 0) { throw 'beta_publish_failed' }
    $null = New-Item -ItemType Directory -Path $output
    foreach ($name in @('Service', 'Helper', 'Cli', 'Desktop', 'LICENSE')) {
        Copy-Item -LiteralPath (Join-Path $payload $name) -Destination $output -Recurse
    }
    $betaDocs = Join-Path $output 'docs'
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
    $inventory = & (Join-Path $PSScriptRoot 'New-SigningDependencyInventory.ps1') -SourcePath $source -SourceCommit $commit -PackagePath $output -OutputPath (Join-Path $output ('docs/legal/' + $inventoryName))
    if ($inventory.status -cne 'written') { throw 'beta_inventory_failed' }

    $stage = 'custom_action'
    . (Join-Path $PSScriptRoot 'installer/Build-InstallerAction.ps1')
    . (Join-Path $PSScriptRoot 'installer/New-InstallerSource.ps1')
    $action = Build-HostAgentInstallerAction -WorkDirectory $work -DtfRoot $DtfRoot -Version $Version
    $stage = 'msi'
    $xml = New-HostAgentInstallerSource -PackageRoot $output -Version $Version -EmbeddedActionPath $action.EmbeddedPath -Channel UnsignedBeta
    $wxs = Join-Path $work 'Product.wxs'
    [IO.File]::WriteAllText($wxs, $xml, [Text.UTF8Encoding]::new($false))
    & $WixPath build $wxs -arch x64 -ext ('WixToolset.Util.wixext/' + $pins.WixVersion) -pdbtype none -out (Join-Path $output 'HostAgent.msi')
    if ($LASTEXITCODE -ne 0) { throw 'beta_msi_build_failed' }

    $null = New-Item -ItemType Directory -Path (Join-Path $output 'tools')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Test-UnsignedBeta.ps1') -Destination (Join-Path $output 'tools/Test-UnsignedBeta.ps1')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'UnsignedBetaValidation.psm1') -Destination (Join-Path $output 'tools/UnsignedBetaValidation.psm1')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Test-Installer.ps1') -Destination (Join-Path $output 'tools/Test-Installer.ps1')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-UnsignedBeta.ps1') -Destination (Join-Path $output 'tools/Install-UnsignedBeta.ps1')
    $readme = @"
Host Agent 1.2.27 beta — UNSIGNED PRE-RELEASE

This is an experimental volunteer-test build. It is not a stable release and has not been digitally signed. Windows may show an unknown-publisher warning or block the application. Do not disable or bypass Windows protections, security policy, Smart App Control, Defender, Code Integrity or UAC. If Windows blocks it, stop and use the feedback link on the official release page.

Before installation, verify the external SHA-256 receipt and read docs/operations/unsigned-beta.md and docs/operations/privacy.md. Use only the verified tools/Install-UnsignedBeta.ps1 wrapper, not direct MSI execution. Installation is per-machine and uses the ordinary Windows Installer/UAC authorization flow. The installer requires the explicit HOSTAGENT_INSTALL_ACK=YES acknowledgement described in the testing guide; this does not grant administrator rights or bypass Windows authorization.

Source commit: $commit
Source tree:  $tree
"@
    [IO.File]::WriteAllText((Join-Path $output 'README-FIRST.txt'), $readme, [Text.UTF8Encoding]::new($false))

    $stage = 'manifest'
    $files = @(foreach ($file in Get-ChildItem -LiteralPath $output -File -Recurse | Sort-Object FullName) {
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'beta_reparse_point' }
        [ordered]@{ path = [IO.Path]::GetRelativePath($output, $file.FullName).Replace('\', '/'); length = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
    })
    $manifestPath = Join-Path $output 'manifest.json'
    $manifest = [ordered]@{
        format = 1; channel = 'unsigned-beta'; signed = $false; prerelease = $true; version = $Version
        repository = $env:GITHUB_REPOSITORY; sourceRef = $env:GITHUB_REF; sourceCommit = $commit; sourceTree = $tree
        workflow = $env:GITHUB_WORKFLOW; workflowRunId = $env:GITHUB_RUN_ID; workflowRunAttempt = $env:GITHUB_RUN_ATTEMPT
        files = $files
    } | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText($manifestPath, $manifest, [Text.UTF8Encoding]::new($false))
    $manifestSha = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash

    $stage = 'artifact_validation'
    & (Join-Path $PSScriptRoot 'Test-UnsignedBeta.ps1') -PackagePath $output -ExpectedSourceCommit $commit -ExpectedSourceTree $tree -ExpectedManifestSha256 $manifestSha
    if ($LASTEXITCODE -ne 0) { throw 'beta_artifact_validation_failed' }
    $stage = 'archive'
    [IO.Compression.ZipFile]::CreateFromDirectory($output, ($output + '.zip'), [IO.Compression.CompressionLevel]::Optimal, $false)
    & (Join-Path $PSScriptRoot 'Test-UnsignedBeta.ps1') -PackagePath $output -ExpectedSourceCommit $commit -ExpectedSourceTree $tree -ExpectedManifestSha256 $manifestSha -ArchivePath ($output + '.zip')
    if ($LASTEXITCODE -ne 0) { throw 'beta_archive_validation_failed' }

    $receipt = [ordered]@{
        format = 1; status = 'UNSIGNED_BETA_ARTIFACT_CANDIDATE'; channel = 'unsigned-beta'; signed = $false; prerelease = $true
        version = $Version; sourceRef = $env:GITHUB_REF; sourceCommit = $commit; sourceTree = $tree
        repository = $env:GITHUB_REPOSITORY; workflow = $env:GITHUB_WORKFLOW; workflowRunId = $env:GITHUB_RUN_ID; workflowRunAttempt = $env:GITHUB_RUN_ATTEMPT
        manifestSha256 = $manifestSha; msiSha256 = (Get-FileHash -LiteralPath (Join-Path $output 'HostAgent.msi') -Algorithm SHA256).Hash
        zipSha256 = (Get-FileHash -LiteralPath ($output + '.zip') -Algorithm SHA256).Hash; installerExecuted = $false
    }
    $receiptPath = $output + '-receipt.json'
    [IO.File]::WriteAllText($receiptPath, ($receipt | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
    $receiptSha = (Get-FileHash -LiteralPath $receiptPath -Algorithm SHA256).Hash
    [ordered]@{ status = $receipt.status; version = $Version; sourceCommit = $commit; sourceTree = $tree; manifestSha256 = $manifestSha; msiSha256 = $receipt.msiSha256; zipSha256 = $receipt.zipSha256; receiptPath = $receiptPath; receiptSha256 = $receiptSha; installerExecuted = $false } | ConvertTo-Json -Compress
} catch {
    $code = [string]$_.Exception.Message
    if ($code -notmatch '^(beta_|submission_|release_)[a-z_]+$') { $code = 'beta_build_failed' }
    [Console]::Error.WriteLine($code + ':stage=' + $stage)
    exit 1
}
