param([Parameter(Mandatory)][string]$PackagePath,[switch]$DevVm,[switch]$ArtifactOnly,[switch]$SubmissionPreview,[switch]$UnsignedBeta)
$ErrorActionPreference='Stop'
if($ArtifactOnly -and $DevVm){throw 'release_installer_artifact_only_dev_identity'}
if($SubmissionPreview -and -not $ArtifactOnly){throw 'release_installer_submission_requires_artifact_only'}
if($UnsignedBeta -and -not $ArtifactOnly){throw 'release_installer_beta_requires_artifact_only'}
if($UnsignedBeta -and $SubmissionPreview){throw 'release_installer_channel_conflict'}
function Assert-HostAgentSubmissionPreviewTables([object[]]$Conditions,[object[]]$Properties){
    if(@($Conditions|Where-Object {$_[0] -like '*DEV_MACHINE_GUID*'}).Count -ne 0){throw 'release_installer_submission_identity'}
    $ackCondition=@($Conditions | Where-Object {$_[0] -ceq 'REMOVE~="ALL" OR HOSTAGENT_INSTALL_ACK="YES"'})
    if($ackCondition.Count -ne 1){throw 'release_installer_submission_acknowledgement'}
    foreach($term in @('docs/operations/privacy.md','NT SERVICE\HostAgent','LocalSystem','Performance Monitor Users','ProgramData','Shadow','off')){
        if(-not $ackCondition[0][1].Contains($term,[StringComparison]::Ordinal)){throw 'release_installer_submission_disclosure'}
    }
    $secure=@($Properties|Where-Object {$_[0] -ceq 'SecureCustomProperties'})
    if($secure.Count -ne 1 -or 'HOSTAGENT_INITIAL_MODE' -cnotin $secure[0][1].Split(';') -or
        'HOSTAGENT_INSTALL_ACK' -cnotin $secure[0][1].Split(';') -or
        @($Properties|Where-Object {$_[0] -ceq 'HOSTAGENT_INITIAL_MODE' -and $_[1] -ceq 'Shadow'}).Count -ne 1 -or
        @($Properties|Where-Object {$_[0] -ceq 'HOSTAGENT_INSTALL_ACK' -and $_[1] -ne ''}).Count -ne 0){
        throw 'release_installer_submission_acknowledgement'
    }
}
function Assert-HostAgentServiceDependencies([object[]]$DependencyRows){
    if($DependencyRows.Count -ne 2){throw 'release_installer_helper_start_order'}
    $monitorDependencies=@($DependencyRows | Where-Object {$_ -is [array] -and $_.Count -eq 3 -and $_[0] -ceq 'InstallService' -and $_[1] -ceq 'HostAgent'})
    $helperDependencies=@($DependencyRows | Where-Object {$_ -is [array] -and $_.Count -eq 3 -and $_[0] -ceq 'InstallHelper' -and $_[1] -ceq 'HostAgent.Helper'})
    # ServiceInstall.Dependencies is a formatted, null-separated list, terminated by [~][~].
    # HostAgent may depend only on HostAgent.Helper; HostAgent.Helper must have no dependencies.
    if($monitorDependencies.Count -ne 1 -or $helperDependencies.Count -ne 1 -or
        $monitorDependencies[0][2] -cne 'HostAgent.Helper[~][~]' -or
        -not [string]::IsNullOrEmpty($helperDependencies[0][2])){throw 'release_installer_helper_start_order'}
}
function Assert-HostAgentInstallerUi([object[]]$Properties,[object[]]$Styles,[object[]]$Dialogs,[object[]]$Controls,[object[]]$Events,[object[]]$InstallUi,[object[]]$AdminUi,[object[]]$ListRows) {
    $fail='release_installer_required_ui'
    foreach($pair in @(@('ErrorDialog','HostAgentErrorDlg'),@('DefaultUIFont','HostAgentFont'))){
        $rows=@($Properties|Where-Object {$_[0] -ceq $pair[0]})
        if($rows.Count -ne 1 -or $rows[0][1] -cne $pair[1]){throw $fail}
    }
    $style=@($Styles|Where-Object {$_[0] -ceq 'HostAgentFont'})
    if($style.Count -ne 1 -or $style[0][1] -cne 'Tahoma' -or [int]$style[0][2] -ne 8 -or $ListRows.Count -ne 0){throw $fail}
    $ids=@('FilesInUse','HostAgentErrorDlg','ExitDialog','UserExit','FatalError','InitialOperatingModeDialog')
    if($Dialogs.Count -ne $ids.Count){throw $fail}
    foreach($id in $ids){
        $row=@($Dialogs|Where-Object {$_[0] -ceq $id})
        if($row.Count -ne 1){throw $fail}
        if($id -ceq 'HostAgentErrorDlg'){
            if(([int]$row[0][1] -band 65536) -eq 0 -or $row[0][2] -cne 'ErrorText'){throw $fail}
        }elseif($id -ceq 'FilesInUse'){
            if($row[0][3] -cne 'Retry' -or $row[0][4] -cne 'Cancel'){throw $fail}
        }elseif($id -cin @('ExitDialog','UserExit','FatalError')){
            if($row[0][3] -cne 'Finish' -or $row[0][4] -cne 'Finish'){throw $fail}
        }elseif($row[0][3] -cne 'Continue' -or $row[0][4] -cne 'Cancel'){throw $fail}
    }
    foreach($spec in @(@('FilesInUse','List','ListBox','FileInUseProcess'),@('HostAgentErrorDlg','ErrorText','Text',''))){
        $rows=@($Controls|Where-Object {$_[0] -ceq $spec[0] -and $_[1] -ceq $spec[1]})
        if($rows.Count -ne 1 -or $rows[0][2] -cne $spec[2] -or $rows[0][3] -cne $spec[3]){throw $fail}
    }
    $buttons=@(
        @('FilesInUse','Retry','Retry'),@('FilesInUse','Ignore','Ignore'),@('FilesInUse','Cancel','Exit'),
        @('ExitDialog','Finish','Return'),@('UserExit','Finish','Exit'),@('FatalError','Finish','Exit'),
        @('InitialOperatingModeDialog','Continue','Return'),@('InitialOperatingModeDialog','Cancel','Exit'),
        @('HostAgentErrorDlg','A','ErrorAbort'),@('HostAgentErrorDlg','C','ErrorCancel'),@('HostAgentErrorDlg','I','ErrorIgnore'),
        @('HostAgentErrorDlg','N','ErrorNo'),@('HostAgentErrorDlg','O','ErrorOk'),@('HostAgentErrorDlg','R','ErrorRetry'),@('HostAgentErrorDlg','Y','ErrorYes')
    )
    if($Events.Count -ne $buttons.Count){throw $fail}
    foreach($button in $buttons){
        $control=@($Controls|Where-Object {$_[0] -ceq $button[0] -and $_[1] -ceq $button[1] -and $_[2] -ceq 'PushButton'})
        $event=@($Events|Where-Object {$_[0] -ceq $button[0] -and $_[1] -ceq $button[1]})
        if($control.Count -ne 1 -or $event.Count -ne 1 -or $event[0][2] -cne 'EndDialog' -or $event[0][3] -cne $button[2] -or $event[0][4] -cnotin @('','1')){throw $fail}
    }
    foreach($seq in @(@{Rows=$InstallUi;Install=$true},@{Rows=$AdminUi;Install=$false})){
        $terminal=@($seq.Rows|Where-Object {[int]$_[2] -lt 0})
        if($terminal.Count -ne 3){throw $fail}
        foreach($pair in @(@('ExitDialog',-1),@('UserExit',-2),@('FatalError',-3))){
            $rows=@($terminal|Where-Object {$_[0] -ceq $pair[0] -and [int]$_[2] -eq $pair[1] -and $_[1] -cin @('','1')})
            if($rows.Count -ne 1){throw $fail}
        }
        $mode=@($seq.Rows|Where-Object {$_[0] -ceq 'InitialOperatingModeDialog'})
        if($seq.Install){
            $execute=@($seq.Rows|Where-Object {$_[0] -ceq 'ExecuteAction'})
            if($mode.Count -ne 1 -or $execute.Count -ne 1 -or [int]$mode[0][2] -le 0 -or [int]$mode[0][2] -ge [int]$execute[0][2]){throw $fail}
        }elseif($mode.Count -ne 0){throw $fail}
    }
}
$installer=New-Object -ComObject WindowsInstaller.Installer
$db=$installer.OpenDatabase((Join-Path ([IO.Path]::GetFullPath($PackagePath)) 'HostAgent.msi'),0)
function Rows([string]$sql,[int]$columns) {
    $view=$db.OpenView($sql);$null=$view.Execute()
    try {
        while ($null -ne ($row=$view.Fetch())) {
            $values=@();for ($i=1;$i -le $columns;$i++) { $values+= $row.StringData($i) }
            ,$values
        }
    } finally { $null=$view.Close() }
}
$productCodeRows=@(Rows 'SELECT `Value` FROM `Property` WHERE `Property`=''ProductCode''' 1)
$upgradeCodeRows=@(Rows 'SELECT `Value` FROM `Property` WHERE `Property`=''UpgradeCode''' 1)
$upgradeTableRows=@(Rows 'SELECT DISTINCT `UpgradeCode` FROM `Upgrade`' 1)
$productVersionRows=@(Rows 'SELECT `Value` FROM `Property` WHERE `Property`=''ProductVersion''' 1)
[guid]$productCode=[guid]::Empty;[guid]$upgradeCode=[guid]::Empty
if($productCodeRows.Count -ne 1 -or -not [guid]::TryParse($productCodeRows[0][0],[ref]$productCode) -or $productCode -eq [guid]::Empty -or
    $upgradeCodeRows.Count -ne 1 -or -not [guid]::TryParse($upgradeCodeRows[0][0],[ref]$upgradeCode) -or $upgradeCode -eq [guid]::Empty -or $upgradeTableRows.Count -lt 1 -or
    $productVersionRows.Count -ne 1 -or $productVersionRows[0][0] -notmatch '^\d+\.\d+\.\d+$') { throw 'release_installer_identity_invalid' }
