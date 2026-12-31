#requires -Version 7.0
Set-StrictMode -Version Latest

if ($null -eq ('HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'OfflineNuGetFeedSnapshot.cs') -ErrorAction Stop
}

function Assert-OfflineWixVersion {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string[]]$Output,
        [Parameter(Mandatory)][int]$ExitCode,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Pins
    )
    $version = [string]$Pins.WixVersion
    $sourceCommit = [string]$Pins.WixSourceCommit
    if ($version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+$' -or
        $null -eq $Pins.WixToolPackage -or [string]$Pins.WixToolPackage.Version -cne $version -or
        $sourceCommit -cnotmatch '^[a-f0-9]{40}$') {
        throw 'beta_offline_wix_pin_invalid'
    }

    # WiX reports an eight-character source revision. Bind that exact metadata
    # to the full pinned source commit and the already hash-verified tool package.
    $expectedOutput = $version + '+' + $sourceCommit.Substring(0, 8)
    $actualOutput = ($Output -join ' ').Trim()
    if ($ExitCode -ne 0 -or $actualOutput -cne $expectedOutput) {
        throw 'beta_offline_wix_version_mismatch'
    }

    return [ordered]@{ ReportedVersion = $actualOutput; PinnedVersion = $version; PinnedSourceCommit = $sourceCommit }
}

function ConvertTo-OfflineWixRuntimeEvidence {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$DotNetRoot,
        [Parameter(Mandatory)][string[]]$RuntimeOutput
    )
    $trimChars = [char[]]@([char]92, [char]47)
    $root = [IO.Path]::GetFullPath($DotNetRoot).TrimEnd($trimChars)
    $expectedRuntimePath = [IO.Path]::GetFullPath((Join-Path $root 'shared/Microsoft.NETCore.App')).TrimEnd($trimChars)
    $runtimes = @(
        foreach ($line in $RuntimeOutput) {
            if ($line -match '^Microsoft\.NETCore\.App\s+([0-9]+\.[0-9]+\.[0-9]+)\s+\[(.+)\]$') {
                $version = [version]$Matches[1]
                $path = [IO.Path]::GetFullPath($Matches[2]).TrimEnd($trimChars)
                if ($path -ine $expectedRuntimePath -or $version.Major -ne 10) { throw 'beta_offline_wix_runtime_invalid' }
                [pscustomobject]@{ Version = $version; VersionText = $Matches[1] }
            }
        }
    )
    if ($runtimes.Count -lt 1) { throw 'beta_offline_wix_runtime_invalid' }
    $selected = $runtimes | Sort-Object -Property Version -Descending | Select-Object -First 1
    return [pscustomobject]@{
        DotNetRoot = $root
        Framework = 'Microsoft.NETCore.App'
        RuntimeVersion = $selected.VersionText
        RollForward = 'Major'
    }
}

function Invoke-OfflineWixProcess {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$DotNetRoot,
        [Parameter(Mandatory)][scriptblock]$Invocation
    )
    $priorDotnetRoot = $env:DOTNET_ROOT
    $priorDotnetRollForward = $env:DOTNET_ROLL_FORWARD
    try {
        $env:DOTNET_ROOT = $DotNetRoot
        $env:DOTNET_ROLL_FORWARD = 'Major'
        return (& $Invocation)
    } finally {
        if ($null -eq $priorDotnetRoot) { Remove-Item Env:DOTNET_ROOT -ErrorAction SilentlyContinue } else { $env:DOTNET_ROOT = $priorDotnetRoot }
        if ($null -eq $priorDotnetRollForward) { Remove-Item Env:DOTNET_ROLL_FORWARD -ErrorAction SilentlyContinue } else { $env:DOTNET_ROLL_FORWARD = $priorDotnetRollForward }
    }
}

function Assert-OfflineDevVmEvidence {
    [CmdletBinding()]
    param([Parameter(Mandatory)][System.Collections.IDictionary]$Evidence)
    if ($Evidence.ComputerName -ine 'AGENTPC' -or $Evidence.Model -cne 'VirtualBox' -or
        # Win32_ComputerSystemProduct.UUID is VirtualBox's guest hardware UUID.
        # It can differ from the host-side VirtualBox VM UUID.
        $Evidence.ProductUuid -ine '0bb543d1-7bb0-43ed-9c94-596d63ef3310' -or
        $Evidence.VBoxServiceStatus -cne 'Running' -or $Evidence.UserName -ine 'AgentPC\vmdev' -or
        $Evidence.IsAdministrator) { throw 'beta_offline_dev_vm_required' }
}

function Get-OfflineDevVmEvidence {
    [CmdletBinding()]
    param()
    $computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $product = Get-CimInstance -ClassName Win32_ComputerSystemProduct -ErrorAction Stop
    $service = Get-Service -Name VBoxService -ErrorAction Stop
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    $evidence = [ordered]@{
        ComputerName = [string]$computer.Name
        Model = [string]$computer.Model
        ProductUuid = ([string]$product.UUID).ToLowerInvariant()
        VBoxServiceStatus = [string]$service.Status
        UserName = [string]$identity.Name
        IsAdministrator = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }
    Assert-OfflineDevVmEvidence $evidence
    return $evidence
}

function Assert-OfflineSourceIdentity {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ExpectedCommit,
        [Parameter(Mandatory)][string]$ExpectedTree,
        [Parameter(Mandatory)][string]$ActualCommit,
        [Parameter(Mandatory)][string]$ActualTree,
        [Parameter(Mandatory)][AllowEmptyString()][string]$Status
    )
    if ($ExpectedCommit -cnotmatch '^[a-f0-9]{40}$' -or $ExpectedTree -cnotmatch '^[a-f0-9]{40}$' -or
        $ActualCommit -cne $ExpectedCommit -or $ActualTree -cne $ExpectedTree -or $Status.Length -ne 0) {
        throw 'beta_offline_source_identity_invalid'
    }
}

function Assert-OfflineSourceIdentityStable {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ExpectedCommit,
        [Parameter(Mandatory)][string]$ExpectedTree,
        [Parameter(Mandatory)][scriptblock]$IdentityReader
    )
    $current = & $IdentityReader
    if ($null -eq $current -or $null -eq $current.Commit -or $null -eq $current.Tree -or $null -eq $current.Status) {
        throw 'beta_offline_source_identity_invalid'
    }
    Assert-OfflineSourceIdentity -ExpectedCommit $ExpectedCommit -ExpectedTree $ExpectedTree -ActualCommit ([string]$current.Commit) -ActualTree ([string]$current.Tree) -Status ([string]$current.Status)
    return $current
}

function Assert-OfflinePlainPath {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath, [switch]$AllowMissingLeaf)
    $full = [IO.Path]::GetFullPath($LiteralPath)
    $itemPath = if ($AllowMissingLeaf -and -not (Test-Path -LiteralPath $full)) { [IO.Path]::GetDirectoryName($full) } else { $full }
    if (-not (Test-Path -LiteralPath $itemPath)) { throw 'beta_offline_path_missing' }
    $item = Get-Item -LiteralPath $itemPath -Force -ErrorAction Stop
    while ($null -ne $item) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'beta_offline_reparse_point' }
        if ($item -is [IO.FileInfo]) { $item = $item.Directory } else { $item = $item.Parent }
    }
}

