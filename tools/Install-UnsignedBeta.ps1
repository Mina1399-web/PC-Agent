#requires -Version 7.0
# Separate public unsigned-beta orchestrator; does not modify signed stable/DEV guards.
# Not packaged until protected receipt consumption, supported rollback preflight,
# and full internal install/upgrade acceptance are complete.
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$ArchivePath,
    [Parameter(Mandatory)][string]$ReceiptPath,
    [Parameter(Mandatory)][string]$ExpectedReceiptSha256,
    [string]$PreAuditBaselinePackagePath,
    [switch]$InternalLocal,
    [switch]$AcknowledgeBeta,
    [switch]$CompletePending,
    [switch]$ValidateOnly
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
function Fail([string]$Code){throw $Code}
function Assert-PlainPath([string]$LiteralPath){
    $item=Get-Item -LiteralPath $LiteralPath -Force
    while($null -ne $item){
        if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){Fail 'beta_install_reparse_point'}
        $item=if($item -is [IO.DirectoryInfo]){$item.Parent}else{$item.Directory}
    }
}
function Get-StreamHash([IO.Stream]$Stream){
    $Stream.Position=0;$sha=[Security.Cryptography.SHA256]::Create()
    try{[Convert]::ToHexString($sha.ComputeHash($Stream))}finally{$sha.Dispose();$Stream.Position=0}
}
function Convert-ClosedJsonObject([string]$Json){
    # JsonElement preserves the exact UTC string across PowerShell versions;
    # ConvertFrom-Json's default ISO-date conversion does not.
    $options=[System.Text.Json.JsonDocumentOptions]::new();$options.MaxDepth=2
    $doc=[System.Text.Json.JsonDocument]::Parse($Json,$options)
    try{
        if($doc.RootElement.ValueKind -ne [System.Text.Json.JsonValueKind]::Object){Fail 'beta_install_receipt_invalid'}
        $result=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
        foreach($property in $doc.RootElement.EnumerateObject()){
            if($result.ContainsKey($property.Name)){Fail 'beta_install_duplicate_property'}
            $value=switch($property.Value.ValueKind){
                'String'{$property.Value.GetString();break}
                'Number'{[long]$number=0;if(-not $property.Value.TryGetInt64([ref]$number)){Fail 'beta_install_receipt_invalid'};$number;break}
                'True'{$true;break}
                'False'{$false;break}
                'Null'{$null;break}
                default{Fail 'beta_install_receipt_invalid'}
            }
            $result.Add($property.Name,$value)
        }
        return $result
    }finally{$doc.Dispose()}
}

