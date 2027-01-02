$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if($PSVersionTable.PSVersion.Major -lt 7){throw 'installer_source_tests_require_pwsh7'}
$repository=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$null=& (Join-Path $PSScriptRoot 'Test-ServiceEventResource.ps1')
$generator=Join-Path $repository 'tools/installer/New-InstallerSource.ps1'
$legacyBuilder=Join-Path $repository 'tools/Build-Installer.ps1'
$fixtureParent=Join-Path ([IO.Path]::GetTempPath()) ('HostAgent-InstallerSource-'+[guid]::NewGuid().ToString('N'))
$fixture=Join-Path $fixtureParent 'package'
$action=Join-Path $fixtureParent 'Preflight.CA.dll'
$devGuid='24381333-0909-4444-a555-901922223333'
$passed=0

function Assert-Source([bool]$Condition,[string]$Code){if(-not $Condition){throw ('installer_source_assertion:'+ $Code)}}
function Get-Source([string]$Root,[string]$Version,[string]$Action,[string]$Channel,[string]$Guid=''){
    if(Test-Path -LiteralPath $generator -PathType Leaf){
        . $generator
        return New-HostAgentInstallerSource -PackageRoot $Root -Version $Version -EmbeddedActionPath $Action -Channel $Channel -DevMachineGuid $Guid
    }
    # Red-phase compatibility adapter: execute only the repository's existing
    # deterministic XML template against disposable files. Never execute the
    # builder's compilation, OS checks, signing, installer, or output steps.
    $legacy=[IO.File]::ReadAllText($legacyBuilder)
    $start=$legacy.IndexOf('function Escape([string]$value)')
    $end=$legacy.IndexOf("`$source=Join-Path `$work 'Product.wxs'")
    if($start -lt 0 -or $end -le $start){throw 'installer_source_legacy_adapter_unavailable'}
    $template=$legacy.Substring($start,$end-$start)
    return & {
        param($Template,$Root,$Version,$Action,$Channel,$Guid)
        $root=$Root;$embedded=$Action;$DevVm=$Channel -ceq 'DevVm'
        function Get-ItemProperty {param([string]$LiteralPath,[string]$Name) [pscustomobject]@{MachineGuid=$Guid}}
        . ([scriptblock]::Create($Template))
        return $xml
    } $template $Root $Version $Action $Channel $Guid
}
function Read-Source([string]$Channel,[string]$Version='1.2.8'){
    [xml]$xml=Get-Source $fixture $Version $action $Channel $devGuid
    $ns=[Xml.XmlNamespaceManager]::new($xml.NameTable)
    $ns.AddNamespace('w','http://wixtoolset.org/schemas/v4/wxs')
    return @{Xml=$xml;Ns=$ns;Channel=$Channel;Version=$Version;Conditions=@($xml.SelectNodes('//w:Launch',$ns)|ForEach-Object {$_.GetAttribute('Condition')})}
}
function Assert-Common($Source){
    $xml=$Source.Xml;$ns=$Source.Ns
    $services=@($xml.SelectNodes('//w:ServiceInstall',$ns))
    Assert-Source ($services.Count -eq 2) 'two_product_services'
    Assert-Source (@($services|Where-Object {$_.GetAttribute('Name') -ceq 'HostAgent' -and $_.Account -ceq 'NT SERVICE\HostAgent'}).Count -eq 1) 'monitor_identity'
    Assert-Source (@($services|Where-Object {$_.GetAttribute('Name') -ceq 'HostAgent.Helper' -and $_.Account -ceq 'LocalSystem'}).Count -eq 1) 'helper_identity'
    $serviceInstall=$xml.SelectSingleNode('//w:ServiceInstall[@Name="HostAgent"]',$ns)
    Assert-Source (@($serviceInstall.SelectNodes('./w:ServiceDependency[@Id="HostAgent.Helper"]',$ns)).Count -eq 1 -and
        @($xml.SelectNodes('//w:ServiceInstall[@Name="HostAgent.Helper"]/w:ServiceDependency',$ns)).Count -eq 0) 'service_starts_after_helper_dependency'
    foreach($service in $services){
        Assert-Source ($service.Start -ceq 'auto' -and $service.Type -ceq 'ownProcess' -and $service.ErrorControl -ceq 'normal') 'service_lifecycle'
    }
    $package=$xml.SelectSingleNode('/w:Wix/w:Package',$ns)
    $expectedPackageName=if($Source.Channel -ceq 'UnsignedBeta'){
        if($Source.Version -ceq '1.2.8'){'Host Agent V1 1.2.8 Beta (Unsigned)'}elseif($Source.Version -ceq '1.2.20'){'Host Agent V1 1.2.20 Beta (Unsigned)'}elseif($Source.Version -ceq '1.2.21'){'Host Agent V1 1.2.21 Beta (Unsigned)'}elseif($Source.Version -ceq '1.2.22'){'Host Agent V1 1.2.22 Beta (Unsigned)'}elseif($Source.Version -ceq '1.2.23'){'Host Agent V1 1.2.23 Beta (Unsigned)'}elseif($Source.Version -ceq '1.2.24'){'Host Agent V1 1.2.24 Beta (Unsigned)'}elseif($Source.Version -ceq '1.2.25'){'Host Agent V1 1.2.25 Beta (Unsigned)'}elseif($Source.Version -ceq '1.2.26'){'Host Agent V1 1.2.26 Beta (Unsigned)'}elseif($Source.Version -ceq '1.2.27'){'Host Agent V1 1.2.27 Beta (Unsigned)'}else{throw 'installer_source_test_unexpected_beta_version'}
    }else{'Host Agent V1'}
    Assert-Source ($package.Scope -ceq 'perMachine' -and $package.Version -ceq $Source.Version -and $package.GetAttribute('Name') -ceq $expectedPackageName -and $package.UpgradeCode -ceq 'E839C131-FD8D-45AA-927E-A2364BD39AE2') 'package_identity'
    $initialModeProperty=@($xml.SelectNodes('//w:Property[@Id="HOSTAGENT_INITIAL_MODE"]',$ns))
    Assert-Source ($initialModeProperty.Count -eq 1 -and $initialModeProperty[0].Value -ceq 'Shadow' -and $initialModeProperty[0].Secure -ceq 'yes') 'initial_mode_secure_shadow_default'
    foreach($propertyName in @('BOOTSTRAP_PRODUCT_CODE','BOOTSTRAP_OPERATION_ID','BOOTSTRAP_INITIAL_MODE')){
        $property=$xml.SelectSingleNode(('//w:Property[@Id="'+$propertyName+'"]'),$ns)
        Assert-Source ($property -and $property.Secure -ceq 'yes') ('prepared_property_secure_'+$propertyName)
    }
    Assert-Source ('REMOVE~="ALL" OR HOSTAGENT_INITIAL_MODE="Shadow" OR HOSTAGENT_INITIAL_MODE="Confirmation"' -cin $Source.Conditions) 'initial_mode_closed_value_condition'
    $modeDialog=$xml.SelectSingleNode('//w:Dialog[@Id="InitialOperatingModeDialog"]',$ns)
    $modeControl=$modeDialog.SelectSingleNode('./w:Control[@Id="ModeChoice"]',$ns)
    $modeRadios=@($modeDialog.SelectNodes('.//w:RadioButton',$ns)|ForEach-Object {$_.Value})
    $confirmationChoice=$modeDialog.SelectSingleNode('.//w:RadioButton[@Value="Confirmation"]',$ns)
    $modeShow=$xml.SelectSingleNode('//w:InstallUISequence/w:Show[@Dialog="InitialOperatingModeDialog"]',$ns)
    Assert-Source ($modeControl -and $modeControl.Type -ceq 'RadioButtonGroup' -and $modeControl.Property -ceq 'HOSTAGENT_INITIAL_MODE' -and
        $modeRadios.Count -eq 2 -and 'Shadow' -cin $modeRadios -and 'Confirmation' -cin $modeRadios -and
        $confirmationChoice.Text.Contains('pre-approves none',[StringComparison]::Ordinal) -and
        $modeShow -and $modeShow.Condition -ceq 'NOT Installed AND NOT WIX_UPGRADE_DETECTED AND NOT REMOVE~="ALL" AND UILevel > 3') 'fresh_interactive_closed_mode_choice'
    $autostart=@($xml.SelectNodes('//w:RegistryValue[@Root="HKCU" and @Key="Software\Microsoft\Windows\CurrentVersion\Run" and @Name="Host Agent"]',$ns))
    $desktopExe=@($xml.SelectNodes('//w:DirectoryRef[@Id="DirDesktop"]/w:Component/w:File',$ns)|Where-Object {$_.Source -ceq (Join-Path $fixture 'Desktop/HostAgent.Desktop.exe')})
    Assert-Source ($autostart.Count -eq 1 -and $desktopExe.Count -eq 1 -and $autostart[0].Type -ceq 'string' -and $autostart[0].KeyPath -ceq 'yes' -and $autostart[0].Value -ceq '"[DirDesktop]HostAgent.Desktop.exe"') 'current_user_startup_registration'
    Assert-Source ($autostart[0].ParentNode.Id -ceq 'DesktopAutostart' -and $autostart[0].ParentNode.ParentNode.Id -ceq 'DirDesktop' -and $desktopExe[0].ParentNode.Id -cne 'DesktopAutostart' -and
        @($xml.SelectNodes('//w:StandardDirectory[@Id="ProgramFiles64Folder"]/w:Directory[@Id="ProductDirectory" and @Name="HostAgent"]/w:Directory[@Id="DirDesktop" and @Name="Desktop"]',$ns)).Count -eq 1) 'autostart_directory_binding'
    $eventRows=@($xml.SelectNodes('//w:RegistryValue[@Name="EventMessageFile"]',$ns))
    Assert-Source ($eventRows.Count -eq 2) 'native_event_message_count'
    foreach($project in @('Service','Helper')){
        $row=@($eventRows|Where-Object {$_.Key -ceq ('SYSTEM\CurrentControlSet\Services\EventLog\Application\HostAgent.'+$project)})
        Assert-Source ($row.Count -eq 1) ('native_event_message_count_'+$project)
        $expected=if($project -ceq 'Service'){'[#'+$row[0].ParentNode.SelectSingleNode('./w:File',$ns).Id+']'}else{'[System64Folder]mscoree.dll'}
        Assert-Source ($row[0].Root -ceq 'HKLM' -and $row[0].Type -ceq 'expandable' -and $row[0].Value -ceq $expected -and $row[0].ParentNode.ParentNode.Id -ceq ('Dir'+$project)) ('native_event_message_'+$project)
        if($project -ceq 'Service'){
            Assert-Source ($row[0].ParentNode.SelectSingleNode('./w:File',$ns).Source -ceq (Join-Path $fixture 'Service/HostAgent.Service.exe')) 'native_service_event_message_file_component'
        }
    }
    $ui=$xml.SelectSingleNode('//w:UI',$ns)
    Assert-Source (@($xml.SelectNodes('/w:Wix/w:Package/w:EnsureTable[@Id="ListBox"]',$ns)).Count -eq 1 -and @($ui.SelectNodes('.//w:ListItem',$ns)).Count -eq 0) 'engine_owned_file_in_use_list'
    Assert-Source (@($ui.SelectNodes('./w:Property[@Id="ErrorDialog" and @Value="HostAgentErrorDlg"]',$ns)).Count -eq 1 -and
        @($ui.SelectNodes('./w:Property[@Id="DefaultUIFont" and @Value="HostAgentFont"]',$ns)).Count -eq 1 -and
        @($ui.SelectNodes('./w:TextStyle[@Id="HostAgentFont" and @FaceName="Tahoma" and @Size="8"]',$ns)).Count -eq 1) 'native_error_dialog_and_font'
    $errorDialog=$ui.SelectSingleNode('./w:Dialog[@Id="HostAgentErrorDlg" and @ErrorDialog="yes"]',$ns)
    Assert-Source ($null -ne $errorDialog -and $errorDialog.SelectSingleNode('./w:Control[1]',$ns).Id -ceq 'ErrorText' -and
        @($errorDialog.SelectNodes('./w:Control[@Id="ErrorText" and @Type="Text" and @TabSkip="no" and @NoPrefix="yes"]',$ns)).Count -eq 1) 'native_error_text_first'
    Assert-Source (@($ui.SelectNodes('./w:Dialog[@Id="FilesInUse"]/w:Control[@Id="List" and @Type="ListBox" and @Property="FileInUseProcess"]',$ns)).Count -eq 1 -and
        @($ui.SelectNodes('./w:Dialog[@Id="FilesInUse"]/w:Control[@Id="Retry" and @Default="yes"]',$ns)).Count -eq 1 -and
        @($ui.SelectNodes('./w:Dialog[@Id="FilesInUse"]/w:Control[@Id="Cancel" and @Cancel="yes"]',$ns)).Count -eq 1) 'files_in_use_native_retry_cancel'
    $buttons=@(
        @('FilesInUse','Retry','Retry'),@('FilesInUse','Ignore','Ignore'),@('FilesInUse','Cancel','Exit'),
        @('ExitDialog','Finish','Return'),@('UserExit','Finish','Exit'),@('FatalError','Finish','Exit'),
        @('InitialOperatingModeDialog','Continue','Return'),@('InitialOperatingModeDialog','Cancel','Exit'),
        @('HostAgentErrorDlg','A','ErrorAbort'),@('HostAgentErrorDlg','C','ErrorCancel'),@('HostAgentErrorDlg','I','ErrorIgnore'),
        @('HostAgentErrorDlg','N','ErrorNo'),@('HostAgentErrorDlg','O','ErrorOk'),@('HostAgentErrorDlg','R','ErrorRetry'),@('HostAgentErrorDlg','Y','ErrorYes')
    )
    Assert-Source (@($ui.SelectNodes('.//w:Publish',$ns)).Count -eq $buttons.Count) 'no_additional_ui_events'
    foreach($button in $buttons){
        $node=$ui.SelectSingleNode(('./w:Dialog[@Id="'+$button[0]+'"]/w:Control[@Id="'+$button[1]+'" and @Type="PushButton"]/w:Publish'),$ns)
        Assert-Source ($null -ne $node -and $node.Event -ceq 'EndDialog' -and $node.Value -ceq $button[2] -and -not $node.HasAttribute('Condition')) ('native_dialog_event_'+$button[0]+'_'+$button[1])
    }
    foreach($sequenceName in @('InstallUISequence','AdminUISequence')){
        $seq=$ui.SelectSingleNode(('./w:'+$sequenceName),$ns)
        Assert-Source (@($seq.SelectNodes('./w:Show[@OnExit]',$ns)).Count -eq 3) ('native_exit_dialog_count_'+$sequenceName)
        foreach($terminal in @(@('ExitDialog','success'),@('UserExit','cancel'),@('FatalError','error'))){
            Assert-Source (@($seq.SelectNodes(('./w:Show[@Dialog="'+$terminal[0]+'" and @OnExit="'+$terminal[1]+'"]'),$ns)).Count -eq 1) ('native_exit_'+$sequenceName+'_'+$terminal[0])
        }
    }
    Assert-Source ($modeShow.Before -ceq 'ExecuteAction' -and @($ui.SelectNodes('./w:AdminUISequence/w:Show[not(@OnExit)]',$ns)).Count -eq 0 -and
        @($ui.SelectNodes('./w:InstallUISequence/w:Show[not(@OnExit)]',$ns)).Count -eq 1) 'fresh_mode_only_positive_ui_action'
    Assert-Source (@($xml.SelectNodes('//w:RegistryValue[(@Root="HKLM" or @Root="HKMU") and contains(@Key,"CurrentVersion\Run")]',$ns)).Count -eq 0 -and @($xml.SelectNodes('//w:StandardDirectory[@Id="StartupFolder" or @Id="CommonStartupFolder"]',$ns)).Count -eq 0) 'no_machine_or_all_users_startup'
    Assert-Source (@($xml.SelectNodes('//w:Feature/w:ComponentRef[@Id="DesktopAutostart"]',$ns)).Count -eq 1) 'autostart_installed_by_feature'
    Assert-Source ($xml.SelectSingleNode('//w:MajorUpgrade',$ns).Schedule -ceq 'afterInstallInitialize') 'transactional_upgrade'
    $actions=@($xml.SelectNodes('//w:CustomAction',$ns)|ForEach-Object {$_.Id})
    Assert-Source ($actions.Count -eq 14) 'only_declared_actions'
    foreach($name in @('ValidateInstallTree','PrepareBootstrapTransaction','PrepareFreshBootstrapProof','StageFreshBootstrapProof','Bootstrap','RollbackBootstrap','PrepareCounterRead','ValidatePolicyUpgradeState','GrantCounterRead','RollbackCounterReadGrant','CommitCounterReadGrant','ReleaseCounterRead','RollbackCounterReadRelease','CommitCounterReadRelease')){
        Assert-Source ($name -cin $actions) ('required_action_'+$name)
    }
    $upgradePreflight=$xml.SelectSingleNode('//w:CustomAction[@Id="ValidatePolicyUpgradeState"]',$ns)
    Assert-Source ($upgradePreflight.BinaryRef -ceq 'PreflightBinary' -and $upgradePreflight.DllEntry -ceq 'ValidatePolicyUpgradeState' -and
        -not $upgradePreflight.HasAttribute('Execute') -and -not $upgradePreflight.HasAttribute('Impersonate')) 'legacy_upgrade_guard_is_immediate_preflight'
    $bootstrap=$xml.SelectSingleNode('//w:CustomAction[@Id="Bootstrap"]',$ns)
    Assert-Source ($bootstrap.FileRef -and $bootstrap.ExeCommand -ceq '--installer-bootstrap [BOOTSTRAP_PRODUCT_CODE] [BOOTSTRAP_OPERATION_ID] [BOOTSTRAP_INITIAL_MODE]' -and
        $bootstrap.Execute -ceq 'deferred' -and $bootstrap.Impersonate -ceq 'no' -and $bootstrap.Return -ceq 'check') 'bootstrap_binds_product_identity'
    $stageProof=$xml.SelectSingleNode('//w:CustomAction[@Id="StageFreshBootstrapProof"]',$ns)
    Assert-Source ($stageProof.BinaryRef -ceq 'PreflightBinary' -and $stageProof.DllEntry -ceq 'StageFreshBootstrapProof' -and
        $stageProof.Execute -ceq 'deferred' -and $stageProof.Impersonate -ceq 'no' -and $stageProof.Return -ceq 'check') 'fresh_proof_is_staged_by_system_action'
    $prepareProof=$xml.SelectSingleNode('//w:CustomAction[@Id="PrepareFreshBootstrapProof"]',$ns)
    Assert-Source ($prepareProof.BinaryRef -ceq 'PreflightBinary' -and $prepareProof.DllEntry -ceq 'PrepareFreshBootstrapProof' -and
        -not $prepareProof.HasAttribute('Execute')) 'fresh_proof_custom_action_data_is_prepared_immediately'
    $rollbackBootstrap=$xml.SelectSingleNode('//w:CustomAction[@Id="RollbackBootstrap"]',$ns)
    Assert-Source ($rollbackBootstrap.FileRef -and $rollbackBootstrap.ExeCommand -ceq '--installer-rollback [BOOTSTRAP_PRODUCT_CODE] [BOOTSTRAP_OPERATION_ID]' -and
        $rollbackBootstrap.Execute -ceq 'rollback' -and $rollbackBootstrap.Impersonate -ceq 'no' -and $rollbackBootstrap.Return -ceq 'check') 'upgrade_rollback_binds_product_identity'
    $prepareBootstrap=$xml.SelectSingleNode('//w:CustomAction[@Id="PrepareBootstrapTransaction"]',$ns)
    Assert-Source ($prepareBootstrap.BinaryRef -ceq 'PreflightBinary' -and $prepareBootstrap.DllEntry -ceq 'PrepareBootstrapTransaction' -and
        -not $prepareBootstrap.HasAttribute('Execute')) 'bootstrap_rollback_has_unique_operation_id'
    $preflightSource=[IO.File]::ReadAllText((Join-Path $repository 'tools/installer/Preflight.cs'))
    Assert-Source ($preflightSource.Contains('Guid productCode;',[StringComparison]::Ordinal) -and
        $preflightSource.Contains('Guid.TryParseExact(rawProductCode, "B", out productCode)',[StringComparison]::Ordinal) -and
        $preflightSource.Contains('Guid.TryParseExact(rawProductCode, "D", out productCode)',[StringComparison]::Ordinal) -and
        $preflightSource.Contains('session["StageFreshBootstrapProof"]',[StringComparison]::Ordinal) -and
        $preflightSource.Contains('session.CustomActionData',[StringComparison]::Ordinal) -and
        $preflightSource.Contains('StageProof(Environment.GetFolderPath',[StringComparison]::Ordinal) -and
        $preflightSource.Contains('BOOTSTRAP_INITIAL_MODE',[StringComparison]::Ordinal)) 'product_code_formats_are_normalized_before_staging'
    Assert-Source (-not [regex]::IsMatch($preflightSource,'\bout\s+var\b')) 'preflight_uses_framework_csharp5_out_syntax'
    Assert-Source (-not [regex]::IsMatch($preflightSource,'(?<![\w.])FileAttributes\s*\.') -and
        [regex]::Matches($preflightSource,'\bSystem\.IO\.FileAttributes\.ReparsePoint\b').Count -ge 5) 'preflight_reparse_checks_use_unambiguous_system_io_attributes'
    Assert-Source ($preflightSource.Contains('fileSecurity.SetOwner(system);',[StringComparison]::Ordinal) -and
        $preflightSource.Contains('File.SetAccessControl(pending, fileSecurity);',[StringComparison]::Ordinal) -and
        $preflightSource.IndexOf('File.SetAccessControl(pending, fileSecurity);',[StringComparison]::Ordinal) -lt
        $preflightSource.IndexOf('ValidateProofFile(pending, system);',[StringComparison]::Ordinal)) 'fresh_proof_owner_is_set_before_acl_readback'
    $proofSource=[IO.File]::ReadAllText((Join-Path $repository 'src/HostAgent.Infrastructure/Administration/FreshInstallBootstrapProof.cs'))
    foreach($fieldName in @('Version','Purpose','ProductCode','OperationId','Mode','ServiceBinarySha256','HelperBinarySha256','IssuedAtUtc','ExpiresAtUtc')){
        Assert-Source ($proofSource.Contains($fieldName,[StringComparison]::Ordinal) -and $preflightSource.Contains($fieldName,[StringComparison]::Ordinal)) ('cross_runtime_proof_schema_'+$fieldName)
    }
    $sequence=@($xml.SelectNodes('//w:InstallExecuteSequence/w:Custom',$ns))
    Assert-Source ($sequence.Count -eq 14) 'only_declared_sequence'
    foreach($pair in @(@('ValidatePolicyUpgradeState','Before','PrepareCounterRead','NOT REMOVE~="ALL" AND WIX_UPGRADE_DETECTED'),@('PrepareCounterRead','Before','InstallInitialize','1'),@('ValidateInstallTree','Before','CreateFolders','NOT REMOVE~="ALL"'),@('PrepareBootstrapTransaction','After','InstallServices','NOT REMOVE~="ALL"'),@('RollbackBootstrap','After','PrepareBootstrapTransaction','NOT REMOVE~="ALL"'),@('PrepareFreshBootstrapProof','After','RollbackBootstrap','NOT Installed AND NOT WIX_UPGRADE_DETECTED AND NOT REMOVE~="ALL"'),@('StageFreshBootstrapProof','After','PrepareFreshBootstrapProof','NOT Installed AND NOT WIX_UPGRADE_DETECTED AND NOT REMOVE~="ALL"'),@('Bootstrap','After','StageFreshBootstrapProof','NOT REMOVE~="ALL"'),@('RollbackCounterReadGrant','After','Bootstrap','NOT REMOVE~="ALL"'),@('GrantCounterRead','After','RollbackCounterReadGrant','NOT REMOVE~="ALL"'),@('CommitCounterReadGrant','After','GrantCounterRead','NOT REMOVE~="ALL"'),@('RollbackCounterReadRelease','After','StopServices','REMOVE~="ALL" AND NOT UPGRADINGPRODUCTCODE'),@('ReleaseCounterRead','After','RollbackCounterReadRelease','REMOVE~="ALL" AND NOT UPGRADINGPRODUCTCODE'),@('CommitCounterReadRelease','After','ReleaseCounterRead','REMOVE~="ALL" AND NOT UPGRADINGPRODUCTCODE'))){
        $entry=@($sequence|Where-Object {$_.Action -ceq $pair[0]})
        Assert-Source ($entry.Count -eq 1 -and $entry[0].GetAttribute($pair[1]) -ceq $pair[2] -and $entry[0].Condition -ceq $pair[3]) ('sequence_'+$pair[0])
    }
    foreach($name in @('ValidateInstallTree','GrantCounterRead','ReleaseCounterRead')){
        $node=$xml.SelectSingleNode(('//w:CustomAction[@Id="'+$name+'"]'),$ns)
        Assert-Source ($node.BinaryRef -ceq 'PreflightBinary' -and $node.Execute -ceq 'deferred' -and $node.Impersonate -ceq 'no' -and $node.Return -ceq 'check') ('system_deferred_'+$name)
    }
    foreach($name in @('RollbackCounterReadGrant','RollbackCounterReadRelease','CommitCounterReadGrant','CommitCounterReadRelease')){
        $node=$xml.SelectSingleNode(('//w:CustomAction[@Id="'+$name+'"]'),$ns)
        $expected=if($name.StartsWith('Rollback')){'rollback'}else{'commit'}
        Assert-Source ($node.BinaryRef -ceq 'PreflightBinary' -and $node.Execute -ceq $expected -and $node.Impersonate -ceq 'no' -and $node.Return -ceq 'check') ('transaction_action_'+$name)
    }
    Assert-Source ('NOT DISABLEROLLBACK AND NOT RollbackDisabled' -cin $Source.Conditions) 'rollback_required'
    Assert-Source ('Installed OR WIX_UPGRADE_DETECTED OR (NOT EXISTING_MONITOR AND NOT EXISTING_HELPER)' -cin $Source.Conditions) 'existing_service_guard'
    $paths=@($xml.SelectNodes('//w:File',$ns)|ForEach-Object {$_.Source})
    Assert-Source ((Join-Path $fixture 'docs/operations/privacy.md') -cin $paths) 'privacy_bundled'
}
function Expect-Failure([scriptblock]$Check,[string]$Code){
    $caught=$false
    try{& $Check|Out-Null}catch{if($_.Exception.Message -ceq $Code){$caught=$true}else{throw}}
    Assert-Source $caught ('expected_failure_'+$Code)
}
function Pass([string]$Name){$script:passed++;Write-Output ('PASS '+$Name)}