function Assert-OfflineRestrictedAclState {
    [CmdletBinding()]
    param([Parameter(Mandatory)][System.Collections.IDictionary]$State, [Parameter(Mandatory)][string]$CurrentSid, [switch]$RequireProtectedDacl)
    if ($State.OwnerSid -cne $CurrentSid -or ($RequireProtectedDacl -and -not $State.Protected)) { throw 'beta_offline_output_acl_invalid' }
    $allowed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $null = $allowed.Add($CurrentSid)
    $null = $allowed.Add('S-1-5-18')
    $null = $allowed.Add('S-1-5-32-544')
    $fullControl = [int][Security.AccessControl.FileSystemRights]::FullControl
    $grants = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($rule in $State.Rules) {
        if ($rule.Sid -isnot [string] -or -not $allowed.Contains($rule.Sid) -or $rule.AccessControlType -cne 'Allow' -or
            ([int]$rule.Rights -band $fullControl) -ne $fullControl) { throw 'beta_offline_output_acl_invalid' }
        $null = $grants.Add($rule.Sid)
    }
    if (-not $grants.Contains($CurrentSid) -or -not $grants.Contains('S-1-5-18') -or -not $grants.Contains('S-1-5-32-544')) {
        throw 'beta_offline_output_acl_invalid'
    }
}

function Assert-OfflineRestrictedDirectory {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath, [Parameter(Mandatory)][string]$CurrentSid, [switch]$RequireProtectedDacl)
    Assert-OfflinePlainPath -LiteralPath $LiteralPath
    $item = Get-Item -LiteralPath $LiteralPath -Force -ErrorAction Stop
    if (-not $item.PSIsContainer) { throw 'beta_offline_output_acl_invalid' }
    $driveRoot = [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($item.FullName))
    if ([string]::IsNullOrWhiteSpace($driveRoot) -or $driveRoot.StartsWith('\\', [StringComparison]::Ordinal)) { throw 'beta_offline_output_not_local' }
    $drive = [IO.DriveInfo]::new($driveRoot)
    if ($drive.DriveType -ne [IO.DriveType]::Fixed) { throw 'beta_offline_output_not_fixed' }

    $acl = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
    $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) | ForEach-Object {
        [ordered]@{ Sid = $_.IdentityReference.Value; Rights = [int]$_.FileSystemRights; AccessControlType = [string]$_.AccessControlType }
    })
    Assert-OfflineRestrictedAclState -State ([ordered]@{ OwnerSid = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value; Protected = [bool]$acl.AreAccessRulesProtected; Rules = $rules }) -CurrentSid $CurrentSid -RequireProtectedDacl:$RequireProtectedDacl
}

function Assert-OfflineRestrictedFile {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath, [Parameter(Mandatory)][string]$CurrentSid)
    Assert-OfflinePlainPath -LiteralPath $LiteralPath
    $item = Get-Item -LiteralPath $LiteralPath -Force -ErrorAction Stop
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'beta_offline_output_acl_invalid' }
    $driveRoot = [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($item.FullName))
    if ([string]::IsNullOrWhiteSpace($driveRoot) -or $driveRoot.StartsWith('\\', [StringComparison]::Ordinal) -or
        [IO.DriveInfo]::new($driveRoot).DriveType -ne [IO.DriveType]::Fixed) { throw 'beta_offline_output_not_fixed' }
    $acl = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
    $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) | ForEach-Object {
        [ordered]@{ Sid = $_.IdentityReference.Value; Rights = [int]$_.FileSystemRights; AccessControlType = [string]$_.AccessControlType }
    })
    Assert-OfflineRestrictedAclState -State ([ordered]@{ OwnerSid = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value; Protected = [bool]$acl.AreAccessRulesProtected; Rules = $rules }) -CurrentSid $CurrentSid
}

function Assert-OfflineLocalDirectory {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath)
    Assert-OfflinePlainPath -LiteralPath $LiteralPath
    $item = Get-Item -LiteralPath $LiteralPath -Force -ErrorAction Stop
    if (-not $item.PSIsContainer) { throw 'beta_offline_path_not_directory' }
    $driveRoot = [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($item.FullName))
    if ([string]::IsNullOrWhiteSpace($driveRoot) -or $driveRoot.StartsWith('\\', [StringComparison]::Ordinal) -or
        [IO.DriveInfo]::new($driveRoot).DriveType -ne [IO.DriveType]::Fixed) { throw 'beta_offline_path_not_local' }
}

function Assert-OfflineLocalPath {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath)
    Assert-OfflinePlainPath -LiteralPath $LiteralPath
    $full = [IO.Path]::GetFullPath($LiteralPath)
    $driveRoot = [IO.Path]::GetPathRoot($full)
    if ([string]::IsNullOrWhiteSpace($driveRoot) -or $driveRoot.StartsWith('\\', [StringComparison]::Ordinal) -or
        [IO.DriveInfo]::new($driveRoot).DriveType -ne [IO.DriveType]::Fixed) { throw 'beta_offline_path_not_local' }
}

function Get-OfflineNupkgIdentity {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath)
    $stream = [IO.File]::OpenRead($LiteralPath)
    $archive = $null
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $false)
        $nuspecs = @($archive.Entries | Where-Object { $_.FullName -match '^[^/\\]+\.nuspec$' })
        if ($nuspecs.Count -ne 1) { throw 'beta_offline_nupkg_identity_invalid' }
        $nuspecStream = $nuspecs[0].Open()
        try {
            $settings = [Xml.XmlReaderSettings]::new()
            $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
            $settings.XmlResolver = $null
            $reader = [Xml.XmlReader]::Create($nuspecStream, $settings)
            try {
                $document = [Xml.XmlDocument]::new()
                $document.XmlResolver = $null
                $document.Load($reader)
            } finally { $reader.Dispose() }
        } finally { $nuspecStream.Dispose() }
        $id = $document.SelectSingleNode('//*[local-name()="metadata"]/*[local-name()="id"]')
        $version = $document.SelectSingleNode('//*[local-name()="metadata"]/*[local-name()="version"]')
        if ($null -eq $id -or $null -eq $version -or $id.InnerText -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$' -or
            $version.InnerText -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?(?:[-+][A-Za-z0-9.-]+)?$') {
            throw 'beta_offline_nupkg_identity_invalid'
        }
        return [pscustomobject]@{ Id = $id.InnerText.ToLowerInvariant(); Version = $version.InnerText; Archive = $archive }
    } catch {
        if ($archive) { $archive.Dispose() } else { $stream.Dispose() }
        throw
    }
}

function Get-OfflineNupkgFileHash {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath, [Parameter(Mandatory)][string]$EntryPath)
    $archive = [IO.Compression.ZipFile]::OpenRead($LiteralPath)
    try {
        $entry = $archive.GetEntry($EntryPath)
        if ($null -eq $entry -or $entry.Length -gt 64MB) { throw 'beta_dependency_asset_missing' }
        $stream = $entry.Open()
        try { return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
        finally { $stream.Dispose() }
    } finally { $archive.Dispose() }
}