function Read-PinnedJson([IO.Stream]$Stream,[string]$Expected,[long]$Maximum,[switch]$ClosedObject){
    if($Expected -cnotmatch '^[A-Fa-f0-9]{64}$' -or $Stream.Length -lt 2 -or $Stream.Length -gt $Maximum -or
        (Get-StreamHash $Stream) -cne $Expected.ToUpperInvariant()){Fail 'beta_install_integrity_failed'}
    $streamReader=[IO.StreamReader]::new($Stream,[Text.UTF8Encoding]::new($false,$true),$false,4096,$true)
    try{$raw=$streamReader.ReadToEnd()}finally{$streamReader.Dispose();$Stream.Position=0}
    $options=[System.Text.Json.JsonDocumentOptions]::new();$options.MaxDepth=16
    $document=[System.Text.Json.JsonDocument]::Parse($raw,$options)
    function Assert-Unique([System.Text.Json.JsonElement]$element){
        if($element.ValueKind -eq [System.Text.Json.JsonValueKind]::Object){
            $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach($property in $element.EnumerateObject()){if(-not $seen.Add($property.Name)){Fail 'beta_install_duplicate_property'};Assert-Unique $property.Value}
        }elseif($element.ValueKind -eq [System.Text.Json.JsonValueKind]::Array){foreach($child in $element.EnumerateArray()){Assert-Unique $child}}
    }
    try{Assert-Unique $document.RootElement}finally{$document.Dispose()}
    if($ClosedObject){return Convert-ClosedJsonObject $raw}
    return ($raw|ConvertFrom-Json -AsHashtable)
}
function Assert-PublicBetaReceipt([System.Collections.IDictionary]$receipt){
    $required=@('format','status','channel','signed','prerelease','version','sourceRef','sourceCommit','sourceTree','repository','workflow','workflowRunId','workflowRunAttempt','manifestSha256','msiSha256','zipSha256','installerExecuted')
    if((@($receipt.Keys|Sort-Object)-join '|') -cne (@($required|Sort-Object)-join '|') -or
        $receipt.sourceRef -cne 'refs/heads/main' -or $receipt.workflow -cne 'HostAgent unsigned beta package' -or
        [string]$receipt.workflowRunId -cnotmatch '^[1-9][0-9]*$' -or [string]$receipt.workflowRunAttempt -cnotmatch '^[1-9][0-9]*$'){Fail 'beta_install_receipt_invalid'}
    if($receipt.format -ne 1 -or $receipt.status -cne 'UNSIGNED_BETA_ARTIFACT_CANDIDATE' -or $receipt.channel -cne 'unsigned-beta' -or
        $receipt.signed -isnot [bool] -or $receipt.signed -or $receipt.prerelease -isnot [bool] -or -not $receipt.prerelease -or
        $receipt.version -cne '1.2.27' -or $receipt.repository -cne 'Mina1399-web/PC-Agent' -or $receipt.installerExecuted -isnot [bool] -or $receipt.installerExecuted -or
        $receipt.sourceCommit -cnotmatch '^[a-f0-9]{40}$' -or $receipt.sourceTree -cnotmatch '^[a-f0-9]{40}$' -or
        $receipt.manifestSha256 -cnotmatch '^[A-Fa-f0-9]{64}$' -or $receipt.msiSha256 -cnotmatch '^[A-Fa-f0-9]{64}$' -or $receipt.zipSha256 -cnotmatch '^[A-Fa-f0-9]{64}$'){Fail 'beta_install_receipt_invalid'}
}
function Assert-InternalBetaReceipt([System.Collections.IDictionary]$receipt){
    $required=@('format','status','channel','distribution','buildMode','signed','prerelease','version','sourceCommit','sourceTree','sdkVersion',
        'wixRuntime','dependencyInventorySha256','nugetHashProvider','nugetAllowlistSha256','nugetSourcePackageCount','nugetRestoredPackageCount',
        'productCode','upgradeCode','productVersion','toolPins','manifestSha256','msiSha256','zipSha256','installerExecuted','uploaded','released','signedArtifact')
    if((@($receipt.Keys|Sort-Object)-join '|') -cne (@($required|Sort-Object)-join '|') -or
        $receipt.format -ne 3 -or $receipt.status -cne 'INTERNAL_UNSIGNED_PREBETA_CANDIDATE' -or
        $receipt.channel -cne 'internal-unsigned-prebeta' -or $receipt.distribution -cne 'local-only' -or
        $receipt.buildMode -cne 'internal-local-offline' -or $receipt.version -cnotin @('1.2.22','1.2.23','1.2.24','1.2.25','1.2.26') -or $receipt.productVersion -cne $receipt.version -or
        $receipt.upgradeCode -cne '{E839C131-FD8D-45AA-927E-A2364BD39AE2}' -or $receipt.sdkVersion -cne '10.0.401' -or
        $receipt.sourceCommit -cnotmatch '^[a-f0-9]{40}$' -or $receipt.sourceTree -cnotmatch '^[a-f0-9]{40}$'){Fail 'beta_install_internal_receipt_invalid'}
    foreach($flag in 'signed','installerExecuted','uploaded','released','signedArtifact'){
        if($receipt[$flag] -isnot [bool] -or $receipt[$flag]){Fail 'beta_install_internal_receipt_invalid'}
    }
    if($receipt.prerelease -isnot [bool] -or -not $receipt.prerelease){Fail 'beta_install_internal_receipt_invalid'}
    foreach($field in 'dependencyInventorySha256','nugetAllowlistSha256','manifestSha256','msiSha256','zipSha256'){
        if($receipt[$field] -isnot [string] -or $receipt[$field] -cnotmatch '^[A-Fa-f0-9]{64}$'){Fail 'beta_install_internal_receipt_invalid'}
    }
    [guid]$product=[guid]::Empty
    if(-not [guid]::TryParseExact($receipt.productCode,'B',[ref]$product) -or $product -eq [guid]::Empty -or $product.ToString('B').ToUpperInvariant() -cne $receipt.productCode){Fail 'beta_install_internal_receipt_invalid'}
    foreach($key in 'wixRuntime','nugetHashProvider','toolPins'){if($receipt[$key] -isnot [Collections.IDictionary]){Fail 'beta_install_internal_receipt_invalid'}}
    foreach($key in 'nugetSourcePackageCount','nugetRestoredPackageCount'){if(($receipt[$key] -isnot [long] -and $receipt[$key] -isnot [int]) -or $receipt[$key] -lt 1){Fail 'beta_install_internal_receipt_invalid'}}
    if($receipt.nugetRestoredPackageCount -gt $receipt.nugetSourcePackageCount){Fail 'beta_install_internal_receipt_invalid'}
}
function Assert-InternalBetaPath([string]$Root,[string]$Archive,[string]$Receipt,[string]$PrivateRoot){
    if(-not [IO.Path]::IsPathFullyQualified($Root) -or -not [IO.Path]::IsPathFullyQualified($Archive) -or -not [IO.Path]::IsPathFullyQualified($Receipt)){Fail 'beta_install_internal_path_invalid'}
    $rootPath=[IO.Path]::GetFullPath($Root).TrimEnd('\','/')
    $privatePath=[IO.Path]::GetFullPath($PrivateRoot).TrimEnd('\','/')
    if(-not $rootPath.StartsWith($privatePath+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) -or
        -not [string]::Equals([IO.Path]::GetFullPath($Archive),$rootPath+'.zip',[StringComparison]::OrdinalIgnoreCase) -or
        -not [string]::Equals([IO.Path]::GetFullPath($Receipt),$rootPath+'-receipt.json',[StringComparison]::OrdinalIgnoreCase)){Fail 'beta_install_internal_path_invalid'}
}
function Assert-InternalBetaManifestReceipt([System.Collections.IDictionary]$Manifest,[System.Collections.IDictionary]$Receipt){
    if($Manifest.format -ne 3 -or $Manifest.channel -cne 'internal-unsigned-prebeta' -or $Manifest.distribution -cne 'local-only' -or
        $Manifest.buildMode -cne 'internal-local-offline' -or $Manifest.signed -isnot [bool] -or $Manifest.signed -or $Manifest.prerelease -isnot [bool] -or -not $Manifest.prerelease){Fail 'beta_install_provenance_mismatch'}
    foreach($key in 'version','sourceCommit','sourceTree','sdkVersion','dependencyInventorySha256','nugetAllowlistSha256','nugetSourcePackageCount','nugetRestoredPackageCount'){
        if([string]$Manifest[$key] -cne [string]$Receipt[$key]){Fail 'beta_install_provenance_mismatch'}
    }
    foreach($key in 'nugetHashProvider','toolPins'){
        if(($Manifest[$key]|ConvertTo-Json -Depth 16 -Compress) -cne ($Receipt[$key]|ConvertTo-Json -Depth 16 -Compress)){Fail 'beta_install_provenance_mismatch'}
    }
}

function Assert-StageRelativePath([string]$relative){
    if($relative.Length -gt 512 -or $relative -cnotmatch '^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$' -or $relative -eq 'manifest.json'){Fail 'beta_install_manifest_invalid'}
    foreach($part in $relative.Split('/')){
        if($part -in '.','..' -or $part.EndsWith('.') -or $part -match '^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)'){Fail 'beta_install_manifest_invalid'}
    }
}
$admin=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$system=[Security.Principal.SecurityIdentifier]::new('S-1-5-18')
function New-StageDirectorySecurity{
    $acl=[Security.AccessControl.DirectorySecurity]::new();$acl.SetOwner($admin);$acl.SetAccessRuleProtection($true,$false)
    foreach($sid in @($admin,$system)){$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
    return $acl
}
function Assert-StageDirectory([string]$Path){
    Assert-PlainPath $Path;$acl=Get-Acl -LiteralPath $Path
    if(-not $acl.AreAccessRulesProtected -or $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $admin.Value){Fail 'beta_install_stage_unsafe'}
    $rules=@($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]));$seen=[Collections.Generic.HashSet[string]]::new()
    foreach($rule in $rules){
        if($rule.IsInherited -or $rule.IdentityReference.Value -notin @($admin.Value,$system.Value) -or
            $rule.AccessControlType -ne 'Allow' -or ($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]::FullControl) -ne [Security.AccessControl.FileSystemRights]::FullControl -or
            $rule.InheritanceFlags -ne 'ContainerInherit,ObjectInherit' -or $rule.PropagationFlags -ne 'None' -or -not $seen.Add($rule.IdentityReference.Value)){Fail 'beta_install_stage_unsafe'}
    }
    if($seen.Count -ne 2){Fail 'beta_install_stage_unsafe'}
}
function New-StageDirectory([string]$Path){
    if(-not (Test-Path -LiteralPath $Path)){[IO.FileSystemAclExtensions]::CreateDirectory((New-StageDirectorySecurity),$Path)|Out-Null}
    Assert-StageDirectory $Path
}
function New-StageFileSecurity{
    $acl=[Security.AccessControl.FileSecurity]::new();$acl.SetOwner($admin);$acl.SetAccessRuleProtection($true,$false)
    foreach($sid in @($admin,$system)){$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','Allow'))}
    return $acl
}
function Enter-InstallSerialization([string]$Root){
    # One protected machine-wide lock for every wrapper version and completion.
    # Keep the fixed file; never delete/recreate an existing lock as recovery.
    Assert-StageDirectory $Root
    $path=Join-Path $Root 'activation-install.serial'
    try {
        $stream=[IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($path),[IO.FileMode]::CreateNew,([Security.AccessControl.FileSystemRights]::Read -bor [Security.AccessControl.FileSystemRights]::Write),[IO.FileShare]::None,4096,[IO.FileOptions]::None,(New-StageFileSecurity))
        return $stream
    }catch [IO.IOException]{
        # Creation can fail because another wrapper holds the lock. Open only
        # the same existing ACL-protected file, without any fallback creation.
        try {
            Assert-PlainPath $path
            $acl=Get-Acl -LiteralPath $path;$expected=New-StageFileSecurity
            $sections=[Security.AccessControl.AccessControlSections]::Owner -bor [Security.AccessControl.AccessControlSections]::Access
            if($acl.GetSecurityDescriptorSddlForm($sections) -cne $expected.GetSecurityDescriptorSddlForm($sections)){Fail 'beta_install_serialization_unsafe'}
            $stream=[IO.File]::Open($path,'Open','ReadWrite','None')
            if($stream.Length -ne 0){$stream.Dispose();Fail 'beta_install_serialization_unsafe'}
            return $stream
        }catch {Fail 'beta_install_serialization_unavailable'}
    }
}
function Copy-VerifiedFile([IO.Stream]$InputStream,[string]$OutputPath,[long]$Length,[string]$Expected){
    if($Length -lt 0 -or $Length -gt 1GB -or $InputStream.Length -ne $Length -or (Get-StreamHash $InputStream) -cne $Expected.ToUpperInvariant()){Fail 'beta_install_integrity_failed'}
    $output=[IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($OutputPath),[IO.FileMode]::CreateNew,[Security.AccessControl.FileSystemRights]::Write,[IO.FileShare]::None,65536,[IO.FileOptions]::WriteThrough,(New-StageFileSecurity))
    try{$InputStream.CopyTo($output);$output.Flush($true)}finally{$output.Dispose()}
    if((Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash -cne $Expected.ToUpperInvariant()){Fail 'beta_install_integrity_failed'}
}
function Assert-WitnessDirectory([string]$Directory){
    Assert-PlainPath $Directory
    $sid=[Security.Principal.NTAccount]::new('NT SERVICE','HostAgent').Translate([Security.Principal.SecurityIdentifier])
    $trusted=@($admin.Value,$system.Value,$sid.Value)
    $acl=Get-Acl -LiteralPath $Directory
    if(-not $acl.AreAccessRulesProtected -or $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted){Fail 'beta_install_witness_directory_unsafe'}
    $seen=[Collections.Generic.HashSet[string]]::new()
    foreach($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){
        if($rule.IsInherited -or $rule.IdentityReference.Value -notin $trusted -or $rule.AccessControlType -ne 'Allow' -or
            ($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]::FullControl) -ne [Security.AccessControl.FileSystemRights]::FullControl -or
            $rule.InheritanceFlags -ne 'ContainerInherit,ObjectInherit' -or $rule.PropagationFlags -ne 'None'){Fail 'beta_install_witness_directory_unsafe'}
        $null=$seen.Add($rule.IdentityReference.Value)
    }
    if($seen.Count -ne 3){Fail 'beta_install_witness_directory_unsafe'}
    return $sid
}
function Write-CommitWitness([System.Collections.IDictionary]$Observation,[string]$Directory){
    # Actual successful MSI exit plus independently matching installed writer.
    $sid=Assert-WitnessDirectory $Directory
    $operation=[guid]::ParseExact($Observation.installOperationId,'D')
    if($operation -eq [guid]::Empty -or $operation.ToString('D') -cne $Observation.installOperationId){Fail 'beta_install_observation_invalid'}
    $record=[ordered]@{format=1;purpose='hostagent-writer-msi-commit';productCode=$Observation.productCode;productVersion=$Observation.productVersion;serviceSha256=$Observation.serviceSha256;helperSha256=$Observation.helperSha256;installOperationId=$Observation.installOperationId;committedAtUtc=[DateTimeOffset]::UtcNow.ToString('O',[Globalization.CultureInfo]::InvariantCulture)}
    $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($record|ConvertTo-Json -Compress))
    $fileAcl=New-StageFileSecurity
    $fileAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute','Allow'))
    $path=Join-Path $Directory ('secret-install-commit-'+$operation.ToString('N')+'.json')
    # CreateNew, no overwrite or retry of a partial receipt. Reader must require
    # complete exact schema, protected ACL and independently current op/identity.
    $stream=[IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($path),[IO.FileMode]::CreateNew,[Security.AccessControl.FileSystemRights]::Write,[IO.FileShare]::None,4096,[IO.FileOptions]::WriteThrough,$fileAcl)
    try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
    $proof=[IO.File]::Open($path,'Open','Read','Read')
    try{if($proof.Length -ne $bytes.Length -or (Get-StreamHash $proof) -cne [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))){Fail 'beta_install_witness_unverified'}}finally{$proof.Dispose()}
}
function Assert-UpgradePreflight([System.Collections.IDictionary]$Observation,[System.Collections.IDictionary]$Target){
    $required=@('status','activationRoute','productCode','productVersion','serviceSha256','helperSha256','installOperationId','installPurpose','installerPreflightAtUtc','priorOperationId')
    if((@($Observation.Keys|Sort-Object)-join '|') -cne (@($required|Sort-Object)-join '|') -or $Observation.status -cne 'registered_writer_observed' -or
        $Observation.productVersion -cnotmatch '^1\.2\.(21|22|23|24|25|26)$' -or $Observation.serviceSha256 -cnotmatch '^[A-F0-9]{64}$' -or $Observation.helperSha256 -cnotmatch '^[A-F0-9]{64}$' -or
        $Observation.installPurpose -cnotin @('FreshInstall','Upgrade','LegacyMigration') -or [version]$Target.productVersion -le [version]$Observation.productVersion){Fail 'beta_install_upgrade_source_not_approved'}
    $product=Convert-CanonicalOperation $Observation.productCode;$null=Convert-CanonicalOperation $Observation.installOperationId
    $null=Convert-CanonicalUtc $Observation.installerPreflightAtUtc
    if($null -ne $Observation.priorOperationId){$null=Convert-CanonicalOperation $Observation.priorOperationId}
    if($product -ceq $Target.productCode){Fail 'beta_install_upgrade_source_not_approved'}
    if($Observation.activationRoute -ceq 'preaudit-baseline' -and $Observation.productVersion -ceq '1.2.21' -and $Target.productVersion -ceq '1.2.22'){return 'preaudit-baseline'}
    if($Observation.activationRoute -ceq 'activated-upgrade' -and (($Observation.productVersion -ceq '1.2.22' -and $Target.productVersion -ceq '1.2.23') -or ($Observation.productVersion -ceq '1.2.23' -and $Target.productVersion -ceq '1.2.24') -or ($Observation.productVersion -ceq '1.2.24' -and $Target.productVersion -ceq '1.2.25') -or ($Observation.productVersion -ceq '1.2.25' -and $Target.productVersion -ceq '1.2.26') -or ($Observation.productVersion -ceq '1.2.26' -and $Target.productVersion -ceq '1.2.27'))){return 'activated-upgrade'}
    Fail 'beta_install_upgrade_source_not_approved'
}
function Assert-PreAuditObservation([System.Collections.IDictionary]$Observation){
    $operation=[guid]::Empty
    if($Observation.status -cne 'registered_writer_observed' -or
        $Observation.productCode -cne 'b24c3ad4-e6b5-488a-8322-ebb9a6699652' -or $Observation.productVersion -cne '1.2.21' -or
        $Observation.serviceSha256 -cne '07654A8748FD76660FCA9321E4862D900F6CFAA0E5D532ECB7C2960277D4268C' -or
        $Observation.helperSha256 -cne 'F7FA932A2338FAE1A6576A360E955E88CCC8765E16F096F0C118D6761C22360B' -or
        -not [guid]::TryParseExact($Observation.installOperationId,'D',[ref]$operation) -or $operation -eq [guid]::Empty -or
        $operation.ToString('D') -cne $Observation.installOperationId){Fail 'beta_install_preaudit_baseline_unverified'}
    return $operation
}
function New-PreAuditBaselineRecord([System.Collections.IDictionary]$Observation,[DateTimeOffset]$ObservedAt){
    $operation=Assert-PreAuditObservation $Observation
    if($ObservedAt.Offset -ne [TimeSpan]::Zero -or $ObservedAt -le [DateTimeOffset]::UnixEpoch){Fail 'beta_install_preaudit_baseline_unverified'}
    [ordered]@{format=1;purpose='hostagent-preaudit-baseline';productCode=$Observation.productCode;productVersion=$Observation.productVersion;
        serviceSha256=$Observation.serviceSha256;helperSha256=$Observation.helperSha256;priorOperationId=$operation.ToString('D');
        msiSha256='4C46BAE270D86169CEA8C76EA968C99E229648AC022525D300DF430E745D2127';
        manifestSha256='4242A712333B59EDF2F2118E2973566D9E242BE5ECADABA5FB80D2F4B3EF9634';
        sourceCommit='e59f21ed0c0b8f3c9d7d1e3d4380dc4c6bbfaab0';sourceTree='90d8b4bdeedd338f60ab42acbe9577b9e8a22142';
        observedAtUtc=$ObservedAt.ToString('O',[Globalization.CultureInfo]::InvariantCulture)}
}
function Assert-PreAuditBaselineRecord([System.Collections.IDictionary]$Record,[System.Collections.IDictionary]$Expected,[DateTimeOffset]$Now){
    if((@($Record.Keys|Sort-Object)-join '|') -cne (@($Expected.Keys|Sort-Object)-join '|')){Fail 'beta_install_preaudit_baseline_unverified'}
    foreach($key in $Expected.Keys){if($key -cne 'observedAtUtc' -and [string]$Record[$key] -cne [string]$Expected[$key]){Fail 'beta_install_preaudit_baseline_unverified'}}
    $time=[DateTimeOffset]::MinValue
    if(-not [DateTimeOffset]::TryParseExact($Record.observedAtUtc,'O',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::None,[ref]$time) -or
        $time.Offset -ne [TimeSpan]::Zero -or $time -le [DateTimeOffset]::UnixEpoch -or $time -gt $Now -or
        $time.ToString('O',[Globalization.CultureInfo]::InvariantCulture) -cne $Record.observedAtUtc){Fail 'beta_install_preaudit_baseline_unverified'}
}
function Write-PreAuditBaselineWitness([System.Collections.IDictionary]$Observation,[string]$Directory,[string]$PriorPackage){
    # The staged current CLI actually observed the installed prior MSI version,
    # product and fixed binary hashes. Independently validate the exact old package
    # bytes; no old MSI/script is executed, no version or success claim from caller.
    $operation=Assert-PreAuditObservation $Observation
    $root=[IO.Path]::GetFullPath($PriorPackage);Assert-PlainPath $root
    $manifestPath=Join-Path $root 'manifest.json';$msiPath=Join-Path $root 'HostAgent.msi'
    Assert-PlainPath $manifestPath;Assert-PlainPath $msiPath
    $manifestStream=[IO.File]::Open($manifestPath,'Open','Read','Read');$msiStream=$null
    try{
        $manifest=Read-PinnedJson $manifestStream '4242A712333B59EDF2F2118E2973566D9E242BE5ECADABA5FB80D2F4B3EF9634' 4MB
        $msiStream=[IO.File]::Open($msiPath,'Open','Read','Read')
        if((Get-StreamHash $msiStream) -cne '4C46BAE270D86169CEA8C76EA968C99E229648AC022525D300DF430E745D2127' -or
            $manifest.version -cne '1.2.21' -or $manifest.sourceCommit -cne 'e59f21ed0c0b8f3c9d7d1e3d4380dc4c6bbfaab0' -or
            $manifest.sourceTree -cne '90d8b4bdeedd338f60ab42acbe9577b9e8a22142' -or $manifest.channel -cne 'internal-unsigned-prebeta' -or
            $manifest.distribution -cne 'local-only'){Fail 'beta_install_preaudit_baseline_unverified'}
        $service=@($manifest.files | Where-Object path -ceq 'Service/HostAgent.Service.exe')
        $helper=@($manifest.files | Where-Object path -ceq 'Helper/HostAgent.Helper.exe')
        if($service.Count -ne 1 -or $helper.Count -ne 1 -or $service[0].sha256 -cne $Observation.serviceSha256 -or $helper[0].sha256 -cne $Observation.helperSha256){Fail 'beta_install_preaudit_baseline_unverified'}
        $sid=Assert-WitnessDirectory $Directory
        $now=[DateTimeOffset]::UtcNow;$record=New-PreAuditBaselineRecord $Observation $now
        $fileAcl=New-StageFileSecurity
        $fileAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute','Allow'))
        $path=Join-Path $Directory ('secret-preaudit-baseline-'+$operation.ToString('N')+'.json')
        if(Test-Path -LiteralPath $path){
            # A previously completed preflight can be reused only when it is still
            # this exact prior operation and protected content. Never overwrite.
            Assert-PlainPath $path
            $existingAcl=Get-Acl -LiteralPath $path
            if($existingAcl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Owner -bor [Security.AccessControl.AccessControlSections]::Access) -cne
                $fileAcl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Owner -bor [Security.AccessControl.AccessControlSections]::Access)){Fail 'beta_install_preaudit_baseline_unverified'}
            $existing=[IO.File]::Open($path,'Open','Read','Read')
            try{$prior=Read-PinnedJson $existing (Get-StreamHash $existing) 2048 -ClosedObject;Assert-PreAuditBaselineRecord $prior $record $now}finally{$existing.Dispose()}
            return
        }
        $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($record|ConvertTo-Json -Compress))
        $stream=[IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($path),[IO.FileMode]::CreateNew,[Security.AccessControl.FileSystemRights]::Write,[IO.FileShare]::None,4096,[IO.FileOptions]::WriteThrough,$fileAcl)
        try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
        $proof=[IO.File]::Open($path,'Open','Read','Read')
        try{if($proof.Length -ne $bytes.Length -or (Get-StreamHash $proof) -cne [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))){Fail 'beta_install_preaudit_baseline_unverified'}}finally{$proof.Dispose()}
    }finally{if($null -ne $msiStream){$msiStream.Dispose()};$manifestStream.Dispose()}
}
function Convert-CanonicalUtc([string]$Text){
    $value=[DateTimeOffset]::MinValue
    if(-not [DateTimeOffset]::TryParseExact($Text,'O',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::None,[ref]$value) -or
        $value.Offset -ne [TimeSpan]::Zero -or $value -le [DateTimeOffset]::UnixEpoch -or $value.ToString('O',[Globalization.CultureInfo]::InvariantCulture) -cne $Text){Fail 'beta_install_reboot_evidence_invalid'}
    return $value
}
function Convert-CanonicalOperation([string]$Text){
    $id=[guid]::Empty
    if(-not [guid]::TryParseExact($Text,'D',[ref]$id) -or $id -eq [guid]::Empty -or $id.ToString('D') -cne $Text){Fail 'beta_install_reboot_evidence_invalid'}
    return $id.ToString('D')
}
function Get-BootEvidence{
    # Independent local boot event and OS boot time. Missing/ambiguous evidence
    # fails closed rather than treating a resume, clock change or exit as reboot.
    $event=Get-WinEvent -FilterHashtable @{LogName='System';ProviderName='Microsoft-Windows-Kernel-General';Id=12} -MaxEvents 1 -ErrorAction Stop
    $os=Get-CimInstance Win32_OperatingSystem -ErrorAction Stop
    $boot=([DateTimeOffset]$os.LastBootUpTime).ToUniversalTime()
    $eventTime=([DateTimeOffset]$event.TimeCreated).ToUniversalTime()
    if([long]$event.RecordId -le 0 -or [Math]::Abs(($eventTime-$boot).TotalMinutes) -gt 15 -or $eventTime -gt [DateTimeOffset]::UtcNow -or $boot -gt [DateTimeOffset]::UtcNow){Fail 'beta_install_reboot_evidence_invalid'}
    [ordered]@{bootRecordId=[string]$event.RecordId;bootAtUtc=$boot.ToString('O',[Globalization.CultureInfo]::InvariantCulture);bootEventAtUtc=$eventTime.ToString('O',[Globalization.CultureInfo]::InvariantCulture)}
}
function Assert-BootEvidence([System.Collections.IDictionary]$Boot){
    [long]$record=0
    if($Boot.bootRecordId -isnot [string] -or $Boot.bootRecordId -cnotmatch '^[1-9][0-9]*$' -or -not [long]::TryParse($Boot.bootRecordId,[ref]$record)){Fail 'beta_install_reboot_evidence_invalid'}
    $at=Convert-CanonicalUtc $Boot.bootAtUtc;$event=Convert-CanonicalUtc $Boot.bootEventAtUtc
    if([Math]::Abs(($event-$at).TotalMinutes) -gt 15){Fail 'beta_install_reboot_evidence_invalid'}
    return $at
}
function New-InstallTarget([System.Collections.IDictionary]$Validated,[System.Collections.IDictionary]$Receipt,$Entries,[string]$ReceiptSha){
    $product=[guid]$Validated.productCode
    if($product -eq [guid]::Empty -or $ReceiptSha -cnotmatch '^[A-Fa-f0-9]{64}$'){Fail 'beta_install_reboot_evidence_invalid'}
    [ordered]@{productCode=$product.ToString('D');productVersion=$Receipt.version;serviceSha256=$Entries['Service/HostAgent.Service.exe'].sha256.ToUpperInvariant();
        helperSha256=$Entries['Helper/HostAgent.Helper.exe'].sha256.ToUpperInvariant();receiptSha256=$ReceiptSha.ToUpperInvariant();
        msiSha256=$Receipt.msiSha256.ToUpperInvariant();manifestSha256=$Receipt.manifestSha256.ToUpperInvariant();zipSha256=$Receipt.zipSha256.ToUpperInvariant();
        sourceCommit=$Receipt.sourceCommit;sourceTree=$Receipt.sourceTree}
}
function New-PendingRebootRecord([System.Collections.IDictionary]$Target,[string]$PriorOperation,[System.Collections.IDictionary]$Boot,[DateTimeOffset]$Started,[DateTimeOffset]$Exited){
    $bootAt=Assert-BootEvidence $Boot
    if($Started.Offset -ne [TimeSpan]::Zero -or $Exited.Offset -ne [TimeSpan]::Zero -or $Started -lt $bootAt -or $Started -gt $Exited){Fail 'beta_install_reboot_evidence_invalid'}
    $priorId=if([string]::IsNullOrEmpty($PriorOperation)){$null}else{Convert-CanonicalOperation $PriorOperation}
    $record=[ordered]@{format=1;purpose='hostagent-writer-msi-reboot-pending';exitCode=3010}
    foreach($key in $Target.Keys){$record[$key]=$Target[$key]}
    $record['priorOperationId']=$priorId
    $record['installPurpose']=if($null -eq $priorId){'FreshInstall'}else{'Upgrade'}
    foreach($key in $Boot.Keys){$record[$key]=$Boot[$key]}
    $record['startedAtUtc']=$Started.ToString('O',[Globalization.CultureInfo]::InvariantCulture)
    $record['exitedAtUtc']=$Exited.ToString('O',[Globalization.CultureInfo]::InvariantCulture)
    return $record
}
function Assert-CurrentInstallObservation([System.Collections.IDictionary]$Observation,[System.Collections.IDictionary]$Target,[string]$PriorOperation,[DateTimeOffset]$Started,[DateTimeOffset]$Exited){
    if($Observation.status -cne 'registered_writer_observed'){Fail 'beta_install_observation_invalid'}
    foreach($key in 'productCode','productVersion','serviceSha256','helperSha256'){
        if($Observation[$key] -cne $Target[$key]){Fail 'beta_install_observation_invalid'}
    }
    $operation=Convert-CanonicalOperation $Observation.installOperationId
    $prior=if([string]::IsNullOrEmpty($PriorOperation)){$null}else{Convert-CanonicalOperation $PriorOperation}
    $expected=if($null -eq $prior){'FreshInstall'}else{'Upgrade'}
    $preflightAt=Convert-CanonicalUtc $Observation.installerPreflightAtUtc
    if($Observation.installPurpose -cne $expected -or $Observation.priorOperationId -cne $prior -or $operation -ceq $prior -or
        $preflightAt -lt $Started -or $preflightAt -gt $Exited){Fail 'beta_install_observation_invalid'}
}
function Assert-PendingRebootCompletion([System.Collections.IDictionary]$Record,[System.Collections.IDictionary]$Target,[System.Collections.IDictionary]$Boot,[DateTimeOffset]$Now,[System.Collections.IDictionary]$Observation){
    $expected=@('format','purpose','exitCode')+@($Target.Keys)+@('priorOperationId','installPurpose','bootRecordId','bootAtUtc','bootEventAtUtc','startedAtUtc','exitedAtUtc')
    if((@($Record.Keys|Sort-Object)-join '|') -cne (@($expected|Sort-Object)-join '|') -or $Record.format -ne 1 -or $Record.purpose -cne 'hostagent-writer-msi-reboot-pending' -or $Record.exitCode -ne 3010){Fail 'beta_install_reboot_evidence_invalid'}
    foreach($key in $Target.Keys){if($Record[$key] -cne $Target[$key]){Fail 'beta_install_reboot_evidence_invalid'}}
    $oldBoot=Assert-BootEvidence $Record;$newBoot=Assert-BootEvidence $Boot
    $oldEvent=Convert-CanonicalUtc $Record.bootEventAtUtc;$newEvent=Convert-CanonicalUtc $Boot.bootEventAtUtc
    $started=Convert-CanonicalUtc $Record.startedAtUtc;$exited=Convert-CanonicalUtc $Record.exitedAtUtc
    $purpose=if([string]::IsNullOrEmpty($Record.priorOperationId)){'FreshInstall'}else{'Upgrade'}
    if($Record.installPurpose -cne $purpose -or $oldBoot -gt $started -or $oldEvent -gt $started -or $started -gt $exited -or $exited -ge $newBoot -or
        $newBoot -gt $Now -or $newEvent -le $exited -or $newEvent -gt $Now -or [long]$Boot.bootRecordId -le [long]$Record.bootRecordId){Fail 'beta_install_reboot_evidence_invalid'}
    Assert-CurrentInstallObservation $Observation $Target $Record.priorOperationId $started $exited
}
function Write-PendingReboot([string]$Path,[System.Collections.IDictionary]$Record){
    # Only called after this wrapper's own MSI process actually returns 3010.
    # An admin/SYSTEM-only, fixed CreateNew record survives staging cleanup.
    Assert-StageDirectory ([IO.Path]::GetDirectoryName($Path))
    $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($Record|ConvertTo-Json -Compress))
    $stream=[IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($Path),[IO.FileMode]::CreateNew,[Security.AccessControl.FileSystemRights]::Write,[IO.FileShare]::None,4096,[IO.FileOptions]::WriteThrough,(New-StageFileSecurity))
    try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
    $proof=[IO.File]::Open($Path,'Open','Read','Read')
    try{if($proof.Length -ne $bytes.Length -or (Get-StreamHash $proof) -cne [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))){Fail 'beta_install_reboot_evidence_invalid'}}finally{$proof.Dispose()}
}
function Read-PendingReboot([string]$Path){
    Assert-StageDirectory ([IO.Path]::GetDirectoryName($Path));Assert-PlainPath $Path
    $acl=Get-Acl -LiteralPath $Path;$expected=New-StageFileSecurity
    $sections=[Security.AccessControl.AccessControlSections]::Owner -bor [Security.AccessControl.AccessControlSections]::Access
    if($acl.GetSecurityDescriptorSddlForm($sections) -cne $expected.GetSecurityDescriptorSddlForm($sections)){Fail 'beta_install_reboot_evidence_invalid'}
    $stream=[IO.File]::Open($Path,'Open','Read','Read')
    try{return Read-PinnedJson $stream (Get-StreamHash $stream) 8192 -ClosedObject}finally{$stream.Dispose()}
}