try{
    $null=[IO.Directory]::CreateDirectory($fixture)
    foreach($relative in @('Service/HostAgent.Service.exe','Helper/HostAgent.Helper.exe','Cli/HostAgent.Cli.exe','Desktop/HostAgent.Desktop.exe','LICENSE','docs/operations/privacy.md','docs/legal/dotnet-runtime-10.0.12-LICENSE.txt','docs/legal/dotnet-runtime-10.0.12-THIRD-PARTY-NOTICES.txt')){
        $path=Join-Path $fixture $relative
        $null=[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
        [IO.File]::WriteAllText($path,'synthetic fixture')
    }
    [IO.File]::WriteAllText($action,'synthetic custom action')

    $dev=Read-Source 'DevVm';Assert-Common $dev
    Assert-Source (@($dev.Conditions|Where-Object {$_ -ceq ('ComputerName~="AgentPC" AND DEV_MACHINE_GUID="'+$devGuid+'"')}).Count -eq 1) 'exact_dev_machine_guard'
    Assert-Source (@($dev.Conditions|Where-Object {$_ -like '*HOSTAGENT_INSTALL_ACK*'}).Count -eq 0) 'dev_semantics_preserved'
    Pass 'DevVm exact machine guard and existing MSI semantics'

    $signed=Read-Source 'SignedRelease';Assert-Common $signed
    Assert-Source (@($signed.Conditions|Where-Object {$_ -like '*DEV_MACHINE_GUID*' -or $_ -like '*HOSTAGENT_INSTALL_ACK*'}).Count -eq 0) 'signed_release_semantics_preserved'
    Pass 'SignedRelease existing MSI semantics'

    $preview=Read-Source 'SubmissionPreview';Assert-Common $preview
    Assert-Source ('REMOVE~="ALL" OR HOSTAGENT_INSTALL_ACK="YES"' -cin $preview.Conditions) 'preview_requires_explicit_ack'
    Assert-Source (@($preview.Conditions|Where-Object {$_ -like '*DEV_MACHINE_GUID*'}).Count -eq 0) 'preview_no_dev_identity'
    $ack=@($preview.Xml.SelectNodes('//w:Property[@Id="HOSTAGENT_INSTALL_ACK"]',$preview.Ns))
    Assert-Source ($ack.Count -eq 1 -and $ack[0].Secure -ceq 'yes' -and -not $ack[0].HasAttribute('Value')) 'preview_no_implicit_ack'
    $disclosure=@($preview.Xml.SelectNodes('//w:Launch[contains(@Condition,"HOSTAGENT_INSTALL_ACK")]',$preview.Ns))[0].Message
    foreach($term in @('NT SERVICE\HostAgent','LocalSystem','Performance Monitor Users','ProgramData','Shadow','off','privacy.md')){
        Assert-Source ($disclosure.Contains($term,[StringComparison]::Ordinal)) ('disclosure_'+$term)
    }
    Pass 'SubmissionPreview explicit acknowledgement and bounded disclosure'

    $beta=Read-Source 'UnsignedBeta' '1.2.8';Assert-Common $beta
    Assert-Source ('REMOVE~="ALL" OR HOSTAGENT_INSTALL_ACK="YES"' -cin $beta.Conditions) 'beta_requires_explicit_ack'
    Assert-Source (@($beta.Conditions|Where-Object {$_ -like '*DEV_MACHINE_GUID*'}).Count -eq 0) 'beta_no_dev_identity'
    $betaDisclosure=@($beta.Xml.SelectNodes('//w:Launch[contains(@Condition,"HOSTAGENT_INSTALL_ACK")]',$beta.Ns))[0].Message
    foreach($term in @('UNSIGNED PRE-RELEASE BETA','unsigned-beta.md','unknown-publisher warning','never bypass Windows protection')){
        Assert-Source ($betaDisclosure.Contains($term,[StringComparison]::Ordinal)) ('beta_disclosure_'+$term)
    }
    $betaPackage=$beta.Xml.SelectSingleNode('/w:Wix/w:Package',$beta.Ns)
    Assert-Source ($betaPackage.GetAttribute('Name') -ceq 'Host Agent V1 1.2.8 Beta (Unsigned)') 'beta_installer_product_label'
    $betaAck=@($beta.Xml.SelectNodes('//w:Property[@Id="HOSTAGENT_INSTALL_ACK"]',$beta.Ns))
    Assert-Source ($betaAck.Count -eq 1 -and $betaAck[0].Secure -ceq 'yes' -and -not $betaAck[0].HasAttribute('Value')) 'beta_ack_not_implicit'
    Pass 'UnsignedBeta uses normal UAC path, explicit privacy acknowledgement and no dev-identity bypass'

    $beta120=Read-Source 'UnsignedBeta' '1.2.20';Assert-Common $beta120
    $beta120Package=$beta120.Xml.SelectSingleNode('/w:Wix/w:Package',$beta120.Ns)
    Assert-Source ($beta120Package.Version -ceq '1.2.20' -and $beta120Package.GetAttribute('Name') -ceq 'Host Agent V1 1.2.20 Beta (Unsigned)' -and $beta120Package.UpgradeCode -ceq 'E839C131-FD8D-45AA-927E-A2364BD39AE2') 'beta_1_2_20_package_identity'
    Pass 'UnsignedBeta 1.2.20 preserves exact version, product label and UpgradeCode'

    $beta121=Read-Source 'UnsignedBeta' '1.2.21';Assert-Common $beta121
    $beta121Package=$beta121.Xml.SelectSingleNode('/w:Wix/w:Package',$beta121.Ns)
    Assert-Source ($beta121Package.Version -ceq '1.2.21' -and $beta121Package.GetAttribute('Name') -ceq 'Host Agent V1 1.2.21 Beta (Unsigned)' -and $beta121Package.UpgradeCode -ceq $beta120Package.UpgradeCode) 'private_patch_upgrade_identity'
    $beta121Upgrade=$beta121.Xml.SelectSingleNode('//w:MajorUpgrade',$beta121.Ns)
    Assert-Source ($beta121Upgrade.Schedule -ceq 'afterInstallInitialize' -and -not $beta121Upgrade.HasAttribute('AllowSameVersionUpgrades')) 'private_patch_upgrade_transaction'
    Pass 'Private 1.2.21 MSI source shares UpgradeCode and preserves transactional major-upgrade guard'

    $beta122=Read-Source 'UnsignedBeta' '1.2.22';Assert-Common $beta122
    $beta122Package=$beta122.Xml.SelectSingleNode('/w:Wix/w:Package',$beta122.Ns)
    Assert-Source ($beta122Package.Version -ceq '1.2.22' -and $beta122Package.GetAttribute('Name') -ceq 'Host Agent V1 1.2.22 Beta (Unsigned)' -and $beta122Package.UpgradeCode -ceq $beta121Package.UpgradeCode) 'private_next_upgrade_identity'
    $beta122Upgrade=$beta122.Xml.SelectSingleNode('//w:MajorUpgrade',$beta122.Ns)
    Assert-Source ($beta122Upgrade.Schedule -ceq 'afterInstallInitialize' -and -not $beta122Upgrade.HasAttribute('AllowSameVersionUpgrades')) 'private_next_upgrade_transaction'
    Pass 'Private 1.2.22 MSI source preserves UpgradeCode, major-upgrade transaction and no same-version upgrade'
    $beta123=Read-Source 'UnsignedBeta' '1.2.23';Assert-Common $beta123
    $beta123Package=$beta123.Xml.SelectSingleNode('/w:Wix/w:Package',$beta123.Ns)
    Assert-Source ($beta123Package.Version -ceq '1.2.23' -and $beta123Package.GetAttribute('Name') -ceq 'Host Agent V1 1.2.23 Beta (Unsigned)' -and $beta123Package.UpgradeCode -ceq $beta122Package.UpgradeCode) 'public_next_upgrade_identity'
    $beta123Upgrade=$beta123.Xml.SelectSingleNode('//w:MajorUpgrade',$beta123.Ns)
    Assert-Source ($beta123Upgrade.Schedule -ceq 'afterInstallInitialize' -and -not $beta123Upgrade.HasAttribute('AllowSameVersionUpgrades')) 'public_next_upgrade_transaction'
    Pass 'Private 1.2.23 MSI source preserves UpgradeCode and requires major upgrade'
    $beta124=Read-Source 'UnsignedBeta' '1.2.24';Assert-Common $beta124
    $beta124Package=$beta124.Xml.SelectSingleNode('/w:Wix/w:Package',$beta124.Ns)
    Assert-Source ($beta124Package.Version -ceq '1.2.24' -and $beta124Package.GetAttribute('Name') -ceq 'Host Agent V1 1.2.24 Beta (Unsigned)' -and $beta124Package.UpgradeCode -ceq $beta123Package.UpgradeCode) 'public_124_upgrade_identity'
    $beta124Upgrade=$beta124.Xml.SelectSingleNode('//w:MajorUpgrade',$beta124.Ns)
    Assert-Source ($beta124Upgrade.Schedule -ceq 'afterInstallInitialize' -and -not $beta124Upgrade.HasAttribute('AllowSameVersionUpgrades')) 'public_124_upgrade_transaction'
    Pass 'Private 1.2.24 MSI source preserves UpgradeCode and requires major upgrade'
    $beta125=Read-Source 'UnsignedBeta' '1.2.25';Assert-Common $beta125
    $beta125Package=$beta125.Xml.SelectSingleNode('/w:Wix/w:Package',$beta125.Ns)
    Assert-Source ($beta125Package.Version -ceq '1.2.25' -and $beta125Package.GetAttribute('Name') -ceq 'Host Agent V1 1.2.25 Beta (Unsigned)' -and $beta125Package.UpgradeCode -ceq $beta124Package.UpgradeCode) 'public_125_upgrade_identity'
    $beta125Upgrade=$beta125.Xml.SelectSingleNode('//w:MajorUpgrade',$beta125.Ns)
    Assert-Source ($beta125Upgrade.Schedule -ceq 'afterInstallInitialize' -and -not $beta125Upgrade.HasAttribute('AllowSameVersionUpgrades')) 'public_125_upgrade_transaction'
    Pass 'Private 1.2.25 MSI source preserves UpgradeCode and requires major upgrade'
    $beta126=Read-Source 'UnsignedBeta' '1.2.26';Assert-Common $beta126
    $beta126Package=$beta126.Xml.SelectSingleNode('/w:Wix/w:Package',$beta126.Ns)
    Assert-Source ($beta126Package.Version -ceq '1.2.26' -and $beta126Package.GetAttribute('Name') -ceq 'Host Agent V1 1.2.26 Beta (Unsigned)' -and $beta126Package.UpgradeCode -ceq $beta125Package.UpgradeCode) 'public_126_upgrade_identity'
    $beta126Upgrade=$beta126.Xml.SelectSingleNode('//w:MajorUpgrade',$beta126.Ns)
    Assert-Source ($beta126Upgrade.Schedule -ceq 'afterInstallInitialize' -and -not $beta126Upgrade.HasAttribute('AllowSameVersionUpgrades')) 'public_126_upgrade_transaction'
    Pass 'Private 1.2.26 MSI source preserves UpgradeCode and requires major upgrade'

    $beta127=Read-Source 'UnsignedBeta' '1.2.27';Assert-Common $beta127
    $beta127Package=$beta127.Xml.SelectSingleNode('/w:Wix/w:Package',$beta127.Ns)
    Assert-Source ($beta127Package.Version -ceq '1.2.27' -and $beta127Package.GetAttribute('Name') -ceq 'Host Agent V1 1.2.27 Beta (Unsigned)' -and $beta127Package.UpgradeCode -ceq $beta126Package.UpgradeCode) 'public_127_upgrade_identity'
    $beta127Upgrade=$beta127.Xml.SelectSingleNode('//w:MajorUpgrade',$beta127.Ns)
    Assert-Source ($beta127Upgrade.Schedule -ceq 'afterInstallInitialize' -and -not $beta127Upgrade.HasAttribute('AllowSameVersionUpgrades')) 'public_127_upgrade_transaction'
    Pass 'Public 1.2.27 MSI source preserves UpgradeCode and requires major upgrade'

    Expect-Failure {Get-Source $fixture '1.2' $action 'SignedRelease'} 'release_version_invalid'
    Expect-Failure {Get-Source 'relative/package' '1.2.8' $action 'SignedRelease'} 'release_path_invalid'
    Expect-Failure {Get-Source $fixture '1.2.8' 'relative/action.dll' 'SignedRelease'} 'release_path_invalid'
    Expect-Failure {Get-Source $fixture '1.2.8' $action 'DevVm' 'invalid'} 'release_dev_vm_required'
    Pass 'Invalid version, paths and DEV identity rejected'

    $notice=Join-Path $fixture 'docs/legal/dotnet-runtime-10.0.12-LICENSE.txt'
    [IO.File]::Move($notice,($notice+'.saved'))
    Expect-Failure {Get-Source $fixture '1.2.8' $action 'SignedRelease'} 'release_missing_notices'
    [IO.File]::Move(($notice+'.saved'),$notice)
    Pass 'Missing required notice rejected'

    $junction=Join-Path $fixtureParent 'package-junction'
    $null=New-Item -ItemType Junction -Path $junction -Target $fixture
    Expect-Failure {Get-Source $junction '1.2.8' $action 'SignedRelease'} 'release_reparse_point'
    Remove-Item -LiteralPath $junction -Force
    Pass 'Reparse package path rejected without following it'

    $builder=[IO.File]::ReadAllText($legacyBuilder)
    $vmGuard=$builder.IndexOf("if (`$env:COMPUTERNAME -ne 'AgentPC'")
    $compile=$builder.IndexOf('Build-HostAgentInstallerAction')
    Assert-Source ($vmGuard -ge 0 -and $compile -gt $vmGuard -and $builder.Contains('0bb543d1-7bb0-43ed-9c94-596d63ef3310') -and $builder.Contains("(Get-Service VBoxService).Status -ne 'Running'")) 'build_installer_preserves_vm_guard_before_compile'
    Assert-Source ($builder.IndexOf('publisher_signature_required') -lt $compile) 'build_installer_preserves_certificate_guard'
    Pass 'Existing builder retains VM/certificate guards before action compilation'

    # These invalid flag combinations must stop before creating even a
    # read-only Windows Installer COM object. No MSI file is supplied.
    $inspector=Join-Path $repository 'tools/Test-Installer.ps1'
    Expect-Failure {& $inspector -PackagePath $fixture -DevVm -ArtifactOnly} 'release_installer_artifact_only_dev_identity'
    Expect-Failure {& $inspector -PackagePath $fixture -SubmissionPreview} 'release_installer_submission_requires_artifact_only'
    Pass 'Artifact-only inspector rejects incompatible modes before COM'

    $tokens=$null;$errors=$null
    $inspectorAst=[Management.Automation.Language.Parser]::ParseFile($inspector,[ref]$tokens,[ref]$errors)
    $tableValidator=$inspectorAst.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Assert-HostAgentSubmissionPreviewTables'},$false)
    Assert-Source ($null -ne $tableValidator) 'pure_preview_table_validator_available'
    # Load only this pure trusted function declaration, never the COM reader.
    . ([scriptblock]::Create($tableValidator.Extent.Text))
    $tableConditions=@($preview.Xml.SelectNodes('//w:Launch',$preview.Ns)|ForEach-Object {,@($_.Condition,$_.Message)})
    $tableProperties=@(,@('SecureCustomProperties','HOSTAGENT_INITIAL_MODE;HOSTAGENT_INSTALL_ACK'))
    $tableProperties+= ,@('HOSTAGENT_INITIAL_MODE','Shadow')
    $tableProperties+= ,@('HOSTAGENT_INSTALL_ACK','')
    Assert-HostAgentSubmissionPreviewTables $tableConditions $tableProperties
    $withDevGuards=$tableConditions+ ,@('DEV_MACHINE_GUID="one"','guard one')+ ,@('DEV_MACHINE_GUID="two"','guard two')
    Expect-Failure {Assert-HostAgentSubmissionPreviewTables $withDevGuards $tableProperties} 'release_installer_submission_identity'
    Expect-Failure {Assert-HostAgentSubmissionPreviewTables @() $tableProperties} 'release_installer_submission_acknowledgement'
    $badDisclosure=@(,@('REMOVE~="ALL" OR HOSTAGENT_INSTALL_ACK="YES"','incomplete'))
    Expect-Failure {Assert-HostAgentSubmissionPreviewTables $badDisclosure $tableProperties} 'release_installer_submission_disclosure'
    $implicitAck=$tableProperties+ ,@('HOSTAGENT_INSTALL_ACK','YES')
    Expect-Failure {Assert-HostAgentSubmissionPreviewTables $tableConditions $implicitAck} 'release_installer_submission_acknowledgement'
    $notSecure=@(,@('SecureCustomProperties','OTHER_PROPERTY'))
    Expect-Failure {Assert-HostAgentSubmissionPreviewTables $tableConditions $notSecure} 'release_installer_submission_acknowledgement'
    Pass 'Preview table validation rejects DEV guards, missing acknowledgement, incomplete disclosure and implicit consent'

    $dependencyValidator=$inspectorAst.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Assert-HostAgentServiceDependencies'},$false)
    Assert-Source ($null -ne $dependencyValidator) 'pure_service_dependency_validator_available'
    . ([scriptblock]::Create($dependencyValidator.Extent.Text))
    $monitorDependency=@('InstallService','HostAgent','HostAgent.Helper[~][~]')
    $helperDependency=@('InstallHelper','HostAgent.Helper','')
    Assert-HostAgentServiceDependencies (@(,$monitorDependency)+ ,$helperDependency)
    Assert-HostAgentServiceDependencies (@(,$helperDependency)+ ,$monitorDependency)
    Assert-HostAgentServiceDependencies (@(,$monitorDependency)+ ,@('InstallHelper','HostAgent.Helper',$null))
    Pass 'ServiceInstall dependency validator accepts only the monitor-to-helper edge and empty helper dependency'

    Expect-Failure {Assert-HostAgentServiceDependencies @()} 'release_installer_helper_start_order'
    Expect-Failure {Assert-HostAgentServiceDependencies @(,$monitorDependency)} 'release_installer_helper_start_order'
    Expect-Failure {Assert-HostAgentServiceDependencies (@(,$monitorDependency)+ ,$helperDependency+ ,@('InstallExtra','Extra',''))} 'release_installer_helper_start_order'
    Expect-Failure {Assert-HostAgentServiceDependencies (@(,$monitorDependency)+ ,$monitorDependency)} 'release_installer_helper_start_order'
    Expect-Failure {Assert-HostAgentServiceDependencies (@(,@('InstallOther','HostAgent','HostAgent.Helper[~][~]'))+ ,$helperDependency)} 'release_installer_helper_start_order'
    Expect-Failure {Assert-HostAgentServiceDependencies (@(,@('InstallService','HostAgent.Helper','HostAgent.Helper[~][~]'))+ ,@('InstallHelper','HostAgent',''))} 'release_installer_helper_start_order'
    Expect-Failure {Assert-HostAgentServiceDependencies (@(,$monitorDependency)+ ,@('InstallHelper','HostAgent.Helper'))} 'release_installer_helper_start_order'
    foreach($badDependency in @('','OtherService[~][~]','HostAgent[~][~]','HostAgent.Helper[~]',
        'HostAgent.Helper[~]HostAgent.Helper[~][~]','HostAgent.Helper[~]OtherService[~][~]')){
        Expect-Failure {Assert-HostAgentServiceDependencies (@(,@('InstallService','HostAgent',$badDependency))+ ,$helperDependency)} 'release_installer_helper_start_order'
    }
    Expect-Failure {Assert-HostAgentServiceDependencies (@(,$monitorDependency)+ ,@('InstallHelper','HostAgent.Helper','HostAgent[~][~]'))} 'release_installer_helper_start_order'
    Expect-Failure {Assert-HostAgentServiceDependencies (@(,@('InstallService','HostAgent',''))+ ,@('InstallHelper','HostAgent.Helper','HostAgent[~][~]'))} 'release_installer_helper_start_order'
    Expect-Failure {Assert-HostAgentServiceDependencies (@(,$monitorDependency)+ ,@('InstallHelper','HostAgent.Helper',' '))} 'release_installer_helper_start_order'
    Pass 'ServiceInstall dependency validator rejects missing, extra, malformed, duplicate, self, reversed and circular dependencies'

    . (Join-Path $repository 'tools/installer/Build-InstallerAction.ps1')
    $originalActionHash=(Get-FileHash -LiteralPath $action -Algorithm SHA256).Hash
    Expect-Failure {Build-HostAgentInstallerAction -WorkDirectory $fixtureParent -DtfRoot $fixtureParent -Version '1.2'} 'release_version_invalid'
    Expect-Failure {Build-HostAgentInstallerAction -WorkDirectory 'relative/work' -DtfRoot $fixtureParent -Version '1.2.8'} 'release_path_invalid'
    Expect-Failure {Build-HostAgentInstallerAction -WorkDirectory $fixtureParent -DtfRoot $fixtureParent -Version '1.2.8'} 'release_output_exists'
    Assert-Source ((Get-FileHash -LiteralPath $action -Algorithm SHA256).Hash -ceq $originalActionHash -and -not (Test-Path -LiteralPath (Join-Path $fixtureParent 'AssemblyInfo.cs'))) 'action_helper_did_not_overwrite_or_compile'
    Pass 'Action helper rejects unsafe input/output before compilation'

    foreach($relative in @('tools/installer/New-InstallerSource.ps1','tools/installer/Build-InstallerAction.ps1','tools/Build-Installer.ps1','tools/Test-Installer.ps1')){
        $tokens=$null;$errors=$null
        $null=[Management.Automation.Language.Parser]::ParseFile((Join-Path $repository $relative),[ref]$tokens,[ref]$errors)
        Assert-Source ($errors.Count -eq 0) ('parser_'+$relative)
    }
    Pass 'Installer source and action helper parse'
    Write-Output ('installer_source_tests=PASS count='+$passed)
}catch{
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}finally{
    if(Test-Path -LiteralPath $fixtureParent){
        $resolved=[IO.Path]::GetFullPath($fixtureParent)
        $temp=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/')
        if([IO.Path]::GetDirectoryName($resolved) -ceq $temp -and [IO.Path]::GetFileName($resolved) -cmatch '^HostAgent-InstallerSource-[a-f0-9]{32}$'){
            $junction=Join-Path $resolved 'package-junction'
            if(Test-Path -LiteralPath $junction){Remove-Item -LiteralPath $junction -Force}
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
