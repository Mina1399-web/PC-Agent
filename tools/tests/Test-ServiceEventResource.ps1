#requires -Version 7.0
param([string]$SdkAppHostFixturePath)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$scriptPath=Join-Path $repo 'tools/installer/Set-ServiceEventMessages.ps1'
$tokens=$null;$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile($scriptPath,[ref]$tokens,[ref]$errors)
if($errors.Count){throw 'event_resource_script_parse_failed'}
$tableFunction=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'New-MessageTable'},$false)
if(-not $tableFunction){throw 'event_resource_table_function_missing'}
. ([scriptblock]::Create($tableFunction.Extent.Text))
$idsAssignment=$ast.Find({param($node) $node -is [Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -ceq '[uint32[]]$ids'},$false)
if(-not $idsAssignment){throw 'event_resource_ids_missing'}
. ([scriptblock]::Create($idsAssignment.Extent.Text))
$warningSource=[IO.File]::ReadAllText((Join-Path $repo 'src/HostAgent.Service/ServiceWarningEvents.cs'))
$expected=@(0)+@([regex]::Matches($warningSource,'EventId \w+ = new\((\d+),') | ForEach-Object {[uint32]$_.Groups[1].Value})
if(($ids -join ',') -cne (($expected | Sort-Object -Unique) -join ',')){throw 'event_resource_ids_differ_from_emitters'}
[byte[]]$table=New-MessageTable $ids
if([BitConverter]::ToUInt32($table,0) -ne $ids.Count -or $table.Length -ne (4+24*$ids.Count)){throw 'event_resource_table_length'}
for($i=0;$i -lt $ids.Count;$i++){
    $block=4+12*$i
    $offset=[BitConverter]::ToUInt32($table,$block+8)
    if([BitConverter]::ToUInt32($table,$block) -ne $ids[$i] -or [BitConverter]::ToUInt32($table,$block+4) -ne $ids[$i] -or $offset -ne (4+12*$ids.Count+12*$i)){throw 'event_resource_block_mismatch'}
    if([BitConverter]::ToUInt16($table,$offset) -ne 12 -or [BitConverter]::ToUInt16($table,$offset+2) -ne 1 -or [Text.Encoding]::Unicode.GetString($table,$offset+4,6) -cne "%1`0" -or [BitConverter]::ToUInt16($table,$offset+10) -ne 0){throw 'event_resource_entry_mismatch'}
}
foreach($builder in @('Build-Release.ps1','Build-Review.ps1','Build-UnsignedBetaOffline.ps1')){
    $text=[IO.File]::ReadAllText((Join-Path $repo ('tools/'+$builder)))
    $publish=$text.IndexOf('dotnet publish',[StringComparison]::Ordinal)
    $resource=$text.IndexOf('installer/Set-ServiceEventMessages.ps1',[StringComparison]::Ordinal)
    if($publish -lt 0 -or $resource -le $publish){throw 'event_resource_build_order'}
}
$nativeStatus='verified during package build; not run by this pure test'
if($SdkAppHostFixturePath){
    $peFunction=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Read-NonResourcePe'},$false)
    . ([scriptblock]::Create($peFunction.Extent.Text))
    $nativeSource=[regex]::Match([IO.File]::ReadAllText($scriptPath),'(?s)Add-Type -TypeDefinition @"\r?\n(.*?)\r?\n"@')
    if(-not ('HostAgentBuild.EventResources' -as [type])){Add-Type -TypeDefinition $nativeSource.Groups[1].Value}
    # This optional test never executes or writes the SDK apphost. Work on one
    # disposable copy of the explicitly provided fixture, verify, then remove it.
    $fixture=[IO.Path]::GetFullPath($SdkAppHostFixturePath)
    $temp=Join-Path $repo ('event-resource-fixture-'+[guid]::NewGuid().ToString('N')+'.exe')
    try{
        [IO.File]::Copy($fixture,$temp,$false)
        $before=Read-NonResourcePe $temp
        [HostAgentBuild.EventResources]::Write($temp,$table)
        $after=Read-NonResourcePe $temp
        foreach($property in @('Entry','ImageBase','Subsystem','Characteristics','DllCharacteristics','Sections','Directories')){
            if($after.$property -cne $before.$property){throw 'event_resource_native_fixture_pe_changed'}
        }
        [HostAgentBuild.EventResources]::Verify($temp,$ids)
        $nativeStatus='SDK fixture data-only; all IDs and both languages passed'
    }finally{if([IO.File]::Exists($temp)){[IO.File]::Delete($temp)}}
}
@{passed=$true;eventIds=$ids.Count;tableBytes=$table.Length;nativeFormatting=$nativeStatus} | ConvertTo-Json -Compress
