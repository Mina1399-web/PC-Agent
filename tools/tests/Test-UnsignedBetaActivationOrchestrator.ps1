# Source/pure validation only: never dot-source the orchestrator main or run MSI.
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
$path=Join-Path $PSScriptRoot '../Install-UnsignedBeta.ps1'
$tokens=$null;$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile((Resolve-Path $path),[ref]$tokens,[ref]$errors)
if($errors.Count){throw 'orchestrator_ast_invalid'}
foreach($name in 'Fail','Get-StreamHash','Read-PinnedJson','Assert-PublicBetaReceipt','Assert-StageRelativePath','Assert-PreAuditObservation','Assert-UpgradePreflight','New-PreAuditBaselineRecord','Assert-PreAuditBaselineRecord','Convert-ClosedJsonObject','Convert-CanonicalUtc','Convert-CanonicalOperation','Assert-BootEvidence','New-PendingRebootRecord','Assert-CurrentInstallObservation','Assert-PendingRebootCompletion','Assert-InternalBetaReceipt','Assert-InternalBetaPath','Assert-InternalBetaManifestReceipt'){
    $definition=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name},$true))
    if($definition.Count -ne 1){throw 'orchestrator_function_missing'}
    . ([scriptblock]::Create($definition[0].Extent.Text))
}
$passed=0
function Pass([string]$Name){$script:passed++;"PASS $Name"}
function ExpectFailure([scriptblock]$Test,[string]$Code){
    try{& $Test;throw 'missing_failure'}catch{if($_.Exception.Message -cne $Code){throw}}
}
$receipt=[ordered]@{format=1;status='UNSIGNED_BETA_ARTIFACT_CANDIDATE';channel='unsigned-beta';signed=$false;prerelease=$true;version='1.2.27';sourceRef='refs/heads/main';sourceCommit=('a'*40);sourceTree=('b'*40);repository='Mina1399-web/PC-Agent';workflow='HostAgent unsigned beta package';workflowRunId='123';workflowRunAttempt='1';manifestSha256=('C'*64);msiSha256=('D'*64);zipSha256=('E'*64);installerExecuted=$false}
Assert-PublicBetaReceipt $receipt;Pass 'Exact public beta receipt accepted'
foreach($case in @(@{key='channel';value='internal-unsigned-prebeta'},@{key='signed';value=$true},@{key='version';value='1.2.19'},@{key='sourceRef';value='refs/heads/dev'},@{key='installerExecuted';value=$true},@{key='workflow';value='DEV'},@{key='repository';value='other/repo'})){
    $bad=@{};foreach($key in $receipt.Keys){$bad[$key]=$receipt[$key]};$bad[$case.key]=$case.value
    ExpectFailure {Assert-PublicBetaReceipt $bad} 'beta_install_receipt_invalid';Pass ('Refuse '+$case.key)
}
$extra=@{};foreach($key in $receipt.Keys){$extra[$key]=$receipt[$key]};$extra['claim']='msi-success';ExpectFailure {Assert-PublicBetaReceipt $extra} 'beta_install_receipt_invalid';Pass 'Reject extra claim'
$bytes=[Text.Encoding]::UTF8.GetBytes('{"format":1}');$hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes));$stream=[IO.MemoryStream]::new($bytes)
try{$read=Read-PinnedJson $stream $hash 4096;if($read.format -ne 1){throw 'bad_json'};Pass 'Pinned bytes parsed';ExpectFailure {Read-PinnedJson $stream ('F'*64) 4096} 'beta_install_integrity_failed';Pass 'Pinned digest mismatch refused'}finally{$stream.Dispose()}
$duplicate=[Text.Encoding]::UTF8.GetBytes('{"format":1,"format":2}');$hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($duplicate));$stream=[IO.MemoryStream]::new($duplicate)
try{ExpectFailure {Read-PinnedJson $stream $hash 4096} 'beta_install_duplicate_property';Pass 'Duplicate JSON refused'}finally{$stream.Dispose()}
Assert-StageRelativePath 'Cli/HostAgent.Cli.exe';Pass 'Safe stage path'
foreach($bad in @('../outside','Cli/CON.txt','Cli/prn','Cli/Folder.','C:/root','manifest.json','Cli/a:b')){ExpectFailure {Assert-StageRelativePath $bad} 'beta_install_manifest_invalid';Pass ('Refuse path '+$bad)}
$prior=[ordered]@{status='registered_writer_observed';productCode='b24c3ad4-e6b5-488a-8322-ebb9a6699652';productVersion='1.2.21';
    serviceSha256='07654A8748FD76660FCA9321E4862D900F6CFAA0E5D532ECB7C2960277D4268C';helperSha256='F7FA932A2338FAE1A6576A360E955E88CCC8765E16F096F0C118D6761C22360B';
    installOperationId='01234567-89ab-cdef-0123-456789abcdef'}
