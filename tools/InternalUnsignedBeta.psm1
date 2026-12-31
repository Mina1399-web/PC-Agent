#requires -Version 7.0
Set-StrictMode -Version Latest

function Set-InternalBetaDirectoryProtection {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Path)

    if (-not [OperatingSystem]::IsWindows()) { throw 'beta_internal_windows_required' }
    $currentSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    if ($null -eq $currentSid) { throw 'beta_internal_identity_invalid' }
    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetOwner($currentSid)
    $security.SetAccessRuleProtection($true, $false)
    foreach ($sid in @($currentSid, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'), [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            $sid,
            [Security.AccessControl.FileSystemRights]::FullControl,
            [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit,
            [Security.AccessControl.PropagationFlags]::None,
            [Security.AccessControl.AccessControlType]::Allow)
        $security.AddAccessRule($rule)
    }
    $null = [IO.Directory]::CreateDirectory($Path)
    [IO.FileSystemAclExtensions]::SetAccessControl([IO.DirectoryInfo]::new($Path), $security)
    $actual = [IO.FileSystemAclExtensions]::GetAccessControl([IO.DirectoryInfo]::new($Path))
    $actualOwner = $actual.GetOwner([Security.Principal.SecurityIdentifier])
    $actualRules = @($actual.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
    $expectedSids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($sid in @($currentSid.Value, 'S-1-5-18', 'S-1-5-32-544')) { $null = $expectedSids.Add($sid) }
    $actualSids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($rule in $actualRules) {
        if ($rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow -or
            $rule.FileSystemRights -ne [Security.AccessControl.FileSystemRights]::FullControl -or
            $rule.InheritanceFlags -ne ([Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit)) {
            throw 'beta_internal_output_acl_invalid'
        }
        $null = $actualSids.Add($rule.IdentityReference.Value)
    }
    if ($actualOwner -ne $currentSid -or -not $actual.AreAccessRulesProtected -or $actualRules.Count -ne 3 -or
        $actualSids.Count -ne $expectedSids.Count -or @($expectedSids | Where-Object { -not $actualSids.Contains($_) }).Count -ne 0) {
        throw 'beta_internal_output_acl_invalid'
    }
}

function Get-InternalUnsignedBetaRoot {
    [CmdletBinding()]
    param([string]$LocalAppDataPath)

    if ([string]::IsNullOrWhiteSpace($LocalAppDataPath)) { $LocalAppDataPath = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData) }
    if ([string]::IsNullOrWhiteSpace($LocalAppDataPath) -or -not [IO.Path]::IsPathFullyQualified($LocalAppDataPath)) { throw 'beta_internal_profile_path_invalid' }
    $profileRoot = [IO.Path]::GetFullPath($LocalAppDataPath).TrimEnd('\', '/')
    $driveRoot = [IO.Path]::GetPathRoot($profileRoot)
    if ([string]::IsNullOrWhiteSpace($driveRoot) -or $profileRoot.StartsWith('\\', [StringComparison]::Ordinal) -or
        [IO.DriveInfo]::new($driveRoot).DriveType -ne [IO.DriveType]::Fixed) { throw 'beta_internal_profile_path_invalid' }
    $profileItem = Get-Item -LiteralPath $profileRoot -Force -ErrorAction Stop
    if (-not $profileItem.PSIsContainer) { throw 'beta_internal_profile_path_invalid' }
    for ($cursor = $profileItem; $null -ne $cursor; $cursor = $cursor.Parent) {
        if ($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'beta_internal_reparse_point' }
    }

    $root = Join-Path $profileRoot 'HostAgent.InternalPrebeta'
    if (Test-Path -LiteralPath $root) {
        $item = Get-Item -LiteralPath $root -Force -ErrorAction Stop
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'beta_internal_output_path_invalid' }
        $currentSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $acl = [IO.FileSystemAclExtensions]::GetAccessControl([IO.DirectoryInfo]::new($root))
        $actualOwner = $acl.GetOwner([Security.Principal.SecurityIdentifier])
        $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
        $expectedSids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($sid in @($currentSid.Value, 'S-1-5-18', 'S-1-5-32-544')) { $null = $expectedSids.Add($sid) }
        $actualSids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($rule in $rules) {
            if ($rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow -or
                $rule.FileSystemRights -ne [Security.AccessControl.FileSystemRights]::FullControl -or
                $rule.InheritanceFlags -ne ([Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit)) {
                throw 'beta_internal_output_acl_invalid'
            }
            $null = $actualSids.Add($rule.IdentityReference.Value)
        }
        if ($actualOwner -ne $currentSid -or -not $acl.AreAccessRulesProtected -or $rules.Count -ne 3 -or
            $actualSids.Count -ne $expectedSids.Count -or @($expectedSids | Where-Object { -not $actualSids.Contains($_) }).Count -ne 0) {
            throw 'beta_internal_output_acl_invalid'
        }
    } else {
        Set-InternalBetaDirectoryProtection -Path $root
    }
    return $root
}

function Assert-InternalUnsignedBetaOutputPath {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$SourceRoot, [string]$LocalAppDataPath = $env:LOCALAPPDATA)

    $root = Get-InternalUnsignedBetaRoot -LocalAppDataPath $LocalAppDataPath
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
    $prefix = $root.TrimEnd('\', '/') + '\'
    if (-not $full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or
        $full.Equals([IO.Path]::GetFullPath($SourceRoot).TrimEnd('\', '/'), [StringComparison]::OrdinalIgnoreCase) -or
        (Test-Path -LiteralPath $full) -or (Test-Path -LiteralPath ($full + '.zip'))) { throw 'beta_internal_output_path_invalid' }
    for ($cursor = Get-Item -LiteralPath ([IO.Path]::GetDirectoryName($full)) -Force -ErrorAction Stop; $null -ne $cursor; $cursor = $cursor.Parent) {
        if ($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'beta_internal_reparse_point' }
        if ($cursor.FullName.Equals($root, [StringComparison]::OrdinalIgnoreCase)) { break }
        if (-not $cursor.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'beta_internal_output_path_invalid' }
    }
    return $full
}

function New-InternalUnsignedBetaGateResult {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Commit, [Parameter(Mandatory)][string]$Tree, [Parameter(Mandatory)][string]$MainRef)
    return [ordered]@{
        status = 'PASS'; channel = 'internal-local'; sourceCommit = $Commit; sourceTree = $Tree; mainRef = $MainRef
        artifactUpload = $false; releasePublication = $false
        requiredWorkflows = @('Public review build', 'CodeQL Advanced')
        requiredChecks = @('windows-review', 'Analyze (actions)', 'Analyze (csharp)', 'Analyze (python)')
        artifactBuilt = $false
    }
}

Export-ModuleMember -Function Get-InternalUnsignedBetaRoot, Assert-InternalUnsignedBetaOutputPath, New-InternalUnsignedBetaGateResult
