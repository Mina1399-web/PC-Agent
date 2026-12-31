# Source/pure validation only: never dot-source the orchestrator main or run MSI.
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
$path=Join-Path $PSScriptRoot '../Install-UnsignedBeta.ps1'
$tokens=$null;$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile((Resolve-Path $path),[ref]$tokens,[ref]$errors)
if($errors.Count){throw 'orchestrator_ast_invalid'}
foreach($name in 'Fail','Get-StreamHash','Read-PinnedJson','Assert-PublicBetaReceipt','Assert-StageRelativePath','Assert-PreAuditObservation','New-PreAuditBaselineRecord','Assert-PreAuditBaselineRecord'){
    $definition=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name},$true))
    if($definition.Count -ne 1){throw 'orchestrator_function_missing'}
    . ([scriptblock]::Create($definition[0].Extent.Text))
}
$passed=0
function Pass([string]$Name){$script:passed++;"PASS $Name"}
function ExpectFailure([scriptblock]$Test,[string]$Code){
    try{& $Test;throw 'missing_failure'}catch{if($_.Exception.Message -cne $Code){throw}}
}
$receipt=[ordered]@{format=1;status='UNSIGNED_BETA_ARTIFACT_CANDIDATE';channel='unsigned-beta';signed=$false;prerelease=$true;version='1.2.20';sourceRef='refs/heads/main';sourceCommit=('a'*40);sourceTree=('b'*40);repository='Mina1399-web/PC-Agent';workflow='HostAgent unsigned beta package';workflowRunId='123';workflowRunAttempt='1';manifestSha256=('C'*64);msiSha256=('D'*64);zipSha256=('E'*64);installerExecuted=$false}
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
"$passed pure/source checks passed; no MSI or live receipt creation."