$now=[DateTimeOffset]::Parse('2026-12-31T20:00:00+00:00')
$baseline=New-PreAuditBaselineRecord $prior $now
Assert-PreAuditBaselineRecord $baseline $baseline $now;Pass 'Exact prior pre-audit evidence shape'
foreach($field in 'productVersion','productCode','serviceSha256','helperSha256','installOperationId'){
    $bad=@{};foreach($key in $prior.Keys){$bad[$key]=$prior[$key]};$bad[$field]='invalid'
    ExpectFailure {New-PreAuditBaselineRecord $bad $now} 'beta_install_preaudit_baseline_unverified';Pass ('Refuse prior '+$field)
}
foreach($field in 'msiSha256','manifestSha256','sourceCommit','sourceTree','observedAtUtc'){
    $bad=@{};foreach($key in $baseline.Keys){$bad[$key]=$baseline[$key]};$bad[$field]='invalid'
    ExpectFailure {Assert-PreAuditBaselineRecord $bad $baseline $now} 'beta_install_preaudit_baseline_unverified';Pass ('Refuse baseline '+$field)
}
ExpectFailure {Assert-PreAuditBaselineRecord $baseline $baseline $now.AddSeconds(-1)} 'beta_install_preaudit_baseline_unverified';Pass 'Refuse future baseline'

$target=[ordered]@{productCode='11111111-2222-3333-4444-555555555555';productVersion='1.2.27';serviceSha256=('A'*64);helperSha256=('B'*64);
    receiptSha256=('C'*64);msiSha256=('D'*64);manifestSha256=('E'*64);zipSha256=('F'*64);sourceCommit=('a'*40);sourceTree=('b'*40)}
$boot=[ordered]@{bootRecordId='100';bootAtUtc='2026-12-31T18:00:00.0000000+00:00';bootEventAtUtc='2026-12-31T18:00:02.0000000+00:00'}
$next=[ordered]@{bootRecordId='150';bootAtUtc='2026-12-31T21:00:00.0000000+00:00';bootEventAtUtc='2026-12-31T21:00:02.0000000+00:00'}
$startAt=[DateTimeOffset]::Parse('2026-12-31T19:00:00+00:00');$exitAt=$startAt.AddMinutes(2);$completeAt=[DateTimeOffset]::Parse('2026-12-31T21:05:00+00:00')
$priorId='01234567-89ab-cdef-0123-456789abcdef'
$record=New-PendingRebootRecord $target $priorId $boot $startAt $exitAt
$observed=[ordered]@{status='registered_writer_observed';productCode=$target.productCode;productVersion=$target.productVersion;serviceSha256=$target.serviceSha256;helperSha256=$target.helperSha256;
    installOperationId='99999999-2222-3333-4444-555555555555';installPurpose='Upgrade';installerPreflightAtUtc=$startAt.AddSeconds(5).ToString('O');priorOperationId=$priorId}