foreach($upgradeRow in $upgradeTableRows){[guid]$tableCode=[guid]::Empty;if(-not [guid]::TryParse($upgradeRow[0],[ref]$tableCode) -or $tableCode -ne $upgradeCode){throw 'release_installer_identity_invalid'}}
$productCodeText=$productCode.ToString('B').ToUpperInvariant()
$upgradeCodeText=$upgradeCode.ToString('B').ToUpperInvariant()
$productVersionText=$productVersionRows[0][0]
$initialMode=@(Rows 'SELECT `Property`,`Value` FROM `Property` WHERE `Property`=''HOSTAGENT_INITIAL_MODE''' 2)
$secureInitialMode=@(Rows 'SELECT `Value` FROM `Property` WHERE `Property`=''SecureCustomProperties''' 1)
$initialModeCondition=@(Rows 'SELECT `Condition`,`Description` FROM `LaunchCondition`' 2 | Where-Object { $_[0] -ceq 'REMOVE~="ALL" OR HOSTAGENT_INITIAL_MODE="Shadow" OR HOSTAGENT_INITIAL_MODE="Confirmation"' })
$initialModeChoices=@(Rows 'SELECT `Property`,`Value` FROM `RadioButton`' 2 | Where-Object { $_[0] -ceq 'HOSTAGENT_INITIAL_MODE' })
$initialModeUi=@(Rows 'SELECT `Action`,`Condition` FROM `InstallUISequence`' 2 | Where-Object { $_[0] -ceq 'InitialOperatingModeDialog' })
$initialModeControl=@(Rows 'SELECT `Type`,`Property` FROM `Control` WHERE `Dialog_`=''InitialOperatingModeDialog'' AND `Control`=''ModeChoice''' 2)
if($initialMode.Count -ne 1 -or $initialMode[0][1] -cne 'Shadow' -or $secureInitialMode.Count -ne 1 -or
    'HOSTAGENT_INITIAL_MODE' -cnotin $secureInitialMode[0][0].Split(';') -or
    'BOOTSTRAP_PRODUCT_CODE' -cnotin $secureInitialMode[0][0].Split(';') -or
    'BOOTSTRAP_OPERATION_ID' -cnotin $secureInitialMode[0][0].Split(';') -or
    'BOOTSTRAP_INITIAL_MODE' -cnotin $secureInitialMode[0][0].Split(';') -or $initialModeCondition.Count -ne 1 -or
    $initialModeUi.Count -ne 1 -or $initialModeUi[0][1] -cne 'NOT Installed AND NOT WIX_UPGRADE_DETECTED AND NOT REMOVE~="ALL" AND UILevel > 3' -or
    $initialModeControl.Count -ne 1 -or $initialModeControl[0][0] -cne 'RadioButtonGroup' -or $initialModeControl[0][1] -cne 'HOSTAGENT_INITIAL_MODE' -or
    $initialModeChoices.Count -ne 2 -or @($initialModeChoices|Where-Object { $_[1] -ceq 'Shadow' }).Count -ne 1 -or
    @($initialModeChoices|Where-Object { $_[1] -ceq 'Confirmation' }).Count -ne 1) { throw 'release_installer_initial_mode' }