function Assert-OfflineNupkg {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath, [Parameter(Mandatory)][System.Collections.IDictionary]$Pin)
    Assert-OfflineLocalPath -LiteralPath $LiteralPath
    $info = Get-OfflineNupkgIdentity -LiteralPath $LiteralPath
    try {
        if ($info.Id -cne ([string]$Pin.Id).ToLowerInvariant() -or $info.Version -cne [string]$Pin.Version -or
            (Get-FileHash -LiteralPath $LiteralPath -Algorithm SHA256).Hash -cne [string]$Pin.Sha256) {
            throw 'beta_dependency_hash_mismatch'
        }
        foreach ($asset in $Pin.Assets) {
            if ((Get-OfflineNupkgFileHash -LiteralPath $LiteralPath -EntryPath ([string]$asset.Path)) -cne [string]$asset.Sha256) {
                throw 'beta_dependency_asset_hash_mismatch'
            }
        }
        return [ordered]@{ id = [string]$Pin.Id; version = [string]$Pin.Version; packageSha256 = [string]$Pin.Sha256; assets = @($Pin.Assets | ForEach-Object { [ordered]@{ path = [string]$_.Path; sha256 = [string]$_.Sha256 } }) }
    } finally { $info.Archive.Dispose() }
}

function Get-OfflineNuGetHashProvider {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$DotNetRoot,
        [Parameter(Mandatory)][string]$DotNetVersion,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Allowlist
    )
    $providerPins = $Allowlist.hashProvider
    $assemblyNames = @('NuGet.Common.dll', 'NuGet.Configuration.dll', 'NuGet.Frameworks.dll', 'NuGet.Versioning.dll', 'NuGet.Packaging.dll')
    if ($Allowlist.format -ne 2 -or $Allowlist.feed -cne 'https://api.nuget.org/v3/index.json' -or
        $null -eq $providerPins -or $providerPins.implementation -cne 'NuGet.Packaging.PackageArchiveReader.GetContentHash' -or
        $providerPins.sdkVersion -cnotmatch '^10\.0\.[0-9]+$' -or $DotNetVersion -cne [string]$providerPins.sdkVersion -or
        @($providerPins.assemblies).Count -ne $assemblyNames.Count) { throw 'beta_offline_nuget_hash_provider_invalid' }

    $assemblies = @{}
    $evidence = [Collections.Generic.List[object]]::new()
    $sdkDirectory = Join-Path ([IO.Path]::GetFullPath($DotNetRoot)) ('sdk/' + [string]$providerPins.sdkVersion)
    foreach ($name in $assemblyNames) {
        $assemblyPinMatches = @($providerPins.assemblies | Where-Object { [string]$_.file -ceq $name })
        if ($assemblyPinMatches.Count -ne 1 -or [string]$assemblyPinMatches[0].assemblyVersion -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$' -or
            [string]$assemblyPinMatches[0].sha256 -cnotmatch '^[A-F0-9]{64}$') { throw 'beta_offline_nuget_hash_provider_invalid' }
        $assemblyPath = Join-Path $sdkDirectory $name
        if (-not (Test-Path -LiteralPath $assemblyPath -PathType Leaf) -or
            (Get-FileHash -LiteralPath $assemblyPath -Algorithm SHA256).Hash -cne [string]$assemblyPinMatches[0].sha256) {
            throw 'beta_offline_nuget_hash_provider_mismatch'
        }
        $assembly = [Reflection.Assembly]::LoadFrom([IO.Path]::GetFullPath($assemblyPath))
        if ($assembly.Location -ine [IO.Path]::GetFullPath($assemblyPath) -or
            $assembly.GetName().Version.ToString() -cne [string]$assemblyPinMatches[0].assemblyVersion) {
            throw 'beta_offline_nuget_hash_provider_mismatch'
        }
        $assemblies[$name] = $assembly
        $evidence.Add([ordered]@{ file = $name; assemblyVersion = $assembly.GetName().Version.ToString(); sha256 = [string]$assemblyPinMatches[0].sha256 })
    }
    $resolvedNuGetDependencies = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($assembly in $assemblies.Values) {
        foreach ($reference in $assembly.GetReferencedAssemblies()) {
            if ($reference.Name.StartsWith('NuGet.', [StringComparison]::Ordinal)) { $resolvedNuGetDependencies.Add($reference.Name + '.dll') | Out-Null }
        }
    }
    $resolvedNuGetDependencies.Add('NuGet.Packaging.dll') | Out-Null
    if ($resolvedNuGetDependencies.Count -ne $assemblyNames.Count -or
        @($assemblyNames | Where-Object { -not $resolvedNuGetDependencies.Contains($_) }).Count -ne 0) {
        throw 'beta_offline_nuget_hash_provider_invalid'
    }
    $readerType = $assemblies['NuGet.Packaging.dll'].GetType('NuGet.Packaging.PackageArchiveReader', $true, $false)
    $constructor = $readerType.GetConstructor([type[]]@([IO.Stream]))
    $method = $readerType.GetMethod('GetContentHash', [type[]]@([Threading.CancellationToken], [Func[string]]))
    $isSignedMethod = $readerType.GetMethod('IsSignedAsync', [type[]]@([Threading.CancellationToken]))
    if ($null -eq $constructor -or $null -eq $method -or $null -eq $isSignedMethod) { throw 'beta_offline_nuget_hash_provider_invalid' }
    return [pscustomobject]@{
        SdkVersion = [string]$providerPins.sdkVersion
        ReaderType = $readerType
        ReaderConstructor = $constructor
        ContentHashMethod = $method
        IsSignedMethod = $isSignedMethod
        Evidence = [ordered]@{ implementation = [string]$providerPins.implementation; sdkVersion = [string]$providerPins.sdkVersion; assemblies = @($evidence.ToArray()) }
    }
}

function Get-OfflineNuGetPackageHashes {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath, [Parameter(Mandatory)][psobject]$HashProvider)
    Assert-OfflineLocalPath -LiteralPath $LiteralPath
    $stream = [IO.File]::Open($LiteralPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $reader = $null
    try {
        $archiveSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
        $stream.Position = 0
        $archiveSha512 = [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData($stream))
        $stream.Position = 0
        $reader = $HashProvider.ReaderConstructor.Invoke([object[]]@($stream))
        $unsignedArchiveHash = $archiveSha512
        $unsignedPackageHash = [Func[string]]{ return $unsignedArchiveHash }
        $nugetContentHash = [string]$HashProvider.ContentHashMethod.Invoke($reader, [object[]]@([Threading.CancellationToken]::None, $unsignedPackageHash))
        if ($nugetContentHash -cnotmatch '^[A-Za-z0-9+/]{86}==$') { throw 'beta_offline_nuget_content_hash_invalid' }
        return [pscustomobject]@{ ArchiveSha256 = $archiveSha256; ArchiveSha512 = $archiveSha512; NuGetContentHash = $nugetContentHash }
    } finally {
        if ($null -ne $reader) { $reader.Dispose() }
        $stream.Dispose()
    }
}

function Test-OfflineNuGetPackageSigned {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LiteralPath, [Parameter(Mandatory)][psobject]$HashProvider)
    Assert-OfflineLocalPath -LiteralPath $LiteralPath
    $stream = [IO.File]::Open($LiteralPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $reader = $null
    try {
        $reader = $HashProvider.ReaderConstructor.Invoke([object[]]@($stream))
        $task = $HashProvider.IsSignedMethod.Invoke($reader, [object[]]@([Threading.CancellationToken]::None))
        return [bool]$task.GetAwaiter().GetResult()
    } finally {
        if ($null -ne $reader) { $reader.Dispose() }
        $stream.Dispose()
    }
}