Assert-PendingRebootCompletion $record $target $next $completeAt $observed;Pass 'Exact target, later boot, prior and preflight accept completion'
$roundtrip=Convert-ClosedJsonObject ($record|ConvertTo-Json -Compress)
Assert-PendingRebootCompletion $roundtrip $target $next $completeAt $observed;Pass 'Closed JSON roundtrip preserves exact UTC'
ExpectFailure {Assert-PendingRebootCompletion $record $target $boot $completeAt $observed} 'beta_install_reboot_evidence_invalid';Pass 'Refuse same boot'
$oldRecord=Convert-ClosedJsonObject ($next|ConvertTo-Json -Compress);$oldRecord.bootRecordId='100'
ExpectFailure {Assert-PendingRebootCompletion $record $target $oldRecord $completeAt $observed} 'beta_install_reboot_evidence_invalid';Pass 'Refuse repeated boot event ID'
foreach($field in 'productVersion','productCode','receiptSha256','manifestSha256','msiSha256','zipSha256','sourceCommit','sourceTree','exitCode','purpose','startedAtUtc','exitedAtUtc','installPurpose'){
    $bad=Convert-ClosedJsonObject ($record|ConvertTo-Json -Compress);$bad[$field]='invalid'
    ExpectFailure {Assert-PendingRebootCompletion $bad $target $next $completeAt $observed} 'beta_install_reboot_evidence_invalid';Pass ('Refuse pending '+$field)
}
foreach($field in 'productCode','productVersion','serviceSha256','helperSha256','installPurpose','priorOperationId','installerPreflightAtUtc','installOperationId'){
    $bad=Convert-ClosedJsonObject ($observed|ConvertTo-Json -Compress);$bad[$field]=switch($field){'installerPreflightAtUtc'{$exitAt.AddSeconds(1).ToString('O')};'installOperationId'{$priorId};default{'invalid'}}
    ExpectFailure {Assert-PendingRebootCompletion $record $target $next $completeAt $bad} 'beta_install_observation_invalid';Pass ('Refuse observed '+$field)
}
$fresh=New-PendingRebootRecord $target $null $boot $startAt $exitAt
$freshObserved=Convert-ClosedJsonObject ($observed|ConvertTo-Json -Compress);$freshObserved.installPurpose='FreshInstall';$freshObserved.priorOperationId=$null
Assert-PendingRebootCompletion $fresh $target $next $completeAt $freshObserved;Pass 'Fresh completion has no prior op'

$internal=[ordered]@{format=3;status='INTERNAL_UNSIGNED_PREBETA_CANDIDATE';channel='internal-unsigned-prebeta';distribution='local-only';buildMode='internal-local-offline';
    signed=$false;prerelease=$true;version='1.2.26';sourceCommit=('a'*40);sourceTree=('b'*40);sdkVersion='10.0.401';wixRuntime=@{framework='synthetic'};
    dependencyInventorySha256=('A'*64);nugetHashProvider=@{kind='synthetic'};nugetAllowlistSha256=('B'*64);nugetSourcePackageCount=10;nugetRestoredPackageCount=9;
    productCode='{11111111-2222-3333-4444-555555555555}';upgradeCode='{E839C131-FD8D-45AA-927E-A2364BD39AE2}';productVersion='1.2.26';toolPins=@{test='synthetic'};
    manifestSha256=('C'*64);msiSha256=('D'*64);zipSha256=('E'*64);installerExecuted=$false;uploaded=$false;released=$false;signedArtifact=$false}