Assert-HostAgentInstallerUi -Properties @(Rows 'SELECT `Property`,`Value` FROM `Property`' 2) `
    -Styles @(Rows 'SELECT `TextStyle`,`FaceName`,`Size` FROM `TextStyle`' 3) `
    -Dialogs @(Rows 'SELECT `Dialog`,`Attributes`,`Control_First`,`Control_Default`,`Control_Cancel` FROM `Dialog`' 5) `
    -Controls @(Rows 'SELECT `Dialog_`,`Control`,`Type`,`Property` FROM `Control`' 4) `
    -Events @(Rows 'SELECT `Dialog_`,`Control_`,`Event`,`Argument`,`Condition` FROM `ControlEvent`' 5) `
    -InstallUi @(Rows 'SELECT `Action`,`Condition`,`Sequence` FROM `InstallUISequence`' 3) `
    -AdminUi @(Rows 'SELECT `Action`,`Condition`,`Sequence` FROM `AdminUISequence`' 3) `
    -ListRows @(Rows 'SELECT `Property` FROM `ListBox`' 1)
$services=@(Rows 'SELECT `Name`,`StartName`,`ServiceType`,`StartType` FROM `ServiceInstall`' 4)
if ($services.Count -ne 2) { throw 'release_installer_services' }
$monitor=@($services | Where-Object { $_[0] -eq 'HostAgent' })
$helper=@($services | Where-Object { $_[0] -eq 'HostAgent.Helper' })
if ($monitor.Count -ne 1 -or $helper.Count -ne 1 -or $monitor[0][1] -ne 'NT SERVICE\HostAgent' -or $helper[0][1] -ne 'LocalSystem') { throw 'release_installer_identity' }
foreach ($service in $services) { if ($service[2] -ne '16' -or $service[3] -ne '2') { throw 'release_installer_start' } }
$controls=@(Rows 'SELECT `Name`,`Event` FROM `ServiceControl`' 2)
if ($controls.Count -ne 2 -or @($controls | Where-Object { ([int]$_[1] -band 163) -ne 163 }).Count -ne 0) { throw 'release_installer_lifecycle' }
$dependencies=@(Rows 'SELECT `ServiceInstall`,`Name`,`Dependencies` FROM `ServiceInstall`' 3)
Assert-HostAgentServiceDependencies $dependencies
$bootstrap=@(Rows "SELECT ``Type``,``Target`` FROM ``CustomAction`` WHERE ``Action``='Bootstrap'" 2)
$stageProof=@(Rows "SELECT ``Type``,``Source``,``Target`` FROM ``CustomAction`` WHERE ``Action``='StageFreshBootstrapProof'" 3)
$rollbackBootstrap=@(Rows "SELECT ``Type``,``Target`` FROM ``CustomAction`` WHERE ``Action``='RollbackBootstrap'" 2)
$prepareBootstrap=@(Rows "SELECT ``Type``,``Source``,``Target`` FROM ``CustomAction`` WHERE ``Action``='PrepareBootstrapTransaction'" 3)
$preflight=@(Rows "SELECT ``Type``,``Target`` FROM ``CustomAction`` WHERE ``Action``='ValidateInstallTree'" 2)
$sequence=@(Rows 'SELECT `Action`,`Condition`,`Sequence` FROM `InstallExecuteSequence`' 3)
$upgradeSequence=@{}
foreach ($action in @('InstallInitialize','RemoveExistingProducts','ProcessComponents','InstallFiles','InstallFinalize')) {
    $rows=@($sequence | Where-Object { $_[0] -eq $action })
    if ($rows.Count -ne 1) { throw 'release_installer_upgrade_transaction' }
    $upgradeSequence[$action]=[int]$rows[0][2]
    if ($upgradeSequence[$action] -le 0) { throw 'release_installer_upgrade_transaction' }
}
if ($upgradeSequence['InstallInitialize'] -ge $upgradeSequence['RemoveExistingProducts'] -or
    $upgradeSequence['RemoveExistingProducts'] -ge $upgradeSequence['ProcessComponents'] -or
    $upgradeSequence['RemoveExistingProducts'] -ge $upgradeSequence['InstallFiles'] -or
    $upgradeSequence['RemoveExistingProducts'] -ge $upgradeSequence['InstallFinalize']) { throw 'release_installer_upgrade_transaction' }
$preflightSequence=@($sequence | Where-Object { $_[0] -eq 'ValidateInstallTree' })
$firstWrite=@($sequence | Where-Object { $_[0] -in @('CreateFolders','InstallFiles') } | ForEach-Object { [int]$_[2] } | Sort-Object)[0]
if ($preflight.Count -ne 1 -or [int]$preflight[0][0] -ne 3073 -or $preflight[0][1] -ne 'ValidateInstallTree' -or
    $preflightSequence.Count -ne 1 -or [int]$preflightSequence[0][2] -ge $firstWrite -or $preflightSequence[0][1] -ne 'NOT REMOVE~="ALL"') { throw 'release_installer_preflight' }
if ($bootstrap.Count -ne 1 -or ([int]$bootstrap[0][0] -band 3072) -ne 3072 -or
    $bootstrap[0][1] -ne '--installer-bootstrap [BOOTSTRAP_PRODUCT_CODE] [BOOTSTRAP_OPERATION_ID] [BOOTSTRAP_INITIAL_MODE]') { throw 'release_installer_bootstrap' }
if ($stageProof.Count -ne 1 -or [int]$stageProof[0][0] -ne 3073 -or
    $stageProof[0][1] -ne 'PreflightBinary' -or $stageProof[0][2] -ne 'StageFreshBootstrapProof') { throw 'release_installer_bootstrap_proof' }
if ($rollbackBootstrap.Count -ne 1 -or ([int]$rollbackBootstrap[0][0] -band 3328) -ne 3328 -or
    ([int]$rollbackBootstrap[0][0] -band 3) -ne 2 -or
    $rollbackBootstrap[0][1] -ne '--installer-rollback [BOOTSTRAP_PRODUCT_CODE] [BOOTSTRAP_OPERATION_ID]') {
    throw 'release_installer_bootstrap_rollback'
}
if ($prepareBootstrap.Count -ne 1 -or [int]$prepareBootstrap[0][0] -ne 1 -or
    $prepareBootstrap[0][1] -ne 'PreflightBinary' -or $prepareBootstrap[0][2] -ne 'PrepareBootstrapTransaction') {
    throw 'release_installer_bootstrap_transaction_id'
}
$recovery=@(Rows 'SELECT `ServiceName`,`FirstFailureActionType`,`SecondFailureActionType`,`ThirdFailureActionType` FROM `Wix4ServiceConfig`' 4)
if ($recovery.Count -ne 2 -or @($recovery | Where-Object { $_[1] -ne 'restart' -or $_[2] -ne 'restart' -or $_[3] -ne 'none' }).Count -ne 0) { throw 'release_installer_recovery' }
$dirs=@(Rows 'SELECT `Directory` FROM `Directory`' 1)
if (@($dirs | Where-Object { $_[0] -match 'AppData|ProgramData' }).Count -ne 0) { throw 'release_installer_data_removal' }
$files=@(Rows 'SELECT `File` FROM `File`' 1)
$directoryRows=@(Rows 'SELECT `Directory`,`Directory_Parent`,`DefaultDir` FROM `Directory`' 3)
$directoryMap=@{};foreach($row in $directoryRows){$directoryMap[$row[0]]=$row}
function RelativeDirectory([string]$id) {
    if($id -eq 'ProductDirectory'){return ''}
    if(-not $directoryMap.ContainsKey($id)){throw 'release_installer_directory'}
    $row=$directoryMap[$id];$name=($row[2].Split('|') | Select-Object -Last 1)
    $parent=RelativeDirectory $row[1]
    if($parent){return $parent+'/'+$name};return $name
}
$componentRows=@(Rows 'SELECT `Component`,`Directory_` FROM `Component`' 2)
$componentMap=@{};foreach($row in $componentRows){$componentMap[$row[0]]=$row[1]}
$installedPaths=@(foreach($row in @(Rows 'SELECT `Component_`,`FileName` FROM `File`' 2)) {
    $directory=RelativeDirectory $componentMap[$row[0]]
    $name=($row[1].Split('|') | Select-Object -Last 1)
    if($directory){$directory+'/'+$name}else{$name}
})
$registryRows=@(Rows 'SELECT `Registry`,`Root`,`Key`,`Name`,`Value`,`Component_` FROM `Registry`' 6)
$autostart=@($registryRows|Where-Object {$_[1] -ceq '1' -and $_[2] -ceq 'Software\Microsoft\Windows\CurrentVersion\Run' -and $_[3] -ceq 'Host Agent'})
if($autostart.Count -ne 1 -or $autostart[0][4] -cne '"[DirDesktop]HostAgent.Desktop.exe"'){throw 'release_installer_per_user_autostart'}
$desktopDirectory=@($directoryRows|Where-Object {$_[0] -ceq 'DirDesktop' -and $_[1] -ceq 'ProductDirectory' -and $_[2].Split('|')[-1] -ceq 'Desktop'})
$productDirectory=@($directoryRows|Where-Object {$_[0] -ceq 'ProductDirectory' -and $_[1] -ceq 'ProgramFiles64Folder' -and $_[2].Split('|')[-1] -ceq 'HostAgent'})
$desktopFiles=@(Rows 'SELECT `Component_`,`FileName` FROM `File`' 2 | Where-Object {$componentMap[$_[0]] -ceq 'DirDesktop' -and $_[1].Split('|')[-1] -ceq 'HostAgent.Desktop.exe'})
if($desktopDirectory.Count -ne 1 -or $productDirectory.Count -ne 1 -or $desktopFiles.Count -ne 1 -or $autostart[0][5] -cne 'DesktopAutostart' -or $componentMap['DesktopAutostart'] -cne 'DirDesktop' -or $desktopFiles[0][0] -ceq 'DesktopAutostart'){throw 'release_installer_per_user_autostart'}
$autostartFeature=@(Rows 'SELECT `Feature_`,`Component_` FROM `FeatureComponents`' 2 | Where-Object {$_[1] -ceq 'DesktopAutostart'})
$desktopFeature=@(Rows 'SELECT `Feature_`,`Component_` FROM `FeatureComponents`' 2 | Where-Object {$_[1] -ceq $desktopFiles[0][0]})
if($autostartFeature.Count -ne 1 -or $desktopFeature.Count -ne 1 -or $autostartFeature[0][0] -cne 'MainFeature' -or $desktopFeature[0][0] -cne 'MainFeature'){throw 'release_installer_per_user_autostart'}
$eventRows=@($registryRows|Where-Object {$_[3] -ceq 'EventMessageFile' -and $_[2] -like 'SYSTEM\CurrentControlSet\Services\EventLog\Application\HostAgent.*'})
if($eventRows.Count -ne 2){throw 'release_installer_event_message_file'}
$nativeComponents=@(Rows 'SELECT `Component`,`Attributes` FROM `Component`' 2)
foreach($project in @('Service','Helper')){
    $event=@($eventRows|Where-Object {$_[1] -ceq '2' -and $_[2] -ceq ('SYSTEM\CurrentControlSet\Services\EventLog\Application\HostAgent.'+$project)})
    if($event.Count -ne 1){throw 'release_installer_event_message_file'}
    $expectedMessageFile='#%[System64Folder]mscoree.dll'
    if($project -ceq 'Service'){
        $serviceFiles=@(Rows 'SELECT `File`,`Component_`,`FileName` FROM `File`' 3 | Where-Object {$_[1] -ceq $event[0][5] -and $_[2].Split('|')[-1] -ceq 'HostAgent.Service.exe'})
        if($serviceFiles.Count -ne 1){throw 'release_installer_event_message_file'}
        $expectedMessageFile='#%[#'+$serviceFiles[0][0]+']'
    }
    if($event[0][4] -cne $expectedMessageFile){throw 'release_installer_event_message_file'}
    $component=@($nativeComponents|Where-Object {$_[0] -ceq $event[0][5]})
    if($component.Count -ne 1 -or ([int]$component[0][1] -band 256) -eq 0 -or $componentMap[$event[0][5]] -cne ('Dir'+$project)){throw 'release_installer_event_message_file'}
}
$componentRows=@(Rows 'SELECT `Component`,`KeyPath` FROM `Component`' 2)
$autostartComponent=@($componentRows|Where-Object {$_[0] -ceq $autostart[0][5]})
if($autostartComponent.Count -ne 1 -or $autostartComponent[0][1] -cne $autostart[0][0]){throw 'release_installer_per_user_autostart_keypath'}
if(@($registryRows|Where-Object {$_[1] -in @('2','-1') -and $_[2] -match 'CurrentVersion\\Run'}).Count -ne 0){throw 'release_installer_machine_autostart'}
foreach($required in @('LICENSE','docs/operations/privacy.md','docs/legal/dotnet-runtime-10.0.12-LICENSE.txt','docs/legal/dotnet-runtime-10.0.12-THIRD-PARTY-NOTICES.txt')) {
    if($required -notin $installedPaths){throw 'release_missing_notices'}
}
$conditions=@(Rows 'SELECT `Condition`,`Description` FROM `LaunchCondition`' 2)
$counterActions=@{
    PrepareCounterRead=1
    GrantCounterRead=3073
    RollbackCounterReadGrant=3329
    CommitCounterReadGrant=3585
    ReleaseCounterRead=3073
    RollbackCounterReadRelease=3329
    CommitCounterReadRelease=3585
}
$counterSequence=@{}
foreach($name in $counterActions.Keys) {
    $actions=@(Rows ("SELECT ``Type``,``Source``,``Target`` FROM ``CustomAction`` WHERE ``Action``='"+$name+"'") 3)
    $positions=@($sequence | Where-Object {$_[0] -ceq $name})
    $condition=if($name -eq 'PrepareCounterRead'){'1'}elseif($name -match 'Release'){'REMOVE~="ALL" AND NOT UPGRADINGPRODUCTCODE'}else{'NOT REMOVE~="ALL"'}
    if($actions.Count -ne 1 -or [int]$actions[0][0] -ne $counterActions[$name] -or
        $actions[0][1] -cne 'PreflightBinary' -or $actions[0][2] -cne $name -or
        $positions.Count -ne 1 -or $positions[0][1] -cne $condition -or [int]$positions[0][2] -le 0) {
        throw 'release_installer_counter_read'
    }
    $counterSequence[$name]=[int]$positions[0][2]
}
foreach($name in @('StopServices','DeleteServices','InstallServices','StartServices','PrepareBootstrapTransaction','RollbackBootstrap','PrepareFreshBootstrapProof','StageFreshBootstrapProof','Bootstrap','InstallInitialize')) {
    $positions=@($sequence|Where-Object {$_[0] -ceq $name})
    if($positions.Count -ne 1){throw 'release_installer_counter_read'}
    $counterSequence[$name]=[int]$positions[0][2]
}
foreach($chain in @(
    @('PrepareCounterRead','InstallInitialize'),
    @('StopServices','RollbackCounterReadRelease','ReleaseCounterRead','CommitCounterReadRelease','DeleteServices'),
    @('InstallServices','PrepareBootstrapTransaction','RollbackBootstrap','PrepareFreshBootstrapProof','StageFreshBootstrapProof','Bootstrap','RollbackCounterReadGrant','GrantCounterRead','CommitCounterReadGrant','StartServices')
)) {
    for($i=1;$i -lt $chain.Count;$i++) {
        if($counterSequence[$chain[$i-1]] -ge $counterSequence[$chain[$i]]){throw 'release_installer_counter_read'}
    }
}
if(@($conditions|Where-Object {$_[0] -ceq 'NOT DISABLEROLLBACK AND NOT RollbackDisabled'}).Count -ne 1) {
    throw 'release_installer_counter_read'
}
$guarded=@($conditions | Where-Object { $_[0] -eq 'Installed OR WIX_UPGRADE_DETECTED OR (NOT EXISTING_MONITOR AND NOT EXISTING_HELPER)' }).Count -eq 1
if (-not $guarded) { throw 'release_installer_existing_services_guard' }
$devGuard=@($conditions | Where-Object { $_[0] -like '*DEV_MACHINE_GUID*' }).Count -eq 1
if ($DevVm -and -not $devGuard) { throw 'release_installer_dev_vm_guard' }
$devMatches=$false
if($ArtifactOnly){$devMatches=$null}
if($SubmissionPreview -or $UnsignedBeta){
    $properties=@(Rows 'SELECT `Property`,`Value` FROM `Property`' 2)
    Assert-HostAgentSubmissionPreviewTables $conditions $properties
}
if($devGuard -and -not $ArtifactOnly){
    # Read-only MSI session: evaluate the actual condition with Windows' own
    # ComputerName property and the local identity value; no install actions.
    $session=$installer.OpenPackage((Join-Path ([IO.Path]::GetFullPath($PackagePath)) 'HostAgent.msi'),1)
    $session.Property('DEV_MACHINE_GUID')=(Get-ItemProperty -LiteralPath 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography' -Name MachineGuid).MachineGuid
    $condition=@($conditions | Where-Object { $_[0] -like '*DEV_MACHINE_GUID*' })[0][0]
    $devMatches=$session.EvaluateCondition($condition) -eq 1
}
if ($DevVm -and -not $devMatches) { throw 'release_installer_dev_vm_identity' }
$devIdentityStatus=if($ArtifactOnly){'NOTRUN'}elseif($devGuard -and $devMatches){'VERIFIED'}elseif($devGuard){'MISMATCH'}else{'NOT_APPLICABLE'}
$shortcuts=@(Rows 'SELECT `Name`,`Directory_` FROM `Shortcut`' 2)
$desktopShortcuts=@($shortcuts | Where-Object { $_[0].Split('|')[-1] -eq 'Host Agent' -and $_[1] -eq 'ProgramMenuFolder' })
if($installedPaths -contains 'Desktop/HostAgent.Desktop.exe' -and ($desktopShortcuts.Count -ne 1 -or @($shortcuts|Where-Object {$_[1] -match 'Startup'}).Count -ne 0)){throw 'release_installer_desktop_shortcut'}
@{valid=$true;productCode=$productCodeText;upgradeCode=$upgradeCodeText;productVersion=$productVersionText;monitorAccount=$monitor[0][1];helperAccount=$helper[0][1];serviceCount=2;bootstrapIsSystemDeferred=$true;precopyValidationIsSystemDeferred=$true;counterReadTransactionGuarded=$true;uninstallPreservesData=$true;recoveryServiceCount=$recovery.Count;fileCount=$files.Count;installedPaths=$installedPaths;existingServicesGuarded=$guarded;devVmGuard=$devGuard;devVmIdentityMatches=$devMatches;devVmIdentityStatus=$devIdentityStatus;artifactOnly=[bool]$ArtifactOnly;submissionPreview=[bool]$SubmissionPreview;unsignedBeta=[bool]$UnsignedBeta;desktopShortcutCount=$desktopShortcuts.Count;perUserAutostart=$true} | ConvertTo-Json -Compress