function Assert-OfflineNuGetSource {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$LiteralPath,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Allowlist,
        [Parameter(Mandatory)][psobject]$HashProvider
    )
    Assert-OfflineLocalDirectory -LiteralPath $LiteralPath
    if ($Allowlist.format -ne 2 -or $Allowlist.feed -cne 'https://api.nuget.org/v3/index.json' -or $Allowlist.packages.Count -eq 0 -or
        [string]$HashProvider.SdkVersion -cne [string]$Allowlist.hashProvider.sdkVersion) { throw 'beta_offline_nuget_allowlist_invalid' }
    $approved = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($pin in $Allowlist.packages) {
        if ($pin.id -cnotmatch '^[a-z0-9][a-z0-9._-]{0,99}$' -or $pin.version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?(?:[-+][A-Za-z0-9.-]+)?$' -or
            $pin.archiveSha256 -cnotmatch '^[A-F0-9]{64}$' -or $pin.archiveSha512 -cnotmatch '^[A-Za-z0-9+/]{86}==$' -or
            $pin.nugetContentHash -cnotmatch '^[A-Za-z0-9+/]{86}==$') { throw 'beta_offline_nuget_allowlist_invalid' }
        $key = $pin.id.ToLowerInvariant() + '/' + [string]$pin.version
        if ($approved.ContainsKey($key)) { throw 'beta_offline_nuget_allowlist_invalid' }
        $approved.Add($key, $pin)
    }
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push([IO.Path]::GetFullPath($LiteralPath))
    $directories = 0
    $files = 0
    $packages = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $observed = [Collections.Generic.List[object]]::new()
    while ($pending.Count) {
        $directory = $pending.Pop()
        if (++$directories -gt 4096) { throw 'beta_offline_nuget_source_limit' }
        foreach ($item in Get-ChildItem -LiteralPath $directory -Force -ErrorAction Stop) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'beta_offline_reparse_point' }
            if ($item.PSIsContainer) { $pending.Push($item.FullName); continue }
            if (++$files -gt 100000) { throw 'beta_offline_nuget_source_limit' }
            if ($item.Extension -cne '.nupkg') { throw 'beta_offline_nuget_unexpected_file' }
            $info = Get-OfflineNupkgIdentity -LiteralPath $item.FullName
            try {
                $key = $info.Id + '/' + $info.Version
                if (-not $approved.ContainsKey($key)) { throw 'beta_offline_nuget_package_unapproved' }
                if (-not $packages.Add($key)) { throw 'beta_offline_nuget_duplicate_package' }
                $pin = $approved[$key]
                $hashes = Get-OfflineNuGetPackageHashes -LiteralPath $item.FullName -HashProvider $HashProvider
                if ($hashes.ArchiveSha256 -cne [string]$pin.archiveSha256 -or $hashes.ArchiveSha512 -cne [string]$pin.archiveSha512 -or
                    $hashes.NuGetContentHash -cne [string]$pin.nugetContentHash) { throw 'beta_offline_nuget_hash_mismatch' }
                $observed.Add([ordered]@{ id = $info.Id; version = $info.Version; archiveSha256 = $hashes.ArchiveSha256; archiveSha512 = $hashes.ArchiveSha512; nugetContentHash = $hashes.NuGetContentHash })
            } finally { $info.Archive.Dispose() }
        }
    }
    if ($packages.Count -eq 0) { throw 'beta_offline_nuget_source_empty' }
    return [pscustomobject]@{ PackageCount = $packages.Count; FileCount = $files; DirectoryCount = $directories; Packages = @($observed | Sort-Object id, version) }
}