Assert-InternalBetaReceipt $internal;Pass 'Exact internal 1.2.26 private receipt'
ExpectFailure {Assert-PublicBetaReceipt $internal} 'beta_install_receipt_invalid';Pass 'Refuse internal receipt in public mode'
ExpectFailure {Assert-InternalBetaReceipt $receipt} 'beta_install_internal_receipt_invalid';Pass 'Refuse public receipt in internal mode'
foreach($field in 'version','productVersion','productCode','upgradeCode','distribution','channel','buildMode','sourceCommit','sourceTree','manifestSha256','msiSha256','zipSha256','installerExecuted','uploaded','released','signedArtifact'){
    $bad=@{};foreach($key in $internal.Keys){$bad[$key]=$internal[$key]};$bad[$field]='invalid'
    ExpectFailure {Assert-InternalBetaReceipt $bad} 'beta_install_internal_receipt_invalid';Pass ('Refuse internal '+$field)
}
$badPublic=@{};foreach($key in $receipt.Keys){$badPublic[$key]=$receipt[$key]};$badPublic.version='1.2.26'
ExpectFailure {Assert-PublicBetaReceipt $badPublic} 'beta_install_receipt_invalid';Pass 'Refuse private-version public receipt'
$badPrivate=@{};foreach($key in $internal.Keys){$badPrivate[$key]=$internal[$key]};$badPrivate.version='1.2.27';$badPrivate.productVersion='1.2.27'
ExpectFailure {Assert-InternalBetaReceipt $badPrivate} 'beta_install_internal_receipt_invalid';Pass 'Refuse public-version local receipt'
$badPrivate.version='1.2.22';$badPrivate.productVersion='1.2.23'
ExpectFailure {Assert-InternalBetaReceipt $badPrivate} 'beta_install_internal_receipt_invalid';Pass 'Refuse mismatched local version evidence'
$internalManifest=[ordered]@{}
foreach($key in 'format','channel','distribution','buildMode','signed','prerelease','version','sourceCommit','sourceTree','sdkVersion','dependencyInventorySha256','nugetAllowlistSha256','nugetSourcePackageCount','nugetRestoredPackageCount','nugetHashProvider','toolPins'){$internalManifest[$key]=$internal[$key]}
Assert-InternalBetaManifestReceipt $internalManifest $internal;Pass 'Exact private manifest identity'
$badManifest=@{};foreach($key in $internalManifest.Keys){$badManifest[$key]=$internalManifest[$key]};$badManifest.sourceCommit='different'
ExpectFailure {Assert-InternalBetaManifestReceipt $badManifest $internal} 'beta_install_provenance_mismatch';Pass 'Refuse changed private manifest provenance'
$private=Join-Path ([IO.Path]::GetTempPath()) 'HostAgent.InternalPrebeta-synthetic'
$local=Join-Path $private 'candidate'
Assert-InternalBetaPath $local ($local+'.zip') ($local+'-receipt.json') $private;Pass 'Private root and adjacent exact receipt/archive'
ExpectFailure {Assert-InternalBetaPath ($private+'-outside') ($private+'-outside.zip') ($private+'-outside-receipt.json') $private} 'beta_install_internal_path_invalid';Pass 'Refuse outside private root'
ExpectFailure {Assert-InternalBetaPath $local ($local+'-other.zip') ($local+'-receipt.json') $private} 'beta_install_internal_path_invalid';Pass 'Refuse different archive'

