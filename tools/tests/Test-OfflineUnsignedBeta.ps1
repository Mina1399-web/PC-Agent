#requires -Version 7.0
param([string]$SignedPackageFixturePath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$modulePath = Join-Path $root 'tools/signing/OfflineUnsignedBeta.psm1'
$builderPath = Join-Path $root 'tools/Build-UnsignedBetaOffline.ps1'
$validatorPath = Join-Path $root 'tools/Test-UnsignedBeta.ps1'
$passed = 0
function Assert-Offline([bool]$Condition, [string]$Code) { if (-not $Condition) { throw ('offline_unsigned_beta:' + $Code) } }
function Pass-Offline([string]$Name) { $script:passed++; Write-Output ('PASS ' + $Name) }
function Assert-Throws([scriptblock]$Action, [string]$Expected) {
    $actionError = $null
    try { & $Action }
    catch { $actionError = $_ }
    if ($null -eq $actionError) { throw ('offline_unsigned_beta:expected_' + $Expected) }
    if ($actionError.Exception.Message -cnotmatch [regex]::Escape($Expected)) { throw $actionError }
}
function Assert-IOFailure([scriptblock]$Action, [string]$Code) {
    $blocked = $false
    try { & $Action }
    catch [IO.IOException] { $blocked = $true }
    catch [UnauthorizedAccessException] { $blocked = $true }
    Assert-Offline $blocked $Code
}
function Restore-TestSnapshotFixture([object]$Lease) {
    [OfflineNuGetSnapshotFixtureRecovery]::Restore($Lease)
}
function New-TestNupkg([string]$LiteralPath, [string]$Id, [string]$Version, [string]$Payload) {
    $stream = [IO.File]::Open($LiteralPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $false)
    $fixedPackageTimestamp = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
    try {
        $nuspec = $archive.CreateEntry(($Id + '.nuspec'))
        $nuspec.LastWriteTime = $fixedPackageTimestamp
        $nuspecStream = $nuspec.Open()
        try {
            $bytes = [Text.Encoding]::UTF8.GetBytes('<package><metadata><id>' + $Id + '</id><version>' + $Version + '</version></metadata></package>')
            $nuspecStream.Write($bytes, 0, $bytes.Length)
        } finally { $nuspecStream.Dispose() }
        $asset = $archive.CreateEntry('lib/net8.0/payload.txt')
        $asset.LastWriteTime = $fixedPackageTimestamp
        $assetStream = $asset.Open()
        try { $bytes = [Text.Encoding]::UTF8.GetBytes($Payload); $assetStream.Write($bytes, 0, $bytes.Length) }
        finally { $assetStream.Dispose() }
    } finally { $archive.Dispose(); $stream.Dispose() }
}
function Get-TestPackagePin([string]$LiteralPath, [string]$Id, [string]$Version, [psobject]$HashProvider) {
    $hashes = Get-OfflineNuGetPackageHashes -LiteralPath $LiteralPath -HashProvider $HashProvider
    return [ordered]@{ id = $Id.ToLowerInvariant(); version = $Version; archiveSha256 = $hashes.ArchiveSha256; archiveSha512 = $hashes.ArchiveSha512; nugetContentHash = $hashes.NuGetContentHash }
}
# Explicit fixture source graph; never infer allowed edges from the assets being validated.
function New-TestRestoreSourceGraph([string]$SourceRoot, [string]$PackageCache, [switch]$InfrastructureFixture) {
    $paths = [ordered]@{
        'HostAgent.Service' = 'src/HostAgent.Service/HostAgent.Service.csproj'
        'HostAgent.Helper' = 'src/HostAgent.Helper/HostAgent.Helper.csproj'
        'HostAgent.Cli' = 'src/HostAgent.Cli/HostAgent.Cli.csproj'
        'HostAgent.Desktop' = 'src/HostAgent.Desktop/HostAgent.Desktop.csproj'
        'HostAgent.Core' = 'src/HostAgent.Core/HostAgent.Core.csproj'
        'HostAgent.PowerDiagnostics' = 'src/HostAgent.PowerDiagnostics/HostAgent.PowerDiagnostics.csproj'
        'HostAgent.DeviceControlCenter' = 'src/HostAgent.DeviceControlCenter/HostAgent.DeviceControlCenter.csproj'
        'IncidentReportCenter' = 'src/HostAgent.IncidentReportCenter/IncidentReportCenter.csproj'
        'HostAgent.GuidedRecommendations.Demo' = 'tools/GuidedRecommendations.Demo/HostAgent.GuidedRecommendations.Demo.csproj'
    }
    $refs = @{
        'HostAgent.Desktop' = @('HostAgent.PowerDiagnostics','HostAgent.DeviceControlCenter')
    }
    if ($InfrastructureFixture) {
        $paths['HostAgent.Infrastructure.Tests'] = 'tests/HostAgent.Infrastructure.Tests/HostAgent.Infrastructure.Tests.csproj'
        $paths['HostAgent.PipeProbe'] = 'tests/HostAgent.PipeProbe/HostAgent.PipeProbe.csproj'
        $paths['HostAgent.DeviceControlCenter.Tests'] = 'tests/HostAgent.DeviceControlCenter.Tests/HostAgent.DeviceControlCenter.Tests.csproj'
        $refs['HostAgent.Infrastructure.Tests'] = @('HostAgent.PipeProbe','HostAgent.Core','HostAgent.Service','HostAgent.DeviceControlCenter','HostAgent.PowerDiagnostics')
        $refs['HostAgent.Helper'] = @('HostAgent.Core')
        $refs['HostAgent.DeviceControlCenter.Tests'] = @('HostAgent.DeviceControlCenter')
    }
    $lines = @('Microsoft Visual Studio Solution File, Format Version 12.00')
    foreach ($name in $paths.Keys) {
        $projectPath = [IO.Path]::GetFullPath((Join-Path $SourceRoot $paths[$name]))
        $dir = [IO.Path]::GetDirectoryName($projectPath)
        $null = New-Item -ItemType Directory -Path (Join-Path $dir 'obj') -Force
        $referenceXml = ''
        if ($refs.ContainsKey($name)) {
            foreach ($target in $refs[$name]) {
                $include = [IO.Path]::GetRelativePath($dir, (Join-Path $SourceRoot $paths[$target])).Replace('\','/')
                $referenceXml += '<ProjectReference Include="' + $include + '" />'
            }
        }
        [IO.File]::WriteAllText($projectPath, ('<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>' + $referenceXml + '</ItemGroup></Project>'), [Text.UTF8Encoding]::new($false))
        if ($name -cne 'HostAgent.PowerDiagnostics') {
            $lines += 'Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "' + $name + '", "' + $paths[$name].Replace('/','\') + '", "{' + [guid]::NewGuid().ToString() + '}"'
            $lines += 'EndProject'
        }
        $assetPath = Join-Path $dir 'obj/project.assets.json'
        if (-not (Test-Path -LiteralPath $assetPath)) {
            $simple = [ordered]@{
                packageFolders = [ordered]@{ (([IO.Path]::GetFullPath($PackageCache).TrimEnd('\','/') + '\')) = [ordered]@{} }
                project = [ordered]@{ restore = [ordered]@{ projectName = $name; projectPath = $projectPath; projectUniqueName = $projectPath }; frameworks = [ordered]@{} }
                libraries = [ordered]@{}
            }
            [IO.File]::WriteAllText($assetPath, ($simple | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        }
    }
    [IO.File]::WriteAllLines((Join-Path $SourceRoot 'HostAgent.sln'), [string[]]$lines, [Text.UTF8Encoding]::new($false))
}
function New-TestPublishAssets([string]$SourceRoot, [string]$PackageCache, [string]$DownloadId, [string]$DownloadVersion, [string]$SdkDownloadId = '', [string]$SdkDownloadVersion = '') {
    $powerDiagnosticsProjectPath = Join-Path $SourceRoot 'src/HostAgent.PowerDiagnostics/HostAgent.PowerDiagnostics.csproj'
    $deviceControlProjectPath = Join-Path $SourceRoot 'src/HostAgent.DeviceControlCenter/HostAgent.DeviceControlCenter.csproj'
    $deviceControlTestsProjectPath = Join-Path $SourceRoot 'tests/HostAgent.DeviceControlCenter.Tests/HostAgent.DeviceControlCenter.Tests.csproj'
    foreach ($projectPath in @($powerDiagnosticsProjectPath, $deviceControlProjectPath, $deviceControlTestsProjectPath)) {
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $projectPath) -Force
        if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
            [IO.File]::WriteAllText($projectPath, '<Project Sdk="Microsoft.NET.Sdk" />', [Text.UTF8Encoding]::new($false))
        }
    }
    foreach ($projectName in @('HostAgent.Service', 'HostAgent.Helper', 'HostAgent.Cli', 'HostAgent.Desktop')) {
        $projectDirectory = Join-Path $SourceRoot ('src/' + $projectName)
        $assetsDirectory = Join-Path $projectDirectory 'obj'
        $null = New-Item -ItemType Directory -Path $assetsDirectory -Force
        $projectPath = [IO.Path]::GetFullPath((Join-Path $projectDirectory ($projectName + '.csproj')))
        if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
            [IO.File]::WriteAllText($projectPath, '<Project Sdk="Microsoft.NET.Sdk" />', [Text.UTF8Encoding]::new($false))
        }
        $targetFramework = if ($projectName -ceq 'HostAgent.Desktop') { 'net10.0-windows10.0.19041.0' } else { 'net10.0-windows' }
        $targetKey = $targetFramework + '/win-x64'
        $downloadDependencies = @(@{ name = $DownloadId; version = ('[' + $DownloadVersion + ', ' + $DownloadVersion + ']') })
        if (-not [string]::IsNullOrWhiteSpace($SdkDownloadId)) {
            $downloadDependencies += @{ name = $SdkDownloadId; version = ('[' + $SdkDownloadVersion + ', ' + $SdkDownloadVersion + ']') }
        }
        $libraries = [ordered]@{}
        $targets = [ordered]@{ $targetKey = [ordered]@{} }
        if ($projectName -ceq 'HostAgent.Desktop') {
            $relativePowerDiagnosticsPath = [IO.Path]::GetRelativePath($projectDirectory, $powerDiagnosticsProjectPath).Replace('\', '/')
            $libraries['HostAgent.PowerDiagnostics/1.0.0'] = [ordered]@{ type = 'project'; path = $relativePowerDiagnosticsPath; msbuildProject = $relativePowerDiagnosticsPath }
            $targets[$targetKey]['HostAgent.PowerDiagnostics/1.0.0'] = [ordered]@{ type = 'project' }
            $relativeDeviceControlPath = [IO.Path]::GetRelativePath($projectDirectory, $deviceControlProjectPath).Replace('\', '/')
            $libraries['HostAgent.DeviceControlCenter/1.0.0'] = [ordered]@{ type = 'project'; path = $relativeDeviceControlPath; msbuildProject = $relativeDeviceControlPath }
            $targets[$targetKey]['HostAgent.DeviceControlCenter/1.0.0'] = [ordered]@{ type = 'project' }
        }
        $assets = [ordered]@{
            packageFolders = [ordered]@{ (([IO.Path]::GetFullPath($PackageCache).TrimEnd('\', '/') + '\')) = [ordered]@{} }
            targets = $targets
            libraries = $libraries
            project = [ordered]@{
                restore = [ordered]@{ projectName = $projectName; projectPath = $projectPath; projectUniqueName = $projectPath; originalTargetFrameworks = @($targetFramework) }
                frameworks = [ordered]@{ $targetFramework = [ordered]@{ targetAlias = $targetFramework; downloadDependencies = $downloadDependencies } }
                runtimes = [ordered]@{ 'win-x64' = [ordered]@{} }
            }
        }
        [IO.File]::WriteAllText((Join-Path $assetsDirectory 'project.assets.json'), ($assets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
    }
    $powerDiagnosticsDirectory = Join-Path $SourceRoot 'src/HostAgent.PowerDiagnostics'
    $powerDiagnosticsAssetsDirectory = Join-Path $powerDiagnosticsDirectory 'obj'
    $null = New-Item -ItemType Directory -Path $powerDiagnosticsAssetsDirectory -Force
    $powerDiagnosticsProjectPath = [IO.Path]::GetFullPath((Join-Path $powerDiagnosticsDirectory 'HostAgent.PowerDiagnostics.csproj'))
    $powerDiagnosticsTfm = 'net10.0-windows'
    $powerDiagnosticsAssets = [ordered]@{
        packageFolders = [ordered]@{ (([IO.Path]::GetFullPath($PackageCache).TrimEnd('\', '/') + '\')) = [ordered]@{} }
        targets = [ordered]@{ $powerDiagnosticsTfm = [ordered]@{} }
        libraries = [ordered]@{}
        project = [ordered]@{
            restore = [ordered]@{ projectName = 'HostAgent.PowerDiagnostics'; projectPath = $powerDiagnosticsProjectPath; projectUniqueName = $powerDiagnosticsProjectPath; originalTargetFrameworks = @($powerDiagnosticsTfm) }
            frameworks = [ordered]@{ $powerDiagnosticsTfm = [ordered]@{ targetAlias = $powerDiagnosticsTfm; downloadDependencies = @() } }
            runtimes = [ordered]@{}
        }
    }
    [IO.File]::WriteAllText((Join-Path $powerDiagnosticsAssetsDirectory 'project.assets.json'), ($powerDiagnosticsAssets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
    if (-not [string]::IsNullOrWhiteSpace($SdkDownloadId)) {
        $deviceControlTargetFramework = 'net10.0-windows10.0.19041.0'
        foreach ($projectName in @('HostAgent.DeviceControlCenter', 'HostAgent.DeviceControlCenter.Tests')) {
            $projectDirectory = Join-Path $SourceRoot $(if ($projectName -ceq 'HostAgent.DeviceControlCenter') { 'src/' + $projectName } else { 'tests/' + $projectName })
            $projectPath = [IO.Path]::GetFullPath((Join-Path $projectDirectory ($projectName + '.csproj')))
            $assetsDirectory = Join-Path $projectDirectory 'obj'
            $null = New-Item -ItemType Directory -Path $assetsDirectory -Force
            $libraries = [ordered]@{}
            $targetLibraries = [ordered]@{}
            if ($projectName -ceq 'HostAgent.DeviceControlCenter.Tests') {
                $relativeDeviceControlPath = [IO.Path]::GetRelativePath($projectDirectory, $deviceControlProjectPath).Replace('\', '/')
                $libraries['HostAgent.DeviceControlCenter/1.0.0'] = [ordered]@{ type = 'project'; path = $relativeDeviceControlPath; msbuildProject = $relativeDeviceControlPath }
                $targetLibraries['HostAgent.DeviceControlCenter/1.0.0'] = [ordered]@{ type = 'project' }
            }
            $assets = [ordered]@{
                packageFolders = [ordered]@{ (([IO.Path]::GetFullPath($PackageCache).TrimEnd('\', '/') + '\')) = [ordered]@{} }
                targets = [ordered]@{ $deviceControlTargetFramework = $targetLibraries }
                libraries = $libraries
                project = [ordered]@{
                    restore = [ordered]@{ projectName = $projectName; projectPath = $projectPath; projectUniqueName = $projectPath; originalTargetFrameworks = @($deviceControlTargetFramework) }
                    frameworks = [ordered]@{ $deviceControlTargetFramework = [ordered]@{ targetAlias = $deviceControlTargetFramework; downloadDependencies = @(@{ name = $SdkDownloadId; version = ('[' + $SdkDownloadVersion + ', ' + $SdkDownloadVersion + ']') }) } }
                    runtimes = [ordered]@{}
                }
            }
            [IO.File]::WriteAllText((Join-Path $assetsDirectory 'project.assets.json'), ($assets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        }
    }
}
function Add-TestCachedPackage([string]$PackageCache, [string]$PackagePath, [System.Collections.IDictionary]$Pin) {
    $directory = Join-Path (Join-Path $PackageCache ([string]$Pin.id)) ([string]$Pin.version)
    $null = New-Item -ItemType Directory -Path $directory -Force
    $cached = Join-Path $directory ([string]$Pin.id + '.' + [string]$Pin.version + '.nupkg')
    Copy-Item -LiteralPath $PackagePath -Destination $cached -Force
    [IO.File]::WriteAllText(($cached + '.sha512'), [string]$Pin.archiveSha512, [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText((Join-Path $directory '.nupkg.metadata'), (ConvertTo-Json -InputObject ([ordered]@{ version = 2; contentHash = [string]$Pin.nugetContentHash; source = 'offline-test-fixture' }) -Compress), [Text.UTF8Encoding]::new($false))
}
function Set-TestRestrictedDirectoryAcl([string]$LiteralPath) {
    $currentSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $acl = Get-Acl -LiteralPath $LiteralPath
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sidText in @($currentSid, 'S-1-5-18', 'S-1-5-32-544')) {
        $sid = [Security.Principal.SecurityIdentifier]::new($sidText)
        $inheritance = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
        $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid, [Security.AccessControl.FileSystemRights]::FullControl, $inheritance,
            [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow)
        $null = $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $LiteralPath -AclObject $acl
}
function Get-TestDescriptorSnapshot([string]$LiteralPath) {
    $acl = Get-Acl -LiteralPath $LiteralPath -ErrorAction Stop
    # The fixture harness changes only the DACL; owner/group stay untouched and SACL is never requested.
    $sections = [Security.AccessControl.AccessControlSections]::Access
    $rules = [Collections.Generic.List[string]]::new()
    foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        # Preserve ACE order so deny/allow precedence remains part of the comparison.
        $rules.Add(([string[]]@(
            $rule.IdentityReference.Value,
            [int]$rule.AccessControlType,
            [int]$rule.FileSystemRights,
            [int]$rule.InheritanceFlags,
            [int]$rule.PropagationFlags,
            [bool]$rule.IsInherited
        )) -join '|')
    }
    return [pscustomobject]@{
        Sections = $sections
        Sddl = [string]$acl.GetSecurityDescriptorSddlForm($sections)
        # Compare parsed ACE meaning/order separately from SDDL text normalization.
        AccessRules = [string[]]$rules.ToArray()
        OwnerSid = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
        GroupSid = $acl.GetGroup([Security.Principal.SecurityIdentifier]).Value
        Protected = [bool]$acl.AreAccessRulesProtected
    }
}
function Restore-TestDescriptorSnapshot([string]$LiteralPath, [object]$Snapshot) {
    if ($null -eq $Snapshot -or -not (Test-Path -LiteralPath $LiteralPath -PathType Container)) {
        throw 'offline_unsigned_beta:fixture_descriptor_restore_target_missing'
    }
    # Persist only the captured DACL; do not request audit/SACL rights during non-admin fixture cleanup.
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetSecurityDescriptorSddlForm([string]$Snapshot.Sddl, [Security.AccessControl.AccessControlSections]$Snapshot.Sections)
    [IO.FileSystemAclExtensions]::SetAccessControl([IO.DirectoryInfo]::new($LiteralPath), $acl)
    $actual = Get-TestDescriptorSnapshot -LiteralPath $LiteralPath
    $daclSddlEqual = $actual.Sddl -ceq $Snapshot.Sddl
    $daclRulesEqual = $actual.AccessRules.Count -eq $Snapshot.AccessRules.Count
    if ($daclRulesEqual) {
        for ($index = 0; $index -lt $actual.AccessRules.Count; $index++) {
            if ($actual.AccessRules[$index] -cne $Snapshot.AccessRules[$index]) {
                $daclRulesEqual = $false
                break
            }
        }
    }
    $ownerEqual = $actual.OwnerSid -ceq $Snapshot.OwnerSid
    $groupEqual = $actual.GroupSid -ceq $Snapshot.GroupSid
    $protectionEqual = $actual.Protected -eq $Snapshot.Protected
    if (-not ($daclRulesEqual -and $ownerEqual -and $groupEqual -and $protectionEqual)) {
        $diagnostics = @(
            ('dacl_sddl_equal=' + $daclSddlEqual.ToString().ToLowerInvariant()),
            ('dacl_rules_equal=' + $daclRulesEqual.ToString().ToLowerInvariant()),
            ('owner_equal=' + $ownerEqual.ToString().ToLowerInvariant()),
            ('group_equal=' + $groupEqual.ToString().ToLowerInvariant()),
            ('dacl_protection_equal=' + $protectionEqual.ToString().ToLowerInvariant())
        )
        throw ('offline_unsigned_beta:fixture_descriptor_restore_mismatch:' + [string]::Join(',', $diagnostics))
    }
}
function New-TestJunction([string]$LiteralPath, [string]$TargetPath, [Collections.Generic.List[string]]$CreatedJunctions) {
    if (Test-Path -LiteralPath $LiteralPath) { throw 'offline_unsigned_beta:junction_path_not_new' }
    $target = [IO.Path]::GetFullPath($TargetPath)
    if (-not (Test-Path -LiteralPath $target -PathType Container)) { throw 'offline_unsigned_beta:junction_target_missing' }
    $null = New-Item -ItemType Junction -Path $LiteralPath -Target $target -ErrorAction Stop
    $attributes = [IO.File]::GetAttributes($LiteralPath)
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) { throw 'offline_unsigned_beta:junction_not_reparse_point' }
    $CreatedJunctions.Add([IO.Path]::GetFullPath($LiteralPath))
}
function Remove-TestJunction([string]$LiteralPath) {
    if (-not (Test-Path -LiteralPath $LiteralPath)) { return }
    $attributes = [IO.File]::GetAttributes($LiteralPath)
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -or ($attributes -band [IO.FileAttributes]::Directory) -eq 0) {
        throw 'offline_unsigned_beta:junction_cleanup_target_not_link'
    }
    [IO.Directory]::Delete([IO.Path]::GetFullPath($LiteralPath), $false)
    if (Test-Path -LiteralPath $LiteralPath) { throw 'offline_unsigned_beta:junction_cleanup_failed' }
}
try {
    $nonThrowingActionFailure = $null
    try { Assert-Throws { $null = 'no exception' } 'fixture_expected_failure' }
    catch { $nonThrowingActionFailure = $_.Exception.Message }
    Assert-Offline ($nonThrowingActionFailure -ceq 'offline_unsigned_beta:expected_fixture_expected_failure') 'assert-throws rejects a non-throwing action'
    Pass-Offline 'negative assertion rejects actions that return normally'

    foreach ($path in @($modulePath, $builderPath, $validatorPath)) {
        $tokens = $null; $errors = $null
        [Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors) | Out-Null
        Assert-Offline ($errors.Count -eq 0) ('powershell_parse_' + [IO.Path]::GetFileName($path))
    }
    Pass-Offline 'offline builder and validator PowerShell parse'

    Import-Module $modulePath -Force
    # Regression: former layout exceeded MAX_PATH for this pinned publish DLL.
    $profileRoot = Join-Path ([IO.Path]::GetPathRoot($root)) 'Users/fixture-profile/AppData/Local/HostAgent.InternalPrebeta'
    $layout = Get-OfflineWorkLayout -OutputRoot $profileRoot
    $layout2 = Get-OfflineWorkLayout -OutputRoot $profileRoot
    $asset = 'microsoft.extensions.configuration.environmentvariables/10.0.16/lib/net10.0/Microsoft.Extensions.Configuration.EnvironmentVariables.dll'
    $oldCache = Join-Path (Join-Path $profileRoot ('.HostAgent-offline-work-' + ('a' * 32))) 'nuget-packages'
    $oldAsset = Join-Path $oldCache $asset
    $newAsset = Join-Path $layout.NuGetPackages $asset
    Assert-Offline ($oldAsset.Length -gt 259 -and $newAsset.Length -le 259) 'offline_publish_path_budget'
    Assert-Offline ($layout.Work -cne $layout2.Work -and (Test-OfflineWorkCleanupPath -OutputRoot $profileRoot -Work $layout.Work) -and (Test-OfflineWorkCleanupPath -OutputRoot $profileRoot -Work $layout2.Work)) 'offline_work_identity_unique_and_full_guid'
    Assert-Offline ($layout.NuGetPackages -ceq (Join-Path $layout.Work 'p')) 'offline_cache_inside_work'
    foreach ($badWork in @((Join-Path $profileRoot ('.haw-' + ('a' * 31))), (Join-Path $profileRoot ('.haw-' + ('g' * 32))), (Join-Path $profileRoot ('.haw-' + ('a' * 32) + '.bak')), (Join-Path $profileRoot ('.HostAgent-offline-work-' + ('a' * 32))), (Join-Path (Join-Path $profileRoot 'nested') ('.haw-' + ('a' * 32))), (Join-Path ($profileRoot + '-other') ('.haw-' + ('a' * 32))), $profileRoot)) {
        Assert-Offline (-not (Test-OfflineWorkCleanupPath -OutputRoot $profileRoot -Work $badWork)) 'offline_cleanup_rejects_non_owned_work'
    }
    Pass-Offline 'shortened work path retains a full unique GUID and strict direct-child cleanup'
    $checkedInAllowlist = Get-Content -LiteralPath (Join-Path $root 'tools/signing/OfflineNuGetAllowlist.json') -Raw | ConvertFrom-Json -AsHashtable
    $dotnetCommand = Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1
    $dotnetPath = [IO.Path]::GetFullPath($dotnetCommand.Source)
    $dotnetRoot = [IO.Path]::GetDirectoryName($dotnetPath)
    $dotnetVersion = (& $dotnetPath --version).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'offline_unsigned_beta:dotnet_version_query_failed' }
    $nugetHashProvider = Get-OfflineNuGetHashProvider -DotNetRoot $dotnetRoot -DotNetVersion $dotnetVersion -Allowlist $checkedInAllowlist
    Assert-Throws { Get-OfflineNuGetHashProvider -DotNetRoot $dotnetRoot -DotNetVersion '10.0.402' -Allowlist $checkedInAllowlist } 'beta_offline_nuget_hash_provider_invalid'
    Assert-Throws { Get-OfflineNuGetHashProvider -DotNetRoot (Join-Path $env:TEMP 'not-a-pinned-dotnet-root') -DotNetVersion $dotnetVersion -Allowlist $checkedInAllowlist } 'beta_offline_nuget_hash_provider_mismatch'
    $wrongHashProviderAllowlist = ConvertFrom-Json -InputObject (ConvertTo-Json -InputObject $checkedInAllowlist -Depth 10) -AsHashtable
    $wrongHashProviderAllowlist.hashProvider.assemblies[0].sha256 = '0' * 64
    Assert-Throws { Get-OfflineNuGetHashProvider -DotNetRoot $dotnetRoot -DotNetVersion $dotnetVersion -Allowlist $wrongHashProviderAllowlist } 'beta_offline_nuget_hash_provider_mismatch'
    Pass-Offline 'NuGet content hash provider fails closed on unsupported SDK and changed assembly pin'
    if ([string]::IsNullOrWhiteSpace($SignedPackageFixturePath)) {
        $SignedPackageFixturePath = Join-Path (Join-Path (Join-Path $env:USERPROFILE '.nuget/packages/microsoft.data.sqlite') '10.0.16') 'microsoft.data.sqlite.10.0.16.nupkg'
    }
    if (-not (Test-Path -LiteralPath $SignedPackageFixturePath -PathType Leaf)) { throw 'offline_unsigned_beta:signed_nupkg_test_fixture_missing' }
    Add-Type -Path (Join-Path $PSScriptRoot 'OfflineNuGetSnapshotFixtureRecovery.cs') -ErrorAction Stop
    $publicLeaseMethods = ([HostAgent.OfflineBuild.OfflineNuGetSnapshotLease]).GetMethods([Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::Public)
    Assert-Offline (@($publicLeaseMethods | Where-Object Name -ceq 'RestoreFixtureDescriptorsForTest').Count -eq 0) 'production_loaded_lease_exposes_no_fixture_acl_recovery_method'
    Pass-Offline 'test fixture recovery is external to the production-loaded lease API'
    $runtimeRoot = [IO.Path]::GetFullPath((Join-Path $env:TEMP 'offline-wix-runtime-test'))
    $runtimeFolder = [IO.Path]::GetFullPath((Join-Path $runtimeRoot 'shared/Microsoft.NETCore.App'))
    $runtimeInfo = ConvertTo-OfflineWixRuntimeEvidence -DotNetRoot $runtimeRoot -RuntimeOutput @(
        ('Microsoft.NETCore.App 10.0.10 [' + $runtimeFolder + ']'),
        ('Microsoft.NETCore.App 10.0.12 [' + $runtimeFolder + ']'),
        ('Microsoft.WindowsDesktop.App 10.0.12 [' + [IO.Path]::GetFullPath((Join-Path $runtimeRoot 'shared/Microsoft.WindowsDesktop.App')) + ']')
    )
    Assert-Offline ($runtimeInfo.RuntimeVersion -ceq '10.0.12' -and $runtimeInfo.Framework -ceq 'Microsoft.NETCore.App' -and $runtimeInfo.DotNetRoot -ceq $runtimeRoot -and $runtimeInfo.RollForward -ceq 'Major') 'wix_runtime_evidence_records_selected_runtime_and_roll_forward'
    Assert-Throws { ConvertTo-OfflineWixRuntimeEvidence -DotNetRoot $runtimeRoot -RuntimeOutput @('Microsoft.NETCore.App 6.0.33 [' + $runtimeFolder + ']') } 'beta_offline_wix_runtime_invalid'
    Assert-Throws { ConvertTo-OfflineWixRuntimeEvidence -DotNetRoot $runtimeRoot -RuntimeOutput @('Microsoft.NETCore.App 10.0.12 [C:\other\shared\Microsoft.NETCore.App]') } 'beta_offline_wix_runtime_invalid'
    $previousRoot = $env:DOTNET_ROOT
    $previousRollForward = $env:DOTNET_ROLL_FORWARD
    try {
        $env:DOTNET_ROOT = 'C:\prior-dotnet-root'
        $env:DOTNET_ROLL_FORWARD = 'LatestPatch'
        $observed = Invoke-OfflineWixProcess -DotNetRoot $runtimeRoot -Invocation { [pscustomobject]@{ DotNetRoot = $env:DOTNET_ROOT; RollForward = $env:DOTNET_ROLL_FORWARD } }
        Assert-Offline ($observed.DotNetRoot -ceq $runtimeRoot -and $observed.RollForward -ceq 'Major') 'wix_process_receives_pinned_runtime_environment'
        Assert-Offline ($env:DOTNET_ROOT -ceq 'C:\prior-dotnet-root' -and $env:DOTNET_ROLL_FORWARD -ceq 'LatestPatch') 'wix_process_environment_is_restored'
        Remove-Item Env:DOTNET_ROOT -ErrorAction SilentlyContinue
        Remove-Item Env:DOTNET_ROLL_FORWARD -ErrorAction SilentlyContinue
        $observed = Invoke-OfflineWixProcess -DotNetRoot $runtimeRoot -Invocation { [pscustomobject]@{ DotNetRoot = $env:DOTNET_ROOT; RollForward = $env:DOTNET_ROLL_FORWARD } }
        Assert-Offline ($observed.DotNetRoot -ceq $runtimeRoot -and $observed.RollForward -ceq 'Major' -and $null -eq $env:DOTNET_ROOT -and $null -eq $env:DOTNET_ROLL_FORWARD) 'wix_process_environment_returns_to_unset_state'
        $env:DOTNET_ROOT = 'C:\prior-dotnet-root'
        $env:DOTNET_ROLL_FORWARD = 'LatestPatch'
        Assert-Throws { Invoke-OfflineWixProcess -DotNetRoot $runtimeRoot -Invocation { throw 'synthetic_wix_failure' } } 'synthetic_wix_failure'
        Assert-Offline ($env:DOTNET_ROOT -ceq 'C:\prior-dotnet-root' -and $env:DOTNET_ROLL_FORWARD -ceq 'LatestPatch') 'wix_process_environment_is_restored_after_failure'
    } finally {
        if ($null -eq $previousRoot) { Remove-Item Env:DOTNET_ROOT -ErrorAction SilentlyContinue } else { $env:DOTNET_ROOT = $previousRoot }
        if ($null -eq $previousRollForward) { Remove-Item Env:DOTNET_ROLL_FORWARD -ErrorAction SilentlyContinue } else { $env:DOTNET_ROLL_FORWARD = $previousRollForward }
    }
    Pass-Offline 'WiX runtime roll-forward is scoped to the child process and recorded'
    $hostVmUuid = '290c26ce-ad00-4c3d-8b7a-e1f88dc2086c'
    $guestHardwareUuid = '0bb543d1-7bb0-43ed-9c94-596d63ef3310'
    Assert-Offline ($hostVmUuid -cne $guestHardwareUuid) 'virtualbox_vm_uuid_differs_from_guest_hardware_uuid'
    $validVm = [ordered]@{
        ComputerName = 'AGENTPC'; Model = 'VirtualBox'; ProductUuid = $guestHardwareUuid
        VBoxServiceStatus = 'Running'; UserName = 'AgentPC\vmdev'; IsAdministrator = $false
    }
    Assert-OfflineDevVmEvidence $validVm
    Pass-Offline 'approved guest hardware UUID is accepted'
    foreach ($mutation in @(
        @{ Key = 'ComputerName'; Value = 'MINAPC' },
        @{ Key = 'Model'; Value = 'Physical' },
        @{ Key = 'ProductUuid'; Value = $hostVmUuid },
        @{ Key = 'VBoxServiceStatus'; Value = 'Stopped' },
        @{ Key = 'UserName'; Value = 'AgentPC\other' },
        @{ Key = 'IsAdministrator'; Value = $true }
    )) {
        $candidate = [ordered]@{}; foreach ($key in $validVm.Keys) { $candidate[$key] = $validVm[$key] }
        $candidate[$mutation.Key] = $mutation.Value
        Assert-Throws { Assert-OfflineDevVmEvidence $candidate } 'beta_offline_dev_vm_required'
    }
    Pass-Offline 'host VM UUID cannot substitute for guest hardware UUID; other identity guards fail closed'

    $shaA = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
    $shaB = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'
    Assert-OfflineSourceIdentity -ExpectedCommit $shaA -ExpectedTree $shaB -ActualCommit $shaA -ActualTree $shaB -Status ''
    $identityCalls = 0
    $identityReader = { $script:identityCalls++; [pscustomobject]@{ Commit = $shaA; Tree = $shaB; Status = '' } }
    $stableIdentity = Assert-OfflineSourceIdentityStable -ExpectedCommit $shaA -ExpectedTree $shaB -IdentityReader $identityReader
    Assert-Offline ($stableIdentity.Commit -ceq $shaA -and $identityCalls -eq 1) 'final source identity reader is invoked and checked'
    $movedIdentityReader = { [pscustomobject]@{ Commit = $shaA; Tree = $shaA; Status = '' } }
    Assert-Throws { Assert-OfflineSourceIdentityStable -ExpectedCommit $shaA -ExpectedTree $shaB -IdentityReader $movedIdentityReader } 'beta_offline_source_identity_invalid'
    Assert-Throws { Assert-OfflineSourceIdentity -ExpectedCommit $shaA -ExpectedTree $shaB -ActualCommit $shaB -ActualTree $shaB -Status '' } 'beta_offline_source_identity_invalid'
    Assert-Throws { Assert-OfflineSourceIdentity -ExpectedCommit $shaA -ExpectedTree $shaB -ActualCommit $shaA -ActualTree $shaB -Status '?? untracked.txt' } 'beta_offline_source_identity_invalid'
    Assert-Throws { Assert-OfflineSourceIdentity -ExpectedCommit 'not-a-sha' -ExpectedTree $shaB -ActualCommit $shaA -ActualTree $shaB -Status '' } 'beta_offline_source_identity_invalid'
    Pass-Offline 'commit, tree and complete clean-status pins are required'

    $currentSid = 'S-1-5-21-1-2-3-1001'
    $fullControl = [int][Security.AccessControl.FileSystemRights]::FullControl
    $rules = @(
        @{ Sid = $currentSid; Rights = $fullControl; AccessControlType = 'Allow' },
        @{ Sid = 'S-1-5-18'; Rights = $fullControl; AccessControlType = 'Allow' },
        @{ Sid = 'S-1-5-32-544'; Rights = $fullControl; AccessControlType = 'Allow' }
    )
    Assert-OfflineRestrictedAclState -State ([ordered]@{ OwnerSid = $currentSid; Protected = $true; Rules = $rules }) -CurrentSid $currentSid -RequireProtectedDacl
    Assert-Throws { Assert-OfflineRestrictedAclState -State ([ordered]@{ OwnerSid = $currentSid; Protected = $false; Rules = $rules }) -CurrentSid $currentSid -RequireProtectedDacl } 'beta_offline_output_acl_invalid'
    $broadRules = @($rules) + @{ Sid = 'S-1-1-0'; Rights = $fullControl; AccessControlType = 'Allow' }
    Assert-Throws { Assert-OfflineRestrictedAclState -State ([ordered]@{ OwnerSid = $currentSid; Protected = $true; Rules = $broadRules }) -CurrentSid $currentSid -RequireProtectedDacl } 'beta_offline_output_acl_invalid'
    $denyRules = @($rules) + @{ Sid = $currentSid; Rights = $fullControl; AccessControlType = 'Deny' }
    Assert-Throws { Assert-OfflineRestrictedAclState -State ([ordered]@{ OwnerSid = $currentSid; Protected = $true; Rules = $denyRules }) -CurrentSid $currentSid -RequireProtectedDacl } 'beta_offline_output_acl_invalid'
    $missingGrant = @($rules | Where-Object Sid -ne 'S-1-5-32-544')
    Assert-Throws { Assert-OfflineRestrictedAclState -State ([ordered]@{ OwnerSid = $currentSid; Protected = $true; Rules = $missingGrant }) -CurrentSid $currentSid -RequireProtectedDacl } 'beta_offline_output_acl_invalid'
    Pass-Offline 'output ACL requires protected owner-only/SYSTEM/Administrators allow rules'

    $snapshot = $null
    $testSnapshotLeases = [Collections.Generic.List[object]]::new()
    $testJunctions = [Collections.Generic.List[string]]::new()
    $fixture = Join-Path ([IO.Path]::GetTempPath()) ('hostagent-offline-guard-' + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $fixture
    $fixtureOriginalDescriptor = Get-TestDescriptorSnapshot -LiteralPath $fixture
    try {
        Set-TestRestrictedDirectoryAcl -LiteralPath $fixture
        $currentSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        Assert-OfflineRestrictedDirectory -LiteralPath $fixture -CurrentSid $currentSid -RequireProtectedDacl
        $restrictedFixtureDescriptor = Get-TestDescriptorSnapshot -LiteralPath $fixture
        Assert-Offline ($restrictedFixtureDescriptor.OwnerSid -ceq $currentSid -and $restrictedFixtureDescriptor.Protected) 'temporary fixture applies and verifies its test-only restricted DACL'
        $source = Join-Path $fixture 'source'; $rootPath = Join-Path $fixture 'output'
        $null = New-Item -ItemType Directory -Path $source
        $null = New-Item -ItemType Directory -Path $rootPath
        $nugetSource = Join-Path $fixture 'nuget'
        $null = New-Item -ItemType Directory -Path $nugetSource
        $package = Join-Path $rootPath 'HostAgent-1.2.20-review'
        Assert-OfflinePackagePath -PackagePath $package -OutputRoot $rootPath -SourcePath $source
        Assert-Throws { Assert-OfflinePackagePath -PackagePath (Join-Path $fixture 'HostAgent-outside') -OutputRoot $rootPath -SourcePath $source } 'beta_offline_output_path_invalid'
        Assert-Throws { Assert-OfflinePackagePath -PackagePath $source -OutputRoot $rootPath -SourcePath $source } 'beta_offline_output_path_invalid'
        $null = New-Item -ItemType Directory -Path $package
        Assert-Throws { Assert-OfflinePackagePath -PackagePath $package -OutputRoot $rootPath -SourcePath $source } 'beta_offline_output_path_invalid'
        Assert-OfflineLocalDirectory -LiteralPath $rootPath
        Assert-Throws { Assert-OfflineNuGetSource -LiteralPath $nugetSource -Allowlist ([ordered]@{ format = 2; feed = 'https://api.nuget.org/v3/index.json'; hashProvider = $checkedInAllowlist.hashProvider; packages = @() }) -HashProvider $nugetHashProvider } 'beta_offline_nuget_allowlist_invalid'
        $samplePackage = Join-Path $nugetSource 'sample.package.1.0.0.nupkg'
        New-TestNupkg -LiteralPath $samplePackage -Id 'sample.package' -Version '1.0.0' -Payload 'pinned-content'
        $samplePin = Get-TestPackagePin -LiteralPath $samplePackage -Id 'sample.package' -Version '1.0.0' -HashProvider $nugetHashProvider
        Assert-Offline ($samplePin.archiveSha512 -ceq $samplePin.nugetContentHash) 'unsigned package callback preserves full archive SHA512'
        $nestedFeed = Join-Path $nugetSource 'nested'
        $null = New-Item -ItemType Directory -Path $nestedFeed
        $nestedPackage = Join-Path $nestedFeed 'nested.package.1.0.0.nupkg'
        New-TestNupkg -LiteralPath $nestedPackage -Id 'nested.package' -Version '1.0.0' -Payload 'nested-pinned-content'
        $nestedPin = Get-TestPackagePin -LiteralPath $nestedPackage -Id 'nested.package' -Version '1.0.0' -HashProvider $nugetHashProvider
        $runtimePackage = Join-Path $nugetSource 'microsoft.aspnetcore.app.runtime.win-x64.10.0.12.nupkg'
        New-TestNupkg -LiteralPath $runtimePackage -Id 'Microsoft.AspNetCore.App.Runtime.win-x64' -Version '10.0.12' -Payload 'pinned-runtime-pack-fixture'
        $runtimePin = Get-TestPackagePin -LiteralPath $runtimePackage -Id 'Microsoft.AspNetCore.App.Runtime.win-x64' -Version '10.0.12' -HashProvider $nugetHashProvider
        $allowlist = [ordered]@{ format = 2; feed = 'https://api.nuget.org/v3/index.json'; hashProvider = $checkedInAllowlist.hashProvider; packages = @($samplePin, $nestedPin, $runtimePin) }
        $sourceCount = Assert-OfflineNuGetSource -LiteralPath $nugetSource -Allowlist $allowlist -HashProvider $nugetHashProvider
        $nestedMatches = @($sourceCount.Packages | Where-Object { $_.archiveSha256 -ceq $nestedPin.archiveSha256 }).Count
        Assert-Offline ($sourceCount.PackageCount -eq 3 -and $nestedMatches -eq 1) 'offline feed package identity and content hashes match allowlist across nested feed'

        $signedPin = @($checkedInAllowlist.packages | Where-Object { $_.id -ceq 'microsoft.data.sqlite' -and $_.version -ceq '10.0.16' })
        if ($signedPin.Count -ne 1) { throw 'offline_unsigned_beta:signed_nupkg_test_pin_missing' }
        $signedHashes = Get-OfflineNuGetPackageHashes -LiteralPath $SignedPackageFixturePath -HashProvider $nugetHashProvider
        if (-not (Test-OfflineNuGetPackageSigned -LiteralPath $SignedPackageFixturePath -HashProvider $nugetHashProvider)) {
            throw 'offline_unsigned_beta:signed_nupkg_test_fixture_not_signed'
        }
        Assert-Offline ($signedHashes.ArchiveSha256 -ceq [string]$signedPin[0].archiveSha256 -and
            $signedHashes.ArchiveSha512 -ceq [string]$signedPin[0].archiveSha512 -and
            $signedHashes.NuGetContentHash -ceq [string]$signedPin[0].nugetContentHash -and
            $signedHashes.ArchiveSha512 -cne $signedHashes.NuGetContentHash) 'signed_nupkg_uses_distinct_pinned_archive_and_nuget_content_hashes'
        $signedFeed = Join-Path $fixture 'signed-nuget-feed'
        $null = New-Item -ItemType Directory -Path $signedFeed
        $signedFixtureCopy = Join-Path $signedFeed 'microsoft.data.sqlite.10.0.16.nupkg'
        Copy-Item -LiteralPath $SignedPackageFixturePath -Destination $signedFixtureCopy
        $signedAllowlist = [ordered]@{ format = 2; feed = $checkedInAllowlist.feed; hashProvider = $checkedInAllowlist.hashProvider; packages = @($signedPin[0], $runtimePin) }
        $signedFeedResult = Assert-OfflineNuGetSource -LiteralPath $signedFeed -Allowlist $signedAllowlist -HashProvider $nugetHashProvider
        Assert-Offline ($signedFeedResult.PackageCount -eq 1 -and $signedFeedResult.Packages[0].nugetContentHash -ceq [string]$signedPin[0].nugetContentHash) 'signed_nupkg_feed_is_bound_to_nuget_content_hash'
        foreach ($field in @('archiveSha256', 'archiveSha512', 'nugetContentHash')) {
            $badPin = [ordered]@{
                id = [string]$signedPin[0].id; version = [string]$signedPin[0].version
                archiveSha256 = [string]$signedPin[0].archiveSha256; archiveSha512 = [string]$signedPin[0].archiveSha512
                nugetContentHash = [string]$signedPin[0].nugetContentHash
            }
            if ($field -ceq 'archiveSha256') { $badPin[$field] = ('0' * 64) }
            else { $badPin[$field] = [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData([Text.Encoding]::UTF8.GetBytes('wrong-' + $field))) }
            $badAllowlist = [ordered]@{ format = 2; feed = $checkedInAllowlist.feed; hashProvider = $checkedInAllowlist.hashProvider; packages = @($badPin) }
            Assert-Throws { Assert-OfflineNuGetSource -LiteralPath $signedFeed -Allowlist $badAllowlist -HashProvider $nugetHashProvider } 'beta_offline_nuget_hash_mismatch'
        }
        Pass-Offline 'signed package fixture rejects tampering in archive SHA256, archive SHA512 and NuGet content hash domains'

        $signedRestoreRoot = Join-Path $fixture 'signed-restore-root'
        $signedPackageCache = Join-Path $fixture 'signed-package-cache'
        $signedAssetsDirectory = Join-Path $signedRestoreRoot 'src/HostAgent.Core/obj'
        $signedCachedDirectory = Join-Path (Join-Path $signedPackageCache $signedPin[0].id) $signedPin[0].version
        $null = New-Item -ItemType Directory -Path $signedAssetsDirectory -Force
        $null = New-Item -ItemType Directory -Path $signedCachedDirectory -Force
        $signedCachedPackage = Join-Path $signedCachedDirectory 'microsoft.data.sqlite.10.0.16.nupkg'
        Copy-Item -LiteralPath $SignedPackageFixturePath -Destination $signedCachedPackage
        [IO.File]::WriteAllText(($signedCachedPackage + '.sha512'), [string]$signedPin[0].archiveSha512, [Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText((Join-Path $signedCachedDirectory '.nupkg.metadata'), (ConvertTo-Json -InputObject ([ordered]@{ version = 2; contentHash = [string]$signedPin[0].nugetContentHash; source = 'offline-test-fixture' }) -Compress), [Text.UTF8Encoding]::new($false))
        Add-TestCachedPackage -PackageCache $signedPackageCache -PackagePath $runtimePackage -Pin $runtimePin
        $signedAssets = [ordered]@{
            packageFolders = [ordered]@{ (([IO.Path]::GetFullPath($signedPackageCache).TrimEnd('\', '/') + '\')) = [ordered]@{} }
            project = [ordered]@{ restore = [ordered]@{ projectName = 'HostAgent.Core'; projectPath = (Join-Path $signedRestoreRoot 'src/HostAgent.Core/HostAgent.Core.csproj'); projectUniqueName = (Join-Path $signedRestoreRoot 'src/HostAgent.Core/HostAgent.Core.csproj') }; frameworks = [ordered]@{} }
            libraries = [ordered]@{ 'microsoft.data.sqlite/10.0.16' = [ordered]@{ type = 'package'; sha512 = [string]$signedPin[0].nugetContentHash } }
        }
        $signedAssetsPath = Join-Path $signedAssetsDirectory 'project.assets.json'
        [IO.File]::WriteAllText($signedAssetsPath, ($signedAssets | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
        New-TestPublishAssets -SourceRoot $signedRestoreRoot -PackageCache $signedPackageCache -DownloadId $runtimePin.id -DownloadVersion $runtimePin.version
        New-TestRestoreSourceGraph -SourceRoot $signedRestoreRoot -PackageCache $signedPackageCache
        $signedRestoreResult = Assert-OfflineRestoredPackages -SourceRoot $signedRestoreRoot -PackageCache $signedPackageCache -Allowlist $signedAllowlist -HashProvider $nugetHashProvider
        Assert-Offline ($signedRestoreResult.PackageCount -eq 2 -and $signedRestoreResult.PublishProjects.Count -eq 4) 'signed restore validates download-only runtime pack, four win-x64 publish assets, and content hash separately from archive sidecar'
        [IO.File]::WriteAllText(($signedCachedPackage + '.sha512'), [string]$signedPin[0].nugetContentHash, [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $signedRestoreRoot -PackageCache $signedPackageCache -Allowlist $signedAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_cache_hash_mismatch'
        [IO.File]::WriteAllText(($signedCachedPackage + '.sha512'), [string]$signedPin[0].archiveSha512, [Text.UTF8Encoding]::new($false))
        $signedAssets.libraries['microsoft.data.sqlite/10.0.16'].sha512 = [string]$signedPin[0].archiveSha512
        [IO.File]::WriteAllText($signedAssetsPath, ($signedAssets | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $signedRestoreRoot -PackageCache $signedPackageCache -Allowlist $signedAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_package_unapproved'
        $signedAssets.libraries['microsoft.data.sqlite/10.0.16'].sha512 = [string]$signedPin[0].nugetContentHash
        [IO.File]::WriteAllText($signedAssetsPath, ($signedAssets | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
        $signedMetadataPath = Join-Path $signedCachedDirectory '.nupkg.metadata'
        [IO.File]::WriteAllText($signedMetadataPath, (ConvertTo-Json -InputObject ([ordered]@{ version = 2; contentHash = ('A' * 88); source = 'offline-test-fixture' }) -Compress), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $signedRestoreRoot -PackageCache $signedPackageCache -Allowlist $signedAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_cache_hash_mismatch'
        Pass-Offline 'signed restore rejects archive hash in assets and mismatched NuGet metadata content hash'
        $snapshotParent = Join-Path $fixture 'snapshot-work'
        $null = New-Item -ItemType Directory -Path $snapshotParent
        $snapshot = Copy-OfflineNuGetSourceSnapshot -SourcePath $nugetSource -SnapshotPath (Join-Path $snapshotParent 'verified-nuget') -Allowlist $allowlist -HashProvider $nugetHashProvider -CurrentSid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
        $testSnapshotLeases.Add($snapshot.Lease)
        $snapshotPath = $snapshot.Path
        $snapshotInventory = $snapshot.Inventory
        Assert-Offline ($snapshotInventory.PackageCount -eq 3 -and (Test-Path -LiteralPath (Join-Path $snapshotPath 'nested/nested.package.1.0.0.nupkg') -PathType Leaf)) 'handle-copied snapshot preserves a verified nested package and identity'
        $snapshot.Lease.VerifyLockedSnapshot()
        $snapshotFiles = @(Get-ChildItem -LiteralPath $snapshotPath -File -Recurse -ErrorAction Stop)
        $snapshotPackagePath = Join-Path $snapshotPath 'sample.package.1.0.0.nupkg'
        $nestedSnapshotPath = Join-Path $snapshotPath 'nested/nested.package.1.0.0.nupkg'
        $beforeBlockedWrites = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($snapshotPackagePath)))
        Assert-IOFailure { [IO.File]::WriteAllText((Join-Path $snapshotPath 'unexpected.nupkg'), 'unapproved') } 'snapshot_add_entry_blocked'
        Assert-IOFailure { $null = [IO.Directory]::CreateDirectory((Join-Path $snapshotPath 'unexpected-directory')) } 'snapshot_add_directory_blocked'
        Assert-IOFailure { $null = [IO.Directory]::CreateDirectory((Join-Path (Join-Path $snapshotPath 'nested') 'unexpected-directory')) } 'snapshot_nested_add_directory_blocked'
        Assert-IOFailure { $stream = [IO.File]::Open($snapshotPackagePath, [IO.FileMode]::Open, [IO.FileAccess]::Write, [IO.FileShare]::Read); $stream.Dispose() } 'snapshot_package_write_blocked'
        Assert-IOFailure { $stream = [IO.File]::Open($nestedSnapshotPath, [IO.FileMode]::Open, [IO.FileAccess]::Write, [IO.FileShare]::Read); $stream.Dispose() } 'snapshot_nested_package_write_blocked'
        Assert-IOFailure { [IO.File]::Move($snapshotPackagePath, ($snapshotPackagePath + '.renamed')) } 'snapshot_package_rename_blocked'
        Assert-IOFailure { [IO.File]::Delete($snapshotPackagePath) } 'snapshot_package_delete_blocked'
        $afterBlockedWrites = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($snapshotPackagePath)))
        $snapshot.Lease.VerifyLockedSnapshot()
        Assert-Offline ($snapshotFiles.Count -eq 3 -and $beforeBlockedWrites -ceq $afterBlockedWrites) 'snapshot remains readable/enumerable and inventory/hash verification passes after direct add/write/rename/delete attempts are blocked'
        Pass-Offline 'snapshot DACL permits reads while denying direct add, write, rename and delete; inventory/hash verification remains valid'
        $restoreFailureState = @{ Count = 0 }
        $restoreFailureHook = {
            param($relativePath)
            $restoreFailureState.Count++
            if ($restoreFailureState.Count -eq 1) { throw 'injected_after_original_dacl_restored' }
        }.GetNewClosure()
        $restoreFailure = $null
        try { $snapshot.Lease.RestoreOriginalSecurityForTest([Action[string]]$restoreFailureHook, $null, $null) } catch { $restoreFailure = $_.Exception }
        Assert-Offline ($null -ne $restoreFailure -and $restoreFailure.Message -match 'beta_offline_nuget_snapshot_acl_restore_failed_relocked_verified' -and
            $restoreFailureState.Count -eq 1 -and $snapshot.Lease.LockAttempted -and $snapshot.Lease.FullyLockedAndVerified -and $snapshot.Lease.RetainWork -and -not $snapshot.Lease.SecurityRestored) 'partial original ACL restore is surfaced after a verified relock'
        Pass-Offline 'partial original ACL restore relocked and verified'
        $snapshot.Lease.VerifyLockedSnapshot()
        Assert-IOFailure { [IO.File]::WriteAllText((Join-Path $snapshotPath 'still-locked.nupkg'), 'unapproved') } 'snapshot_restore_failure_keeps_dacl_locked'
        $snapshot.Lease.VerifyLockedSnapshot()
        Pass-Offline 'snapshot remains DACL-verified after partial restore failure'

        $partialRelockRestoreState = @{ Count = 0 }
        $partialRelockOriginalHook = {
            param($relativePath)
            $partialRelockRestoreState.Count++
            if ($partialRelockRestoreState.Count -eq 1) { throw 'injected_after_original_dacl_restored_before_relock' }
        }.GetNewClosure()
        $partialRelockHook = { param($relativePath) throw 'injected_relock_failure_after_dacl_applied' }.GetNewClosure()
        $partialRelockFailure = $null
        try { $snapshot.Lease.RestoreOriginalSecurityForTest([Action[string]]$partialRelockOriginalHook, [Action[string]]$partialRelockHook, $null) } catch { $partialRelockFailure = $_.Exception }
        Assert-Offline ($null -ne $partialRelockFailure -and $partialRelockFailure.Message -match 'beta_offline_nuget_snapshot_acl_restore_failed_relock_unverified' -and
            $partialRelockRestoreState.Count -eq 1 -and $snapshot.Lease.LockAttempted -and -not $snapshot.Lease.FullyLockedAndVerified -and $snapshot.Lease.RetainWork -and -not $snapshot.Lease.SecurityRestored) 'failed relock after partial original restore remains explicitly unverified and retained'
        Assert-Throws { $snapshot.Lease.VerifyLockedSnapshot() } 'beta_offline_nuget_snapshot_not_locked'
        Assert-Offline (Test-Path -LiteralPath $snapshotPackagePath -PathType Leaf) 'unverified relock failure preserves the unique snapshot without automatic deletion'
        Restore-TestSnapshotFixture $snapshot.Lease
        Assert-Offline ($snapshot.Lease.SecurityRestored -and -not $snapshot.Lease.FullyLockedAndVerified -and -not $snapshot.Lease.RetainWork) 'test-only fixture recovery restores descriptors after unverified relock failure'
        Pass-Offline 'partial restore and relock failure remain surfaced and fixture-only recovery is explicit'

        $finalVerifySnapshotPath = Join-Path $snapshotParent 'final-verify-failure'
        $finalVerifySnapshot = Copy-OfflineNuGetSourceSnapshot -SourcePath $nugetSource -SnapshotPath $finalVerifySnapshotPath -Allowlist $allowlist -HashProvider $nugetHashProvider -CurrentSid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
        $testSnapshotLeases.Add($finalVerifySnapshot.Lease)
        $finalVerifyOriginalState = @{ Count = 0 }
        $finalVerifyOriginalHook = {
            param($relativePath)
            $finalVerifyOriginalState.Count++
            if ($finalVerifyOriginalState.Count -eq 1) { throw 'injected_partial_original_restore_before_final_verify' }
        }.GetNewClosure()
        $finalVerifyHook = { throw 'injected_final_locked_tree_verification_failure' }.GetNewClosure()
        $finalVerifyFailure = $null
        try { $finalVerifySnapshot.Lease.RestoreOriginalSecurityForTest([Action[string]]$finalVerifyOriginalHook, $null, [Action]$finalVerifyHook) } catch { $finalVerifyFailure = $_.Exception }
        Assert-Offline ($null -ne $finalVerifyFailure -and $finalVerifyFailure.Message -match 'beta_offline_nuget_snapshot_acl_restore_failed_relock_unverified' -and
            $finalVerifySnapshot.Lease.LockAttempted -and -not $finalVerifySnapshot.Lease.FullyLockedAndVerified -and $finalVerifySnapshot.Lease.RetainWork -and -not $finalVerifySnapshot.Lease.SecurityRestored) 'final full-tree verification failure after relock is surfaced as unverified'
        Restore-TestSnapshotFixture $finalVerifySnapshot.Lease
        $finalVerifySnapshot.Lease.Dispose()
        $snapshot.Lease.Dispose()
        Pass-Offline 'final lock verification failure preserves an unverified snapshot'

        $successfulRestoreSnapshotPath = Join-Path $snapshotParent 'successful-restore'
        $successfulRestoreSnapshot = Copy-OfflineNuGetSourceSnapshot -SourcePath $nugetSource -SnapshotPath $successfulRestoreSnapshotPath -Allowlist $allowlist -HashProvider $nugetHashProvider -CurrentSid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
        $testSnapshotLeases.Add($successfulRestoreSnapshot.Lease)
        $successfulRestoreSnapshot.Lease.RestoreOriginalSecurity()
        Assert-Offline ($successfulRestoreSnapshot.Lease.SecurityRestored -and -not $successfulRestoreSnapshot.Lease.FullyLockedAndVerified -and -not $successfulRestoreSnapshot.Lease.RetainWork) 'successful restoration clears lock verification and retention state'
        $successfulRestoreSnapshot.Lease.Dispose()
        Pass-Offline 'original DACL restoration completes only with exact successful state'
        $lockFailureSnapshot = Join-Path $snapshotParent 'lock-failure-check'
        $lockFailureState = @{ Count = 0 }
        $lockFailureHook = {
            param($relativePath)
            $lockFailureState.Count++
            if ($lockFailureState.Count -eq 1) { throw 'injected_snapshot_lock_failure_after_dacl_applied' }
        }.GetNewClosure()
        $lockFailureLease = $null
        try { Copy-OfflineNuGetSourceSnapshot -SourcePath $nugetSource -SnapshotPath $lockFailureSnapshot -Allowlist $allowlist -HashProvider $nugetHashProvider -CurrentSid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) -AfterLockForTest $lockFailureHook | Out-Null }
        catch [HostAgent.OfflineBuild.OfflineNuGetSnapshotException] { $lockFailureLease = $_.Exception.Lease }
        if ($null -ne $lockFailureLease) { $testSnapshotLeases.Add($lockFailureLease) }
        Assert-Offline ($null -ne $lockFailureLease -and $lockFailureState.Count -eq 1 -and $lockFailureLease.LockAttempted -and -not $lockFailureLease.FullyLockedAndVerified -and $lockFailureLease.RetainWork -and -not $lockFailureLease.SecurityRestored) 'partial freeze failure returns retained but unverified lease after an actual DACL change'
        $partialLockAcl = Get-Acl -LiteralPath $lockFailureSnapshot -ErrorAction Stop
        $partialOwnerRightsDeny = @($partialLockAcl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) | Where-Object { $_.IdentityReference.Value -ceq 'S-1-3-4' -and $_.AccessControlType -eq [Security.AccessControl.AccessControlType]::Deny })
        $partialOwnerRightsDenyWriteDac = @($partialOwnerRightsDeny | Where-Object { ([int]$_.FileSystemRights -band [int][Security.AccessControl.FileSystemRights]::ChangePermissions) -ne 0 })
        $partialOwnerRightsDenyWriteOwner = @($partialOwnerRightsDeny | Where-Object { ([int]$_.FileSystemRights -band [int][Security.AccessControl.FileSystemRights]::TakeOwnership) -ne 0 })
        Assert-Offline ($partialLockAcl.AreAccessRulesProtected -and $partialLockAcl.GetOwner([Security.Principal.SecurityIdentifier]).Value -ceq [Security.Principal.WindowsIdentity]::GetCurrent().User.Value -and $partialOwnerRightsDeny.Count -eq 1 -and $partialOwnerRightsDenyWriteDac.Count -eq 1 -and $partialOwnerRightsDenyWriteOwner.Count -eq 0) 'partial freeze retains OWNER RIGHTS WRITE_DAC denial and omits WRITE_OWNER denial'
        Assert-Throws { $lockFailureLease.VerifyLockedSnapshot() } 'beta_offline_nuget_snapshot_not_locked'
        Assert-Throws { $lockFailureLease.RestoreOriginalSecurity() } 'beta_offline_nuget_snapshot_restore_state_invalid'
        Assert-Offline (Test-Path -LiteralPath (Join-Path $lockFailureSnapshot 'sample.package.1.0.0.nupkg') -PathType Leaf) 'partial freeze failure neither restores nor deletes the snapshot'
        Restore-TestSnapshotFixture $lockFailureLease
        $lockFailureLease.Dispose()
        Pass-Offline 'partial freeze failure remains unverified, retained, and unavailable to restore'
        [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::AssertCopyBounds([HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumPackageBytes, 0, 0, 2, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumPackageBytes, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumTotalBytes)
        Assert-Throws { [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::AssertCopyBounds(([HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumPackageBytes + 1), 0, 0, 2, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumPackageBytes, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumTotalBytes) } 'beta_offline_nuget_source_limit'
        [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::AssertCopyBounds(1, ([HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumTotalBytes - 1), 0, 2, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumPackageBytes, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumTotalBytes)
        Assert-Throws { [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::AssertCopyBounds(2, ([HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumTotalBytes - 1), 0, 2, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumPackageBytes, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumTotalBytes) } 'beta_offline_nuget_source_limit'
        Assert-Throws { [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::AssertCopyBounds(1, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumTotalBytes, 0, 2, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumPackageBytes, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumTotalBytes) } 'beta_offline_nuget_source_limit'
        [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::AssertCopyBounds(1, 0, 0, 1, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumPackageBytes, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumTotalBytes)
        Assert-Throws { [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::AssertCopyBounds(1, 0, 1, 1, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumPackageBytes, [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumTotalBytes) } 'beta_offline_nuget_source_limit'
        Pass-Offline 'snapshot enforces exact per-file and total byte bounds'
        Remove-Item -LiteralPath $samplePackage -Force
        New-TestNupkg -LiteralPath $samplePackage -Id 'sample.package' -Version '1.0.0' -Payload 'changed-after-snapshot'
        $snapshotAfterSourceMutation = Assert-OfflineNuGetSource -LiteralPath $snapshotPath -Allowlist $allowlist -HashProvider $nugetHashProvider
        $snapshotSample = @($snapshotAfterSourceMutation.Packages | Where-Object { $_.id -ieq $samplePin.id -and $_.version -ceq $samplePin.version })
        Assert-Offline ($snapshotSample.Count -eq 1 -and $snapshotSample[0].archiveSha256 -ceq $samplePin.archiveSha256) 'restore snapshot is unaffected by subsequent source feed mutation'
        Remove-Item -LiteralPath $samplePackage -Force
        New-TestNupkg -LiteralPath $samplePackage -Id 'sample.package' -Version '1.0.0' -Payload 'pinned-content'
        Pass-Offline 'verified feed snapshot is isolated from later source mutation'

        $replacementSnapshot = Join-Path $snapshotParent 'replacement-check'
        $replacementHook = {
            param($relativePath)
            if ($relativePath -ceq 'sample.package.1.0.0.nupkg' -and (Test-Path -LiteralPath $samplePackage)) {
                Remove-Item -LiteralPath $samplePackage -Force
                New-TestNupkg -LiteralPath $samplePackage -Id 'sample.package' -Version '1.0.0' -Payload 'replaced-between-enumeration-and-open'
            }
        }.GetNewClosure()
        Assert-Throws { Copy-OfflineNuGetSourceSnapshot -SourcePath $nugetSource -SnapshotPath $replacementSnapshot -Allowlist $allowlist -HashProvider $nugetHashProvider -CurrentSid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) -AfterEnumerationForTest $replacementHook } 'beta_offline_nuget_source_identity_changed'
        Remove-Item -LiteralPath $samplePackage -Force
        New-TestNupkg -LiteralPath $samplePackage -Id 'sample.package' -Version '1.0.0' -Payload 'pinned-content'
        Pass-Offline 'replacement between enumeration and same-handle open fails closed'

        foreach ($fixtureCase in @(
            @{ Scope = 'root'; Attributes = [uint]0x410 },
            @{ Scope = 'ancestor'; Attributes = [uint]0x410 },
            @{ Scope = 'nested-directory'; Attributes = [uint]0x410 },
            @{ Scope = 'package-file'; Attributes = [uint]0x400 }
        )) {
            Assert-Throws { [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::AssertNoReparsePoint($fixtureCase.Attributes, $fixtureCase.Scope) } 'beta_offline_reparse_point'
        }
        Pass-Offline 'synthetic reparse attribute gate rejects root, ancestor, nested-directory and file entries'

        $junctionTarget = Join-Path $fixture 'junction-target'
        $null = New-Item -ItemType Directory -Path $junctionTarget
        $targetSentinel = Join-Path $junctionTarget 'untouched.txt'
        [IO.File]::WriteAllText($targetSentinel, 'junction-target-sentinel', [Text.UTF8Encoding]::new($false))
        $targetSentinelHash = (Get-FileHash -LiteralPath $targetSentinel -Algorithm SHA256).Hash

        $rootJunction = Join-Path $fixture 'feed-root-junction'
        New-TestJunction -LiteralPath $rootJunction -TargetPath $junctionTarget -CreatedJunctions $testJunctions
        Assert-Throws { Copy-OfflineNuGetSourceSnapshot -SourcePath $rootJunction -SnapshotPath (Join-Path $snapshotParent 'root-junction') -Allowlist $allowlist -HashProvider $nugetHashProvider -CurrentSid $currentSid } 'beta_offline_reparse_point'
        Assert-Offline ((Get-FileHash -LiteralPath $targetSentinel -Algorithm SHA256).Hash -ceq $targetSentinelHash) 'root junction rejection leaves isolated target unchanged'

        $ancestorTarget = Join-Path $fixture 'ancestor-target'
        $null = New-Item -ItemType Directory -Path $ancestorTarget
        $ancestorTargetFeed = Join-Path $ancestorTarget 'feed'
        $null = New-Item -ItemType Directory -Path $ancestorTargetFeed
        $ancestorTargetSentinel = Join-Path $ancestorTargetFeed 'untouched.txt'
        [IO.File]::WriteAllText($ancestorTargetSentinel, 'ancestor-junction-sentinel', [Text.UTF8Encoding]::new($false))
        $ancestorTargetHash = (Get-FileHash -LiteralPath $ancestorTargetSentinel -Algorithm SHA256).Hash
        $ancestorJunction = Join-Path $fixture 'feed-ancestor-junction'
        New-TestJunction -LiteralPath $ancestorJunction -TargetPath $ancestorTarget -CreatedJunctions $testJunctions
        $ancestorFeed = Join-Path $ancestorJunction 'feed'
        Assert-Throws { Copy-OfflineNuGetSourceSnapshot -SourcePath $ancestorFeed -SnapshotPath (Join-Path $snapshotParent 'ancestor-junction') -Allowlist $allowlist -HashProvider $nugetHashProvider -CurrentSid $currentSid } 'beta_offline_reparse_point'
        Assert-Offline ((Get-FileHash -LiteralPath $ancestorTargetSentinel -Algorithm SHA256).Hash -ceq $ancestorTargetHash) 'ancestor junction rejection leaves isolated target unchanged'

        $nestedJunctionFeed = Join-Path $fixture 'feed-with-junction'
        $null = New-Item -ItemType Directory -Path $nestedJunctionFeed
        New-TestNupkg -LiteralPath (Join-Path $nestedJunctionFeed 'sample.package.1.0.0.nupkg') -Id 'sample.package' -Version '1.0.0' -Payload 'pinned-content'
        $nestedJunction = Join-Path $nestedJunctionFeed 'external'
        New-TestJunction -LiteralPath $nestedJunction -TargetPath $junctionTarget -CreatedJunctions $testJunctions
        $targetHashBeforeNestedCopy = (Get-FileHash -LiteralPath $targetSentinel -Algorithm SHA256).Hash
        Assert-Throws { Copy-OfflineNuGetSourceSnapshot -SourcePath $nestedJunctionFeed -SnapshotPath (Join-Path $snapshotParent 'nested-junction') -Allowlist $allowlist -HashProvider $nugetHashProvider -CurrentSid $currentSid } 'beta_offline_reparse_point'
        Assert-Offline ((Get-FileHash -LiteralPath $targetSentinel -Algorithm SHA256).Hash -ceq $targetHashBeforeNestedCopy) 'nested junction rejection leaves isolated target unchanged'
        Pass-Offline 'real root, ancestor and nested directory junctions are rejected without target changes'
        $assetHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes('pinned-content')))
        $currentPackagePin = Get-TestPackagePin -LiteralPath $samplePackage -Id 'sample.package' -Version '1.0.0' -HashProvider $nugetHashProvider
        $wixLikePin = [ordered]@{ Id = 'sample.package'; Version = '1.0.0'; Sha256 = $currentPackagePin.archiveSha256; Assets = @(@{ Path = 'lib/net8.0/payload.txt'; Sha256 = $assetHash }) }
        $verifiedPackage = Assert-OfflineNupkg -LiteralPath $samplePackage -Pin $wixLikePin
        Assert-Offline ($verifiedPackage.packageSha256 -ceq $currentPackagePin.archiveSha256) 'versioned package and named tool assets are hash-verified'
        $wrongPin = [ordered]@{ Id = 'sample.package'; Version = '1.0.0'; Sha256 = ('A' * 64); Assets = @() }
        Assert-Throws { Assert-OfflineNupkg -LiteralPath $samplePackage -Pin $wrongPin } 'beta_dependency_hash_mismatch'
        $restoreRoot = Join-Path $fixture 'restore-root'
        $packageCache = Join-Path $fixture 'isolated-cache'
        $sdkPin = @($checkedInAllowlist.packages | Where-Object { $_.id -ceq 'microsoft.windows.sdk.net.ref' -and $_.version -ceq '10.0.19041.57' })
        if ($sdkPin.Count -ne 1) { throw 'offline_unsigned_beta:windows_sdk_test_pin_missing' }
        $sdkPackage = Join-Path (Join-Path (Join-Path $env:USERPROFILE '.nuget/packages/microsoft.windows.sdk.net.ref') '10.0.19041.57') 'microsoft.windows.sdk.net.ref.10.0.19041.57.nupkg'
        if (-not (Test-Path -LiteralPath $sdkPackage -PathType Leaf)) { throw 'offline_unsigned_beta:windows_sdk_test_fixture_missing' }
        $restoreAllowlist = [ordered]@{ format = 2; feed = $allowlist.feed; hashProvider = $allowlist.hashProvider; packages = @($allowlist.packages) + @($sdkPin[0]) }
        $assetsDirectory = Join-Path $restoreRoot 'tests/HostAgent.Infrastructure.Tests/obj'
        $cachedPackageDirectory = Join-Path $packageCache 'sample.package/1.0.0'
        $projectFilePath = Join-Path $restoreRoot 'tests/HostAgent.Infrastructure.Tests/HostAgent.Infrastructure.Tests.csproj'
        $pipeProbeProjectPath = Join-Path $restoreRoot 'tests/HostAgent.PipeProbe/HostAgent.PipeProbe.csproj'
        $coreProjectPath = Join-Path $restoreRoot 'src/HostAgent.Core/HostAgent.Core.csproj'
        $serviceProjectPath = Join-Path $restoreRoot 'src/HostAgent.Service/HostAgent.Service.csproj'
        $helperProjectPath = Join-Path $restoreRoot 'src/HostAgent.Helper/HostAgent.Helper.csproj'
        $helperAssetsPath = Join-Path (Join-Path $restoreRoot 'src/HostAgent.Helper/obj') 'project.assets.json'
        $null = New-Item -ItemType Directory -Path $assetsDirectory -Force
        $null = New-Item -ItemType Directory -Path $cachedPackageDirectory -Force
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $pipeProbeProjectPath) -Force
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $coreProjectPath) -Force
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $serviceProjectPath) -Force
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $helperProjectPath) -Force
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $helperAssetsPath) -Force
        [IO.File]::WriteAllText($projectFilePath, '<Project Sdk="Microsoft.NET.Sdk" />', [Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText($pipeProbeProjectPath, '<Project Sdk="Microsoft.NET.Sdk" />', [Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText($coreProjectPath, '<Project Sdk="Microsoft.NET.Sdk" />', [Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText($serviceProjectPath, '<Project Sdk="Microsoft.NET.Sdk" />', [Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText($helperProjectPath, '<Project Sdk="Microsoft.NET.Sdk" />', [Text.UTF8Encoding]::new($false))
        Copy-Item -LiteralPath $snapshotPackagePath -Destination (Join-Path $cachedPackageDirectory 'sample.package.1.0.0.nupkg')
        [IO.File]::WriteAllText((Join-Path $cachedPackageDirectory 'sample.package.1.0.0.nupkg.sha512'), $samplePin.archiveSha512, [Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText((Join-Path $cachedPackageDirectory '.nupkg.metadata'), (ConvertTo-Json -InputObject ([ordered]@{ version = 2; contentHash = [string]$samplePin.nugetContentHash; source = 'offline-test-fixture' }) -Compress), [Text.UTF8Encoding]::new($false))
        Add-TestCachedPackage -PackageCache $packageCache -PackagePath $runtimePackage -Pin $runtimePin
        Add-TestCachedPackage -PackageCache $packageCache -PackagePath $sdkPackage -Pin $sdkPin[0]
        $assetsPath = Join-Path $assetsDirectory 'project.assets.json'
        $assets = [ordered]@{ packageFolders = [ordered]@{ (([IO.Path]::GetFullPath($packageCache).TrimEnd('\', '/') + '\')) = [ordered]@{} }; targets = [ordered]@{ 'net8.0' = [ordered]@{ 'HostAgent.Core/1.0.0' = [ordered]@{ type = 'project' }; 'HostAgent.Service/1.0.0' = [ordered]@{ type = 'project' } } }; project = [ordered]@{ restore = [ordered]@{ projectName = 'HostAgent.Infrastructure.Tests'; projectPath = [IO.Path]::GetFullPath($projectFilePath); projectUniqueName = [IO.Path]::GetFullPath($projectFilePath) }; frameworks = [ordered]@{ 'net8.0' = [ordered]@{} } }; libraries = [ordered]@{ 'sample.package/1.0.0' = [ordered]@{ type = 'package'; sha512 = $samplePin.nugetContentHash }; 'HostAgent.PipeProbe/1.0.0' = [ordered]@{ type = 'project'; path = '../HostAgent.PipeProbe/HostAgent.PipeProbe.csproj'; msbuildProject = '../HostAgent.PipeProbe/HostAgent.PipeProbe.csproj' }; 'HostAgent.Core/1.0.0' = [ordered]@{ type = 'project'; path = '../../src/HostAgent.Core/HostAgent.Core.csproj'; msbuildProject = '../../src/HostAgent.Core/HostAgent.Core.csproj' }; 'HostAgent.Service/1.0.0' = [ordered]@{ type = 'project'; path = '../../src/HostAgent.Service/HostAgent.Service.csproj'; msbuildProject = '../../src/HostAgent.Service/HostAgent.Service.csproj' } } }
        $infraTestTfm = 'net10.0-windows10.0.19041.0'
        $assets.targets[$infraTestTfm] = $assets.targets['net8.0']
        $assets.targets.Remove('net8.0')
        $assets.project.frameworks.Remove('net8.0')
        $assets.project.frameworks[$infraTestTfm] = [ordered]@{ targetAlias = $infraTestTfm; downloadDependencies = @(@{ name = $sdkPin[0].id; version = '[10.0.19041.57, 10.0.19041.57]' }) }
        $assets.project.restore.originalTargetFrameworks = @($infraTestTfm)
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
        New-TestPublishAssets -SourceRoot $restoreRoot -PackageCache $packageCache -DownloadId $runtimePin.id -DownloadVersion $runtimePin.version -SdkDownloadId $sdkPin[0].id -SdkDownloadVersion $sdkPin[0].version
        $deviceControlRelativePath = '../../src/HostAgent.DeviceControlCenter/HostAgent.DeviceControlCenter.csproj'
        $assets.libraries['HostAgent.DeviceControlCenter/1.0.0'] = [ordered]@{ type = 'project'; path = $deviceControlRelativePath; msbuildProject = $deviceControlRelativePath }
        $assets.targets[$infraTestTfm]['HostAgent.DeviceControlCenter/1.0.0'] = [ordered]@{ type = 'project' }
        $powerDiagnosticsRelativePath = '../../src/HostAgent.PowerDiagnostics/HostAgent.PowerDiagnostics.csproj'
        $assets.libraries['HostAgent.PowerDiagnostics/1.0.0'] = [ordered]@{ type = 'project'; path = $powerDiagnosticsRelativePath; msbuildProject = $powerDiagnosticsRelativePath }
        $assets.targets[$infraTestTfm]['HostAgent.PowerDiagnostics/1.0.0'] = [ordered]@{ type = 'project' }
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        $helperAssets = Get-Content -LiteralPath $helperAssetsPath -Raw | ConvertFrom-Json -AsHashtable
        $helperAssets.libraries['HostAgent.Core/1.0.0'] = [ordered]@{ type = 'project'; path = '../HostAgent.Core/HostAgent.Core.csproj'; msbuildProject = '../HostAgent.Core/HostAgent.Core.csproj' }
        $helperAssets.targets['net10.0-windows/win-x64']['HostAgent.Core/1.0.0'] = [ordered]@{ type = 'project' }
        [IO.File]::WriteAllText($helperAssetsPath, ($helperAssets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        New-TestRestoreSourceGraph -SourceRoot $restoreRoot -PackageCache $packageCache -InfrastructureFixture
        $assets.project.restore.projectName = 'HostAgent.Core'
        $assets.project.restore.projectPath = [IO.Path]::GetFullPath($coreProjectPath)
        $assets.project.restore.projectUniqueName = [IO.Path]::GetFullPath($coreProjectPath)
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        $assets.project.restore.projectName = 'HostAgent.Infrastructure.Tests'
        $assets.project.restore.projectPath = [IO.Path]::GetFullPath($projectFilePath)
        $assets.project.restore.projectUniqueName = [IO.Path]::GetFullPath($projectFilePath)
        $assets.project.restore.projectUniqueName = [IO.Path]::GetFullPath($coreProjectPath)
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        $assets.project.restore.projectUniqueName = [IO.Path]::GetFullPath($projectFilePath)
        $assets.libraries['sample.package/1.0.0']['type'] = 'project'
        $assets.libraries['sample.package/1.0.0']['path'] = '../../src/HostAgent.Core/HostAgent.Core.csproj'
        $assets.libraries['sample.package/1.0.0']['msbuildProject'] = '../../src/HostAgent.Core/HostAgent.Core.csproj'
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        $assets.libraries['sample.package/1.0.0'].Remove('path')
        $assets.libraries['sample.package/1.0.0'].Remove('msbuildProject')
        $assets.libraries['sample.package/1.0.0']['type'] = 'package'
        $assets.libraries['HostAgent.Core/2.0.0'] = [ordered]@{ type = 'project'; path = '../../src/HostAgent.Core/HostAgent.Core.csproj'; msbuildProject = '../../src/HostAgent.Core/HostAgent.Core.csproj' }
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        $assets.libraries.Remove('HostAgent.Core/2.0.0')
        $assets.libraries['Unknown.Project/1.0.0'] = [ordered]@{ type = 'project'; path = '../../src/HostAgent.Core/HostAgent.Core.csproj'; msbuildProject = '../../src/HostAgent.Core/HostAgent.Core.csproj' }
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        $assets.libraries.Remove('Unknown.Project/1.0.0')
        $assets.targets[$infraTestTfm]['Orphan.Library/1.0.0'] = [ordered]@{ type = 'package' }
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_target_library_orphaned:'
        $assets.targets[$infraTestTfm].Remove('Orphan.Library/1.0.0')
        $assets.targets[$infraTestTfm]['HostAgent.Core/1.0.0']['type'] = 'package'
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_target_library_type_mismatch:'
        $assets.targets[$infraTestTfm]['HostAgent.Core/1.0.0']['type'] = 'project'
        $validCoreLibrary = $assets.libraries['HostAgent.Core/1.0.0']
        $validCorePath = $validCoreLibrary['path']
        $validCoreMsbuildProject = $validCoreLibrary['msbuildProject']
        $validCoreLibrary.Remove('path')
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        $validCoreLibrary['path'] = '../../src/HostAgent.Service/HostAgent.Service.csproj'
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        $validCoreLibrary['path'] = $validCorePath
        $validCoreLibrary['msbuildProject'] = '../../src/HostAgent.Service/HostAgent.Service.csproj'
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        $validCoreLibrary['msbuildProject'] = $validCoreMsbuildProject
        $helperAssets.libraries['HostAgent.Service/1.0.0'] = [ordered]@{ type = 'project'; path = '../HostAgent.Service/HostAgent.Service.csproj'; msbuildProject = '../HostAgent.Service/HostAgent.Service.csproj' }
        [IO.File]::WriteAllText($helperAssetsPath, ($helperAssets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        $helperAssets.libraries.Remove('HostAgent.Service/1.0.0')
        [IO.File]::WriteAllText($helperAssetsPath, ($helperAssets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        $missingProjectAssets = [ordered]@{ packageFolders = $assets.packageFolders; libraries = $assets.libraries }
        [IO.File]::WriteAllText($assetsPath, ($missingProjectAssets | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_metadata_invalid:'
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
        $missingFrameworks = [ordered]@{ packageFolders = $assets.packageFolders; project = [ordered]@{}; libraries = $assets.libraries }
        [IO.File]::WriteAllText($assetsPath, ($missingFrameworks | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_frameworks_invalid:'
        $wrongFrameworks = [ordered]@{ packageFolders = $assets.packageFolders; project = [ordered]@{ frameworks = 'invalid' }; libraries = $assets.libraries }
        [IO.File]::WriteAllText($assetsPath, ($wrongFrameworks | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_frameworks_invalid:'
        $malformedDependency = [ordered]@{ packageFolders = $assets.packageFolders; project = [ordered]@{ frameworks = [ordered]@{ $infraTestTfm = [ordered]@{ downloadDependencies = @([ordered]@{ name = 'sample.package' }) } } }; libraries = $assets.libraries }
        [IO.File]::WriteAllText($assetsPath, ($malformedDependency | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_download_dependency_invalid:'
        $assets.libraries['sample.package/1.0.0'].Remove('type')
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_library_invalid:'
        $assets.libraries['sample.package/1.0.0']['type'] = 'package'
        $assets.libraries['sample.package/1.0.0']['type'] = 'unexpected'
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_library_invalid:'
        $assets.libraries['sample.package/1.0.0']['type'] = 'package'
        $assets.libraries['sample.package/1.0.0'].Remove('sha512')
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_package_invalid:'
        $assets.libraries['sample.package/1.0.0']['sha512'] = $samplePin.nugetContentHash
        $assets.libraries['sample.package/1.0.0']['type'] = 'project'
        $assets.libraries['sample.package/1.0.0']['path'] = '../../src/HostAgent.Core/HostAgent.Core.csproj'
        $assets.libraries['sample.package/1.0.0']['msbuildProject'] = '../../src/HostAgent.Core/HostAgent.Core.csproj'
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        $assets.libraries['sample.package/1.0.0'].Remove('path')
        $assets.libraries['sample.package/1.0.0'].Remove('msbuildProject')
        $assets.libraries['sample.package/1.0.0']['type'] = 'package'
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
        $serviceAssetsPath = Join-Path $restoreRoot 'src/HostAgent.Service/obj/project.assets.json'
        $serviceAssets = Get-Content -LiteralPath $serviceAssetsPath -Raw | ConvertFrom-Json -AsHashtable
        $serviceAssets['project']['restore'].Remove('projectName')
        [IO.File]::WriteAllText($serviceAssetsPath, ($serviceAssets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_app_identity_invalid:HostAgent.Service'
        $serviceAssets['project']['restore']['projectName'] = 'HostAgent.Service'
        $serviceAssets['project']['frameworks']['net10.0-windows'].Remove('targetAlias')
        [IO.File]::WriteAllText($serviceAssetsPath, ($serviceAssets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_app_tfm_invalid:HostAgent.Service'
        $serviceAssets['project']['frameworks']['net10.0-windows']['targetAlias'] = 'net10.0-windows'
        [IO.File]::WriteAllText($serviceAssetsPath, ($serviceAssets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        $restoreResult = Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider
        Assert-Offline ($restoreResult.PackageCount -eq 3 -and $restoreResult.PublishProjects.Count -eq 4 -and $restoreResult.PackageKeys -contains 'microsoft.windows.sdk.net.ref/10.0.19041.57') 'restored assets validate runtime and Windows SDK download hashes plus four win-x64 publish projects'
        $incidentAsset = Join-Path $restoreRoot 'src/HostAgent.IncidentReportCenter/obj/project.assets.json'
        $incidentOriginal = [IO.File]::ReadAllText($incidentAsset)
        $incident = $incidentOriginal | ConvertFrom-Json -AsHashtable
        $incident.project.restore.projectName = 'HostAgent.IncidentReportCenter'
        [IO.File]::WriteAllText($incidentAsset, ($incident | ConvertTo-Json -Depth 8))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        [IO.File]::WriteAllText($incidentAsset, $incidentOriginal)
        $originalInfra = [IO.File]::ReadAllText($assetsPath)
        $missing = $originalInfra | ConvertFrom-Json -AsHashtable
        $missing.libraries.Remove('HostAgent.PipeProbe/1.0.0')
        [IO.File]::WriteAllText($assetsPath, ($missing | ConvertTo-Json -Depth 10))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        [IO.File]::WriteAllText($assetsPath, $originalInfra)
        $sourceOriginal = [IO.File]::ReadAllText($projectFilePath)
        foreach ($invalidReference in @('$(Unknown)/HostAgent.Core.csproj','../../../outside.csproj','../../src/Unlisted/Unlisted.csproj')) {
            [IO.File]::WriteAllText($projectFilePath, ('<Project><ItemGroup><ProjectReference Include="' + $invalidReference + '" /></ItemGroup></Project>'))
            Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_source_graph_invalid'
        }
        [IO.File]::WriteAllText($projectFilePath, '<Project />')
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        [IO.File]::WriteAllText($projectFilePath, $sourceOriginal)
        $unlisted = Join-Path $restoreRoot 'src/Unlisted/obj'
        $null = New-Item -ItemType Directory -Path $unlisted -Force
        $unlistedAsset = Join-Path $unlisted 'project.assets.json'
        [IO.File]::WriteAllText($unlistedAsset, $incidentOriginal)
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_project_library_invalid:'
        Remove-Item -LiteralPath $unlistedAsset
        $incidentDir = Split-Path -Parent (Split-Path -Parent $incidentAsset)
        $renamedDir = $incidentDir + '-fixture-original'
        Move-Item -LiteralPath $incidentDir -Destination $renamedDir
        try {
            $null = New-Item -ItemType Junction -Path $incidentDir -Target $renamedDir
            Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_reparse_point'
        } finally {
            if (Test-Path -LiteralPath $incidentDir) { [IO.Directory]::Delete($incidentDir) }
            Move-Item -LiteralPath $renamedDir -Destination $incidentDir
        }
        Pass-Offline 'source graph rejects dynamic or escaping references, changed edges, missing libraries and exceptional owner mismatch'
        foreach ($projectName in @('HostAgent.Service', 'HostAgent.Helper', 'HostAgent.Cli', 'HostAgent.Desktop')) {
            $appAssetsPath = Join-Path $restoreRoot ('src/' + $projectName + '/obj/project.assets.json')
            $appAssets = Get-Content -LiteralPath $appAssetsPath -Raw | ConvertFrom-Json -AsHashtable
            $expectedTfm = if ($projectName -ceq 'HostAgent.Desktop') { 'net10.0-windows10.0.19041.0' } else { 'net10.0-windows' }
            $runtimeTarget = $expectedTfm + '/win-x64'
            $runtimeKey = 'microsoft.aspnetcore.app.runtime.win-x64/10.0.12'
            $frameworkDownloads = @($appAssets.project.frameworks[$expectedTfm].downloadDependencies)
            $runtimeDownloadOnly = @($frameworkDownloads | Where-Object { $_.name -ieq $runtimePin.id -and $_.version -ceq '[10.0.12, 10.0.12]' }).Count -eq 1
            $sdkDownloadOnly = @($frameworkDownloads | Where-Object { $_.name -ieq $sdkPin[0].id -and $_.version -ceq '[10.0.19041.57, 10.0.19041.57]' }).Count -eq 1
            Assert-Offline ($runtimeDownloadOnly -and $sdkDownloadOnly -and -not $appAssets.libraries.ContainsKey($runtimeKey)) ($projectName + '_runtime_and_sdk_packs_are_exact_download_dependencies')
            if ($projectName -ceq 'HostAgent.Desktop') {
                Assert-Offline ($appAssets.project.restore.originalTargetFrameworks -contains 'net10.0-windows10.0.19041.0' -and $appAssets.targets[$runtimeTarget].ContainsKey('HostAgent.DeviceControlCenter/1.0.0') -and $appAssets.targets[$runtimeTarget].ContainsKey('HostAgent.PowerDiagnostics/1.0.0')) 'desktop_assets_include_device_and_power_diagnostics_edges_on_actual_tfm_rid_key'
            }
            $appAssets.targets.Remove($runtimeTarget)
            [IO.File]::WriteAllText($appAssetsPath, ($appAssets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
            Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } ('beta_offline_restore_app_rid_target_missing:' + $projectName)
            $appAssets.targets[$runtimeTarget] = [ordered]@{}
            [IO.File]::WriteAllText($appAssetsPath, ($appAssets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        }
        foreach ($projectName in @('HostAgent.DeviceControlCenter', 'HostAgent.DeviceControlCenter.Tests')) {
            $projectDirectory = if ($projectName -ceq 'HostAgent.DeviceControlCenter') { 'src' } else { 'tests' }
            $projectAssetsPath = Join-Path $restoreRoot ($projectDirectory + '/' + $projectName + '/obj/project.assets.json')
            $projectAssets = Get-Content -LiteralPath $projectAssetsPath -Raw | ConvertFrom-Json -AsHashtable
            $projectTfm = 'net10.0-windows10.0.19041.0'
            $sdkDownloadOnly = @($projectAssets.project.frameworks[$projectTfm].downloadDependencies | Where-Object { $_.name -ieq $sdkPin[0].id -and $_.version -ceq '[10.0.19041.57, 10.0.19041.57]' }).Count -eq 1
            Assert-Offline ($projectAssets.project.restore.projectName -ceq $projectName -and $projectAssets.project.restore.originalTargetFrameworks -contains $projectTfm -and $sdkDownloadOnly) ($projectName + '_uses_pinned_windows_sdk_download')
            if ($projectName -ceq 'HostAgent.DeviceControlCenter.Tests') {
                Assert-Offline ($projectAssets.libraries.ContainsKey('HostAgent.DeviceControlCenter/1.0.0') -and $projectAssets.targets[$projectTfm].ContainsKey('HostAgent.DeviceControlCenter/1.0.0')) 'device_control_tests_restore_transitive_module_project_edge'
            }
        }
        $serviceAssetsPath = Join-Path $restoreRoot 'src/HostAgent.Service/obj/project.assets.json'
        $serviceAssets = Get-Content -LiteralPath $serviceAssetsPath -Raw | ConvertFrom-Json -AsHashtable
        $serviceAssets.project.frameworks['net10.0-windows'].downloadDependencies[0].version = '[10.0.13, 10.0.13]'
        [IO.File]::WriteAllText($serviceAssetsPath, ($serviceAssets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_package_unapproved'
        $serviceAssets.project.frameworks['net10.0-windows'].downloadDependencies[0].version = '[10.0.12, 10.0.12]'
        [IO.File]::WriteAllText($serviceAssetsPath, ($serviceAssets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        $serviceAssets.project.frameworks['net10.0-windows7.0'] = $serviceAssets.project.frameworks['net10.0-windows']
        $serviceAssets.project.frameworks.Remove('net10.0-windows')
        $serviceAssets.project.frameworks['net10.0-windows7.0'].targetAlias = 'net10.0-windows7.0'
        $serviceAssets.project.restore.originalTargetFrameworks = @('net10.0-windows7.0')
        $serviceAssets.targets['net10.0-windows7.0/win-x64'] = [ordered]@{}
        $serviceAssets.targets.Remove('net10.0-windows/win-x64')
        [IO.File]::WriteAllText($serviceAssetsPath, ($serviceAssets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_app_tfm_invalid:HostAgent.Service'
        $serviceAssets.project.frameworks['net10.0-windows'] = $serviceAssets.project.frameworks['net10.0-windows7.0']
        $serviceAssets.project.frameworks.Remove('net10.0-windows7.0')
        $serviceAssets.project.frameworks['net10.0-windows'].targetAlias = 'net10.0-windows'
        $serviceAssets.project.restore.originalTargetFrameworks = @('net10.0-windows')
        $serviceAssets.targets['net10.0-windows/win-x64'] = [ordered]@{}
        $serviceAssets.targets.Remove('net10.0-windows7.0/win-x64')
        [IO.File]::WriteAllText($serviceAssetsPath, ($serviceAssets | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        $runtimeCachedPackage = Join-Path (Join-Path $packageCache $runtimePin.id) $runtimePin.version
        $runtimeCachedPackage = Join-Path $runtimeCachedPackage ($runtimePin.id + '.' + $runtimePin.version + '.nupkg')
        foreach ($pin in @($runtimePin, $sdkPin[0])) {
            foreach ($field in @('archiveSha256', 'archiveSha512', 'nugetContentHash')) {
                $savedHash = [string]$pin[$field]
                $pin[$field] = if ($field -ceq 'archiveSha256') { '0' * 64 } else { [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData([Text.Encoding]::UTF8.GetBytes('wrong-download-' + $pin.id + '-' + $field))) }
                Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_cache_hash_mismatch'
                $pin[$field] = $savedHash
            }
        }
        $runtimeHoldPath = $runtimeCachedPackage + '.hold'
        Move-Item -LiteralPath $runtimeCachedPackage -Destination $runtimeHoldPath
        try { Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_cache_hash_mismatch' }
        finally { Move-Item -LiteralPath $runtimeHoldPath -Destination $runtimeCachedPackage }
        Pass-Offline 'restore binds both runtime and Windows SDK archive/content hashes and validates the DeviceControl project graph'
        $assets.libraries['sample.package/1.0.0'].sha512 = ('A' * 88)
        [IO.File]::WriteAllText($assetsPath, ($assets | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
        Assert-Throws { Assert-OfflineRestoredPackages -SourceRoot $restoreRoot -PackageCache $packageCache -Allowlist $restoreAllowlist -HashProvider $nugetHashProvider } 'beta_offline_restore_package_unapproved'
        $unapprovedPackage = Join-Path $nugetSource 'unexpected.package.1.0.0.nupkg'
        New-TestNupkg -LiteralPath $unapprovedPackage -Id 'unexpected.package' -Version '1.0.0' -Payload 'unexpected'
        Assert-Throws { Assert-OfflineNuGetSource -LiteralPath $nugetSource -Allowlist $allowlist -HashProvider $nugetHashProvider } 'beta_offline_nuget_package_unapproved'
        Remove-Item -LiteralPath $unapprovedPackage -Force
        Remove-Item -LiteralPath $samplePackage -Force
        New-TestNupkg -LiteralPath $samplePackage -Id 'sample.package' -Version '1.0.0' -Payload 'changed-content'
        Assert-Throws { Assert-OfflineNuGetSource -LiteralPath $nugetSource -Allowlist $allowlist -HashProvider $nugetHashProvider } 'beta_offline_nuget_hash_mismatch'
        $toolPins = Import-PowerShellDataFile (Join-Path $root 'tools/signing/SubmissionInputs.psd1')
        foreach ($pin in @($toolPins.WixToolPackage, $toolPins.WixSdkPackage, $toolPins.WixUtilExtensionPackage)) {
            Assert-Offline ($pin.Version -ceq '5.0.2' -and $pin.Sha256 -match '^[A-F0-9]{64}$' -and $pin.Assets.Count -gt 0) ('complete_wix_asset_pin_' + $pin.Id)
        }
    } finally {
        $cleanupFailures = [Collections.Generic.List[string]]::new()
        foreach ($testLease in $testSnapshotLeases) {
            try {
                if ($testLease.LockAttempted -and -not $testLease.SecurityRestored) { Restore-TestSnapshotFixture $testLease }
                if ($testLease.LockAttempted -and -not $testLease.SecurityRestored) { throw 'snapshot_security_not_restored' }
                $testLease.Dispose()
            } catch { $cleanupFailures.Add(('snapshot:' + $_.Exception.Message)) }
        }
        foreach ($junctionPath in @($testJunctions | Sort-Object Length -Descending)) {
            try { Remove-TestJunction -LiteralPath $junctionPath }
            catch { $cleanupFailures.Add(('junction:' + $_.Exception.Message)) }
        }
        try { Restore-TestDescriptorSnapshot -LiteralPath $fixture -Snapshot $fixtureOriginalDescriptor }
        catch { $cleanupFailures.Add(('fixture-acl:' + $_.Exception.Message)) }
        if ($cleanupFailures.Count -eq 0) {
            try {
                $pending = [Collections.Generic.Stack[string]]::new()
                $pending.Push($fixture)
                while ($pending.Count -gt 0) {
                    foreach ($child in Get-ChildItem -LiteralPath $pending.Pop() -Force -ErrorAction Stop) {
                        if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'fixture_contains_unremoved_reparse_point' }
                        if ($child.PSIsContainer) { $pending.Push($child.FullName) }
                    }
                }
                Remove-Item -LiteralPath $fixture -Recurse -Force -ErrorAction Stop
            } catch { $cleanupFailures.Add(('fixture-cleanup:' + $_.Exception.Message)) }
        }
        if ($cleanupFailures.Count -gt 0) {
            throw ('offline_unsigned_beta:fixture_retained_after_cleanup_failure:' + $fixture + ':' + [string]::Join(';', $cleanupFailures))
        }
    }
    Pass-Offline 'package output must be a new direct child of an existing local directory'

    $builder = Get-Content -LiteralPath $builderPath -Raw
    foreach ($term in @('Get-OfflineDevVmEvidence','Assert-OfflineSourceIdentity','Assert-OfflineSourceIdentityStable','Assert-OfflineRestoredPackages','Assert-OfflineRestrictedDirectory','Assert-OfflinePinnedDependencies','ExpectedSourceCommit','ExpectedSourceTree','Invoke-OfflineWixProcess','wixRuntime = [ordered]@','--source','--no-restore','dependencyInventorySha256','nugetAllowlistSha256','installerExecuted = $false','uploaded = $false','released = $false')) {
        Assert-Offline ($builder.Contains($term, [StringComparison]::Ordinal)) ('builder_missing_' + $term)
    }
    Assert-Offline ($builder.Contains('Copy-OfflineNuGetSourceSnapshot', [StringComparison]::Ordinal) -and
        $builder.Contains('Assert-OfflineNuGetSource -LiteralPath $verifiedNugetSource', [StringComparison]::Ordinal) -and
        $builder.Contains('--source $verifiedNugetSource', [StringComparison]::Ordinal) -and
        -not $builder.Contains('--source ([IO.Path]::GetFullPath($OfflineNuGetSource))', [StringComparison]::Ordinal)) 'offline restore uses a validated private feed snapshot'
    $snapshotInventoryIndex = $builder.IndexOf('$restoreSourceInventory = Assert-OfflineNuGetSource', [StringComparison]::Ordinal)
    $restoreCommandIndex = $builder.IndexOf('& $dotnetPath restore', [StringComparison]::Ordinal)
    $restoreCommands = @([regex]::Matches($builder, '(?m)^\s*& \$dotnetPath restore .+$') | ForEach-Object { $_.Value })
    $restoreCommand = if ($restoreCommands.Count -eq 1) { $restoreCommands[0] } else { '' }
    $ridRuntimePins = @($checkedInAllowlist.packages | Where-Object { $_.id -in @('microsoft.aspnetcore.app.runtime.win-x64', 'microsoft.netcore.app.runtime.win-x64', 'microsoft.windowsdesktop.app.runtime.win-x64', 'microsoft.netcore.app.host.win-x64') -and $_.version -ceq '10.0.12' })
    Assert-Offline ($restoreCommands.Count -eq 1 -and $restoreCommand.Contains('--force', [StringComparison]::Ordinal) -and $restoreCommand.Contains('--runtime win-x64', [StringComparison]::Ordinal) -and $restoreCommand.Contains('-p:SelfContained=true', [StringComparison]::Ordinal) -and $restoreCommand.Contains('--packages $nugetPackages', [StringComparison]::Ordinal) -and $restoreCommand.Contains('--source $verifiedNugetSource', [StringComparison]::Ordinal) -and $restoreCommand.Contains('--configfile $restoreConfig', [StringComparison]::Ordinal) -and $ridRuntimePins.Count -eq 4 -and @($ridRuntimePins | Where-Object { $_.archiveSha256 -notmatch '^[A-F0-9]{64}$' -or $_.archiveSha512 -notmatch '^[A-Za-z0-9+/]{86}==$' -or $_.nugetContentHash -notmatch '^[A-Za-z0-9+/]{86}==$' }).Count -eq 0) 'self-contained win-x64 restore and runtime-pack pins are complete'
    Assert-Offline ($snapshotInventoryIndex -ge 0 -and $snapshotInventoryIndex -lt $restoreCommandIndex -and
        $builder.Contains('$nugetSnapshot.Lease.VerifyLockedSnapshot()', [StringComparison]::Ordinal) -and
        $builder.Contains('$nugetSnapshot.Lease.RestoreOriginalSecurity()', [StringComparison]::Ordinal) -and
        $builder.Contains('$nugetSnapshot.Lease.Dispose()', [StringComparison]::Ordinal) -and
        $builder.Contains('$preserveLockedWork', [StringComparison]::Ordinal)) 'snapshot is revalidated while locked before restore and original ACLs restore only after successful restore'
    $restoreFailureIndex = $builder.IndexOf("if (`$LASTEXITCODE -ne 0) { throw 'beta_offline_restore_failed' }", [StringComparison]::Ordinal)
    $restoredAssetsIndex = if ($restoreFailureIndex -ge 0) { $builder.IndexOf('Assert-OfflineRestoredPackages', $restoreFailureIndex, [StringComparison]::Ordinal) } else { -1 }
    $descriptorRestoreIndex = if ($restoredAssetsIndex -ge 0) { $builder.IndexOf('$nugetSnapshot.Lease.RestoreOriginalSecurity()', $restoredAssetsIndex, [StringComparison]::Ordinal) } else { -1 }
    $restoreOnlyStart = if ($descriptorRestoreIndex -ge 0) { $builder.IndexOf('    if ($RestoreOnly) {', $descriptorRestoreIndex, [StringComparison]::Ordinal) } else { -1 }
    $publishStart = if ($restoreOnlyStart -ge 0) { $builder.IndexOf("    `$stage = 'publish'", $restoreOnlyStart, [StringComparison]::Ordinal) } else { -1 }
    $restoreOnlyBranch = if ($restoreOnlyStart -ge 0 -and $publishStart -gt $restoreOnlyStart) { $builder.Substring($restoreOnlyStart, $publishStart - $restoreOnlyStart) } else { '' }
    $restoreReceiptIndex = if ($restoreOnlyStart -ge 0) { $builder.IndexOf("receiptType = 'HostAgent.OfflineRestoreOnly'", $restoreOnlyStart, [StringComparison]::Ordinal) } else { -1 }
    Assert-Offline ($builder.Contains("[CmdletBinding(DefaultParameterSetName = 'FullBuild')]", [StringComparison]::Ordinal) -and
        $builder.Contains("[Parameter(Mandatory, ParameterSetName = 'RestoreOnly')]", [StringComparison]::Ordinal) -and
        $builder.Contains('[switch]$RestoreOnly', [StringComparison]::Ordinal) -and
        $builder.Contains("[Parameter(Mandatory, ParameterSetName = 'FullBuild')][Parameter(Mandatory, ParameterSetName = 'InternalLocal')][string]`$WixToolPackagePath", [StringComparison]::Ordinal) -and
        -not $builder.Contains("[Parameter(Mandatory, ParameterSetName = 'RestoreOnly')][string]`$WixToolPackagePath", [StringComparison]::Ordinal)) 'restore-only is an explicit parameter set without WiX input requirements'
    Assert-Offline ($restoreFailureIndex -ge 0 -and $restoredAssetsIndex -gt $restoreFailureIndex -and $descriptorRestoreIndex -gt $restoredAssetsIndex -and
        $restoreOnlyStart -gt $descriptorRestoreIndex -and $restoreReceiptIndex -gt $restoreOnlyStart -and
        $restoreOnlyBranch.Contains('$nugetSnapshot.Lease.SecurityRestored', [StringComparison]::Ordinal) -and
        $restoreOnlyBranch.Contains('Assert-OfflineSourceIdentityStable', [StringComparison]::Ordinal) -and
        $restoreOnlyBranch.Contains('Assert-OfflinePlainPath -LiteralPath $restoreOnlyReceiptPath', [StringComparison]::Ordinal) -and
        $restoreOnlyBranch.Contains('[IO.FileStream]::new($restoreOnlyReceiptPath', [StringComparison]::Ordinal) -and
        -not $restoreOnlyBranch.Contains('$restoreReceiptPath', [StringComparison]::Ordinal) -and
        $restoreOnlyBranch.Contains('$restoreReceiptStream.Flush($true)', [StringComparison]::Ordinal) -and
        $restoreOnlyBranch.Contains('return', [StringComparison]::Ordinal)) 'restore-only receipt follows successful restore, asset/hash validation, snapshot descriptor restoration and exact source recheck'
    Assert-Offline ($restoreOnlyBranch -notmatch '(?i)dotnet publish|ZipFile\]::CreateFromDirectory|wixPath build|Build-HostAgentInstallerAction|HostAgent\.msi|New-Item -ItemType Directory -Path \$PackagePath' -and
        $restoreOnlyBranch.Contains('publishExecuted = $false', [StringComparison]::Ordinal) -and
        $restoreOnlyBranch.Contains('wixInvoked = $false', [StringComparison]::Ordinal) -and
        $restoreOnlyBranch.Contains('msiCreated = $false', [StringComparison]::Ordinal) -and
        $restoreOnlyBranch.Contains('zipCreated = $false', [StringComparison]::Ordinal) -and
        $builder.Contains("    `$stage = 'publish'", [StringComparison]::Ordinal) -and $builder.Contains('& dotnet publish', [StringComparison]::Ordinal)) 'restore-only exits before package generation while default full build remains present'
    $restoreSetupStart = $builder.IndexOf('$toolPins = $null', [StringComparison]::Ordinal)
    $restoreSetupEnd = $builder.IndexOf('$restoreConfig =', $restoreSetupStart, [StringComparison]::Ordinal)
    $restoreSetup = if ($restoreSetupStart -ge 0 -and $restoreSetupEnd -gt $restoreSetupStart) { $builder.Substring($restoreSetupStart, $restoreSetupEnd - $restoreSetupStart) } else { '' }
    Assert-Offline ($restoreSetup.Contains('if (-not $RestoreOnly)', [StringComparison]::Ordinal) -and
        $restoreSetup.Contains('Assert-OfflinePinnedDependencies', [StringComparison]::Ordinal) -and
        $builder -match '(?s)if \(-not \$RestoreOnly\)\s*\{\s*\$dotnetRuntimeOutput') 'restore-only skips WiX package pins and runtime probe'
    $wixRootIndex = $builder.IndexOf('$wixToolRoot =', [StringComparison]::Ordinal)
    $wixGuardStart = if ($wixRootIndex -ge 0) { $builder.LastIndexOf('if (-not $RestoreOnly) {', $wixRootIndex, [StringComparison]::Ordinal) } else { -1 }
    $restoreConfigIndex = if ($wixGuardStart -ge 0) { $builder.IndexOf('$restoreConfig =', $wixGuardStart, [StringComparison]::Ordinal) } else { -1 }
    $wixSetup = if ($wixGuardStart -ge 0 -and $restoreConfigIndex -gt $wixGuardStart) { $builder.Substring($wixGuardStart, $restoreConfigIndex - $wixGuardStart) } else { '' }
    Assert-Offline ($wixSetup.Contains('[IO.Compression.ZipFile]::ExtractToDirectory', [StringComparison]::Ordinal) -and
        $wixSetup.Contains('$wixPath --version', [StringComparison]::Ordinal) -and
        $wixSetup.Contains('Assert-OfflineWixVersion', [StringComparison]::Ordinal)) 'WiX package extraction and CLI probe run only in FullBuild parameter set'
    Pass-Offline 'restore-only succeeds only after verified restore and exits before packaging; failures cannot emit success receipt'
    $snapshotSource = Get-Content -LiteralPath (Join-Path $root 'tools/signing/OfflineNuGetFeedSnapshot.cs') -Raw
    Assert-Offline ($snapshotSource.Contains('EntryPoint = "CreateFileW"', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('FileFlagOpenReparsePoint', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('FileIdExtdDirectoryRestartInfo', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('GetIdentity(sourceFile)', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('CopyAndHash(sourceFile, destinationFile', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('OpenDirectory(directory.DestinationPath, expectedIdentity.VolumeSerial, false, true)', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('uint shareMode = ShareRead | (allowWriteShare ? ShareWrite : 0);', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('ConvertStringSecurityDescriptorToSecurityDescriptorW', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('ProtectedDaclSecurityInformation', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('(D;;0x000D0156;;;', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('(D;;WD;;;OW)', [StringComparison]::Ordinal) -and
        -not $snapshotSource.Contains('(D;;WDWO;;;OW)', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('(A;;FA;;;SY)(A;;FA;;;BA)', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('VerifyRestrictedDescriptor(state)', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('RestoreOriginalSecurity', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('lease.LockAttempted = true', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('state.RestrictedDaclApplied = true', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('lease.FullyLockedAndVerified = true', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('lease.RetainWork = true', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('AggregateException(ex, relockFailure)', [StringComparison]::Ordinal) -and
        -not $snapshotSource.Contains('FixtureDescriptorsForTest', [StringComparison]::Ordinal) -and
        -not $snapshotSource.Contains('catch { }', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('FreezeDestinationDirectories(directories', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('FileShareDelete', [StringComparison]::Ordinal) -eq $false -and
        $snapshotSource.Contains('MaximumPackageBytes = 64L * 1024L * 1024L', [StringComparison]::Ordinal) -and
        $snapshotSource.Contains('MaximumTotalBytes = 1024L * 1024L * 1024L', [StringComparison]::Ordinal) -and
        -not $snapshotSource.Contains('File.Copy(', [StringComparison]::Ordinal)) 'snapshot uses pinned handles, identity checks and hard byte bounds without path-copy helper'
    $testHarnessSource = Get-Content -LiteralPath $PSCommandPath -Raw
    $packageStart = $testHarnessSource.IndexOf('function New-TestNupkg', [StringComparison]::Ordinal)
    $packageEnd = $testHarnessSource.IndexOf('function Get-TestPackagePin', $packageStart, [StringComparison]::Ordinal)
    $packageHelper = if ($packageStart -ge 0 -and $packageEnd -gt $packageStart) { $testHarnessSource.Substring($packageStart, $packageEnd - $packageStart) } else { '' }
    Assert-Offline ($packageHelper.Contains('$fixedPackageTimestamp = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)', [StringComparison]::Ordinal) -and
        $packageHelper.Contains('$nuspec.LastWriteTime = $fixedPackageTimestamp', [StringComparison]::Ordinal) -and
        $packageHelper.Contains('$asset.LastWriteTime = $fixedPackageTimestamp', [StringComparison]::Ordinal)) 'test NuGet package fixtures use deterministic archive timestamps'
    $snapshotStart = $testHarnessSource.IndexOf('function Get-TestDescriptorSnapshot', [StringComparison]::Ordinal)
    $snapshotEnd = $testHarnessSource.IndexOf('function Restore-TestDescriptorSnapshot', $snapshotStart, [StringComparison]::Ordinal)
    $snapshotHelper = if ($snapshotStart -ge 0 -and $snapshotEnd -gt $snapshotStart) { $testHarnessSource.Substring($snapshotStart, $snapshotEnd - $snapshotStart) } else { '' }
    $restoreStart = $testHarnessSource.IndexOf('function Restore-TestDescriptorSnapshot', [StringComparison]::Ordinal)
    $restoreEnd = $testHarnessSource.IndexOf('function New-TestJunction', $restoreStart, [StringComparison]::Ordinal)
    $restoreHelper = if ($restoreStart -ge 0 -and $restoreEnd -gt $restoreStart) { $testHarnessSource.Substring($restoreStart, $restoreEnd - $restoreStart) } else { '' }
    Assert-Offline ($snapshotHelper.Contains('GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])', [StringComparison]::Ordinal) -and
        $snapshotHelper.Contains('$rule.IdentityReference.Value', [StringComparison]::Ordinal) -and
        $snapshotHelper.Contains('[int]$rule.AccessControlType', [StringComparison]::Ordinal) -and
        $snapshotHelper.Contains('[int]$rule.FileSystemRights', [StringComparison]::Ordinal) -and
        $snapshotHelper.Contains('[int]$rule.InheritanceFlags', [StringComparison]::Ordinal) -and
        $snapshotHelper.Contains('[int]$rule.PropagationFlags', [StringComparison]::Ordinal) -and
        $snapshotHelper.Contains('[bool]$rule.IsInherited', [StringComparison]::Ordinal)) 'fixture snapshot captures complete ordered DACL access-rule tuples'
    Assert-Offline ($restoreHelper.Contains('[Security.AccessControl.DirectorySecurity]::new()', [StringComparison]::Ordinal) -and
        $testHarnessSource.Contains('$sections = [Security.AccessControl.AccessControlSections]::Access', [StringComparison]::Ordinal) -and
        $restoreHelper.Contains('$Snapshot.Sections', [StringComparison]::Ordinal) -and
        $restoreHelper.Contains('[IO.FileSystemAclExtensions]::SetAccessControl', [StringComparison]::Ordinal) -and
        -not $restoreHelper.Contains('Set-Acl', [StringComparison]::Ordinal) -and
        $restoreHelper.Contains('daclRulesEqual', [StringComparison]::Ordinal) -and
        $restoreHelper.Contains('dacl_rules_equal=', [StringComparison]::Ordinal) -and
        $restoreHelper.Contains('owner_equal=', [StringComparison]::Ordinal) -and
        $restoreHelper.Contains('group_equal=', [StringComparison]::Ordinal) -and
        $restoreHelper.Contains('dacl_protection_equal=', [StringComparison]::Ordinal) -and
        $restoreHelper.Contains('fixture_descriptor_restore_mismatch', [StringComparison]::Ordinal)) 'fixture cleanup applies and verifies only the captured DACL without invoking Set-Acl'
    $fixtureRecoverySource = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'OfflineNuGetSnapshotFixtureRecovery.cs') -Raw
    Assert-Offline ($fixtureRecoverySource.Contains('public static void Restore(object lease)', [StringComparison]::Ordinal) -and
        $fixtureRecoverySource.Contains('GetField("securityStates"', [StringComparison]::Ordinal) -and
        -not $snapshotSource.Contains('RestoreFixtureDescriptorsForTest', [StringComparison]::Ordinal)) 'fixture ACL recovery exists only in test helper and is absent from production-loaded API'
    $layoutSource = Get-Content -LiteralPath $modulePath -Raw
    Assert-Offline ($layoutSource.Contains("NewGuid().ToString('N')", [StringComparison]::Ordinal) -and
        $builder.Contains('$layout = Get-OfflineWorkLayout -OutputRoot $OutputRoot', [StringComparison]::Ordinal) -and
        $builder.Contains('$work = $layout.Work', [StringComparison]::Ordinal) -and
        $builder.Contains('$nugetPackages = $layout.NuGetPackages', [StringComparison]::Ordinal) -and
        $builder.Contains('Test-OfflineWorkCleanupPath -OutputRoot $OutputRoot -Work $fullWork', [StringComparison]::Ordinal) -and
        $builder.Contains('New-Item -ItemType Directory -Path $nugetPackages', [StringComparison]::Ordinal) -and
        $builder.Contains('--force', [StringComparison]::Ordinal) -and
        $builder.Contains('--runtime win-x64', [StringComparison]::Ordinal) -and
        $builder.Contains('-p:SelfContained=true', [StringComparison]::Ordinal) -and
        $builder.Contains('--packages $nugetPackages', [StringComparison]::Ordinal) -and
        $builder.Contains('<fallbackPackageFolders><clear/></fallbackPackageFolders>', [StringComparison]::Ordinal)) 'restore uses a new per-attempt cache without fallback package folders'
    Pass-Offline 'restore is bound to the verified feed and isolated per-attempt package cache'
    Assert-Offline ([regex]::Matches($builder, 'Invoke-OfflineWixProcess -DotNetRoot \$wixRuntime\.DotNetRoot').Count -eq 2 -and $builder -notmatch '\$env:DOTNET_(ROOT|ROLL_FORWARD)\s*=') 'only_wix_subprocesses_receive_runtime_roll_forward'
    $module = Get-Content -LiteralPath $modulePath -Raw
    Assert-Offline ($module.Contains('downloads/', [StringComparison]::Ordinal) -and $module.Contains('dtfPackageNugetHashes', [StringComparison]::Ordinal) -and $module.Contains('wixToolPackage', [StringComparison]::Ordinal) -and $module.Contains('wixSdkPackage', [StringComparison]::Ordinal) -and $module.Contains('wixUtilExtensionPackage', [StringComparison]::Ordinal)) 'complete_wix_tool_sdk_and_extension_package_hashes_are_verified_and_reported'
    $allowlistPath = Join-Path $root 'tools/signing/OfflineNuGetAllowlist.json'
    $allowlist = Get-Content -LiteralPath $allowlistPath -Raw | ConvertFrom-Json -AsHashtable
    Assert-Offline ($allowlist.format -eq 2 -and $allowlist.feed -ceq 'https://api.nuget.org/v3/index.json' -and
        $allowlist.hashProvider.implementation -ceq 'NuGet.Packaging.PackageArchiveReader.GetContentHash' -and
        $allowlist.hashProvider.sdkVersion -ceq '10.0.401' -and @($allowlist.hashProvider.assemblies).Count -eq 5 -and
        @($allowlist.hashProvider.assemblies | Where-Object { $_.file -ceq 'NuGet.Configuration.dll' -and $_.sha256 -match '^[A-F0-9]{64}$' }).Count -eq 1 -and
        @($allowlist.packages).Count -eq 101 -and
        @($allowlist.packages | Where-Object { $_.id -ceq 'microsoft.windows.sdk.net.ref' -and $_.version -ceq '10.0.19041.57' -and $_.archiveSha256 -match '^[A-F0-9]{64}$' -and $_.archiveSha512 -match '^[A-Za-z0-9+/]{86}==$' -and $_.nugetContentHash -match '^[A-Za-z0-9+/]{86}==$' }).Count -eq 1 -and
        @($allowlist.packages | Where-Object { $_.archiveSha256 -notmatch '^[A-F0-9]{64}$' -or $_.archiveSha512 -notmatch '^[A-Za-z0-9+/]{86}==$' -or $_.nugetContentHash -notmatch '^[A-Za-z0-9+/]{86}==$' }).Count -eq 0) 'checked_in_nuget_allowlist_pins_both_archive_hashes_and_separate_content_hash'
    Assert-Offline ($module.Contains('PackageArchiveReader', [StringComparison]::Ordinal) -and
        $module.Contains('GetContentHash', [StringComparison]::Ordinal) -and
        $module.Contains('$unsignedPackageHash', [StringComparison]::Ordinal) -and
        $module.Contains('archiveSha512', [StringComparison]::Ordinal) -and
        $module.Contains('nugetContentHash', [StringComparison]::Ordinal) -and
        $module.Contains('metadata.contentHash', [StringComparison]::Ordinal)) 'hash provider is pinned and NuGet metadata/assets use separate content hash'
    Assert-Offline ($builder -notmatch '(?i)GITHUB_SHA|GITHUB_REPOSITORY|GITHUB_RUN_ID|RUNNER_OS|Set-AuthenticodeSignature|Start-Process|msiexec|upload-artifact|gh release create') 'no_hosted_identity_spoof_signing_install_or_publish'
    Assert-Offline ($builder -notmatch '(?i)https?://') 'offline_builder_has_no_remote_package_source'
    Assert-Offline ($builder.Contains('<packageSources><clear/><add key="offline"', [StringComparison]::Ordinal) -and $builder.Contains('<fallbackPackageFolders><clear/>', [StringComparison]::Ordinal) -and $builder.Contains('--configfile $restoreConfig', [StringComparison]::Ordinal) -and $builder -notmatch '(?i)\.nuget[/\\]packages') 'restore_is_single_local_source_with_no_fallback_or_shared_global_cache'
    $vmIndex = $builder.IndexOf('Get-OfflineDevVmEvidence', [StringComparison]::Ordinal)
    $sourceIndex = $builder.IndexOf('Assert-OfflineSourceIdentity', [StringComparison]::Ordinal)
    $aclIndex = $builder.IndexOf('Assert-OfflineRestrictedDirectory -LiteralPath $OutputRoot', [StringComparison]::Ordinal)
    $workspaceIndex = $builder.IndexOf('New-Item -ItemType Directory -Path $work', [StringComparison]::Ordinal)
    $internalChecksIndex = $builder.IndexOf('Test-UnsignedBetaChecks.ps1', [StringComparison]::Ordinal)
    Assert-Offline ($sourceIndex -ge 0 -and $internalChecksIndex -gt $sourceIndex -and $vmIndex -gt $sourceIndex -and $aclIndex -gt $vmIndex -and $aclIndex -gt $internalChecksIndex -and $workspaceIndex -gt $aclIndex) 'all_preflight_gates_precede_build_workspace'
    $hostedBuilder = (& git -C $root diff --quiet dc3c3ab2a7f1745b692394a13af89bdd373e5cc9 -- tools/Build-UnsignedBeta.ps1 .github/workflows/unsigned-beta.yml)
    Assert-Offline ($LASTEXITCODE -eq 0) 'hosted_builder_and_workflow_unchanged'
    $receiptHashIndex = $builder.IndexOf('$receiptSha =', [StringComparison]::Ordinal)
    $finalIdentityIndex = $builder.LastIndexOf('Assert-OfflineSourceIdentityStable', [StringComparison]::Ordinal)
    Assert-Offline ($receiptHashIndex -ge 0 -and $finalIdentityIndex -gt $receiptHashIndex) 'exact_head_tree_and_clean_status_rechecked_after_manifest_archive_and_receipt'
    Pass-Offline 'WiX, allowlisted NuGet restore and final source identity are pinned'
    $validator = Get-Content -LiteralPath $validatorPath -Raw
    Assert-Offline ($validator.Contains('[switch]$OfflineDevVm', [StringComparison]::Ordinal) -and $validator.Contains('$json.buildMode -cne ''offline-dev-vm''', [StringComparison]::Ordinal) -and $validator.Contains('$json.workflowRunId -notmatch', [StringComparison]::Ordinal)) 'offline_and_hosted_manifest_schemas_are_separate'
    Assert-Offline ($validator.Contains('nugetAllowlistSha256', [StringComparison]::Ordinal) -and $validator.Contains('nugetRestoredPackageCount', [StringComparison]::Ordinal) -and $validator.Contains('$pins.WixSdkPackage', [StringComparison]::Ordinal) -and $validator.Contains('$pins.WixUtilExtensionPackage', [StringComparison]::Ordinal)) 'offline_manifest_verifies_allowlist_and_full_wix_pins'
    Pass-Offline 'offline path uses a separate manifest schema and leaves hosted guard/workflow intact'

    Write-Output ('OfflineUnsignedBetaTests=' + $passed)
    exit 0
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