function Copy-OfflineNuGetSourceSnapshot {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$SourcePath,
        [Parameter(Mandatory)][string]$SnapshotPath,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Allowlist,
        [Parameter(Mandatory)][psobject]$HashProvider,
        [Parameter(Mandatory)][string]$CurrentSid,
        [scriptblock]$AfterEnumerationForTest,
        [scriptblock]$AfterLockForTest
    )
    Assert-OfflineLocalDirectory -LiteralPath $SourcePath
    $sourceRoot = [IO.Path]::GetFullPath($SourcePath).TrimEnd('\', '/')
    $snapshot = [IO.Path]::GetFullPath($SnapshotPath)
    if (Test-Path -LiteralPath $snapshot) { throw 'beta_offline_nuget_snapshot_exists' }
    $directoryValidator = [Action[string]]{
        param($path)
        Assert-OfflineRestrictedDirectory -LiteralPath $path -CurrentSid $CurrentSid
    }
    $fileValidator = [Action[string]]{
        param($path)
        Assert-OfflineRestrictedFile -LiteralPath $path -CurrentSid $CurrentSid
    }
    $testCallback = $null
    if ($AfterEnumerationForTest) { $testCallback = [Action[string]]$AfterEnumerationForTest }
    $lockCallback = $null
    if ($AfterLockForTest) { $lockCallback = [Action[string]]$AfterLockForTest }
    try {
        $lease = [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::CopySnapshot(
            $sourceRoot,
            $snapshot,
            [int]$Allowlist.packages.Count,
            $directoryValidator,
            $fileValidator,
            $testCallback,
            $lockCallback,
            [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumPackageBytes,
            [HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot]::MaximumTotalBytes,
            $CurrentSid)
    } catch [HostAgent.OfflineBuild.OfflineNuGetSnapshotException] {
        $failedLease = $_.Exception.Lease
        if ($AfterLockForTest) { throw }
        if ($null -ne $failedLease -and $failedLease.RetainWork) {
            $retainedMarker = Join-Path ([IO.Path]::GetDirectoryName($snapshot)) ('.retain-' + [IO.Path]::GetFileName($snapshot))
            $retentionState = if ($failedLease.FullyLockedAndVerified) { 'verified locked snapshot retained for controlled recovery' } else { 'unverified failed snapshot retained for controlled recovery' }
            [IO.File]::WriteAllText($retainedMarker, $retentionState, [Text.UTF8Encoding]::new($false))
            $failedLease.Dispose()
        }
        throw
    }
    try {
        $inventory = Assert-OfflineNuGetSource -LiteralPath $lease.SnapshotPath -Allowlist $Allowlist -HashProvider $HashProvider
        if ($inventory.PackageCount -gt $Allowlist.packages.Count) { throw 'beta_offline_nuget_source_limit' }
        return [pscustomobject]@{ Path = $lease.SnapshotPath; Lease = $lease; Inventory = $inventory }
    } catch {
        if ($lease.RetainWork) {
            $retainedMarker = Join-Path ([IO.Path]::GetDirectoryName($snapshot)) ('.retain-' + [IO.Path]::GetFileName($snapshot))
            $retentionState = if ($lease.FullyLockedAndVerified) { 'verified locked snapshot retained for controlled recovery' } else { 'unverified failed snapshot retained for controlled recovery' }
            [IO.File]::WriteAllText($retainedMarker, $retentionState, [Text.UTF8Encoding]::new($false))
        }
        $lease.Dispose()
        throw
    }
}

function Assert-OfflineRestoredPackages {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$SourceRoot,
        [Parameter(Mandatory)][string]$PackageCache,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Allowlist,
        [Parameter(Mandatory)][psobject]$HashProvider
    )
    $approved = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($pin in $Allowlist.packages) { $approved.Add($pin.id.ToLowerInvariant() + '/' + [string]$pin.version, $pin) }
    $expectedCache = [IO.Path]::GetFullPath($PackageCache).TrimEnd('\', '/')
    $assetsFiles = @(Get-ChildItem -LiteralPath $SourceRoot -Filter 'project.assets.json' -File -Recurse -ErrorAction Stop)
    if ($assetsFiles.Count -eq 0) { throw 'beta_offline_restore_assets_missing' }
    $resolved = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    $publishProjects = @('HostAgent.Service', 'HostAgent.Helper', 'HostAgent.Cli', 'HostAgent.Desktop')
    $publishAssets = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    $sourceRootFull = [IO.Path]::GetFullPath($SourceRoot).TrimEnd('\', '/')
    # Reviewed source identity allowlist, independent of restored output.
    $projectIdentityPaths = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($entry in @(
        @('HostAgent.Core/1.0.0', 'src/HostAgent.Core/HostAgent.Core.csproj'),
        @('HostAgent.Infrastructure/1.0.0', 'src/HostAgent.Infrastructure/HostAgent.Infrastructure.csproj'),
        @('HostAgent.Service/1.0.0', 'src/HostAgent.Service/HostAgent.Service.csproj'),
        @('HostAgent.Helper/1.0.0', 'src/HostAgent.Helper/HostAgent.Helper.csproj'),
        @('HostAgent.Core.Tests/1.0.0', 'tests/HostAgent.Core.Tests/HostAgent.Core.Tests.csproj'),
        @('HostAgent.Infrastructure.Tests/1.0.0', 'tests/HostAgent.Infrastructure.Tests/HostAgent.Infrastructure.Tests.csproj'),
        @('HostAgent.Cli/1.0.0', 'src/HostAgent.Cli/HostAgent.Cli.csproj'),
        @('HostAgent.PipeProbe/1.0.0', 'tests/HostAgent.PipeProbe/HostAgent.PipeProbe.csproj'),
        @('HostAgent.Desktop/1.0.0', 'src/HostAgent.Desktop/HostAgent.Desktop.csproj'),
        @('HostAgent.Desktop.Tests/1.0.0', 'tests/HostAgent.Desktop.Tests/HostAgent.Desktop.Tests.csproj'),
        @('HostAgent.DeviceControlCenter/1.0.0', 'src/HostAgent.DeviceControlCenter/HostAgent.DeviceControlCenter.csproj'),
        @('HostAgent.DeviceControlCenter.Tests/1.0.0', 'tests/HostAgent.DeviceControlCenter.Tests/HostAgent.DeviceControlCenter.Tests.csproj'),
        @('IncidentReportCenter/1.0.0', 'src/HostAgent.IncidentReportCenter/IncidentReportCenter.csproj'),
        @('HostAgent.IncidentReportCenter.Tests/1.0.0', 'tests/HostAgent.IncidentReportCenter.Tests/HostAgent.IncidentReportCenter.Tests.csproj'),
        @('HostAgent.GuidedRecommendations/1.0.0', 'src/HostAgent.GuidedRecommendations/HostAgent.GuidedRecommendations.csproj'),
        @('HostAgent.GuidedRecommendations.Tests/1.0.0', 'tests/HostAgent.GuidedRecommendations.Tests/HostAgent.GuidedRecommendations.Tests.csproj'),
        @('HostAgent.GuidedRecommendations.Demo/1.0.0', 'tools/GuidedRecommendations.Demo/HostAgent.GuidedRecommendations.Demo.csproj'),
        @('HostAgent.GuidedRecommendations.Dashboard/1.0.0', 'src/HostAgent.GuidedRecommendations.Dashboard/HostAgent.GuidedRecommendations.Dashboard.csproj'),
        @('HostAgent.GuidedRecommendations.Dashboard.Tests/1.0.0', 'tests/HostAgent.GuidedRecommendations.Dashboard.Tests/HostAgent.GuidedRecommendations.Dashboard.Tests.csproj'),
        @('HostAgent.NotificationCenter.Persistence/1.0.0', 'src/HostAgent.NotificationCenter.Persistence/HostAgent.NotificationCenter.Persistence.csproj'),
        @('HostAgent.NotificationCenter/1.0.0', 'src/HostAgent.NotificationCenter/HostAgent.NotificationCenter.csproj'),
        @('HostAgent.NotificationCenter.Persistence.Tests/1.0.0', 'tests/HostAgent.NotificationCenter.Persistence.Tests/HostAgent.NotificationCenter.Persistence.Tests.csproj'),
        @('HostAgent.IncidentReportCenter.Dashboard/1.0.0', 'src/HostAgent.IncidentReportCenter.Dashboard/HostAgent.IncidentReportCenter.Dashboard.csproj'),
        @('HostAgent.IncidentReportCenter.Dashboard.Tests/1.0.0', 'tests/HostAgent.IncidentReportCenter.Dashboard.Tests/HostAgent.IncidentReportCenter.Dashboard.Tests.csproj'),
        @('HostAgent.PowerDiagnostics.Tests/1.0.0', 'tests/HostAgent.PowerDiagnostics.Tests/HostAgent.PowerDiagnostics.Tests.csproj'),
        @('HostAgent.AutomationCenter.Tests/1.0.0', 'tests/HostAgent.AutomationCenter.Tests/HostAgent.AutomationCenter.Tests.csproj'),
        @('HostAgent.AutomationCenter/1.0.0', 'src/HostAgent.AutomationCenter/HostAgent.AutomationCenter.csproj'),
        @('HostAgent.PowerDiagnostics/1.0.0', 'src/HostAgent.PowerDiagnostics/HostAgent.PowerDiagnostics.csproj')
    )) { $projectIdentityPaths.Add($entry[0], $entry[1]) }
    $identityByPath = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($identity in $projectIdentityPaths.Keys) { $identityByPath.Add($projectIdentityPaths[$identity], $identity) }
    $solution = Join-Path $sourceRootFull 'HostAgent.sln'
    Assert-OfflinePlainPath -LiteralPath $solution
    $pending = [Collections.Generic.Queue[string]]::new()
    $solutionRoots = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($line in Get-Content -LiteralPath $solution) {
        if ($line -notmatch '^Project\(') { continue }
        if ($line -cnotmatch '^Project\("\{(?<type>[^}]+)\}"\) = "(?<name>[^"]+)", "(?<path>[^"]+)", "\{[^}]+\}"$') { throw 'beta_offline_restore_source_graph_invalid' }
        if ($Matches.type -ceq '2150E333-8FDC-42A3-9474-1A3956D46DE8') { continue }
        $relative = $Matches.path.Replace('\','/')
        if (-not $identityByPath.ContainsKey($relative) -or ($Matches.name + '/1.0.0') -cne $identityByPath[$relative] -or -not $solutionRoots.Add($relative)) { throw 'beta_offline_restore_source_graph_invalid' }
        $pending.Enqueue($relative)
    }
    if ($pending.Count -eq 0) { throw 'beta_offline_restore_source_graph_invalid' }
    $directReferences = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    $ownerByAssetsPath = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
    while ($pending.Count -gt 0) {
        $relative = $pending.Dequeue()
        if ($directReferences.ContainsKey($relative)) { continue }
        $path = Join-Path $sourceRootFull $relative
        Assert-OfflinePlainPath -LiteralPath $path
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw 'beta_offline_restore_source_graph_invalid' }
        $ownerByAssetsPath.Add([IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetDirectoryName($path)) 'obj/project.assets.json')), $relative)
        $settings = [Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver = $null
        $reader = [Xml.XmlReader]::Create($path, $settings)
        try {
            $xml = [Xml.XmlDocument]::new()
            $xml.XmlResolver = $null
            $xml.Load($reader)
        } finally { $reader.Dispose() }
        $edges = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($reference in $xml.SelectNodes("//*[local-name()='ProjectReference']")) {
            $include = $reference.GetAttribute('Include')
            if ($reference.Attributes.Count -ne 1 -or $reference.HasChildNodes -or
                $reference.ParentNode.LocalName -cne 'ItemGroup' -or $reference.ParentNode.Attributes.Count -ne 0 -or
                $reference.ParentNode.ParentNode -ne $xml.DocumentElement -or
                $include -cnotmatch '^[A-Za-z0-9._/\\-]+\.csproj$' -or [IO.Path]::IsPathRooted($include)) { throw 'beta_offline_restore_source_graph_invalid' }
            $target = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetDirectoryName($path)) $include))
            $targetRelative = [IO.Path]::GetRelativePath($sourceRootFull, $target).Replace('\','/')
            if (-not $identityByPath.ContainsKey($targetRelative) -or -not $edges.Add($targetRelative)) { throw 'beta_offline_restore_source_graph_invalid' }
            if ($include.Replace('\','/') -cne [IO.Path]::GetRelativePath([IO.Path]::GetDirectoryName($path), $target).Replace('\','/')) { throw 'beta_offline_restore_source_graph_invalid' }
            Assert-OfflinePlainPath -LiteralPath $target
            $pending.Enqueue($targetRelative)
        }
        $directReferences.Add($relative, $edges)
    }
    $ownerProjectTargets = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    foreach ($owner in $directReferences.Keys) {
        $closure = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $pending = [Collections.Generic.Queue[string]]::new()
        foreach ($edge in $directReferences[$owner]) { $pending.Enqueue($edge) }
        while ($pending.Count -gt 0) {
            $edge = $pending.Dequeue()
            if ($edge -ceq $owner) { throw 'beta_offline_restore_source_graph_invalid' }
            if ($closure.Add($identityByPath[$edge])) {
                foreach ($child in $directReferences[$edge]) { $pending.Enqueue($child) }
            }
        }
        $ownerProjectTargets.Add($owner, $closure)
    }
    $seenOwners = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($file in $assetsFiles) {
        Assert-OfflinePlainPath -LiteralPath $file.FullName
        $assets = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -AsHashtable
        if ($assets -isnot [System.Collections.IDictionary]) { throw ('beta_offline_restore_assets_shape_invalid:' + $file.FullName) }
        if (-not $assets.Contains('packageFolders') -or $assets['packageFolders'] -isnot [System.Collections.IDictionary] -or
            -not $assets.Contains('libraries') -or $assets['libraries'] -isnot [System.Collections.IDictionary]) {
            throw ('beta_offline_restore_assets_shape_invalid:' + $file.FullName)
        }
        $folders = @($assets['packageFolders'].Keys | ForEach-Object { [IO.Path]::GetFullPath($_).TrimEnd('\', '/') } | Sort-Object -Unique)
        if ($folders.Count -ne 1 -or $folders[0] -ine $expectedCache) { throw 'beta_offline_restore_cache_invalid' }
        if (-not $assets.Contains('project') -or $assets['project'] -isnot [System.Collections.IDictionary]) {
            throw ('beta_offline_restore_project_metadata_invalid:' + $file.FullName)
        }
        $project = $assets['project']
        if (-not $project.Contains('frameworks') -or $project['frameworks'] -isnot [System.Collections.IDictionary]) {
            throw ('beta_offline_restore_frameworks_invalid:' + $file.FullName)
        }
        $assetFrameworks = $project['frameworks']
        foreach ($framework in $assetFrameworks.GetEnumerator()) {
            if ($framework.Value -isnot [System.Collections.IDictionary]) { throw ('beta_offline_restore_framework_invalid:' + $file.FullName) }
            $dependencies = @()
            if ($framework.Value.Contains('downloadDependencies')) {
                $rawDependencies = $framework.Value['downloadDependencies']
                if ($rawDependencies -isnot [System.Array]) { throw ('beta_offline_restore_download_dependencies_invalid:' + $file.FullName) }
                $dependencies = $rawDependencies
            }
            foreach ($dependency in $dependencies) {
                if ($dependency -isnot [System.Collections.IDictionary] -or -not $dependency.Contains('name') -or
                    -not $dependency.Contains('version') -or [string]::IsNullOrWhiteSpace([string]$dependency['name']) -or
                    [string]$dependency['version'] -cnotmatch '^\[(?<minimum>[^,\]]+),\s*(?<maximum>[^\]]+)\]$') {
                    throw ('beta_offline_restore_download_dependency_invalid:' + $file.FullName)
                }
                $minimum = $Matches.minimum.Trim()
                $maximum = $Matches.maximum.Trim()
                if ($minimum -cne $maximum) { throw ('beta_offline_restore_download_dependency_range:' + $file.FullName) }
                $key = ([string]$dependency['name']).ToLowerInvariant() + '/' + $minimum
                if (-not $approved.ContainsKey($key)) { throw 'beta_offline_restore_package_unapproved' }
                $resolved[$key] = $approved[$key]
            }
        }
        $assetPath = [IO.Path]::GetFullPath($file.FullName)
        if (-not $ownerByAssetsPath.ContainsKey($assetPath)) { throw ('beta_offline_restore_project_library_invalid:' + $assetPath) }
        $ownerRelativePath = $ownerByAssetsPath[$assetPath]
        $ownerProjectPath = [IO.Path]::GetFullPath((Join-Path $sourceRootFull $ownerRelativePath))
        $ownerName = [IO.Path]::GetFileNameWithoutExtension($ownerProjectPath)
        $identityError = if ($ownerName -cin $publishProjects) { 'beta_offline_restore_app_identity_invalid:' + $ownerName + ':' } else { 'beta_offline_restore_project_library_invalid:' }
        Assert-OfflinePlainPath -LiteralPath $assetPath
        if (-not $seenOwners.Add($ownerRelativePath) -or -not $project.Contains('restore') -or
            $project['restore'] -isnot [System.Collections.IDictionary]) { throw ($identityError + $assetPath) }
        $ownerRestore = $project['restore']
        if (-not $ownerRestore.Contains('projectName') -or -not $ownerRestore.Contains('projectPath') -or
            -not $ownerRestore.Contains('projectUniqueName') -or $ownerRestore['projectName'] -cne $ownerName) { throw ($identityError + $assetPath) }
        foreach ($identityPath in @($ownerRestore['projectPath'], $ownerRestore['projectUniqueName'])) {
            if ($identityPath -isnot [string] -or -not [IO.Path]::IsPathFullyQualified($identityPath) -or
                [IO.Path]::GetFullPath($identityPath) -ine $ownerProjectPath) { throw ($identityError + $assetPath) }
        }
        $seenProjectLibraries = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($library in $assets['libraries'].GetEnumerator()) {
            if ($library.Value -isnot [System.Collections.IDictionary] -or -not $library.Value.Contains('type') -or
                $library.Value['type'] -isnot [string] -or $library.Value['type'] -cnotin @('package', 'project')) {
                throw ('beta_offline_restore_library_invalid:' + $file.FullName)
            }
            $separator = $library.Key.LastIndexOf('/')
            if ($separator -lt 1) { throw ('beta_offline_restore_package_invalid:' + $file.FullName) }
            if ([string]$library.Value['type'] -ceq 'project') {
                if (-not $library.Value.Contains('path') -or -not $library.Value.Contains('msbuildProject') -or
                    $library.Value['path'] -isnot [string] -or $library.Value['msbuildProject'] -isnot [string] -or
                    [string]::IsNullOrWhiteSpace([string]$library.Value['path']) -or
                    [string]::IsNullOrWhiteSpace([string]$library.Value['msbuildProject']) -or
                    [IO.Path]::IsPathRooted([string]$library.Value['path']) -or
                    [IO.Path]::IsPathRooted([string]$library.Value['msbuildProject']) -or
                    -not $project.Contains('restore') -or $project['restore'] -isnot [System.Collections.IDictionary] -or
                    -not $project['restore'].Contains('projectName') -or -not $project['restore'].Contains('projectPath') -or
                    -not $project['restore'].Contains('projectUniqueName') -or
                    [string]::IsNullOrWhiteSpace([string]$project['restore']['projectName']) -or
                    [string]::IsNullOrWhiteSpace([string]$project['restore']['projectPath']) -or
                    [string]::IsNullOrWhiteSpace([string]$project['restore']['projectUniqueName'])) {
                    throw ('beta_offline_restore_project_library_invalid:' + $file.FullName)
                }
                $projectIdentity = [string]$library.Key
                if (-not $ownerProjectTargets[$ownerRelativePath].Contains($projectIdentity) -or -not $seenProjectLibraries.Add($projectIdentity)) {
                    throw ('beta_offline_restore_project_library_invalid:' + $file.FullName)
                }
                $projectDirectory = [IO.Path]::GetDirectoryName($ownerProjectPath)
                $expectedProject = [IO.Path]::GetFullPath((Join-Path $sourceRootFull $projectIdentityPaths[$projectIdentity]))
                foreach ($relativeLibraryPath in @($library.Value['path'], $library.Value['msbuildProject'])) {
                    if ($relativeLibraryPath -cnotmatch '^[A-Za-z0-9._/\\-]+\.csproj$' -or
                        [IO.Path]::GetFullPath((Join-Path $projectDirectory $relativeLibraryPath)) -ine $expectedProject -or
                        $relativeLibraryPath.Replace('\','/') -cne [IO.Path]::GetRelativePath($projectDirectory, $expectedProject).Replace('\','/')) {
                        throw ('beta_offline_restore_project_library_invalid:' + $file.FullName)
                    }
                }
                Assert-OfflinePlainPath -LiteralPath $expectedProject
                continue
            }
            if ($separator -lt 1 -or -not $library.Value.Contains('sha512') -or
                [string]::IsNullOrWhiteSpace([string]$library.Value['sha512'])) {
                throw ('beta_offline_restore_package_invalid:' + $file.FullName)
            }
            $id = $library.Key.Substring(0, $separator).ToLowerInvariant()
            $version = $library.Key.Substring($separator + 1)
            $key = $id + '/' + $version
            if (-not $approved.ContainsKey($key) -or [string]$library.Value['sha512'] -cne [string]$approved[$key].nugetContentHash) {
                throw ('beta_offline_restore_package_unapproved:' + $file.FullName)
            }
            $resolved[$key] = $approved[$key]
        }
        if (-not $seenProjectLibraries.SetEquals($ownerProjectTargets[$ownerRelativePath])) {
            throw ('beta_offline_restore_project_library_invalid:' + $file.FullName)
        }
        if ($assets.Contains('targets')) {
            if ($assets['targets'] -isnot [System.Collections.IDictionary]) { throw ('beta_offline_restore_targets_invalid:' + $file.FullName) }
            foreach ($targetGroup in $assets['targets'].GetEnumerator()) {
                if ($targetGroup.Value -isnot [System.Collections.IDictionary]) { throw ('beta_offline_restore_targets_invalid:' + $file.FullName) }
                foreach ($targetLibrary in $targetGroup.Value.GetEnumerator()) {
                    if (-not $assets['libraries'].Contains($targetLibrary.Key)) {
                        throw ('beta_offline_restore_target_library_orphaned:' + $file.FullName)
                    }
                    $libraryValue = $assets['libraries'][$targetLibrary.Key]
                    if ($targetLibrary.Value -isnot [System.Collections.IDictionary] -or -not $targetLibrary.Value.Contains('type') -or
                        $libraryValue -isnot [System.Collections.IDictionary] -or -not $libraryValue.Contains('type') -or
                        [string]$targetLibrary.Value['type'] -cne [string]$libraryValue['type']) {
                        throw ('beta_offline_restore_target_library_type_mismatch:' + $file.FullName)
                    }
                }
            }
        }
        foreach ($projectName in $publishProjects) {
            $expectedAssetsPath = Join-Path $SourceRoot ('src/' + $projectName + '/obj/project.assets.json')
            if ([IO.Path]::GetFullPath($file.FullName) -ine [IO.Path]::GetFullPath($expectedAssetsPath)) { continue }
            if (-not $project.Contains('restore') -or $project['restore'] -isnot [System.Collections.IDictionary]) {
                throw ('beta_offline_restore_app_identity_invalid:' + $projectName + ':' + $file.FullName)
            }
            $restore = $project['restore']
            if (-not $restore.Contains('projectName') -or -not $restore.Contains('projectPath') -or -not $restore.Contains('projectUniqueName') -or
                [string]$restore['projectName'] -cne $projectName) { throw ('beta_offline_restore_app_identity_invalid:' + $projectName + ':' + $file.FullName) }
            $expectedProjectPath = [IO.Path]::GetFullPath((Join-Path $SourceRoot ('src/' + $projectName + '/' + $projectName + '.csproj')))
            foreach ($identityPath in @($restore['projectPath'], $restore['projectUniqueName'])) {
                if ([string]::IsNullOrWhiteSpace([string]$identityPath) -or
                    [IO.Path]::GetFullPath([string]$identityPath) -ine $expectedProjectPath) {
                    throw ('beta_offline_restore_app_identity_invalid:' + $projectName + ':' + $file.FullName)
                }
            }
            $expectedTfm = if ($projectName -ceq 'HostAgent.Desktop') { 'net10.0-windows10.0.19041.0' } else { 'net10.0-windows' }
            if (-not $project['frameworks'].Contains($expectedTfm)) { throw ('beta_offline_restore_app_tfm_invalid:' + $projectName + ':' + $file.FullName) }
            $framework = $project['frameworks'][$expectedTfm]
            if ($framework -isnot [System.Collections.IDictionary] -or -not $framework.Contains('targetAlias') -or
                [string]$framework['targetAlias'] -cne $expectedTfm) {
                throw ('beta_offline_restore_app_tfm_invalid:' + $projectName + ':' + $file.FullName)
            }
            if (-not $assets.Contains('targets') -or $assets['targets'] -isnot [System.Collections.IDictionary] -or
                -not $assets['targets'].Contains($expectedTfm + '/win-x64') -or
                -not $project.Contains('runtimes') -or $project['runtimes'] -isnot [System.Collections.IDictionary] -or
                -not $project['runtimes'].Contains('win-x64')) {
                throw ('beta_offline_restore_app_rid_target_missing:' + $projectName + ':' + $file.FullName)
            }
            $publishAssets[$projectName] = $true
        }
    }
    foreach ($projectName in $publishProjects) {
        if (-not $publishAssets.ContainsKey($projectName)) { throw ('beta_offline_restore_app_assets_missing:' + $projectName) }
    }
    if ($seenOwners.Count -ne $ownerProjectTargets.Count) { throw 'beta_offline_restore_assets_missing' }
    foreach ($pair in $resolved.GetEnumerator()) {
        $pin = $pair.Value
        $directory = Join-Path (Join-Path $expectedCache $pin.id) $pin.version
        $nupkg = Join-Path $directory ($pin.id + '.' + $pin.version + '.nupkg')
        $shaPath = $nupkg + '.sha512'
        $metadataPath = Join-Path $directory '.nupkg.metadata'
        if (-not (Test-Path -LiteralPath $nupkg -PathType Leaf) -or -not (Test-Path -LiteralPath $shaPath -PathType Leaf) -or
            -not (Test-Path -LiteralPath $metadataPath -PathType Leaf)) { throw 'beta_offline_restore_cache_hash_mismatch' }
        $hashes = Get-OfflineNuGetPackageHashes -LiteralPath $nupkg -HashProvider $HashProvider
        $metadata = Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json -AsHashtable
        if ($hashes.ArchiveSha256 -cne [string]$pin.archiveSha256 -or $hashes.ArchiveSha512 -cne [string]$pin.archiveSha512 -or
            $hashes.NuGetContentHash -cne [string]$pin.nugetContentHash -or
            (Get-Content -LiteralPath $shaPath -Raw).Trim() -cne [string]$pin.archiveSha512 -or
            [int]$metadata.version -ne 2 -or [string]$metadata.contentHash -cne [string]$pin.nugetContentHash) {
            throw 'beta_offline_restore_cache_hash_mismatch'
        }
    }
    return [pscustomobject]@{ PackageCount = $resolved.Count; PackageKeys = @($resolved.Keys | Sort-Object); PublishProjects = @($publishAssets.Keys | Sort-Object) }
}

# Keep the random 128-bit work identity while leaving enough path budget for
# legacy Windows/MSBuild file APIs. Both locations remain under OutputRoot.
function Get-OfflineWorkLayout {
    param([Parameter(Mandatory)][string]$OutputRoot)
    $work = Join-Path ([IO.Path]::GetFullPath($OutputRoot)) ('.haw-' + [guid]::NewGuid().ToString('N'))
    return [pscustomobject]@{ Work = $work; NuGetPackages = (Join-Path $work 'p') }
}

function Test-OfflineWorkCleanupPath {
    param([Parameter(Mandatory)][string]$OutputRoot, [Parameter(Mandatory)][string]$Work)
    $fullRoot = [IO.Path]::GetFullPath($OutputRoot).TrimEnd('\', '/')
    $fullWork = [IO.Path]::GetFullPath($Work)
    return ([IO.Path]::GetDirectoryName($fullWork).TrimEnd('\', '/') -ieq $fullRoot -and
        [IO.Path]::GetFileName($fullWork) -cmatch '^\.haw-[a-f0-9]{32}$')
}

function Assert-OfflinePackagePath {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$PackagePath, [Parameter(Mandatory)][string]$OutputRoot, [Parameter(Mandatory)][string]$SourcePath)
    $root = [IO.Path]::GetFullPath($OutputRoot).TrimEnd('\', '/')
    $source = [IO.Path]::GetFullPath($SourcePath).TrimEnd('\', '/')
    $output = [IO.Path]::GetFullPath($PackagePath).TrimEnd('\', '/')
    if ([IO.Path]::GetDirectoryName($output).TrimEnd('\', '/') -ine $root -or
        $output -eq $source -or $output.StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($output) -cnotmatch '^HostAgent-[A-Za-z0-9.-]{1,80}$' -or
        (Test-Path -LiteralPath $output) -or (Test-Path -LiteralPath ($output + '.zip')) -or
        (Test-Path -LiteralPath ($output + '-receipt.json'))) { throw 'beta_offline_output_path_invalid' }
}

function Assert-OfflinePinnedDependencies {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$WixToolPackagePath,
        [Parameter(Mandatory)][string]$WixSdkPackagePath,
        [Parameter(Mandatory)][string]$WixUtilExtensionPackagePath,
        [Parameter(Mandatory)][string]$DtfRoot,
        [Parameter(Mandatory)][string]$WixSourceArchive,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Pins
    )
    foreach ($path in @($DtfRoot, $WixSourceArchive)) { Assert-OfflineLocalPath -LiteralPath $path }
    $wixTool = Assert-OfflineNupkg -LiteralPath $WixToolPackagePath -Pin $Pins.WixToolPackage
    $wixSdk = Assert-OfflineNupkg -LiteralPath $WixSdkPackagePath -Pin $Pins.WixSdkPackage
    $wixUtil = Assert-OfflineNupkg -LiteralPath $WixUtilExtensionPackagePath -Pin $Pins.WixUtilExtensionPackage
    $inputs = @{
        (Join-Path $DtfRoot 'wixtoolset.dtf.customaction/tools/x64/SfxCA.dll') = $Pins.SfxCaSha256
        (Join-Path $DtfRoot 'wixtoolset.dtf.windowsinstaller/lib/net20/WixToolset.Dtf.WindowsInstaller.dll') = $Pins.DtfAssemblySha256
        $WixSourceArchive = $Pins.WixSourceSha256
    }
    foreach ($package in $Pins.DtfPackages) {
        $inputs[(Join-Path $DtfRoot ('downloads/' + $package.Id + '.' + $package.Version + '.nupkg'))] = $package.Sha256
    }
    foreach ($path in $inputs.Keys) {
        Assert-OfflineLocalPath -LiteralPath $path
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $inputs[$path]) {
            throw 'beta_dependency_hash_mismatch'
        }
    }
    return [ordered]@{
        wixVersion = [string]$Pins.WixVersion
        wixToolPackage = $wixTool
        wixSdkPackage = $wixSdk
        wixUtilExtensionPackage = $wixUtil
        dtfPackageSfxCaSha256 = [string]$Pins.SfxCaSha256
        dtfWindowsInstallerSha256 = [string]$Pins.DtfAssemblySha256
        dtfPackageNugetHashes = @($Pins.DtfPackages | Sort-Object Id | ForEach-Object { [ordered]@{ id = [string]$_.Id; version = [string]$_.Version; sha256 = [string]$_.Sha256 } })
        wixSourceCommit = [string]$Pins.WixSourceCommit
        wixSourceSha256 = [string]$Pins.WixSourceSha256
    }
}

Export-ModuleMember -Function Assert-OfflineWixVersion, ConvertTo-OfflineWixRuntimeEvidence, Invoke-OfflineWixProcess, Assert-OfflineDevVmEvidence, Get-OfflineDevVmEvidence, Assert-OfflineSourceIdentity, Assert-OfflineSourceIdentityStable, Assert-OfflinePlainPath, Assert-OfflineLocalDirectory, Assert-OfflineLocalPath, Get-OfflineNuGetHashProvider, Get-OfflineNuGetPackageHashes, Test-OfflineNuGetPackageSigned, Assert-OfflineNuGetSource, Copy-OfflineNuGetSourceSnapshot, Assert-OfflineRestoredPackages, Assert-OfflineNupkg, Assert-OfflineRestrictedAclState, Assert-OfflineRestrictedDirectory, Get-OfflineWorkLayout, Test-OfflineWorkCleanupPath, Assert-OfflinePackagePath, Assert-OfflinePinnedDependencies