$source=Get-Content -LiteralPath $path -Raw
$start=$source.IndexOf('$process=Start-Process',[StringComparison]::Ordinal)
$reboot=$source.IndexOf('$process.ExitCode -eq 3010',[StringComparison]::Ordinal)
$success=$source.IndexOf('$process.ExitCode -ne 0',[StringComparison]::Ordinal)
$observe=$source.IndexOf('$observationOutput=@(',[StringComparison]::Ordinal)
$write=$source.IndexOf('Write-CommitWitness $observation',[StringComparison]::Ordinal)
if(-not ($start -ge 0 -and $start -lt $reboot -and $reboot -lt $success -and $success -lt $observe -and $observe -lt $write)){throw 'witness_order_invalid'}
Pass 'Actual process exit checked before observer and witness; reboot path separate'
if(-not ($source.IndexOf('Write-PreAuditBaselineWitness $prior',[StringComparison]::Ordinal) -lt $start)){throw 'baseline_order_invalid'}
Pass 'Prior package witness precedes MSI start'
if(-not ($source.IndexOf('Write-PendingReboot $pendingPath',[StringComparison]::Ordinal) -gt $reboot -and $source.IndexOf('Write-CommitWitness $completion',[StringComparison]::Ordinal) -lt $start -and $source.IndexOf('Assert-PendingRebootCompletion $pending',[StringComparison]::Ordinal) -lt $source.IndexOf('Write-CommitWitness $completion',[StringComparison]::Ordinal))){throw 'pending_order_invalid'}
Pass 'Pending 3010 record after exit and completion before any MSI launch'
$acquire=$source.IndexOf('$installLock=Enter-InstallSerialization $stageRoot',[StringComparison]::Ordinal)
$release=$source.IndexOf('if($null -ne $installLock){$installLock.Dispose()}',[StringComparison]::Ordinal)
if($acquire -lt 0 -or $acquire -gt $source.IndexOf('if($CompletePending){',[StringComparison]::Ordinal) -or $acquire -gt $start -or $release -lt $write -or $source -notmatch 'activation-install\.serial' -or -not $source.Contains('[IO.File]::Open($path,''Open'',''ReadWrite'',''None'')',[StringComparison]::Ordinal)){throw 'serialization_order_invalid'}
Pass 'Both installation and pending completion share a protected fixed lock held through witness and cleanup'
$freshCheck=$source.IndexOf('observe-fresh-installation',[StringComparison]::Ordinal)
if($freshCheck -lt 0 -or $freshCheck -gt $start -or $source.IndexOf("'fresh_install_observed'",[StringComparison]::Ordinal) -gt $start){throw 'fresh_preflight_order_invalid'}
Pass 'Fresh branch requires independent closed CLI absence result before any MSI launch'
$upgrade=[ordered]@{status='registered_writer_observed';activationRoute='activated-upgrade';productCode='11111111-2222-3333-4444-555555555555';productVersion='1.2.22';serviceSha256=('A'*64);helperSha256=('B'*64);installOperationId='11111111-2222-3333-4444-555555555556';installPurpose='Upgrade';installerPreflightAtUtc='2026-12-31T12:00:00.0000000+00:00';priorOperationId='11111111-2222-3333-4444-555555555557'}
$upgradeTarget=@{productCode='11111111-2222-3333-4444-555555555558';productVersion='1.2.23'}
if((Assert-UpgradePreflight $upgrade $upgradeTarget) -cne 'activated-upgrade'){throw 'upgrade_route_invalid'};Pass 'Activated upgrade requires exact observed newer version'
$upgrade.activationRoute='preaudit-baseline';ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse preaudit route for already activated version'
$upgrade.activationRoute='activated-upgrade';$upgradeTarget.productVersion='1.2.22';ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse equal version'
$upgradeTarget.productVersion='1.2.24'
ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse skipping private successor'
$upgrade.productVersion='1.2.23'
if((Assert-UpgradePreflight $upgrade $upgradeTarget) -cne 'activated-upgrade'){throw 'successor_route_invalid'};Pass 'Exact activated private 1.2.23 to private 1.2.24 successor'
$upgradeTarget.productVersion='1.2.25'
ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse skipping 1.2.24'
$upgrade.productVersion='1.2.24'
if((Assert-UpgradePreflight $upgrade $upgradeTarget) -cne 'activated-upgrade'){throw 'successor_route_invalid'};Pass 'Exact activated private 1.2.24 to private 1.2.25 successor'
$upgradeTarget.productVersion='1.2.26'
ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse skipping 1.2.25'
$upgrade.productVersion='1.2.25'
if((Assert-UpgradePreflight $upgrade $upgradeTarget) -cne 'activated-upgrade'){throw 'successor_route_invalid'};Pass 'Exact activated private 1.2.25 to private 1.2.26 successor'
$upgradeTarget.productVersion='1.2.27'
ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse skipping 1.2.26'
$upgrade.productVersion='1.2.26'
if((Assert-UpgradePreflight $upgrade $upgradeTarget) -cne 'activated-upgrade'){throw 'successor_route_invalid'};Pass 'Exact activated private 1.2.26 to public 1.2.27 successor'
$upgradeTarget.productVersion='1.2.26'
ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse newest private same version'
$upgradeTarget.productVersion='1.2.24'
ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse newest private downgrade'
$upgradeTarget.productVersion='1.2.27';$upgrade.activationRoute='preaudit-baseline'
ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse unactivated newest private successor'
$upgrade.productVersion='1.2.24';$upgrade.activationRoute='activated-upgrade'
$upgradeTarget.productVersion='1.2.23'
ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse private downgrade'
$upgradeTarget.productVersion='1.2.24'
ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse private same version'
$upgradeTarget.productVersion='1.2.25'
$upgrade.activationRoute='preaudit-baseline'
ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse unactivated private successor'
$upgrade.productVersion='1.2.21';$upgradeTarget.productVersion='1.2.23'
ExpectFailure {Assert-UpgradePreflight $upgrade $upgradeTarget} 'beta_install_upgrade_source_not_approved';Pass 'Refuse preaudit version skip'
$upgradeTarget.productVersion='1.2.22'
if((Assert-UpgradePreflight $upgrade $upgradeTarget) -cne 'preaudit-baseline'){throw 'baseline_route_invalid'};Pass 'Preserve exact preaudit migration'
if($source.IndexOf('observe-writer-upgrade',[StringComparison]::Ordinal) -gt $start -or $source.IndexOf('Assert-UpgradePreflight $prior',[StringComparison]::Ordinal) -gt $start){throw 'upgrade_preflight_order_invalid'};Pass 'Upgrade preflight precedes MSI launch'
"$passed pure/source checks passed; no MSI or live receipt creation."