$stage=$null;$receiptLock=$null;$archiveLock=$null;$manifestLock=$null;$msiLock=$null;$installLock=$null;$stageRoot=$null
try{
    if(-not $AcknowledgeBeta){Fail 'beta_install_ack_required'}
    $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
    if(-not ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){Fail 'beta_install_administrator_required'}
    $root=[IO.Path]::GetFullPath($PackagePath);Assert-PlainPath $root
    Assert-PlainPath $ReceiptPath;Assert-PlainPath $ArchivePath
    $receiptLock=[IO.File]::Open([IO.Path]::GetFullPath($ReceiptPath),'Open','Read','Read')
    $receipt=Read-PinnedJson $receiptLock $ExpectedReceiptSha256 65536
    if($InternalLocal){
        if([Environment]::MachineName -cne 'MINAPC'){Fail 'beta_install_internal_machine_invalid'}
        Assert-InternalBetaPath $PackagePath $ArchivePath $ReceiptPath (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'HostAgent.InternalPrebeta')
        Assert-InternalBetaReceipt $receipt
    }else{Assert-PublicBetaReceipt $receipt}
    $archiveLock=[IO.File]::Open([IO.Path]::GetFullPath($ArchivePath),'Open','Read','Read')
    if($archiveLock.Length -lt 1 -or $archiveLock.Length -gt 2GB -or (Get-StreamHash $archiveLock) -cne $receipt.zipSha256.ToUpperInvariant()){Fail 'beta_install_integrity_failed'}
    $manifestPath=Join-Path $root 'manifest.json';Assert-PlainPath $manifestPath
    $manifestLock=[IO.File]::Open($manifestPath,'Open','Read','Read')
    $manifest=Read-PinnedJson $manifestLock $receipt.manifestSha256 4MB
    if($InternalLocal){Assert-InternalBetaManifestReceipt $manifest $receipt}
    else{foreach($field in @('version','repository','sourceRef','sourceCommit','sourceTree','workflow','workflowRunId','workflowRunAttempt')){if([string]$manifest[$field] -cne [string]$receipt[$field]){Fail 'beta_install_provenance_mismatch'}}}
    if($manifest.files.Count -lt 1 -or $manifest.files.Count -gt 10000){Fail 'beta_install_manifest_invalid'}
    $stageRoot=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'HostAgent.InstallStaging';Assert-PlainPath ([IO.Path]::GetDirectoryName($stageRoot))
    New-StageDirectory $stageRoot
    $installLock=Enter-InstallSerialization $stageRoot
    $stage=Join-Path $stageRoot ([guid]::NewGuid().ToString('N'));New-StageDirectory $stage
    Copy-VerifiedFile $manifestLock (Join-Path $stage 'manifest.json') $manifestLock.Length $receipt.manifestSha256
    $entries=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase);[long]$total=0
    foreach($entry in $manifest.files){
        if($entry.path -isnot [string]){Fail 'beta_install_manifest_invalid'}
        $relative=$entry.path;Assert-StageRelativePath $relative
        if($entries.ContainsKey($relative) -or $entry.sha256 -cnotmatch '^[A-Fa-f0-9]{64}$' -or
            $entry.length -isnot [long] -or $entry.length -lt 0 -or $entry.length -gt 1GB){Fail 'beta_install_manifest_invalid'}
        $total+=$entry.length;if($total -gt 4GB){Fail 'beta_install_manifest_invalid'}
        $entries.Add($relative,$entry)
        $parts=$relative.Split('/');$destination=$stage
        for($index=0;$index -lt $parts.Length-1;$index++){$destination=Join-Path $destination $parts[$index];New-StageDirectory $destination}
        $source=Join-Path $root $relative;Assert-PlainPath $source
        $stream=[IO.File]::Open($source,'Open','Read','Read')
        try{Copy-VerifiedFile $stream (Join-Path $destination $parts[-1]) $entry.length $entry.sha256}finally{$stream.Dispose()}
    }
    foreach($required in @('HostAgent.msi','tools/Test-UnsignedBeta.ps1','tools/UnsignedBetaValidation.psm1','tools/Test-Installer.ps1','Cli/HostAgent.Cli.exe','Service/HostAgent.Service.exe','Helper/HostAgent.Helper.exe')){if(-not $entries.ContainsKey($required)){Fail 'beta_install_manifest_invalid'}}
    if($entries['HostAgent.msi'].sha256.ToUpperInvariant() -cne $receipt.msiSha256.ToUpperInvariant()){Fail 'beta_install_integrity_failed'}
    # Only now execute the validator copied and verified from the externally pinned manifest, in protected staging.
    $validatorArgs=@{PackagePath=$stage;ArchivePath=[IO.Path]::GetFullPath($ArchivePath);ExpectedSourceCommit=$receipt.sourceCommit;ExpectedSourceTree=$receipt.sourceTree;ExpectedManifestSha256=$receipt.manifestSha256;ExpectedVersion=$receipt.version}
    if($InternalLocal){$validatorArgs.InternalLocal=$true}
    $LASTEXITCODE=0;$validation=@(& (Join-Path $stage 'tools/Test-UnsignedBeta.ps1') @validatorArgs)
    if($LASTEXITCODE -ne 0 -or $validation.Count -ne 1){Fail 'beta_install_validation_failed'}
    $validated=$validation[0]|ConvertFrom-Json -AsHashtable
    $expectedChannel=if($InternalLocal){'internal-unsigned-prebeta'}else{'unsigned-beta'}
    if($validated.status -cne 'PASS' -or $validated.channel -cne $expectedChannel -or $validated.archiveChecked -ne $true -or $validated.installerExecuted -ne $false -or $validated.productVersion -cne $receipt.version -or $validated.upgradeCode -cne '{E839C131-FD8D-45AA-927E-A2364BD39AE2}'){Fail 'beta_install_validation_failed'}
    if($InternalLocal -and ($validated.distribution -cne 'local-only' -or $validated.productCode -cne $receipt.productCode)){Fail 'beta_install_validation_failed'}
    if($ValidateOnly){@{valid=$true;installerExecuted=$false;activationWitnessed=$false}|ConvertTo-Json -Compress;exit 0}
    $policyDirectory=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'HostAgent'
    $helperPolicyDirectory=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'HostAgent.Helper'
    $target=New-InstallTarget $validated $receipt $entries $ExpectedReceiptSha256
    $pendingPath=Join-Path $stageRoot ('pending-reboot-'+([guid]$target.productCode).ToString('N')+'.json')
    if($CompletePending){
        if(-not [string]::IsNullOrWhiteSpace($PreAuditBaselinePackagePath)){Fail 'beta_install_reboot_evidence_invalid'}
        $pending=Read-PendingReboot $pendingPath
        $boot=Get-BootEvidence
        $LASTEXITCODE=0;$completionOutput=@(& (Join-Path $stage 'Cli/HostAgent.Cli.exe') observe-writer-installation)
        if($LASTEXITCODE -ne 0 -or $completionOutput.Count -ne 1){Fail 'beta_install_observation_invalid'}
        $completion=Convert-ClosedJsonObject $completionOutput[0]
        Assert-PendingRebootCompletion $pending $target $boot ([DateTimeOffset]::UtcNow) $completion
        Write-CommitWitness $completion $policyDirectory
        # The protected pending receipt remains as evidence; never rerun MSI to
        # manufacture a success and never overwrite an existing witness.
        @{installed=$true;restartRequired=$false;activationWitnessed=$true;credentialsActivated=$false;completedPending=$true}|ConvertTo-Json -Compress
        exit 0
    }
    if(Test-Path -LiteralPath $pendingPath){Fail 'beta_install_pending_reboot_exists'}
    $priorOperation=$null
    if((Test-Path -LiteralPath $policyDirectory) -or (Test-Path -LiteralPath $helperPolicyDirectory)){
        $LASTEXITCODE=0;$priorOutput=@(& (Join-Path $stage 'Cli/HostAgent.Cli.exe') observe-writer-upgrade $receipt.version)
        if($LASTEXITCODE -ne 0 -or $priorOutput.Count -ne 1){Fail 'beta_install_upgrade_source_not_approved'}
        $prior=Convert-ClosedJsonObject $priorOutput[0]
        $route=Assert-UpgradePreflight $prior $target
        if($route -ceq 'preaudit-baseline'){
            if([string]::IsNullOrWhiteSpace($PreAuditBaselinePackagePath)){Fail 'beta_install_upgrade_source_not_approved'}
            $null=Assert-PreAuditObservation $prior
            Write-PreAuditBaselineWitness $prior $policyDirectory $PreAuditBaselinePackagePath
        }elseif(-not [string]::IsNullOrWhiteSpace($PreAuditBaselinePackagePath)){Fail 'beta_install_upgrade_source_not_approved'}
        $priorOperation=Convert-CanonicalOperation $prior.installOperationId
    }else{
        if(-not [string]::IsNullOrWhiteSpace($PreAuditBaselinePackagePath)){Fail 'beta_install_preaudit_baseline_unverified'}
        $LASTEXITCODE=0;$freshOutput=@(& (Join-Path $stage 'Cli/HostAgent.Cli.exe') observe-fresh-installation)
        if($LASTEXITCODE -ne 0 -or $freshOutput.Count -ne 1){Fail 'beta_install_fresh_unverified'}
        $fresh=Convert-ClosedJsonObject $freshOutput[0]
        if($fresh.Keys.Count -ne 1 -or $fresh.status -cne 'fresh_install_observed'){Fail 'beta_install_fresh_unverified'}
    }

    $msi=Join-Path $stage 'HostAgent.msi';$msiLock=[IO.File]::Open($msi,'Open','Read','Read')
    if((Get-StreamHash $msiLock) -cne $receipt.msiSha256.ToUpperInvariant()){Fail 'beta_install_integrity_failed'}
    # Ordinary administrator/Windows Installer flow only; no policy bypass or silent elevation.
    $boot=Get-BootEvidence
    $startedAt=[DateTimeOffset]::UtcNow
    $process=Start-Process -FilePath (Join-Path ([Environment]::GetFolderPath('System')) 'msiexec.exe') -ArgumentList @('/i',('"'+$msi+'"'),'HOSTAGENT_INSTALL_ACK=YES','/norestart') -Wait -PassThru
    $exitedAt=[DateTimeOffset]::UtcNow
    if($process.ExitCode -eq 3010){
        $pending=New-PendingRebootRecord $target $priorOperation $boot $startedAt $exitedAt
        Write-PendingReboot $pendingPath $pending
        @{installed=$true;restartRequired=$true;activationWitnessed=$false;credentialsActivated=$false;completePendingRequired=$true}|ConvertTo-Json -Compress
        exit 3010
    }
    if($process.ExitCode -ne 0){Fail 'beta_install_msi_failed'}
    $LASTEXITCODE=0;$observationOutput=@(& (Join-Path $stage 'Cli/HostAgent.Cli.exe') observe-writer-installation)
    if($LASTEXITCODE -ne 0 -or $observationOutput.Count -ne 1){Fail 'beta_install_observation_invalid'}
    $observation=Convert-ClosedJsonObject $observationOutput[0]
    Assert-CurrentInstallObservation $observation $target $priorOperation $startedAt $exitedAt
    Write-CommitWitness $observation (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'HostAgent')
    # This proves only the protected installer witness, not credential activation.
    @{installed=$true;restartRequired=$false;activationWitnessed=$true;credentialsActivated=$false}|ConvertTo-Json -Compress
}catch{
    $code=[string]$_.Exception.Message;if($code -cnotmatch '^beta_install_[a-z_]+$'){$code='beta_install_failed'}
    [Console]::Error.WriteLine($code);exit 1
}finally{
    foreach($lock in @($msiLock,$manifestLock,$archiveLock,$receiptLock)){if($null -ne $lock){$lock.Dispose()}}
    if($null -ne $stage -and $null -ne $stageRoot){
        $resolved=[IO.Path]::GetFullPath($stage)
        if([IO.Path]::GetDirectoryName($resolved) -eq [IO.Path]::GetFullPath($stageRoot) -and [IO.Path]::GetFileName($resolved) -cmatch '^[a-f0-9]{32}$'){
            try{Assert-PlainPath $resolved;Remove-Item -LiteralPath $resolved -Recurse -Force -ErrorAction SilentlyContinue}catch{}
        }
    }
    if($null -ne $installLock){$installLock.Dispose()}

}
