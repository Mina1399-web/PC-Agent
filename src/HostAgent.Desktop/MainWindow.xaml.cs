using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Collectors;
using HostAgent.NotificationCenter.Persistence;
using HostAgent.PowerDiagnostics;
using HostAgent.PowerDiagnostics.Providers;

namespace HostAgent.Desktop;

public partial class MainWindow:Window
{
    private readonly DashboardController _controller;
    private readonly IDiskHealthReader _diskHealthReader;
    private readonly INvmeOsStatusReader _nvmeOsStatusReader;
    private NvmeOsStatusReport? _nvmeOsStatusReport;
    private readonly IProcessIdentityReadbackReader _processIdentityReadbackReader;
    private readonly Func<WindowsArea, WindowsInventory> _readWindowsInventory;
    private readonly IStartupEntryManager _startupEntryManager;
    private bool _startupChangePending;
    private StartupEntryTarget? _startupReceiptTarget;
    private LocalChangePresentation? _startupReceipt;
    private readonly Func<string, bool>? _confirmStartupChange;
    private readonly Action<string> _launchExternalUri;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim _windowsInventoryGate=new(1,1);
    private int _windowsInventoryRequest;
    private WindowsInventory? _windowsInventory;
    private string? _cleanupDrive;
    private ViewIncident? _recoveryIncident;
    private ServiceRecoveryReadback? _serviceRecoveryReadback;
    private Guid? _serviceRecoveryExpectedRequestId;
    private bool _guidedActionRunning;
    private Func<string>? _windowsActionText;
    private Func<string>? _smartText;
    private readonly CancellationTokenSource _closing=new();
    private readonly SemaphoreSlim _reading=new(1,1);
    private readonly DispatcherTimer _timer=new(){Interval=TimeSpan.FromSeconds(15)};
    private readonly System.Windows.Forms.NotifyIcon _tray=new(){Text="Host Agent",Icon=System.Drawing.SystemIcons.Information};
    private readonly Func<bool>? _confirmDeveloperMode;
    private ViewMetric[] _cpuHistory=[],_memoryHistory=[];
    private bool _memoryHistoryLoaded;
    private ViewIncidentDetail? _selectedDetail;
    private ViewWerEvent? _selectedWerEvent;
    private string? _selectedOperationIncidentId;
    private int _detailRequestVersion;
    private readonly OperationObservation _observation=new();
    public DesktopLocalization Localization { get; }
    private bool _hasRefreshed, _refreshFailed, _detailLoading;
    private DesktopMode _desktopMode=DesktopMode.Standard;
    private bool _developerConsentOpen;
    private bool _modePreferenceUnavailable, _childWorkflowPending, _maintenanceWindowOpen;
    private DesktopRoute _lastStandardTab = DesktopRoute.Situation;
    private Func<string>? _comparisonText;
    private DashboardSnapshot? _renderedView;
    private ViewDefenderStatus? _defenderStatus;
    private ViewFirewallPosture? _firewallPosture;
    private ViewSecureBootStatus? _secureBootStatus;
    private ViewTpmBitLockerStatus? _tpmBitLockerStatus;
    private string _renderedState="disconnected";
    private string T(string source, params object?[] args) => Localization.Text(source, args);
    private LocalizedMessages Messages => new(Localization);

    public MainWindow(DashboardController controller) : this(controller, DesktopLocalization.ForCurrentUser()) { }
    public MainWindow(DashboardController controller, DesktopLocalization localization) : this(controller, localization, null) { }
    public MainWindow(DashboardController controller, DesktopLocalization localization, IDiskHealthReader? diskHealthReader)
        : this(controller, localization, diskHealthReader, WindowsAdministration.Read) { }
    internal MainWindow(DashboardController controller, DesktopLocalization localization, IDiskHealthReader? diskHealthReader,
        Func<WindowsArea, WindowsInventory> readWindowsInventory, Func<bool>? confirmDeveloperMode=null,
        IProcessIdentityReadbackReader? processIdentityReadbackReader=null, Action<string>? launchExternalUri=null,
        Func<DateTimeOffset>? utcNow=null, IStartupEntryManager? startupEntryManager=null, Func<string,bool>? confirmStartupChange=null,
        INvmeOsStatusReader? nvmeOsStatusReader=null)
    {
        Localization=localization;
        _confirmDeveloperMode=confirmDeveloperMode;
        try{_desktopMode=Localization.ReadDesktopMode();}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {_desktopMode=DesktopMode.Standard;_modePreferenceUnavailable=true;}
        _diskHealthReader = diskHealthReader ?? new WindowsDiskHealthReader();
        _nvmeOsStatusReader = nvmeOsStatusReader ?? new WindowsNvmeOsStatusReader();
        _processIdentityReadbackReader = processIdentityReadbackReader ?? new WindowsProcessIdentityReadbackReader();
        _readWindowsInventory=readWindowsInventory;
        _startupEntryManager=startupEntryManager??StartupEntryManager.Default;
        _confirmStartupChange=confirmStartupChange;
        _launchExternalUri=launchExternalUri??LaunchExternalUri;
        _utcNow=utcNow??(()=>DateTimeOffset.UtcNow);
        InitializeComponent();_controller=controller;
        SubsystemView.LocalNotificationSnapshotSource = () => _controller.Snapshot;
        SubsystemView.LocalNotificationStateSource = () => _controller.State;
        SubsystemView.LocalNotificationClock = _utcNow;
        SubsystemView.LocalNotificationClosing = () => _closing.IsCancellationRequested;
        SubsystemView.LoadRamProcessLoadAsync = async snapshot =>
        {
            if (!ReferenceEquals(snapshot, _controller.Snapshot)) return null;
            var load = await _controller.ReadAsync<ViewProcessLoad>("process-load", new { }, _closing.Token);
            return ReferenceEquals(snapshot, _controller.Snapshot)
                && load is { TopRam.Count: <= 10, RamState: not null } ? load : null;
        };
        SubsystemView.LoadNetworkDiagnosticsAsync = ReadNetworkDiagnosticsForSnapshot;
        var powerDiagnosticsService = new PowerDiagnosticsService(new WindowsPowerDataProvider(), _utcNow,
            IsOrbitPowerExecutionContextValid);
        SubsystemView.PowerDiagnosticsService = powerDiagnosticsService;
        SubsystemView.OrbitPowerPreviewClock = _utcNow;
        SubsystemView.OrbitPowerControlConnected = () => HasCurrentOrbitPowerDashboard(_controller.CurrentContext, _utcNow(), _closing.IsCancellationRequested);
        SubsystemView.OrbitPowerKillSwitchActive = () => _controller.CurrentContext.Snapshot?.KillSwitch != false;
        SubsystemView.LoadOrbitPowerDiagnosticsAsync = async () =>
        {
            var snapshot = await powerDiagnosticsService.RefreshAsync(_closing.Token);
            var catalog = await powerDiagnosticsService.ReadPlanCatalogSnapshotAsync(_closing.Token);
            return new OrbitPowerDiagnosticsLoad(snapshot, catalog);
        };
        SubsystemView.LoadDiskHistoryAsync = ReadOrbitDiskHistory;
        SubsystemView.IncidentEvidenceRequested = OpenRamIncidentEvidence;
        SubsystemView.GuidedActionRequested = OpenManagementArea;
        SubsystemView.NetworkToolsRequested = () => OpenManagementArea(WindowsArea.Network);
        SubsystemView.DiskMaintenanceRequested = OpenGeneralMaintenance;
        SubsystemView.DiskCleanupRequested = OpenDiskCleanup;
        SubsystemView.OrbitCenterRequested = route => NavigateTo(route);
        SubsystemView.GuidedRecommendationsRequested = OpenGuidedRecommendations;
        SubsystemView.WindowsAreaRequested = OpenManagementArea;
        SubsystemView.HardwareManagementRequested = OpenHardwareDetails;
        SubsystemView.DeviceCenterRequested = OpenDeviceCenter;
        SubsystemView.AutomationSimulationRequested = OpenAutomationSimulation;
        SubsystemView.HardwareInventoryReadRequested = () => _ = LoadHardwareInventory();
        SystemHardwareInventoryView.ReadRequested += (_, _) => _ = LoadHardwareInventory();
        SubsystemView.SecurityDetailsRequested = OpenSecurityDetails;
        Localization.Apply(this);
        InitializeDesign();
        ApplyDesktopMode();
        OperationChoice.SelectionChanged += OperationChoiceChanged;
        AliasInput.TextChanged += OperationFieldsChanged;
        PidInput.TextChanged += OperationFieldsChanged;
        TicksInput.TextChanged += OperationFieldsChanged;
        WindowsInventoryGrid.SelectionChanged += WindowsInventorySelectionChanged;
        LanguageChoice.ItemsSource=DesktopLocalization.Languages;
        LanguageChoice.SelectedValue=Localization.LanguageCode;
        LanguageChoice.SelectionChanged+=LanguageSelected;
        SizeChanged+=(_,_)=>MetricsGrid.Columns=ActualWidth<1050?2:4;
        var menu=new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(T("OpenDashboard"),null,(_,_)=>Dispatcher.Invoke(ShowDashboard));
        menu.Items.Add(T("ExitDashboard"),null,(_,_)=>Dispatcher.Invoke(Close));
        _tray.ContextMenuStrip=menu;
        _tray.DoubleClick+=(_,_)=>Dispatcher.Invoke(ShowDashboard);
        _timer.Tick+=async(_,_)=>{RenderNvmeOsStatus();await Refresh();};
        Loaded+=async(_,_)=>{_timer.Start();await Refresh();};
        Localization.Changed+=LanguageChanged;
        Closed+=(_,_)=>{Localization.Changed-=LanguageChanged;_timer.Stop();_closing.Cancel();_tray.Dispose();};
        ProcessRankingChoice.SelectionChanged+=ProcessRankingChanged;
        ProcessGrid.SelectionChanged+=(_,_)=>
        {
            var process=ProcessGrid.SelectedItem as ViewProcess;
            PidInput.Text=process?.Pid.ToString(CultureInfo.InvariantCulture)??"";
            TicksInput.Text=process?.StartTimeUtcTicks?.ToString(CultureInfo.InvariantCulture)??"";
        };
    }

    private bool IsOrbitPowerExecutionContextValid()
    {
        try
        {
            var context = _controller.CurrentContext;
            return HasCurrentOrbitPowerDashboard(context, _utcNow(), _closing.IsCancellationRequested) &&
                context.Snapshot?.KillSwitch == false;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    internal static bool HasCurrentOrbitPowerDashboard(DashboardControllerContext context, DateTimeOffset now, bool closing) =>
        !closing && context.SnapshotGeneration == context.StateGeneration && context.State == "connected" &&
        context.Snapshot is { } snapshot &&
        ViewFreshness.IsFresh(snapshot.GeneratedAtUtc, now);

    internal async Task InitializeNotificationPreferencesAsync()
    {
        try
        {
            var initializer = LocalNotificationPreferenceStoreInitializer.ForCurrentUser(TimeSpan.FromSeconds(5));
            var result = await initializer.InitializeAsync(_closing.Token);
            if (_closing.IsCancellationRequested) return;
            if (!result.Succeeded || result.Store is null)
            {
                SubsystemView.ShowNotificationPreferenceInitializationFailure(result.Code);
                return;
            }

            SubsystemView.NotificationPreferenceTarget = LocalNotificationPreferenceStoreInitializer.CurrentUserTarget;
            SubsystemView.NotificationPreferencePersistence = new NotificationPreferenceCoordinator(result.Store);
            await SubsystemView.LoadNotificationPreferencesAsync(_closing.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!_closing.IsCancellationRequested)
                SubsystemView.ShowNotificationPreferenceInitializationFailure(PersistenceCodes.Unavailable);
        }
    }

    private void LanguageSelected(object sender, SelectionChangedEventArgs e)
    {
        if(LanguageChoice.SelectedValue is not string code)return;
        try {Localization.SelectLanguage(code);}
        catch
        {
            LanguageChoice.SelectedValue=Localization.LanguageCode;
            Messages.Show(this,T("CouldNotSaveTheLanguageThePreviousSelectionRemainsInEffect"));
        }
    }
    private void LanguageChanged(object? sender, EventArgs e)
    {
        Localization.Apply(this);
        UpdateShellNavigation();
        UpdateDesktopModeControls();
        UpdateThemeLabel();
        LanguageChoice.SelectedValue=Localization.LanguageCode;
        _tray.ContextMenuStrip!.Items[0].Text=T("OpenDashboard");
        _tray.ContextMenuStrip.Items[1].Text=T("ExitDashboard");
        if(_hasRefreshed)RenderSnapshot(_renderedView,false);
        else SubsystemView.Render(null, Localization, DateTimeOffset.UtcNow);
        _windowsInvestigationAnnouncementState = null;
        RenderWindowsInvestigation();
        if(!_hasRefreshed)RenderHardwareInventory();
        if(_comparisonText is not null)ComparisonText.Text=_comparisonText();
        if(_smartText is not null)SmartResultText.Text=_smartText();
        RenderNvmeOsStatus();
        RenderWindowsInventory();
        if(_windowsActionText is not null)WindowsActionStatus.Text=_windowsActionText();
        RenderDetail();
        RenderSelectedIncidentSummary();
        foreach(var grid in new[]{DisksGrid,ProcessGrid,HealthGrid,ServicesGrid,IncidentsGrid})grid.Items.Refresh();
    }

    internal DesktopMode CurrentDesktopMode=>_desktopMode;
    internal bool DeveloperFeaturesEnabled=>DesktopModePolicy.CanOpenDeveloperSurface(_desktopMode);

    private void ApplyDesktopMode()
    {
        var developer=DeveloperFeaturesEnabled;
        SubsystemView.CanOpenNetworkTools=developer;
        SubsystemView.CanOpenDiskCleanup=developer;
        if(DashboardTabs.SelectedItem is TabItem active &&
            !DesktopModePolicy.CanNavigateTo(active.Tag as DesktopRoute?, _desktopMode))
            NavigateTo(_lastStandardTab,focus:false);
        foreach(var tab in DashboardTabs.Items.OfType<TabItem>())
        {
            var route=tab.Tag as DesktopRoute?;
            tab.IsEnabled=DesktopModePolicy.CanNavigateTo(route,_desktopMode);
            if(route is {} named && DesktopModePolicy.IsDeveloperTab(named))
                tab.ToolTip=tab.IsEnabled?null:T("DeveloperModeRequired");
        }
        if(developer)_lastStandardTab=DesktopRoute.Situation;
        UpdateDesktopModeControls();
        UpdateOperationReadiness();
    }

    private void UpdateDesktopModeControls()
    {
        var modeText=T(DeveloperFeaturesEnabled?"DesignModeDeveloperActive":"DesignModeStandardActive");
        DesktopModeButton.Content=modeText;
        System.Windows.Automation.AutomationProperties.SetName(DesktopModeButton,modeText);
        DesktopModeButton.ToolTip=_modePreferenceUnavailable?T("ModePreferenceSaveFailed"):
            DeveloperFeaturesEnabled?T("ReturnToStandardMode"):T("DeveloperModeConsent");
    }

    // Shell route buttons and Situation action tiles share one handler so a
    // click reuses the existing NavigateTo route gate for the matching tab.
    private void ShellNavClick(object sender,RoutedEventArgs e)
    {
        if(sender is not Button { Tag: DesktopRoute route })return;
        if(FindTab(route)is not{}tab||!tab.IsEnabled)return;
        NavigateTo(route);
        if(route == DesktopRoute.System) LoadHardwareInventoryOnExplicitEntry();
        if(route == DesktopRoute.Situation) SubsystemView.FocusSelectedArea();
    }

    private void DesktopModeClick(object sender,RoutedEventArgs e)
        =>RequestDesktopMode(DeveloperFeaturesEnabled?DesktopMode.Standard:DesktopMode.Developer);

    internal bool RequestDesktopMode(DesktopMode mode)
    {
        if(mode==_desktopMode)return true;
        if(!DesktopModePolicy.CanChangeMode(_childWorkflowPending,_guidedActionRunning,_maintenanceWindowOpen))
        {Messages.Show(this,T("ModeChangeBlockedWhileActionRuns"));return false;}
        if(mode==DesktopMode.Developer)
        {
            if(_developerConsentOpen)return false;
            _developerConsentOpen=true;
            bool accepted;
            try
            {
                accepted=_confirmDeveloperMode?.Invoke()??Messages.Show(this,T("DeveloperModeConsent"),T("EnableDeveloperMode"),
                    MessageBoxButton.OKCancel,MessageBoxImage.Information)==MessageBoxResult.OK;
            }
            finally { _developerConsentOpen=false; }
            if(!accepted)return false;
        }
        try{Localization.SaveDesktopMode(mode);}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {Messages.Show(this,T("ModePreferenceSaveFailed"));return false;}
        _desktopMode=mode;_modePreferenceUnavailable=false;
        if(mode==DesktopMode.Standard)
        {
            WindowsDiagnosis.Text="";WindowsActionStatus.Text="";
            RouteTitleText.Focus();
        }
        ApplyDesktopMode();
        RenderTriage(_renderedView);
        RenderDetail();
        foreach(var grid in new[]{HealthGrid,ServicesGrid,IncidentsGrid})grid.Items.Refresh();
        return true;
    }

    private bool RequireDeveloperMode()
    {
        if(DeveloperFeaturesEnabled)return true;
        Messages.Show(this,T("DeveloperModeRequired"));
        return false;
    }
    private async Task Refresh()
    {
        if(!await _reading.WaitAsync(0))return;
        RefreshButton.IsEnabled=false;
        _defenderStatus=null;
        _firewallPosture=null;
        _secureBootStatus=null;
        _tpmBitLockerStatus=null;
        SubsystemView.SetGpuEngineStatus(null);
        SubsystemView.SetSecuritySources(null, null, null);
        RenderDefenderStatus();
        RenderFirewallPosture();
        try
        {
            // Mark only the controller-owned temporary cache gap. Its final state must distinguish
            // a successful ordinary refresh from a genuine lost/stale connection.
            SubsystemView.BeginLocalNotificationDashboardRefresh();
            try { await _controller.RefreshAsync(_closing.Token); }
            finally { SubsystemView.EndLocalNotificationDashboardRefresh(); }
            var view=_controller.Snapshot;
            _renderedView=view;_renderedState=_controller.State;
            _hasRefreshed=true;_refreshFailed=false;
            RenderSnapshot(view,true);
            SubsystemView.RequestLocalNotificationControllerRefresh();
            if(view is not null)
            {
                var defenderStatus=await _controller.ReadAsync<ViewDefenderStatus>("defender-status",new{},_closing.Token);
                var firewallPosture=await _controller.ReadAsync<ViewFirewallPosture>("firewall-posture",new{},_closing.Token);
                var secureBootStatus=await _controller.ReadAsync<ViewSecureBootStatus>("secure-boot-status",new{},_closing.Token);
                var tpmBitLockerStatus=await _controller.ReadAsync<ViewTpmBitLockerStatus>("tpm-bitlocker-status",new{},_closing.Token);
                var gpuEngineStatus=await _controller.ReadAsync<ViewGpuEngineStatus>("gpu-engine-status",new{},_closing.Token);
                var cpuHistory=await _controller.ReadAsync<ViewMetric[]>("history",new{metric="cpu"},_closing.Token)??[];
                var memoryHistory=await _controller.ReadAsync<ViewMetric[]>("history",new{metric="memory"},_closing.Token);
                // Publish the batch only after the remaining refresh reads finish and its
                // overview is still current. Both security surfaces share this actual clock.
                var securityNow=DateTimeOffset.UtcNow;
                if(!ViewFreshness.IsFresh(view.GeneratedAtUtc,securityNow))
                {
                    _renderedView=null; _renderedState="stale";
                    RenderSnapshot(null,false);
                }
                else
                {
                    _defenderStatus=defenderStatus; _firewallPosture=firewallPosture;
                    _secureBootStatus=secureBootStatus; _tpmBitLockerStatus=tpmBitLockerStatus;
                    RenderDefenderStatus(securityNow);
                    RenderFirewallPosture(securityNow);
                    SubsystemView.SetSecuritySources(defenderStatus, firewallPosture, secureBootStatus, tpmBitLockerStatus, securityNow);
                    SubsystemView.SetGpuEngineStatus(gpuEngineStatus);
                    _cpuHistory=cpuHistory;
                    _memoryHistoryLoaded=memoryHistory is not null;
                    _memoryHistory=memoryHistory??[];
                    SubsystemView.SetRamHistory(_memoryHistory,_memoryHistoryLoaded);
                    DrawChart();
                }
            }
        }
        catch(OperationCanceledException) when(_closing.IsCancellationRequested){}
        catch {_hasRefreshed=true;_refreshFailed=true;_renderedView=null;_renderedState=_controller.State;RenderSnapshot(null,false);SubsystemView.RequestLocalNotificationControllerRefresh();}
        finally
        {
            RefreshButton.IsEnabled=true;
            _reading.Release();
            RenderWindowsInvestigation();
        }
        await RefreshVisibleProcessRanking();
    }
    private void RenderSnapshot(DashboardSnapshot? view,bool replaceRows)
    {
            var now=DateTimeOffset.UtcNow;
            if(view is not null && !ViewFreshness.IsFresh(view.GeneratedAtUtc,now))
            {
                view=null;
                _renderedState="stale";
            }
            if(view is null)
            {
                _defenderStatus=null; _firewallPosture=null; _secureBootStatus=null; _tpmBitLockerStatus=null;
                SubsystemView.SetSecuritySources(null, null, observedNow: now);
                SubsystemView.SetGpuEngineStatus(null);
            }
            RenderHardwareInventory();
            RenderDeviceHealth();
            SetDataTooltips(view,now);
            RenderDesignMetrics(view);
            RenderWindowsDiagnosis(view);
            HealthSummaryText.Text=HealthSummary.Describe(view,Localization.Culture);
            if(view is null)
            {
                StatusText.Text=_renderedState=="stale"?T("ServiceDataIsOutOfDateTheCurrentStatusIsUnavailableTryRefresh"):T("TheLocalServiceIsUnavailableMakeSureAVersionOfHostAgentThatSupportsT");
                StatusBanner.Background=(Brush)FindResource("ErrorSurfaceBrush");
                StatusText.Foreground=(Brush)FindResource("ErrorBrush");
                CpuText.Text=MemoryText.Text=UptimeText.Text=IncidentCountText.Text="—";NetworkText.Text=T("NetworkDataUnavailable");
                SystemCpuText.Text=SystemMemoryText.Text=SystemUptimeText.Text=SystemIncidentCountText.Text="—";
                SystemEvidenceMetaText.Text=T("DesignEvidenceSourceUnavailable");
                _defenderStatus=null; RenderDefenderStatus();
                _firewallPosture=null; RenderFirewallPosture();
                DisksGrid.ItemsSource=ProcessGrid.ItemsSource=HealthGrid.ItemsSource=ServicesGrid.ItemsSource=null;
                DiskHealthText.Text=DiskIoEvidenceText.Text=DiskIoEvidenceTechnicalText.Text="";
                RenderIncidentOverview(null, replaceRows);
                SetEmptyStates(null);
                _diskHistoryVersion++;
                _diskHistory=null;
                _diskHistoryLoading=false;
                _cpuHistory=[];_memoryHistory=[];_memoryHistoryLoaded=false;SubsystemView.SetRamHistory([],false);DrawChart();RecommendationsPanel.Children.Clear();OperationButton.IsEnabled=false;
                SubsystemView.SetRecommendationSummary(new(null, now, T("OrbitRecommendationsSummaryUnavailable"), 0, []));
                RecommendationsPanel.Children.Add(Notice(T("RecommendationsAreUnavailableWithoutCurrentMeasurementsCheckTheLocal")));
                OperationHintText.Text=T("ActionsAreBlockedTheCurrentServiceStatusIsUnavailable");
                _selectedDetail=null;UpdateIncidentReportPreview();DetailText.Text=T("DetailsAreUnavailableAPreviousStatusIsNotCurrentEvidence");return;
            }
            var limited=view.Degraded || (view.DataState is {} data &&
                new[]{data.Cpu,data.Memory,data.Uptime,data.Disks,data.Processes,data.Services,data.Network}
                    .Any(state=>!state.HasCurrentData(now)||state.Status=="partial"));
            if(view.DataState is null && (CurrentDisplayMetric(view.Cpu,null,now) is null
                || CurrentDisplayMetric(view.Memory,null,now,allowLegacyZero:false) is null))limited=true;
            StatusText.Text=T("KillSwitch",(limited?T("PartialTelemetryLimitations"):T("MonitoringIsRunning")),TechnicalText.Format(view.Mode,Localization.Culture),(view.ReadOnly?T("ReadOnly"):T("ActionsRequireApproval")),(view.KillSwitch?T("On"):T("Off")),view.GeneratedAtUtc.ToLocalTime());
            StatusBanner.Background=(Brush)FindResource(limited?"WarningSurfaceBrush":"GreenSurfaceBrush");
            StatusText.Foreground=(Brush)FindResource(limited?"WarningBrush":"GreenBrush");
            CpuText.Text=Percent(CurrentDisplayMetric(view.Cpu,view.DataState?.Cpu,now));
            MemoryText.Text=Percent(CurrentDisplayMetric(view.Memory,view.DataState?.Memory,now,allowLegacyZero:false));
            UptimeText.Text=(view.DataState?.Uptime.HasCurrentData(now)??true) && view.Uptime is {} up && ViewFreshness.IsFresh(up.AtUtc,now) && up.Value is >=0 and <= int.MaxValue*86400d?up.Value>=86400?T("UptimeDays",(int)(Math.Max(0,up.Value)/86400),(int)(Math.Max(0,up.Value)/3600)%24,(int)(Math.Max(0,up.Value)/60)%60):T("UptimeHours",(int)(Math.Max(0,up.Value)/3600),(int)(Math.Max(0,up.Value)/60)%60):"—";
            IncidentCountText.Text=view.Incidents.Count(x=>x.State!="Resolved").ToString(Localization.Culture);
            SystemCpuText.Text=CpuText.Text;SystemMemoryText.Text=MemoryText.Text;SystemUptimeText.Text=UptimeText.Text;
            SystemIncidentCountText.Text=IncidentCountText.Text;
            SystemEvidenceMetaText.Text=T("DesignEvidenceSourceAndTime",view.GeneratedAtUtc.ToLocalTime());
            RenderDefenderStatus();
            RenderFirewallPosture();
            NetworkText.Text=view.ConnectedAdapters is >=0 and {} count && (view.DataState?.Network.HasCurrentData(now)??true)
                ?T("NetworkActiveAdaptersThisDoesNotVerifyInternetAccess",count):T("NetworkDataUnavailable");
            if(view.DataState?.Network is {Status:not "available"} networkState)
                NetworkText.Text+="\n"+DescribeData(networkState,now);
            if(replaceRows)
            {
            DisksGrid.ItemsSource=view.Disks;HealthGrid.ItemsSource=view.Health;ServicesGrid.ItemsSource=view.Services;
            RenderProcessRanking(view,true);
            SetEmptyStates(view);
            }
            DiskHealthText.Text=DescribeDiskHealth(view.DiskHealth??[],view.DiskHealthState);
            DiskIoEvidenceText.Text=DescribeDiskIoSummary(view.DiskIoDiagnostics);
            DiskIoEvidenceTechnicalText.Text=DescribeDiskIoDetails(view.DiskIoDiagnostics);
            RenderIncidentOverview(view, replaceRows);
            SetEmptyStates(view);
            UpdateOperationReadiness();
            RenderRecommendations(view);
            DrawChart();
            if(_refreshFailed){StatusText.Text=T("CouldNotRefreshTheDataAnotherAttemptWillRunAutomatically");UpdateOperationReadiness();}
    }
    private void RenderDefenderStatus(DateTimeOffset? observedNow = null)
    {
        var status = _defenderStatus;
        var state = SituationSubsystemView.DefenderOrbitState(status, observedNow ?? DateTimeOffset.UtcNow);

        DefenderStatusText.Text = T(state switch
        {
            "active" => "DefenderStatusActive",
            "passive" => "DefenderStatusPassive",
            "disabled" => "DefenderStatusDisabled",
            "partial" => "DefenderStatusPartial",
            "access_denied" => "DefenderStatusAccessDenied",
            "stale" => "DefenderStatusStale",
            "unknown" => "OrbitSecurityUnknown",
            _ => "DefenderStatusUnavailable"
        });
        DefenderEvidenceMetaText.Text = status is null
            ? T("DefenderEvidenceUnavailable")
            : T("DefenderEvidenceMeta",
                status.Source,
                status.ObservedAtUtc?.ToLocalTime().ToString("G", Localization.Culture) ?? T("DataTrustNoTime"),
                status.Reason is null ? "" : T("DefenderStatusReason", LocalizeDefenderReason(status.Reason)));
    }
    private string LocalizeDefenderReason(string reason) => T(reason switch
    {
        "sample_expired" => "DefenderReasonSampleExpired",
        "invalid_sample" => "DefenderReasonInvalidSample",
        "protection_not_enabled" => "DefenderReasonProtectionNotEnabled",
        "status_fields_missing_or_invalid" => "DefenderReasonFieldsInvalid",
        "access_denied" => "DefenderReasonAccessDenied",
        "waiting_for_sample" => "DefenderReasonWaitingForSample",
        "read_timeout" or "timeout" => "DefenderReasonReadTimeout",
        _ => "DefenderReasonUnavailable"
    });
    private void RenderFirewallPosture(DateTimeOffset? observedNow = null)
    {
       var posture = _firewallPosture;
       var state = SituationSubsystemView.FirewallOrbitState(posture, observedNow ?? DateTimeOffset.UtcNow);
       FirewallStatusText.Text = T(state switch
       {
           "available" => "FirewallStatusAvailable",
           "partial" => "FirewallStatusPartial",
           "access_denied" => "FirewallStatusAccessDenied",
           "stale" => "FirewallStatusStale",
           "unknown" => "FirewallStatusUnknown",
           _ => "FirewallStatusUnavailable"
       });
       var showProfiles = posture is not null && (state is "available" or "partial") && posture.Profiles.Count > 0;
       FirewallProfilesText.Text = showProfiles
           ? string.Join(Environment.NewLine, posture!.Profiles.Select(profile =>
               T("FirewallProfileLine", T("FirewallProfile_" + profile.Profile),
                   profile.Reason == "access_denied" ? T("FirewallProfileAccessDenied") :
                   profile.LocalEnabled is true ? T("FirewallProfileEnabled") :
                   profile.LocalEnabled is false ? T("FirewallProfileDisabled") : T("FirewallProfileUnknown"))))
           : T("FirewallProfilesUnavailable");
       FirewallEvidenceMetaText.Text = posture is null
           ? T("FirewallEvidenceUnavailable")
           : T("FirewallEvidenceMeta", posture.Source, posture.Scope,
               posture.ObservedAtUtc?.ToLocalTime().ToString("G", Localization.Culture) ?? T("DataTrustNoTime"),
               posture.Reason is null ? "" : T("FirewallStatusReason", LocalizeFirewallReason(posture.Reason)));
    }
    private string LocalizeFirewallReason(string reason) => T(reason switch
    {
       "sample_expired" => "FirewallReasonSampleExpired",
       "invalid_sample" => "FirewallReasonInvalidSample",
       "access_denied" => "FirewallReasonAccessDenied",
       "waiting_for_sample" => "FirewallReasonWaitingForSample",
       "read_timeout" or "timeout" => "FirewallReasonReadTimeout",
       "no_active_profiles" => "FirewallReasonNoActiveProfiles",
       "unknown_profile_bits" => "FirewallReasonUnknownProfileBits",
       "profile_read_incomplete" => "FirewallReasonProfileReadIncomplete",
       "service_unavailable" => "FirewallReasonServiceUnavailable",
       "unsupported_source" => "FirewallReasonUnsupportedSource",
       _ => "FirewallReasonUnavailable"
    });
    private async void SmartClick(object sender, RoutedEventArgs e)
    {
        if (!SmartReadButton.IsEnabled) return;
        SmartReadButton.IsEnabled = false;
        try
        {
            var result = await _diskHealthReader.ReadAsync(_closing.Token);
            _smartText = () => result.Devices.Count == 0 ? T("SmartPredictionUnavailable") : string.Join(Environment.NewLine,
                result.Devices.Select(item => T(item.Status == "FailurePredicted" ? "SmartFailurePredicted" :
                    item.Status == "NoFailurePredicted" ? "SmartNoFailurePredicted" : "SmartDeviceUnavailable", item.DeviceId)));
            SmartResultText.Text = _smartText();
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch { _smartText = () => T("SmartPredictionUnavailable"); SmartResultText.Text = _smartText(); }
        finally { SmartReadButton.IsEnabled = true; }
    }
    private async void NvmeOsStatusClick(object sender, RoutedEventArgs e)
    {
        if (!NvmeOsStatusReadButton.IsEnabled) return;
        NvmeOsStatusReadButton.IsEnabled = false;
        _nvmeOsStatusReport = null;
        NvmeOsStatusResultText.Text = T("NvmeOsStatusReading");
        try
        {
            var report = await _nvmeOsStatusReader.ReadAsync(_closing.Token);
            if (!_closing.IsCancellationRequested) { _nvmeOsStatusReport = report; RenderNvmeOsStatus(); }
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch
        {
            if (!_closing.IsCancellationRequested)
            {
                _nvmeOsStatusReport = new(NvmeOsStatus.Unknown, _utcNow(), []);
                RenderNvmeOsStatus();
            }
        }
        finally { if (!_closing.IsCancellationRequested) NvmeOsStatusReadButton.IsEnabled = true; }
    }

    private void RenderNvmeOsStatus()
    {
        if (_nvmeOsStatusReport is not { } report)
        {
            if (!NvmeOsStatusReadButton.IsEnabled) NvmeOsStatusResultText.Text = T("NvmeOsStatusReading");
            return;
        }
        var source = T("NvmeOsStatusSource");
        if (!report.IsCurrentAt(_utcNow()) || report.Status == NvmeOsStatus.Unknown)
        {
            NvmeOsStatusResultText.Text = source + Environment.NewLine + T("NvmeOsStatusUnknown");
            return;
        }
        var observed = report.ObservedAtUtc.ToLocalTime().ToString("G", Localization.Culture);
        var lines = report.Status == NvmeOsStatus.NoNvmeDisk ? T("NvmeOsStatusNoDisk") :
            string.Join(Environment.NewLine, report.Disks.Select(row => T("NvmeOsStatusDisk", row.Number,
                T(row.Health switch
                {
                    NvmeOsHealth.Healthy => "NvmeOsHealthHealthy",
                    NvmeOsHealth.Warning => "NvmeOsHealthWarning",
                    NvmeOsHealth.Unhealthy => "NvmeOsHealthUnhealthy",
                    _ => "NvmeOsHealthUnknown"
                }), string.Join(", ", row.OperationalCodes))));
        NvmeOsStatusResultText.Text = source + Environment.NewLine + T("NvmeOsStatusObserved", observed) + Environment.NewLine + lines;
    }

    private string DescribeDiskHealth(IReadOnlyList<ViewDiskHealth> rows,ViewDataState? state)
    {
        if(state is null)return T("SmartPredictionUnavailable");
        if(state.Status=="stale")return T("SmartPredictionStale");
        if(state.Reason=="invalid_sample")return T("SmartPredictionInvalid");
        if(rows.Count==0 || !state.HasCurrentData(DateTimeOffset.UtcNow))
            return T("SmartPredictionUnavailable");
        var text=string.Join(Environment.NewLine,rows.Select(item=>T(item.Status switch
        {
            "FailurePredicted"=>"SmartFailurePredicted",
            "NoFailurePredicted"=>"SmartNoFailurePredicted",
            _=>"SmartDeviceUnavailable"
        },item.DeviceId)));
        return state.Status=="partial" ? T("SmartPredictionPartial")+"\n"+text : text;
    }

    private string DescribeDiskIoSummary(ViewDiskIoDiagnostics? evidence)
    {
        var source=T("DiskIoEvidenceSource");
        if(evidence is null)return T("DiskIoEvidenceUnavailable",source);
        if(evidence.AtUtc is not { } at)return T("DiskIoEvidenceTimestampUnknown",source);
        var now=DateTimeOffset.UtcNow;
        var sampledAt=at.ToLocalTime().ToString("g",Localization.Culture);
        if(at>now)return T("DiskIoEvidenceTimestampFuture",source,sampledAt);
        if(now-at>TimeSpan.FromMinutes(3))return T("DiskIoEvidenceStale",source,sampledAt);
        return evidence.Status switch
        {
            "available" => T("DiskIoEvidenceAvailable",source,sampledAt),
            "not_recorded" => T("DiskIoEvidenceNotRecorded",source,sampledAt),
            "invalid" => T("DiskIoEvidenceInvalid",source,sampledAt),
            _ => T("DiskIoEvidenceSampleUnavailable",source,sampledAt)
        };
    }

    private string DescribeDiskIoDetails(ViewDiskIoDiagnostics? evidence)
    {
        if(evidence is null)return T("DiskIoEvidenceNoTechnicalDetails");
        var source=T("DiskIoEvidenceNativeSource");
        if(evidence.Records.Count==0)return source+Environment.NewLine+T("DiskIoEvidenceNoNativeRecords");
        return source+Environment.NewLine+string.Join(Environment.NewLine,evidence.Records.Select(DescribeDiskIoRecord));
    }

    private string DescribeDiskIoRecord(ViewDiskIoDiagnostic record)
    {
        var text=T("DiskIoRecordStatus",record.Stage,record.Counter,record.Status);
        if(record.DataStatus is { } dataStatus)text+=" "+T("DiskIoRecordDataStatus",dataStatus);
        if(record.ValueFinite is { } finite)text+=" "+T(finite?"DiskIoRecordFinite":"DiskIoRecordNonFinite");
        return text;
    }

    private void MaintenanceClick(object sender,RoutedEventArgs e)
        => OpenGeneralMaintenance();

    private void OpenGeneralMaintenance()
    {
        _maintenanceWindowOpen=true;
        try
        {
            // No target volume: the dialog opens without auto-starting its preview.
            var window=new MaintenanceWindow(_controller,null,Localization,developerMode:()=>DeveloperFeaturesEnabled){Owner=this};
            OrbitTheme.ApplyToDialog(window, this);
            window.ShowDialog();
        }
        finally{_maintenanceWindowOpen=false;}
    }
    private static ViewMetric? CurrentDisplayMetric(ViewMetric? metric,ViewDataState? state,DateTimeOffset now,bool allowLegacyZero=true)
        => metric is not null && ViewFreshness.IsFresh(metric.AtUtc,now) && metric.Value is >=0 and <=100
            && (state?.HasCurrentData(now) ?? (allowLegacyZero || metric.Value!=0)) ? metric : null;

    private string Percent(ViewMetric? metric)=>metric is {} point && ViewFreshness.IsFresh(point.AtUtc,DateTimeOffset.UtcNow)
        && point.Value is >=0 and <=100 ? point.Value.ToString("0.#",Localization.Culture)+" %":"—";

    private void SetDataTooltips(DashboardSnapshot? view,DateTimeOffset now)
    {
        var data=view?.DataState;
        ViewDataState? Legacy(ViewMetric? point,string source)=>point is null?null:new(source,point.AtUtc,"partial","legacy_sample");
        CpuText.ToolTip=SystemCpuText.ToolTip=DescribeData(data?.Cpu??Legacy(view?.Cpu,"GetSystemTimes"),now);
        MemoryText.ToolTip=SystemMemoryText.ToolTip=DescribeData(data?.Memory??Legacy(view?.Memory,"GlobalMemoryStatusEx"),now);
        UptimeText.ToolTip=SystemUptimeText.ToolTip=DescribeData(data?.Uptime??Legacy(view?.Uptime,"system"),now);
        DisksGrid.ToolTip=DescribeData(data?.Disks,now);
        ServicesGrid.ToolTip=DescribeData(data?.Services,now);
        NetworkText.ToolTip=DescribeData(data?.Network,now);
    }

    private string DescribeData(ViewDataState? state,DateTimeOffset now)
    {
        if (state?.AtUtc is { } at && !ViewFreshness.IsFresh(at, now))
            state = state with { Status = "stale", Reason = "sample_expired" };
        return DataTrustDisplay.Describe(Localization, state);
    }

    private void SetListState(TextBlock label,int count,ViewDataState? state)
    {
        var currentEmpty=count==0 && state is {Status:"available"} && state.HasCurrentData(DateTimeOffset.UtcNow);
        label.Text=(currentEmpty?T("DataTrustEmpty")+"\n":"")+DescribeData(state,DateTimeOffset.UtcNow);
        label.Visibility=count==0||state is {Status:not "available"}?Visibility.Visible:Visibility.Collapsed;
    }
    private void SetEmptyStates(DashboardSnapshot? view)
    {
        SetListState(DisksEmptyText,view?.Disks.Count??0,view?.DataState?.Disks);
        RenderProcessRanking(view,false);
        HealthEmptyText.Visibility=view?.Health.Count>0?Visibility.Collapsed:Visibility.Visible;
        SetListState(ServicesEmptyText,view?.Services.Count??0,view?.DataState?.Services);
    }
    private Border Notice(string text)=>new()
    {
        Style=(Style)FindResource("Card"),
        Child=new TextBlock{Text=text,Style=(Style)FindResource("Caption")}
    };
    private void RenderRecommendations(DashboardSnapshot view)
    {
        RecommendationsPanel.Children.Clear();
        var evaluatedAt = DateTimeOffset.UtcNow;
        var cards = new RecommendationEngine().Evaluate(view, evaluatedAt);
        var localizedCards = cards.Select(card => (Card: card, Text: RecommendationText.Localize(card, view, Localization))).ToArray();
        var emptyStatusKey = RecommendationText.EmptyStatusKey(view, evaluatedAt);
        var summaryStatus = cards.Count > 0
            ? T("OrbitRecommendationsSummaryCount", cards.Count)
            : T(emptyStatusKey);
        SubsystemView.SetRecommendationSummary(new(
            view.GeneratedAtUtc,
            evaluatedAt,
            summaryStatus,
            cards.Count,
            localizedCards.Select(item => new OrbitRecommendationSummaryItem(item.Text.Title, item.Text.Evidence))));
        if(cards.Count==0)
        {
            var content=new StackPanel();
            content.Children.Add(new TextBlock{Text=T(emptyStatusKey == "OrbitRecommendationsSummaryOpenIncidentsNoRepair" ? emptyStatusKey : "TheCurrentEvidenceDoesNotCallForANewRecommendationMissingMeasurement"),Style=(Style)FindResource("Caption"),TextWrapping=TextWrapping.Wrap});
            var review=new Button{Content=T("ReviewSavedEvidence"),HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,12,0,0)};
            review.Click+=async(_,_) =>
            {
                if (emptyStatusKey == "OrbitRecommendationsSummaryOpenIncidentsNoRepair")
                    NavigateTo(DesktopRoute.Events);
                else await Investigate();
            };
            content.Children.Add(review);
            RecommendationsPanel.Children.Add(new Border{Child=content,Style=(Style)FindResource("Card"),Margin=new Thickness(0,0,0,16)});
        }
        foreach(var (card, textCard) in localizedCards)
        {
            var panel=new StackPanel();
            panel.Children.Add(new TextBlock{Text=textCard.Title,FontSize=20,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,12)});
            foreach(var text in new[]{T("Evidence")+textCard.Evidence,T("Benefit")+textCard.Benefit,T("Impact")+textCard.Impact,T("Recovery")+textCard.Rollback})
                panel.Children.Add(new TextBlock{Text=text,Style=(Style)FindResource("Caption"),Margin=new Thickness(0,0,0,8)});
            var disk=card.Code.StartsWith("disk_space:",StringComparison.Ordinal)?card.Code["disk_space:".Length..]:null;
            var button=new Button{Content=disk is not null?T("DiskMaintenancePreview"):card.Action==GuidedAction.Investigate?T("ReviewSavedEvidence"):T("OpenWindowsManagement"),HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,10,0,0)};
            if(disk is not null)button.IsEnabled=MaintenanceWindow.MatchesDefaultVolume(disk);
            button.Click += async (_, _) =>
            {
                if (disk is not null) await OpenDiskCleanup(disk);
                else if (card is { Code: "analyze_crash" or "inspect_service_failure", Action: GuidedAction.Investigate, IncidentId: { } id })
                {
                    NavigateTo(DesktopRoute.Events);
                    SelectIncidentForEvidence(id);
                }
                else if (card.Action == GuidedAction.Investigate) await Investigate();
                else OpenManagementArea(card.Action);
            };
            panel.Children.Add(button);RecommendationsPanel.Children.Add(new Border{Child=panel,Style=(Style)FindResource("Card"),Margin=new Thickness(0,0,0,16)});
        }
    }
    private async void IncidentSelected(object sender,SelectionChangedEventArgs e)
    {
        if (_applyingHistoryRows) return;
        _historyPinnedIncident = null;
        await LoadSelectedIncidentAsync();
    }

    private async Task LoadSelectedIncidentAsync()
    {
        var requestVersion=++_detailRequestVersion;
        _selectedDetail=null;
        _detailLoading=false;
        UpdateIncidentReportPreview();
        if (_historySupported && !_historyConnected) { RenderDetail(); return; }
        if(SelectedEventIncident is not { } incident)
        {
            RenderSelectedIncidentSummary();
            DetailText.Text=T("SelectAnIncidentToViewTheAvailableCodesTimesAndNumericEvidence");
            TechnicalDetailsExpander.Visibility=Visibility.Collapsed;
            return;
        }
        RenderSelectedIncidentSummary();
        _detailLoading=true;RenderDetail();
        try
        {
            var readback = _serviceRecoveryReadback is { } recovery
                && recovery.IncidentId == incident.Id
                && incident.AffectedService is { } affectedService
                && _serviceRecoveryExpectedRequestId is { } expectedRequestId
                && recovery.IsValidFor(expectedRequestId, HelperOperation.StartService, incident.Id, affectedService, DateTimeOffset.UtcNow)
                    ? recovery : null;
            object request = readback is null
                ? new { incidentId = incident.Id }
                : new { incidentId = incident.Id, serviceRecoveryReadback = readback };
            var detail=await _controller.ReadAsync<ViewIncidentDetail>("incident",request,_closing.Token);
            if(_closing.IsCancellationRequested||requestVersion!=_detailRequestVersion
                ||SelectedEventIncident?.Id!=incident.Id)return;
            _selectedDetail = detail?.Incident?.Id == incident.Id ? detail : null;
            _detailLoading=false;RenderDetail();
        }
        catch(OperationCanceledException) when(_closing.IsCancellationRequested){}
    }
    private void RenderDetail()
    {
            UpdateIncidentReportPreview();
            if(_hasRefreshed&&_renderedView is null){HideDeviceHealthDetails();TechnicalDetailsExpander.Visibility=Visibility.Collapsed;DetailText.Text=T("DetailsAreUnavailableAPreviousStatusIsNotCurrentEvidence");return;}
            if(_detailLoading){HideDeviceHealthDetails();TechnicalDetailsExpander.Visibility=Visibility.Collapsed;DetailText.Text=T("LoadingLimitedEvidence");return;}
            if(SelectedEventIncident is null){HideDeviceHealthDetails();TechnicalDetailsExpander.Visibility=Visibility.Collapsed;DetailText.Text=T("SelectAnIncidentToViewTheAvailableCodesTimesAndNumericEvidence");return;}
            var detail=_selectedDetail;
            if(detail is null){HideDeviceHealthDetails();TechnicalDetailsExpander.Visibility=Visibility.Collapsed;DetailText.Text=T("DetailsAreUnavailable");return;}
            var scope=detail.ConfidenceScope switch
            {
                "stop_code_classification_only"=>T("ConfidenceRefersToTheStopCodeClassificationItDoesNotIdentifyAFaultyD"),
                "direct_observation"=>T("ConfidenceRefersToDirectObservation"),
                _=>T("ConfidenceIsAnEstimateOfTheLikelyCauseNotAGuaranteeOfTheCorrectRepai")
            };
            var deviceEvidence=detail.Evidence.Where(x=>x.DeviceHealth is not null).ToArray();
            var diskHealthEvidence=detail.Evidence.Where(x=>x.DiskHealth is not null).ToArray();
            var defenderEvidence=detail.Evidence.Where(x=>x.DefenderStatus is not null).ToArray();
            var secureBootEvidence=detail.Evidence.Where(x=>x.SecureBootStatus is not null).ToArray();
            var firewallPostureEvidence=detail.Evidence.Where(x=>x.FirewallPosture is not null).ToArray();
            var processCpuContributorEvidence=detail.Evidence.Where(x=>x.ProcessCpuContributor is not null).Take(1).ToArray();
            var linkedWerEvidence=detail.Evidence.Where(x=>IsValidWerEvent(x.WerEvent)).ToArray();
            var savedShutdownEvidence=detail.Evidence.Where(x=>IsValidSavedWindowsEvent(x,detail.Incident.AtUtc)).ToArray();
            var werEvents=linkedWerEvidence.Select(x=>x.WerEvent!)
                .DistinctBy(x=>(x.LogName,x.Provider,x.EventId,x.RecordId,x.AtUtc))
                .OrderBy(x=>x.AtUtc).ThenBy(x=>x.RecordId).ToArray();
            var regularEvidence=detail.Evidence.Where(x=>x.DeviceHealth is null && x.DiskHealth is null
                && x.DefenderStatus is null && x.SecureBootStatus is null && x.FirewallPosture is null
                && x.ProcessCpuContributor is null && !IsValidWerEvent(x.WerEvent)
                && !IsValidSavedWindowsEvent(x,detail.Incident.AtUtc)).ToArray();
            if (IncidentObservationText.IsUnclassifiedObservation(detail.Incident))
                scope = T("IncidentUnclassifiedObservationScope");
            else if (IncidentObservationText.IsServiceObservation(detail.Incident))
                scope = T("IncidentServiceObservationScope");
            var observationOnly = IncidentObservationText.IsUnclassifiedObservation(detail.Incident)
                || IncidentObservationText.IsServiceObservation(detail.Incident);
            var incidentSummary = T("IncidentSummary",TechnicalText.Format(detail.Incident.Code,Localization.Culture),FormatUtcTime(detail.Incident.AtUtc));
            var status = TechnicalText.Format(detail.Incident.State,Localization.Culture);
            DetailText.Text=(IncidentObservationText.IsUnclassifiedObservation(detail.Incident)
                ? T("IncidentUnclassifiedObservationSummary", incidentSummary, status)
                : IncidentObservationText.IsServiceObservation(detail.Incident)
                    ? T("IncidentServiceObservationSummary", incidentSummary, status, detail.Incident.Confidence)
                    : T("IncidentCodeStatusConfidence", incidentSummary, TechnicalText.Format(detail.Incident.Code,Localization.Culture), status,detail.Incident.Confidence))+
                IncidentObservationText.FormatServiceIdentity(detail.Incident,Localization.Culture)+
                T(observationOnly ? "IncidentRecordedEvidenceHeader" : "LimitedEvidenceSourceValueUTC",scope)+
                FormatProcessCpuContributorSummary(processCpuContributorEvidence)+
                FormatSavedWindowsEventSummary(savedShutdownEvidence)+
                string.Join("\n",regularEvidence.Select(x=>IncidentObservationText.FormatEvidence(detail.Incident,x,Localization.Culture)))+
                FormatDeviceHealthEvidence(deviceEvidence)+
                FormatDiskHealthEvidence(diskHealthEvidence)+
                FormatDefenderEvidence(defenderEvidence)+
                FormatSecureBootEvidence(secureBootEvidence)+
                FormatFirewallPostureEvidence(firewallPostureEvidence)+
                (detail.Truncated?T("AdditionalEvidenceWasOmittedToLimitTheScope"):"")+
                (detail.Incident.State == "Resolved" ? "\n" + T("IncidentHistoryRecoveryUnverified") : "")+
                T("ViewingThisInformationDoesNotApproveAnAutomaticRepair");
            var recovery = _serviceRecoveryReadback;
            var recoveryMatchesIncident = recovery is not null && recovery.IncidentId == detail.Incident.Id
                && detail.Incident.AffectedService is { } affectedService
                && string.Equals(recovery.ServiceName, affectedService, StringComparison.OrdinalIgnoreCase);
            if (recoveryMatchesIncident)
            {
                var current = _serviceRecoveryExpectedRequestId is { } expectedRequestId
                    && recovery!.IsValidFor(expectedRequestId, HelperOperation.StartService, detail.Incident.Id,
                        detail.Incident.AffectedService!, DateTimeOffset.UtcNow);
                DetailText.Text += "\n" + T(current ? "ServiceRecoveryObserved" : "ServiceRecoveryObservedStale", recovery!.ServiceName);
            }
            var serviceCondition = detail.ServiceConditionVerification;
            var serviceConditionMatchesIncident = serviceCondition is not null
                && serviceCondition.IncidentId == detail.Incident.Id
                && detail.Incident.AffectedService is { } conditionService
                && string.Equals(serviceCondition.ServiceName, conditionService, StringComparison.OrdinalIgnoreCase);
            if (serviceConditionMatchesIncident)
            {
                DetailText.Text += "\n" + T(serviceCondition!.State switch
                {
                    ServiceConditionVerification.StillObserved => "ServiceConditionStillObserved",
                    ServiceConditionVerification.NotObserved => "ServiceConditionNotObserved",
                    _ => "ServiceConditionUnverified"
                });
            }
            DeviceHealthDetailsExpander.Visibility=deviceEvidence.Length>0?Visibility.Visible:Visibility.Collapsed;
            DeviceHealthDetailsText.Text=FormatDeviceHealthTechnicalDetails(deviceEvidence);
            DiskHealthEvidenceDetailsExpander.Visibility=diskHealthEvidence.Length>0?Visibility.Visible:Visibility.Collapsed;
            DiskHealthEvidenceDetailsText.Text=FormatDiskHealthTechnicalDetails(diskHealthEvidence);
            DefenderEvidenceDetailsExpander.Visibility=defenderEvidence.Length>0?Visibility.Visible:Visibility.Collapsed;
            DefenderEvidenceDetailsText.Text=FormatDefenderTechnicalDetails(defenderEvidence);
            SecureBootEvidenceDetailsExpander.Visibility=secureBootEvidence.Length>0?Visibility.Visible:Visibility.Collapsed;
            SecureBootEvidenceDetailsText.Text=FormatSecureBootTechnicalDetails(secureBootEvidence);
            FirewallPostureEvidenceDetailsExpander.Visibility=firewallPostureEvidence.Length>0?Visibility.Visible:Visibility.Collapsed;
            FirewallPostureEvidenceDetailsText.Text=FormatFirewallPostureTechnicalDetails(firewallPostureEvidence);
            ProcessCpuContributorDetailsExpander.Visibility=processCpuContributorEvidence.Length>0?Visibility.Visible:Visibility.Collapsed;
            ProcessCpuContributorDetailsText.Text=FormatProcessCpuContributorTechnicalDetails(processCpuContributorEvidence);
            RenderWerEventLinks(werEvents);
            RenderSavedWindowsEventEvidence(savedShutdownEvidence);
            TechnicalDetailsExpander.Visibility=DeveloperFeaturesEnabled?Visibility.Visible:Visibility.Collapsed;
            TechnicalIncidentCodeText.Text=T("TechnicalIncidentIdentifiers",detail.Incident.Id,detail.Incident.Code);
            if (recoveryMatchesIncident)
            {
                var value = recovery!;
                TechnicalIncidentCodeText.Text += "\n" + T("ServiceRecoveryTechnical", value.IncidentId, value.ServiceName, value.Source,
                    FormatUtcTime(value.ActionCompletedAtUtc),
                    FormatUtcTime(value.SampledAtUtc));
            }
            if (serviceConditionMatchesIncident)
            {
                var value = serviceCondition!;
                TechnicalIncidentCodeText.Text += "\n" + T("ServiceConditionVerificationTechnical",
                    value.State, value.Reason,
                    FormatOptionalUtcTime(value.ServiceSampledAtUtc),
                    FormatOptionalUtcTime(value.EventLogSampledAtUtc),
                    FormatOptionalUtcTime(value.ServiceCoverageFromUtc),
                    FormatOptionalUtcTime(value.EventLogCoverageFromUtc),
                    FormatOptionalUtcTime(value.EventLogCoverageThroughUtc));
            }
    }

    private string FormatUtcTime(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("g", Localization.Culture) + " UTC";

    private string FormatOptionalUtcTime(DateTimeOffset? value) =>
        value is { } time ? FormatUtcTime(time) : "—";

    private void HideDeviceHealthDetails()
    {
        _selectedWerEvent=null;
        WerEventLinksPanel.Visibility=Visibility.Collapsed;
        WerEventLinksButtons.Children.Clear();
        WerEventDetailsExpander.Visibility=Visibility.Collapsed;
        WerEventDetailsExpander.IsExpanded=false;
        WerEventSummaryText.Text=string.Empty;
        WerEventTechnicalDetailsExpander.IsExpanded=false;
        WerEventTechnicalDetailsText.Text=string.Empty;
        DeviceHealthDetailsExpander.Visibility=Visibility.Collapsed;
        DeviceHealthDetailsText.Text=string.Empty;
        DiskHealthEvidenceDetailsExpander.Visibility=Visibility.Collapsed;
        DiskHealthEvidenceDetailsText.Text=string.Empty;
        DefenderEvidenceDetailsExpander.Visibility=Visibility.Collapsed;
        DefenderEvidenceDetailsText.Text=string.Empty;
        SecureBootEvidenceDetailsExpander.Visibility=Visibility.Collapsed;
        SecureBootEvidenceDetailsText.Text=string.Empty;
        FirewallPostureEvidenceDetailsExpander.Visibility=Visibility.Collapsed;
        FirewallPostureEvidenceDetailsText.Text=string.Empty;
        ProcessCpuContributorDetailsExpander.Visibility=Visibility.Collapsed;
        ProcessCpuContributorDetailsText.Text=string.Empty;
    }

    private static bool IsValidWerEvent(ViewWerEvent? value)=>value is not null
        && value.EventId==1001 && value.RecordId>0 && value.AtUtc!=default
        && value.AtUtc<=DateTimeOffset.UtcNow
        && string.Equals(value.LogName,"System",StringComparison.OrdinalIgnoreCase)
        && string.Equals(value.Provider,"Microsoft-Windows-WER-SystemErrorReporting",StringComparison.OrdinalIgnoreCase)
        && value.BugCheckParameters is { Count: <=4 };

    private static bool IsValidSavedWindowsEvent(ViewEvidence evidence,DateTimeOffset diagnosisAtUtc)
    {
        var value=evidence.SavedWindowsEvent;
        return evidence.Source=="eventlog" && value is not null && value.RecordId>0
            && value.AtUtc!=default && evidence.AtUtc.ToUniversalTime()==value.AtUtc.ToUniversalTime()
            && value.AtUtc<=diagnosisAtUtc && diagnosisAtUtc-value.AtUtc<=TimeSpan.FromHours(24)
            && string.Equals(value.LogName,"System",StringComparison.Ordinal)
            && (value.EventId==41 && string.Equals(value.Provider,"Microsoft-Windows-Kernel-Power",StringComparison.Ordinal)
                || value.EventId==6008 && string.Equals(value.Provider,"EventLog",StringComparison.Ordinal)
                || value.EventId==18 && string.Equals(value.Provider,"Microsoft-Windows-WHEA-Logger",StringComparison.Ordinal));
    }

    private string FormatSavedWindowsEventSummary(IReadOnlyList<ViewEvidence> evidence)
        =>evidence.Count==0?string.Empty:string.Join("\n",evidence.Select(item=>
        {
            var value=item.SavedWindowsEvent!;
            if(value.EventId==18)
                return T("WheaEventObserved",FormatUtcTime(value.AtUtc))
                    +" "+T("WheaEventEvidenceLimits");
            return T(value.EventId==41?"ShutdownEventKernelPowerObserved":"ShutdownEventLogObserved",
                    FormatUtcTime(value.AtUtc))
                +" "+T("ShutdownEventEvidenceLimits");
        }))+"\n"+T(evidence.Any(item=>item.SavedWindowsEvent!.EventId==18)?"WheaEventNextStep":"ShutdownEventNextStep");

    private void RenderSavedWindowsEventEvidence(IReadOnlyList<ViewEvidence> evidence)
    {
        ShutdownEventEvidenceDetailsExpander.Visibility=evidence.Count>0?Visibility.Visible:Visibility.Collapsed;
        ShutdownEventEvidenceDetailsExpander.IsExpanded=false;
        ShutdownEventEvidenceDetailsText.Text=string.Join("\n",evidence.Select(item=>
        {
            var value=item.SavedWindowsEvent!;
            return T("ShutdownEventTechnicalValues",value.EventId,value.RecordId,value.Provider,value.LogName,
                value.AtUtc.ToUniversalTime().ToString("O",CultureInfo.InvariantCulture));
        }));
    }

    private void RenderWerEventLinks(IReadOnlyList<ViewWerEvent> events)
    {
        WerEventLinksButtons.Children.Clear();
        if(events.Count==0)
        {
            _selectedWerEvent=null;
            WerEventLinksPanel.Visibility=Visibility.Collapsed;
            WerEventDetailsExpander.Visibility=Visibility.Collapsed;
            WerEventDetailsExpander.IsExpanded=false;
            WerEventTechnicalDetailsExpander.IsExpanded=false;
            WerEventSummaryText.Text=string.Empty;
            WerEventTechnicalDetailsText.Text=string.Empty;
            return;
        }

        WerEventLinksPanel.Visibility=Visibility.Visible;
        foreach(var item in events)
        {
            var button=new Button
            {
                Content=T("ViewSavedWerEvent",FormatUtcTime(item.AtUtc),item.RecordId),
                Tag=item,
                HorizontalAlignment=HorizontalAlignment.Left,
                Margin=new Thickness(4,2,4,2),
                Padding=new Thickness(10,6,10,6)
            };
            System.Windows.Automation.AutomationProperties.SetName(button,
                T("ViewSavedWerEventAutomation",FormatUtcTime(item.AtUtc),item.RecordId));
            button.Click+=WerEventLinkClick;
            WerEventLinksButtons.Children.Add(button);
        }

        if(_selectedWerEvent is not null && events.Any(item=>SameWerEvent(item,_selectedWerEvent)))
            RenderSelectedWerEvent();
        else
        {
            _selectedWerEvent=null;
            WerEventDetailsExpander.Visibility=Visibility.Collapsed;
            WerEventDetailsExpander.IsExpanded=false;
            WerEventTechnicalDetailsExpander.IsExpanded=false;
            WerEventSummaryText.Text=string.Empty;
            WerEventTechnicalDetailsText.Text=string.Empty;
        }
    }

    private static bool SameWerEvent(ViewWerEvent left,ViewWerEvent right)
        =>left.EventId==right.EventId && left.RecordId==right.RecordId && left.AtUtc==right.AtUtc
            && string.Equals(left.LogName,right.LogName,StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.Provider,right.Provider,StringComparison.OrdinalIgnoreCase);

    private void WerEventLinkClick(object sender,RoutedEventArgs e)
    {
        if(sender is not Button { Tag: ViewWerEvent item } || !IsValidWerEvent(item))return;
        _selectedWerEvent=item;
        RenderSelectedWerEvent();
        WerEventDetailsExpander.Focus();
    }

    private void RenderSelectedWerEvent()
    {
        if(_selectedWerEvent is not { } item || !IsValidWerEvent(item))return;
        WerEventDetailsExpander.Visibility=Visibility.Visible;
        WerEventDetailsExpander.IsExpanded=true;
        WerEventSummaryText.Text=T("WerEventSavedRecordSummary");
        WerEventTechnicalDetailsText.Text=T("WerEventTechnicalValues",item.EventId,item.RecordId,item.Provider,
            item.LogName,FormatUtcTime(item.AtUtc),
            item.BugCheckCode is { } code?$"0x{code:X8}":"—",
            item.DumpFileName??"—",string.Join(", ",item.BugCheckParameters.Select(value=>$"0x{value:X}")));
    }

    private string FormatProcessCpuContributorSummary(IReadOnlyList<ViewEvidence> evidence)
    {
        if (evidence.Count == 0 || evidence[0].ProcessCpuContributor is not { } contributor)
            return string.Empty;
        return "\n" + T("ConcurrentCpuProcessContributor", contributor.ProcessName,
            contributor.CpuUsagePercent.ToString("F1", Localization.Culture),
            FormatUtcTime(contributor.CpuIntervalThroughUtc));
    }

    private string FormatProcessCpuContributorTechnicalDetails(IReadOnlyList<ViewEvidence> evidence)
        => string.Join("\n", evidence.Where(item => item.ProcessCpuContributor is not null).Select(item =>
        {
            var value = item.ProcessCpuContributor!;
            return T("ConcurrentCpuProcessContributorTechnical", value.Source, value.ProcessId,
                FormatUtcTime(value.ProcessStartedAtUtc),
                FormatUtcTime(value.CpuIntervalFromUtc),
                FormatUtcTime(value.CpuIntervalThroughUtc),
                FormatUtcTime(value.ProcessSnapshotStartedAtUtc),
                FormatUtcTime(value.ProcessSnapshotCompletedAtUtc),
                value.ProcessesEnumerated, value.CpuIntervalsMeasured);
        }));

    private string FormatDiskHealthEvidence(IReadOnlyList<ViewEvidence> evidence)
    {
        if(evidence.Count==0)return string.Empty;
        var lines=new List<string>{"\n\n"+T("DiskHealthEvidenceSummaryHeader")};
        foreach(var item in evidence)
        {
            if(item.DiskHealth is not{} detail)continue;
            lines.Add(T("DiskHealthEvidencePossibleFailure",detail.DeviceId,
                FormatUtcTime(detail.DeviceObservedAtUtc)));
        }
        lines.Add(T("DiskHealthEvidenceNextStep"));
        lines.Add(T("DiskHealthEvidenceScopeLimit"));
        return "\n"+string.Join("\n",lines);
    }

    private string FormatDiskHealthTechnicalDetails(IReadOnlyList<ViewEvidence> evidence)
    {
        var lines=new List<string>();
        foreach(var item in evidence)
        {
            if(item.DiskHealth is not{} detail)continue;
            lines.Add(T("DiskHealthEvidenceTechnicalValues",detail.Source,detail.DeviceId,detail.Status,detail.FailureCode,
                FormatUtcTime(detail.DeviceObservedAtUtc),
                FormatUtcTime(detail.RequestedAtUtc),
                FormatUtcTime(detail.CompletedAtUtc),detail.CandidateIndexesChecked,
                detail.DevicesResponded,detail.CoverageStatus,detail.CoverageReason));
        }
        return string.Join("\n",lines);
    }

    private string FormatSecureBootEvidence(IReadOnlyList<ViewEvidence> evidence)
    {
        if(evidence.Count==0)return string.Empty;
        var lines=new List<string>{"\n\n"+T("SecureBootEvidenceSummaryHeader")};
        foreach(var item in evidence)
        {
            if(item.SecureBootStatus is null)continue;
            lines.Add(T("SecureBootEvidenceOff"));
            lines.Add(T("SecureBootEvidenceCheckedAt",FormatUtcTime(item.AtUtc)));
            lines.Add(T("SecureBootEvidenceImpact"));
            lines.Add(T("SecureBootEvidenceNextStep"));
        }
        return "\n"+string.Join("\n",lines);
    }

    private string FormatSecureBootTechnicalDetails(IReadOnlyList<ViewEvidence> evidence)
    {
        var lines=new List<string>();
        foreach(var item in evidence)
        {
            if(item.SecureBootStatus is not{} status)continue;
            lines.Add(T("SecureBootEvidenceTechnicalValues",status.Source,FormatSecureBootEvidenceState(status.State),
                FormatSecureBootEvidenceReason(status.Reason),FormatNullableBoolean(status.Enabled),
                FormatNullableBoolean(status.Capable),FormatUtcTime(item.AtUtc)));
        }
        return string.Join("\n",lines);
    }

    private string FormatSecureBootEvidenceState(string? state)=>state switch
    {
        "available"=>T("SecureBootEvidenceStateAvailable"),
        "unavailable"=>T("SecureBootEvidenceStateUnavailable"),
        "stale"=>T("SecureBootEvidenceStateStale"),
        "access_denied"=>T("SecureBootEvidenceStateAccessDenied"),
        _=>T("UnknownStatus")
    };

    private string FormatSecureBootEvidenceReason(string? reason)=>reason switch
    {
        "waiting_for_sample"=>T("SecureBootEvidenceReasonWaiting"),
        "sample_expired"=>T("SecureBootEvidenceReasonExpired"),
        "invalid_sample"=>T("SecureBootEvidenceReasonInvalid"),
        "access_denied"=>T("SecureBootEvidenceReasonDenied"),
        "status_source_missing" or "status_value_missing" or "status_query_failed" or "collector_unavailable" or "read_timeout"
            =>T("SecureBootEvidenceReasonUnavailable"),
        null=>T("SecureBootEvidenceReasonNone"),
        _=>T("UnknownStatus")
    };

    private string FormatFirewallPostureEvidence(IReadOnlyList<ViewEvidence> evidence)
    {
        if(evidence.Count==0)return string.Empty;
        var lines=new List<string>{"\n\n"+T("FirewallPostureEvidenceSummaryHeader")};
        foreach(var item in evidence)
        {
            if(item.FirewallPosture is not{} status)continue;
            lines.Add(T("FirewallPostureEvidenceOff",FormatFirewallProfile(status.Profile)));
            lines.Add(T("FirewallPostureEvidenceCheckedAt",FormatUtcTime(item.AtUtc)));
        }
        lines.Add(T("FirewallPostureEvidenceImpact"));
        lines.Add(T("FirewallPostureEvidenceNextStep"));
        return "\n"+string.Join("\n",lines);
    }

    private string FormatFirewallPostureTechnicalDetails(IReadOnlyList<ViewEvidence> evidence)
    {
        var lines=new List<string>();
        foreach(var item in evidence)
        {
            if(item.FirewallPosture is not{} status)continue;
            lines.Add(T("FirewallPostureEvidenceTechnicalValues",status.Source,status.Scope,
                FormatFirewallPostureState(status.State),FormatFirewallPostureReason(status.Reason),
                status.ActiveProfileMask?.ToString(Localization.Culture)??"—",FormatFirewallProfile(status.Profile),
                FormatFirewallProfileState(status.ProfileState),FormatFirewallPostureReason(status.ProfileReason),
                FormatNullableBoolean(status.LocalEnabled),FormatUtcTime(item.AtUtc)));
        }
        return string.Join("\n",lines);
    }

    private string FormatFirewallProfile(string? profile)=>profile switch
    {
        "domain"=>T("FirewallProfileDomain"),
        "private"=>T("FirewallProfilePrivate"),
        "public"=>T("FirewallProfilePublic"),
        _=>T("UnknownStatus")
    };

    private string FormatFirewallProfileState(string? state)=>state switch
    {
        "available"=>T("FirewallPostureStateAvailable"),
        "unavailable"=>T("FirewallPostureStateUnavailable"),
        "unknown"=>T("FirewallPostureStateUnknown"),
        "access_denied"=>T("FirewallPostureStateAccessDenied"),
        _=>T("UnknownStatus")
    };

    private string FormatFirewallPostureState(string? state)=>state switch
    {
        "available"=>T("FirewallPostureStateAvailable"),
        "partial"=>T("FirewallPostureStatePartial"),
        "unknown"=>T("FirewallPostureStateUnknown"),
        "unavailable"=>T("FirewallPostureStateUnavailable"),
        "access_denied"=>T("FirewallPostureStateAccessDenied"),
        "stale"=>T("FirewallPostureStateStale"),
        _=>T("UnknownStatus")
    };

    private string FormatFirewallPostureReason(string? reason)=>reason switch
    {
        null=>T("FirewallPostureReasonNone"),
        "waiting_for_sample"=>T("FirewallPostureReasonWaiting"),
        "sample_expired"=>T("FirewallPostureReasonExpired"),
        "invalid_sample"=>T("FirewallPostureReasonInvalid"),
        "profile_read_incomplete"=>T("FirewallPostureReasonProfileIncomplete"),
        "unknown_profile_bits"=>T("FirewallPostureReasonUnknownProfiles"),
        "no_active_profiles"=>T("FirewallPostureReasonNoActiveProfiles"),
        "access_denied"=>T("FirewallPostureReasonAccessDenied"),
        "service_unavailable"=>T("FirewallPostureReasonServiceUnavailable"),
        "unsupported_source"=>T("FirewallPostureReasonUnsupported"),
        "read_timeout"=>T("FirewallPostureReasonTimeout"),
        "collector_unavailable"=>T("FirewallPostureReasonUnavailable"),
        "policy_read_failed"=>T("FirewallPostureReasonUnavailable"),
        _=>T("UnknownStatus")
    };

    private string FormatDefenderEvidence(IReadOnlyList<ViewEvidence> evidence)
    {
        if(evidence.Count==0)return string.Empty;
        var lines=new List<string>{"\n\n"+T("DefenderEvidenceSummaryHeader")};
        foreach(var item in evidence)
        {
            if(item.DefenderStatus is not{} status)continue;
            if(status.RealTimeProtectionEnabled is false)
                lines.Add(T("DefenderRealTimeProtectionOff"));
            if(status.OnAccessProtectionEnabled is false)
                lines.Add(T("DefenderOnAccessProtectionOff"));
            lines.Add(T("DefenderEvidenceCheckedAt",FormatUtcTime(item.AtUtc)));
        }
        lines.Add(T("DefenderEvidenceNextStep"));
        lines.Add(T("DefenderEvidenceImpact"));
        lines.Add(T("DefenderEvidenceScopeLimit"));
        return "\n"+string.Join("\n",lines);
    }

    private string FormatDefenderTechnicalDetails(IReadOnlyList<ViewEvidence> evidence)
    {
        var lines=new List<string>();
        foreach(var item in evidence)
        {
            if(item.DefenderStatus is not{} status)continue;
            lines.Add(T("DefenderEvidenceTechnicalValues",status.Source,FormatDefenderEvidenceState(status.State),
                FormatDefenderEvidenceReason(status.Reason),FormatDefenderEvidenceMode(status.RunningMode),
                FormatNullableBoolean(status.AntimalwareServiceEnabled),
                FormatNullableBoolean(status.RealTimeProtectionEnabled),FormatNullableBoolean(status.OnAccessProtectionEnabled),
                FormatUtcTime(item.AtUtc)));
        }
        return string.Join("\n",lines);
    }

    private string FormatDefenderEvidenceState(string? state)=>state switch
    {
        "available"=>T("DefenderEvidenceStateAvailable"),
        "partial"=>T("DefenderStatusPartial"),
        "disabled"=>T("DefenderStatusDisabled"),
        "unavailable"=>T("DefenderStatusUnavailable"),
        "stale"=>T("DefenderStatusStale"),
        "access_denied"=>T("DefenderStatusAccessDenied"),
        _=>T("UnknownStatus")
    };

    private string FormatDefenderEvidenceReason(string? reason)=>reason switch
    {
        "protection_not_enabled"=>T("DefenderReasonProtectionNotEnabled"),
        "status_fields_missing_or_invalid"=>T("DefenderReasonFieldsInvalid"),
        "access_denied"=>T("DefenderReasonAccessDenied"),
        "sample_expired"=>T("DefenderReasonSampleExpired"),
        "invalid_sample"=>T("DefenderReasonInvalidSample"),
        "waiting_for_sample"=>T("DefenderReasonWaitingForSample"),
        "read_timeout"=>T("DefenderReasonReadTimeout"),
        "status_source_missing" or "service_unavailable" or "ambiguous_status_instances" or "status_query_failed"
            =>T("DefenderReasonUnavailable"),
        _=>T("UnknownStatus")
    };

    private string FormatDefenderEvidenceMode(string? mode)=>mode switch
    {
        "active"=>T("DefenderStatusActive"),
        "passive"=>T("DefenderStatusPassive"),
        "side_by_side_passive"=>T("DefenderEvidenceModeSideBySidePassive"),
        "edr_block"=>T("DefenderEvidenceModeEdrBlock"),
        _=>T("UnknownStatus")
    };

    private string FormatNullableBoolean(bool? value)=>value switch
    {
        true=>T("DefenderValueEnabled"),
        false=>T("DefenderValueDisabled"),
        _=>T("UnknownStatus")
    };

    private string FormatDeviceHealthEvidence(IReadOnlyList<ViewEvidence> evidence)
    {
        if(evidence.Count==0)return string.Empty;
        var lines=new List<string>{"\n\n"+T("DeviceHealthEvidenceSummaryHeader")};
        var report=evidence.FirstOrDefault(item=>item.Source=="device_health_summary");
        if(report?.DeviceHealth is{} coverage)
        {
            var count=report.Value is{} value && double.IsFinite(value) && value>=0
                ?(int)Math.Clamp(Math.Round(value),0,32):0;
            lines.Add(T("DeviceHealthEvidenceCount",count,FormatUtcTime(report.AtUtc)));
            if(coverage.CoverageStatus=="partial" || coverage.Checked<coverage.Enumerated)
                lines.Add(T("DeviceHealthEvidencePartial",coverage.Checked,coverage.Enumerated));
        }
        foreach(var item in evidence.Where(item=>item.Source=="device_health_finding" && item.DeviceHealth is not null))
        {
            var name=item.DeviceHealth!.DeviceName ?? T("DeviceHealthEvidenceNameUnavailable");
            lines.Add(T("DeviceHealthEvidenceFinding",name,FormatUtcTime(item.AtUtc)));
        }
        lines.Add(T("DeviceHealthEvidenceCauseImpactUnconfirmed"));
        return "\n"+string.Join("\n",lines);
    }

    private string FormatDeviceHealthTechnicalDetails(IReadOnlyList<ViewEvidence> evidence)
    {
        var lines=new List<string>();
        foreach(var item in evidence)
        {
            if(item.DeviceHealth is not{} detail)continue;
            var name=detail.DeviceName ?? T("DeviceHealthEvidenceNameUnavailable");
            var reason=detail.CoverageReason is{} code?TechnicalText.Format(code,Localization.Culture,true):"—";
            var coverage=detail.CoverageStatus switch
            {
                "available"=>T("DeviceHealthCoverageAvailable"),
                "partial"=>T("DeviceHealthCoveragePartial"),
                _=>T("UnknownStatus")
            };
            if(item.Source=="device_health_summary")
                lines.Add(T("DeviceHealthEvidenceTechnicalCoverage",coverage,detail.Checked,detail.Enumerated,reason,
                    FormatUtcTime(item.AtUtc)));
            else if(item.Source=="device_health_finding")
                lines.Add(T("DeviceHealthEvidenceTechnicalFinding",name,
                    detail.ProblemCode?.ToString(CultureInfo.InvariantCulture)??"—",
                    detail.DeviceClass?.ToString("D")??"—",detail.FindingState??"—",
                    detail.IdentityStatus??"unknown",detail.DeviceReference??"—"));
        }
        return string.Join("\n",lines);
    }

    private void RenderSelectedIncidentSummary()
    {
        var selected = SelectedEventIncident;
        // History only opens evidence. Preserve the previous action scope of
        // incidents also present in the current service overview.
        var incident = _historySupported
            ? _renderedView?.Incidents.FirstOrDefault(row => row.Id == selected?.Id)
            : selected;
        if(incident is null)
        {
            _selectedOperationIncidentId=null;
            OperationIncidentSummary.Text=T(selected is null?"NoIncidentSelected":"HistoricalIncidentCannotPrepareAction");
        }
        else
        {
            _selectedOperationIncidentId=incident.Id;
            OperationIncidentSummary.Text=T("IncidentSummary",TechnicalText.Format(incident.Code,Localization.Culture),
                FormatUtcTime(incident.AtUtc));
        }
        UpdateOperationReadiness();
    }
    private async Task Investigate()
        => await LoadWindowsInvestigation();
    private async void ExportClick(object sender,RoutedEventArgs e)
    {
        if(_selectedDetail is not {} detail || !IsCurrentIncidentExportContext(detail.Incident?.Id, detail))
        {Messages.Show(this,T("FirstSelectAnIncidentWithAvailableDetails"));return;}
        await IncidentReportCenterView.BeginCanonicalExportAsync(detail.Incident?.Id, detail);
    }
    private async void OperationClick(object sender,RoutedEventArgs e)
    {
        if(!RequireDeveloperMode())return;
        if(_controller.Snapshot is not {} view)return;
        var readiness=OperationReadiness(view);
        if(readiness is not null){OperationHintText.Text=T(readiness);return;}
        if(OperationChoice.SelectedItem is not ComboBoxItem selectedAction || selectedAction.Tag is not string actionTag ||
            !Enum.TryParse<HelperOperation>(actionTag,out var op))
        {
            OperationHintText.Text=T("SelectActionAfterReviewingEvidence");
            return;
        }
        try
        {
            var incidentId = _selectedOperationIncidentId!;
            var process=op==HelperOperation.TerminateProcess;
            var requestId=Guid.NewGuid();
            int? pid=process&&int.TryParse(PidInput.Text,NumberStyles.None,CultureInfo.InvariantCulture,out var p)?p:null;
            long? ticks=process&&long.TryParse(TicksInput.Text,NumberStyles.None,CultureInfo.InvariantCulture,out var t)?t:null;
            _=DashboardCommands.ProposalArguments(view,incidentId,op,AliasInput.Text,pid,ticks,process?requestId:null);
            if(Messages.Show(this,T("OpenAdministratorVerificationForThisExactActionEndingAProcessOrStopp"),T("ManualAction"),MessageBoxButton.OKCancel,MessageBoxImage.Warning)!=MessageBoxResult.OK)return;
            if(!RequireDeveloperMode())return;
            _observation.Begin(view);_comparisonText=null;ComparisonText.Text="";OperationButton.IsEnabled=false;
            _childWorkflowPending=true;
            try
            {
                ServiceActionReceipt? serviceReceipt=null;
                DateTimeOffset serviceRequestStartedAtUtc=default;
                DateTimeOffset actionCompletedAtUtc;
                bool succeeded;
                if(process)
                {
                    using var child=DashboardCommands.Propose(view,incidentId,op,AliasInput.Text,pid,ticks,requestId);
                    if(child is null)throw new InvalidOperationException();
                    await child.WaitForExitAsync(_closing.Token);
                    succeeded=child.ExitCode==0;
                    actionCompletedAtUtc=_utcNow();
                }
                else
                {
                    serviceRequestStartedAtUtc=_utcNow();
                    using var channel=ServiceActionReceiptChannel.Create();
                    using var child=DashboardCommands.ProposeWithServiceReceipt(view,incidentId,op,AliasInput.Text,requestId,channel.PipeName);
                    if(child is null)throw new InvalidOperationException();
                    var receiptTask=channel.ReceiveAsync(child,requestId,op,AliasInput.Text,serviceRequestStartedAtUtc,_utcNow,_closing.Token);
                    serviceReceipt=await receiptTask;
                    using var childExitTimeout=CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
                    childExitTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    try{await child.WaitForExitAsync(childExitTimeout.Token);}
                    catch(OperationCanceledException) when(!_closing.IsCancellationRequested){serviceReceipt=null;}
                    succeeded=serviceReceipt is { HelperResult: HelperResult.Succeeded };
                    actionCompletedAtUtc=serviceReceipt?.CompletedAtUtc??_utcNow();
                }
                _observation.Complete(actionCompletedAtUtc,succeeded);
                if(succeeded&&process&&pid is { } targetPid&&ticks is { } targetStartTicks)
                {
                    var readback=ProcessIdentityReadbackText.ObserveAfterConfirmedTermination(succeeded,requestId,op,
                        incidentId,targetPid,targetStartTicks,actionCompletedAtUtc,_processIdentityReadbackReader);
                    _comparisonText=()=>T("CLIFinishedWaitForANewMeasurementAndUseTheComparisonImprovementHasNo")+
                        " "+ProcessIdentityReadbackText.Describe(readback,requestId,op,incidentId,targetPid,targetStartTicks,DateTimeOffset.UtcNow,Localization);
                }
                else if(!process)
                {
                    _comparisonText=()=>ServiceActionReadbackText.Describe(serviceReceipt,_controller.Snapshot,requestId,op,
                        AliasInput.Text,serviceRequestStartedAtUtc,actionCompletedAtUtc,_utcNow(),Localization);
                }
                else
                    _comparisonText=()=>succeeded?T("CLIFinishedWaitForANewMeasurementAndUseTheComparisonImprovementHasNo"):T("TheCLIDidNotConfirmTheActionOrRejectedItASuccessfulRepairHasNotBeenE");
                ComparisonText.Text=_comparisonText();
                await Refresh();
            }
            finally{_childWorkflowPending=false;}
        }
        catch(OperationCanceledException) when(_closing.IsCancellationRequested){_observation.Complete(DateTimeOffset.UtcNow,false);}
        catch {_observation.Complete(DateTimeOffset.UtcNow,false);Messages.Show(this,T("CannotPrepareTheActionCheckTheModeInstalledCLIVersionRegisteredAlias"));}
    }
    private string? OperationReadiness(DashboardSnapshot? view)
    {
        if(_observation.Pending||_childWorkflowPending)return "WaitingForTheApprovalWindowToFinish";
        if(_refreshFailed)return "ActionsAreBlockedUntilTheStatusCanBeRefreshed";
        if(view is null||!ViewFreshness.IsFresh(view.GeneratedAtUtc,DateTimeOffset.UtcNow))return "ActionsRequireFreshStatus";
        if(view.KillSwitch)return "ActionsAreBlockedByTheEmergencySwitchKillSwitch";
        if(view.Mode=="Shadow")return "ShadowModeViewAndInvestigateTheStatusActionsAreBlocked";
        if(view.ReadOnly)return "TheServiceIsInReadOnlyModeActionsAreBlocked";
        if(view.Mode!="Confirmation")return "ActionsAreNotAvailableYetWaitingForTheCurrentServiceMode";
        if(_selectedOperationIncidentId is not { } incidentId||!Guid.TryParseExact(incidentId,"N",out var incident)||incident==Guid.Empty)
            return "SelectIncidentBeforeAction";
        if(OperationChoice.SelectedItem is not ComboBoxItem {Tag:string actionTag}||!Enum.TryParse<HelperOperation>(actionTag,out var operation))
            return "SelectActionAfterReviewingEvidence";
        var alias=AliasInput.Text;
        if(alias.Length is <1 or >64||!alias.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))
            return "EnterRegisteredTargetAlias";
        if(operation==HelperOperation.TerminateProcess&&
            (!int.TryParse(PidInput.Text,NumberStyles.None,CultureInfo.InvariantCulture,out var pid)||pid<=0||
             !long.TryParse(TicksInput.Text,NumberStyles.None,CultureInfo.InvariantCulture,out var ticks)||ticks<=0||ticks>DateTimeOffset.MaxValue.UtcTicks))
            return "SelectProcessBeforeAction";
        try{_ = DashboardCommands.ProposalArguments(view,incidentId,operation,alias,
            operation==HelperOperation.TerminateProcess?int.Parse(PidInput.Text,CultureInfo.InvariantCulture):null,
            operation==HelperOperation.TerminateProcess?long.Parse(TicksInput.Text,CultureInfo.InvariantCulture):null,
            requestId:operation==HelperOperation.TerminateProcess?null:Guid.NewGuid());}
        catch{return "ActionTargetNotRegisteredOrRequestInvalid";}
        return null;
    }

    private bool CanOfferOperation(DashboardSnapshot? view)=>OperationReadiness(view) is null;
    private void UpdateOperationReadiness()
    {
        var key=OperationReadiness(_renderedView);
        OperationButton.IsEnabled=key is null;
        OperationHintText.Text=T(key??"ActionReadyRequiresSeparateApproval");
    }
    private void OperationFieldsChanged(object sender,TextChangedEventArgs e)=>UpdateOperationReadiness();
    private void OperationChoiceChanged(object sender,SelectionChangedEventArgs e)
    {UpdateProcessFields();UpdateOperationReadiness();}
    private async void KillSwitchClick(object sender,RoutedEventArgs e)
    {
        if(!RequireDeveloperMode())return;
        if(_childWorkflowPending)return;
        if(Messages.Show(this,T("BlockRepairsInBothTheMonitorAndHelperTheCLIWillRequestUACAndAPPLYCon"),T("EmergencySwitch"),MessageBoxButton.OKCancel,MessageBoxImage.Warning)!=MessageBoxResult.OK)return;
        try
        {
            _childWorkflowPending=true;
            using var child=DashboardCommands.BlockRepairs();if(child is null)return;
            await child.WaitForExitAsync(_closing.Token);await Refresh();
            if(child.ExitCode!=0)Messages.Show(this,T("TheCLIDidNotConfirmTheChangeTheKillSwitchHasNotBeenVerifiedAsOn"));
        }
        catch(OperationCanceledException) when(_closing.IsCancellationRequested){}
        catch {Messages.Show(this,T("CouldNotVerifyTheKillSwitchDoNotPerformAnyFurtherActions"));}
        finally{_childWorkflowPending=false;}
    }
    private async void CompareClick(object sender,RoutedEventArgs e)
    {
        if(!RequireDeveloperMode())return;
        await Refresh();var after=_controller.Snapshot;
        var state=_observation.Compare(after);
        var now=DateTimeOffset.UtcNow;
        var before=_observation.Before;
        var beforeCpu=CurrentDisplayMetric(before?.Cpu,before?.DataState?.Cpu,now);
        var beforeMemory=CurrentDisplayMetric(before?.Memory,before?.DataState?.Memory,now,allowLegacyZero:false);
        var afterCpu=_observation.PostOperationMetric(CurrentDisplayMetric(after?.Cpu,after?.DataState?.Cpu,now));
        var afterMemory=_observation.PostOperationMetric(CurrentDisplayMetric(after?.Memory,after?.DataState?.Memory,now,allowLegacyZero:false));
        _comparisonText=()=>state switch
        {
            ObservationState.Pending=>T("TheApprovalWindowIsStillOpenCompletionOfTheActionIsUnconfirmed"),
            ObservationState.Unconfirmed=>T("TheCLIDidNotConfirmSuccessLowerUtilizationAloneDoesNotProveThatARepa"),
            ObservationState.Observed=>T("MeasurementsAfterCLICompletionCPURAMTheSymbolMeansThereIsNoNewSample",Percent(beforeCpu),Percent(afterCpu),Percent(beforeMemory),Percent(afterMemory)),
            ObservationState.AwaitingMeasurement=>T("ThereIsNoMeasurementNewerThanCLICompletionYetTheResultOfTheActionIsU"),
            _=>T("TheStatusBeforeOrAfterTheActionIsMissing")
        };
        ComparisonText.Text=_comparisonText();
    }
    private void DrawChart()
    {
        RenderDiskHistory();
        Chart.Children.Clear();var width=Math.Max(1,Chart.ActualWidth);var height=Math.Max(1,Chart.ActualHeight-2);var now=DateTimeOffset.UtcNow;
        foreach(var fraction in new[]{0d,0.5,1})
            Chart.Children.Add(new Line{X1=0,X2=width,Y1=1+height*fraction,Y2=1+height*fraction,Stroke=(Brush)FindResource("LineBrush"),StrokeThickness=1,StrokeDashArray=new DoubleCollection{4,4}});
        var seriesDescriptions=new List<string>();
        var bucketTicks=TimeSpan.FromMinutes(15).Ticks;
        foreach(var (points,legend,label) in new[]{(_cpuHistory,CpuHistoryLegend,CpuHistoryLabel),(_memoryHistory,RamHistoryLegend,RamHistoryLabel)})
        {
            var color=legend.Foreground;
            var count=0;
            Polyline? line=null;DateTimeOffset? previous=null;
            foreach(var point in points.OrderBy(x=>x.AtUtc))
            {
                if(point.Value is not (>=0 and <=100)||point.AtUtc>now||now-point.AtUtc>TimeSpan.FromHours(24))continue;
                if(line is null || previous is {} before && point.AtUtc.UtcTicks/bucketTicks-before.UtcTicks/bucketTicks>1)
                {line=new Polyline{Stroke=color,StrokeThickness=2};System.Windows.Automation.AutomationProperties.SetName(line,label.Text);Chart.Children.Add(line);}
                var pointPosition=new Point(width*(1-(now-point.AtUtc).TotalHours/24),1+height*(1-point.Value/100));
                line.Points.Add(pointPosition);previous=point.AtUtc;count++;
                var dot=new Ellipse{Width=4,Height=4,Fill=color};Canvas.SetLeft(dot,pointPosition.X-2);Canvas.SetTop(dot,pointPosition.Y-2);Chart.Children.Add(dot);
            }
            if(count>0)seriesDescriptions.Add(T("HistorySeriesSavedPoints",label.Text,count));
        }
        ChartEmptyText.Visibility=seriesDescriptions.Count==0?Visibility.Visible:Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(ChartSummary,seriesDescriptions.Count==0
            ?T("CPUAndRAMHistoryIsUnavailable")
            :T("CPUAndRAMHistoryOver24Hours")+" "+string.Join(" ",seriesDescriptions));
    }
    private void ChartSizeChanged(object sender,SizeChangedEventArgs e)=>DrawChart();
    private void ShowDashboard(){Show();WindowState=WindowState.Normal;Activate();_tray.Visible=false;}
    private void TrayClick(object sender,RoutedEventArgs e){_tray.Visible=true;Hide();}
    private async void RefreshClick(object sender,RoutedEventArgs e)
    {
        await Refresh();
        if (_renderedView is not null && SelectedDiskHistory is not null) await LoadSelectedDiskHistory();
    }
    private async void InvestigateClick(object sender,RoutedEventArgs e)=>await Investigate();
    private void OpenManagementArea(GuidedAction action)
    {
        var area=action switch
        {
            GuidedAction.Storage=>WindowsArea.Disks,
            GuidedAction.Apps=>WindowsArea.Applications,
            GuidedAction.Startup=>WindowsArea.Startup,
            _=>(WindowsArea?)null
        };
        if(area is {} value)OpenManagementArea(value);
    }

    private void OpenManagementArea(WindowsArea area)
    {
        NavigateTo(DesktopRoute.WindowsTools,focus:false);
        WindowsInventoryArea.SelectedItem=WindowsInventoryArea.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item=>string.Equals(item.Tag as string,area.ToString(),StringComparison.Ordinal));
        Dispatcher.BeginInvoke(new Action(() => WindowsInventoryArea.Focus()),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void StorageClick(object sender,RoutedEventArgs e)=>OpenManagementArea(WindowsArea.Disks);
    private void AppsClick(object sender,RoutedEventArgs e)=>OpenManagementArea(WindowsArea.Applications);
    private void StartupClick(object sender,RoutedEventArgs e)=>OpenManagementArea(WindowsArea.Startup);

    private void WindowsAdministrationClick(object sender,RoutedEventArgs e)
    {
        NavigateTo(DesktopRoute.WindowsTools);
    }

    private async void WindowsDashboardTabChanged(object sender,SelectionChangedEventArgs e)
    {
        if(ReferenceEquals(e.Source,DashboardTabs))
        {
            if(DashboardTabs.SelectedItem is not TabItem selectedTab)return;
            var selected=selectedTab.Tag as DesktopRoute?;
            UpdateShellNavigation(selected);
            if(!DesktopModePolicy.CanNavigateTo(selected,_desktopMode))
            {NavigateTo(_lastStandardTab,focus:false);return;}
            if(selected is {} named && !DesktopModePolicy.IsDeveloperTab(named))_lastStandardTab=named;
            if(selected==DesktopRoute.Situation && ProcessRankingChoice is not null)
                await RefreshVisibleProcessRanking();
            if(selected==DesktopRoute.WindowsTools)RenderWindowsInvestigation();
            if(selected == DesktopRoute.Events) await LoadInitialIncidentHistoryAsync();
        }
        if(ReferenceEquals(e.Source,DashboardTabs)&&WindowsAdministrationTab?.IsSelected==true)
            await ReadWindowsInventory();
    }

    private async void WindowsAreaChanged(object sender,SelectionChangedEventArgs e)
    {
        if(WindowsAdministrationTab?.IsSelected!=true)return;
        if(!string.IsNullOrEmpty(WindowsInventorySearch.Text))WindowsInventorySearch.Clear();
        await ReadWindowsInventory();
    }

    private async void WindowsInventoryRefresh(object sender,RoutedEventArgs e)=>await ReadWindowsInventory();

    private async Task ReadWindowsInventory()
    {
        if(WindowsInventoryArea.SelectedItem is not ComboBoxItem {Tag:string name} ||
            !Enum.TryParse<WindowsArea>(name,out var area))return;
        var request=++_windowsInventoryRequest;
        _windowsInventory=null;
        WindowsToolStatus.ToolTip=null;
        WindowsInventoryGrid.ItemsSource=null;
        SetInventoryStatus("WinInventoryLoading");
        try
        {
            await _windowsInventoryGate.WaitAsync(_closing.Token);
            try
            {
                if(request!=_windowsInventoryRequest||!WindowsAdministrationTab.IsSelected)return;
                var result=await Task.Run(()=>_readWindowsInventory(area),_closing.Token);
                if(request!=_windowsInventoryRequest||_closing.IsCancellationRequested||!WindowsAdministrationTab.IsSelected)return;
                _windowsInventory=result with { AtUtc=DateTimeOffset.UtcNow };
                RenderWindowsInventory();
            }
            finally{_windowsInventoryGate.Release();}
        }
        catch(OperationCanceledException) when(_closing.IsCancellationRequested){}
        catch(Exception error) when(error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException
            or System.Diagnostics.Eventing.Reader.EventLogException)
        {
            if(request==_windowsInventoryRequest&&!_closing.IsCancellationRequested)
            {
                SetInventoryStatus("WinInventoryUnavailable");
                var reason=error is UnauthorizedAccessException or Win32Exception {NativeErrorCode:5}
                    ? "access_denied" : "collector_unavailable";
                WindowsToolStatus.ToolTip=DescribeData(new("Windows",DateTimeOffset.UtcNow,"unavailable",reason),DateTimeOffset.UtcNow);
            }
        }
    }

    private void WindowsInventorySearchChanged(object sender,TextChangedEventArgs e)=>RenderWindowsInventory();

    private void RenderWindowsInventory()
    {
        if(_windowsInventory is not {} inventory)return;
        var isProcesses=WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Processes"};
        WindowsInventoryGrid.Columns[1].Header=T(isProcesses?"ProcessPID":"WinInventoryDetail");
        WindowsInventoryGrid.Columns[3].Header=T(isProcesses?"Memory":"WinInventoryValue");
        var search=WindowsInventorySearch.Text.Trim();
        var rows=inventory.Rows.Select(row=>row with
        {
            State=row.StateKey is {} key?T(key):TechnicalText.Format(row.State,Localization.Culture)
        }).Where(row=>search.Length==0||new[]{row.Name,row.Detail,row.State,row.Value}.Any(
            field=>field.Contains(search,StringComparison.CurrentCultureIgnoreCase))).ToArray();
        WindowsInventoryGrid.ItemsSource=rows;
        var now=DateTimeOffset.UtcNow;
        var dataState=new ViewDataState("Windows",inventory.AtUtc,inventory.Partial?"partial":"available",
            inventory.Partial?"incomplete_sample":null);
        if(!dataState.HasCurrentData(now))
        {
            WindowsInventoryGrid.ItemsSource=null;
            SetInventoryStatus("DataTrustStale");
        }
        else SetInventoryStatus(inventory.Rows.Count>0&&rows.Length==0&&search.Length>0
            ? inventory.Partial?"WinInventoryFilterEmptyPartial":"WinInventoryFilterEmpty"
            : inventory.Partial?"WinInventoryPartial":rows.Length==0?"WinInventoryEmpty":"WinInventoryLoaded");
        WindowsToolStatus.ToolTip=DescribeData(dataState,now);
        WindowsAreaCapabilityText.Text=T(WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Applications"}?"WinInventoryApplicationsReadOnly":
            WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Startup"}?"WinInventoryStartupReadOnly":
            WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Services"}?"WinInventoryServicesCapability":
            WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Processes"}?"WinInventoryProcessesCapability":
            WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Disks"}?"WinInventoryDisksCapability":
            WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Network"}?"WinInventoryNetworkCapability":"WinInventoryEventsCapability");
        UpdateWindowsInventoryActionButtons();
    }

    private void UpdateWindowsInventoryActionButtons()
    {
        var process = WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Processes"};
        var service = WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Services"};
        var startup = WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Startup"};
        var applications = WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Applications"};
        ApplicationsSettingsButton.Visibility=applications?Visibility.Visible:Visibility.Collapsed;
        PrepareProcessActionButton.Visibility=process&&WindowsInventoryGrid.SelectedItem is WindowsInventoryRow {ProcessId:not null,ProcessStartTimeUtcTicks:not null}
            ?Visibility.Visible:Visibility.Collapsed;
        PrepareServiceActionButton.Visibility=service&&WindowsInventoryGrid.SelectedItem is WindowsInventoryRow
            ?Visibility.Visible:Visibility.Collapsed;
        ManageSelectedDiskButton.Visibility=WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Disks"}
            &&WindowsInventoryGrid.SelectedItem is WindowsInventoryRow {Name:var drive}
            &&MaintenanceWindow.MatchesDefaultVolume(drive.TrimEnd('\\'))?Visibility.Visible:Visibility.Collapsed;
        StartupSettingsButton.Visibility=startup?Visibility.Visible:Visibility.Collapsed;
        StartupSettingsHelp.Visibility=startup?Visibility.Visible:Visibility.Collapsed;
        if (StartupEntryObservation is null || StartupEntryReceipt is null) return;
        StartupEntryObservation.Visibility=Visibility.Collapsed;
        RenderStartupReceipt(startup);
        if (startup && WindowsInventoryGrid.SelectedItem is WindowsInventoryRow { StartupTarget: { } target })
        {
            StartupEntryActionButton.Visibility=Visibility.Visible;
            StartupEntryActionButton.IsEnabled=!_startupChangePending && !target.HasConflict;
            StartupEntryObservation.Visibility=Visibility.Visible;
            StartupEntryObservation.Text=DescribeStartupTarget(target);
            StartupEntryActionButton.SetResourceReference(ContentControl.ContentProperty, target.IsDisabled?"Loc.WinStartupRestore":"Loc.WinStartupDisable");
        }
        else StartupEntryActionButton.Visibility=Visibility.Collapsed;
    }

    private static void LaunchExternalUri(string uri) => Process.Start(new ProcessStartInfo(uri){UseShellExecute=true});

    private void StartupSettingsClick(object sender,RoutedEventArgs e)
    {
        if(WindowsInventoryArea.SelectedItem is not ComboBoxItem {Tag:"Startup"})return;
        try
        {
            _launchExternalUri("ms-settings:startupapps");
            WindowsToolStatus.Text=T("WinStartupSettingsLaunchRequested");
        }
        catch(Exception error) when(error is Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            WindowsToolStatus.Text=T("WinStartupSettingsLaunchFailed");
        }
    }

    private void ApplicationsSettingsClick(object sender,RoutedEventArgs e)
    {
        if(WindowsInventoryArea.SelectedItem is not ComboBoxItem {Tag:"Applications"})return;
        try
        {
            _launchExternalUri("ms-settings:appsfeatures");
            WindowsToolStatus.Text=T("WinAppsSettingsLaunchRequested");
        }
        catch(Exception error) when(error is Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
        { WindowsToolStatus.Text=T("WinAppsSettingsLaunchFailed"); }
    }

    private string DescribeStartupTarget(StartupEntryTarget target)
    {
        var time=_windowsInventory?.AtUtc;
        return T("WinStartupObservation", target.Name,target.Kind,target.Data,
            T(target.HasConflict?"WinStartupRecoveryConflict":target.IsDisabled?"WinStartupDisabled":"WinStartupEnabled"),
            time?.ToLocalTime().ToString("G",Localization.Culture)??"—",
            time is {} sampledAt ? Math.Max(0,(DateTimeOffset.UtcNow-sampledAt).TotalSeconds).ToString("0",Localization.Culture):"—",
            T(target.HasConflict?"WinStartupConflictPermission":"WinStartupPermission"));
    }

    private void RenderStartupReceipt(bool startup)
    {
        StartupEntryReceipt.Visibility=startup && _startupReceipt is not null ? Visibility.Visible : Visibility.Collapsed;
        if (_startupReceipt is not { } receipt || _startupReceiptTarget is not { } target) return;
        StartupEntryReceipt.Text=T("WinStartupReceipt",target.Name,T(target.IsDisabled?"WinStartupRestore":"WinStartupDisable"),
            T("WinStartupStage"+receipt.Stage),receipt.AtUtc.ToLocalTime().ToString("G",Localization.Culture),T(receipt.DetailKey));
    }

    private void ShowStartupReceipt(StartupEntryTarget target,LocalChangePresentation receipt)
    {
        _startupReceiptTarget=target;
        _startupReceipt=receipt;
        RenderStartupReceipt(WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Startup"});
    }

    private async void StartupEntryActionClick(object sender,RoutedEventArgs e)
    {
        if(_startupChangePending || WindowsInventoryArea.SelectedItem is not ComboBoxItem {Tag:"Startup"}
            || WindowsInventoryGrid.SelectedItem is not WindowsInventoryRow {StartupTarget:{} target} || target.HasConflict) return;
        var restoring=target.IsDisabled;
        _startupChangePending=true;
        StartupEntryActionButton.IsEnabled=false;
        try
        {
            ShowStartupReceipt(target,new(LocalChangeStage.Requested,"WinStartupAwaitingConsent",_utcNow()));
            var preview=DescribeStartupTarget(target)+Environment.NewLine+Environment.NewLine+
                T(restoring?"WinStartupRestoreConfirm":"WinStartupDisableConfirm",target.Name,target.Kind,target.Data);
            var approved=_confirmStartupChange?.Invoke(preview)
                ?? MessageBox.Show(this,preview,T("WinStartupConfirmTitle"),MessageBoxButton.YesNo,MessageBoxImage.Warning)==MessageBoxResult.Yes;
            if(!approved)
            {
                ShowStartupReceipt(target,new(LocalChangeStage.Cancelled,"WinStartupCancelled",_utcNow()));
                return;
            }
            ShowStartupReceipt(target,new(LocalChangeStage.Consented,"WinStartupConsented",_utcNow()));
            var outcome=await Task.Run(()=>restoring?_startupEntryManager.Restore(target):_startupEntryManager.Disable(target),_closing.Token);
            StartupReadback? observation=null;
            if(outcome is StartupEntryChange.Disabled or StartupEntryChange.Restored)
            {
                ShowStartupReceipt(target,new(LocalChangeStage.Executed,"WinStartupExecutedUnverified",_utcNow()));
                try { observation=await Task.Run(()=>_startupEntryManager.Observe(target),_closing.Token); }
                catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException
                    or InvalidOperationException or System.Text.Json.JsonException) { observation=StartupReadback.Unavailable; }
            }
            ShowStartupReceipt(target,StartupChangePresentation.After(outcome,observation,restoring,_utcNow()));
            // The refreshed list is useful but is not the independent operation readback.
            if(outcome is StartupEntryChange.Disabled or StartupEntryChange.Restored)
                if(WindowsInventoryArea.SelectedItem is ComboBoxItem {Tag:"Startup"}) await ReadWindowsInventory();
        }
        catch(OperationCanceledException) when(_closing.IsCancellationRequested){}
        catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException
            or InvalidOperationException or System.Text.Json.JsonException)
        { ShowStartupReceipt(target,new(LocalChangeStage.Uncertain,"WinStartupUncertain",_utcNow())); }
        finally { _startupChangePending=false; UpdateWindowsInventoryActionButtons(); }
    }
    private void SetInventoryStatus(string key)=>WindowsToolStatus.SetResourceReference(TextBlock.TextProperty,"Loc."+key);

    private void WindowsInventorySelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        UpdateWindowsInventoryActionButtons();
    }

    private void PrepareProcessActionClick(object sender,RoutedEventArgs e)
    {
        if(WindowsInventoryGrid.SelectedItem is not WindowsInventoryRow {ProcessId:{} pid,ProcessStartTimeUtcTicks:{} ticks})return;
        if(!RequireDeveloperMode())return;
        NavigateTo(DesktopRoute.Maintenance,focus:false);
        OperationChoice.SelectedIndex=-1;
        AliasInput.Clear();
        PidInput.Text=pid.ToString(CultureInfo.InvariantCulture);
        TicksInput.Text=ticks.ToString(CultureInfo.InvariantCulture);
        OperationChoice.Focus();
        UpdateOperationReadiness();
    }

    private void PrepareServiceActionClick(object sender,RoutedEventArgs e)
    {
        if(WindowsInventoryArea.SelectedItem is not ComboBoxItem {Tag:"Services"}
            ||WindowsInventoryGrid.SelectedItem is not WindowsInventoryRow)return;
        if(!RequireDeveloperMode())return;
        NavigateTo(DesktopRoute.Maintenance,focus:false);
        OperationChoice.SelectedIndex=-1;
        PidInput.Clear();TicksInput.Clear();
        AliasInput.Clear();
        OperationChoice.Focus();
        UpdateOperationReadiness();
    }

    private async void ManageSelectedDiskClick(object sender,RoutedEventArgs e)
    {
        if(!RequireDeveloperMode())return;
        if(WindowsInventoryGrid.SelectedItem is not WindowsInventoryRow {Name:var drive})return;
        await OpenDiskCleanup(drive.TrimEnd('\\'));
    }

    private void RenderWindowsDiagnosis(DashboardSnapshot? view)
    {
        var now=_utcNow();
        NetworkDiagnosticsButton.IsEnabled = view is not null;
        if (view is null) ClearNetworkDiagnostics();
        RenderNetworkDiagnostics();
        var recommendations=view is null?Array.Empty<Recommendation>():new RecommendationEngine().Evaluate(view,now);
        _cleanupDrive=view?.Disks.FirstOrDefault(disk=>MaintenanceWindow.MatchesDefaultVolume(disk.Drive)
            &&recommendations.Any(card=>card.Code=="disk_space:"+disk.Drive))?.Drive;
        _recoveryIncident=view is null?null:view.Incidents.FirstOrDefault(incident=>DashboardCommands.CanReviewServiceRecovery(view,incident,now));
        DiskCleanupAction.Visibility=_cleanupDrive is null?Visibility.Collapsed:Visibility.Visible;
        ServiceRecoveryAction.Visibility=_recoveryIncident is null?Visibility.Collapsed:Visibility.Visible;
        if(_recoveryIncident is not null)ServiceRecoveryAction.Content=T("ServiceRecoveryReview",_recoveryIncident.AffectedService);
        NetworkProbesAction.Visibility=view?.NetworkChecks is null?Visibility.Collapsed:Visibility.Visible;
        NetworkProbesAction.Content=T(view?.NetworkChecks?.Enabled==true?"NetworkDisableChecks":"NetworkEnableChecks");
        ServiceRecoveryAction.IsEnabled=NetworkProbesAction.IsEnabled=!_guidedActionRunning;
        if(view is null)
        {
            WindowsDiagnosis.Text=T("WinDiagnosisUnavailable");
            return;
        }
        var findings=recommendations.Select(card=>
        {
            var localized=RecommendationText.Localize(card,view,Localization);
            return $"{localized.Title}\n{localized.Evidence}\n{localized.Benefit}";
        }).ToList();
        var service=_recoveryIncident??view.Incidents.FirstOrDefault(i=>i.Code is ("service_crash" or "service_stopped")
            &&i.State is ("Detected" or "Active" or "Acknowledged")&&ViewFreshness.IsFresh(i.AtUtc,now));
        if(service is not null) findings.Add(T(service.Code=="service_crash"?"ServiceCrashFinding":"ServiceStopFinding",service.AffectedService??"—"));
        if(view.NetworkChecks is {} checks)
            findings.Add(DescribeNetwork(checks,view.DataState?.Network.Status is "available" or null?view.ConnectedAdapters:null,now));
        else
            findings.Add(T("NetworkCheckNoSavedResult"));
        WindowsDiagnosis.Text=findings.Count==0?T("WinDiagnosisNone"):string.Join("\n\n",findings);
    }

    private string DescribeNetwork(ViewNetworkChecks checks,int? adapters,DateTimeOffset now)
    {
        if (checks.AtUtc > now)
            return T("NetworkCheckSavedSampleUnknown",DesktopLocalization.FormatLocalTimestamp(checks.AtUtc, Localization.Culture));
        var age=now-checks.AtUtc;
        if (!ViewFreshness.IsFresh(checks.AtUtc,now))
            return T("NetworkCheckSavedSampleStale",DesktopLocalization.FormatLocalTimestamp(checks.AtUtc, Localization.Culture),
                age.TotalMinutes.ToString("0.#",Localization.Culture));
        var sample=T("NetworkCheckSavedSampleFresh",DesktopLocalization.FormatLocalTimestamp(checks.AtUtc, Localization.Culture),
            age.TotalMinutes.ToString("0.#",Localization.Culture));
        if(!checks.Enabled)return sample+"\n"+T("NetworkChecksDisabled");
        string Status(string kind)=>checks.Probes.FirstOrDefault(p=>p.Kind==kind)?.Status??"Unavailable";
        string Display(string status)=>T(status switch
        {
            "Succeeded"=>"NetworkProbePassed",
            "Failed"=>"NetworkProbeFailed",
            "TimedOut"=>"NetworkProbeTimeout",
            _=>"NetworkProbeMissing"
        });
        static bool Failed(string status)=>status is "Failed" or "TimedOut";
        var gateway=Status("Gateway");
        var external=Status("InternetIp");
        var dns=Status("DnsResolution");
        var finding=adapters==0?"NetworkFindingAdapter":Failed(gateway)?"NetworkFindingGateway":
            gateway=="Succeeded"&&external=="Succeeded"&&Failed(dns)?"NetworkFindingDns":
            gateway=="Succeeded"&&Failed(external)?"NetworkFindingExternal":
            gateway=="Succeeded"&&external=="Succeeded"&&dns=="Succeeded"?"NetworkFindingHealthy":"NetworkFindingUnknown";
        return sample+"\n"+T("NetworkProbeSummary",Display(gateway),Display(external),Display(dns))+"\n"+T(finding);
    }

    private async void DiskCleanupClick(object sender,RoutedEventArgs e)
    {
        if(!RequireDeveloperMode())return;
        if(_cleanupDrive is {} drive)await OpenDiskCleanup(drive);
    }

    private async Task OpenDiskCleanup(string drive)
    {
        if(!RequireDeveloperMode())return;
        var targetDrive=MaintenanceWindow.NormalizeDriveTarget(drive);
        if(!MaintenanceWindow.MatchesDefaultVolume(targetDrive) || _controller.Snapshot is not {} view ||
            !new RecommendationEngine().Evaluate(view,DateTimeOffset.UtcNow).Any(card=>card.Code=="disk_space:"+drive))return;
        try
        {
            _maintenanceWindowOpen=true;
            var window=new MaintenanceWindow(_controller,null,Localization,targetDrive,()=>DeveloperFeaturesEnabled){Owner=this};
            OrbitTheme.ApplyToDialog(window, this);
            window.ShowDialog();
            _maintenanceWindowOpen=false;
            await Refresh();
            if(WindowsAdministrationTab.IsSelected&&DeveloperFeaturesEnabled)await ReadWindowsInventory();
        }
        catch(UnauthorizedAccessException){SetWindowsActionStatus("SelectedFolderUnavailable");}
        finally{_maintenanceWindowOpen=false;}
    }

    private async void ServiceRecoveryClick(object sender,RoutedEventArgs e)
    {
        if(!RequireDeveloperMode())return;
        if(_guidedActionRunning||_controller.Snapshot is not {} view||_recoveryIncident is not {} incident)return;
        await RunGuidedAction(async ()=>
        {
            var requestId = Guid.NewGuid();
            _serviceRecoveryExpectedRequestId = requestId;
            _serviceRecoveryReadback=null;
            RenderDetail();
            using var child=DashboardCommands.ReviewServiceRecovery(view,incident,requestId)??throw new InvalidOperationException();
            await child.WaitForExitAsync(_closing.Token);
            if(child.ExitCode!=0){_serviceRecoveryExpectedRequestId=null;SetWindowsActionStatus("ServiceRecoveryUnverified");return;}
            var actionCompletedAtUtc=DateTimeOffset.UtcNow;
            using var service=new System.ServiceProcess.ServiceController(incident.AffectedService!);
            for(var second=0;second<=10;second++)
            {
                service.Refresh();
                var status=service.Status;
                var sampledAtUtc=DateTimeOffset.UtcNow;
                if(status!=System.ServiceProcess.ServiceControllerStatus.Running)
                {
                    SetWindowsActionStatus("ServiceRecoveryUnverified");
                    return;
                }
                if(second==10)
                {
                    var readback=new ServiceRecoveryReadback(requestId,HelperOperation.StartService,incident.Id,
                        service.ServiceName,actionCompletedAtUtc,sampledAtUtc,IsRunning:true,IsComplete:true,
                        ServiceRecoveryReadback.ServiceControllerSource);
                    if(!readback.IsValidFor(requestId,HelperOperation.StartService,incident.Id,incident.AffectedService!,DateTimeOffset.UtcNow))
                    {
                        _serviceRecoveryExpectedRequestId=null;
                        SetWindowsActionStatus("ServiceRecoveryUnverified");
                        return;
                    }
                    _serviceRecoveryReadback=readback;
                }
                else await Task.Delay(TimeSpan.FromSeconds(1),_closing.Token);
            }
            SetWindowsActionStatus("ServiceRecoveryRunning",incident.AffectedService);
            await Refresh();
            await LoadSelectedIncidentAsync();
        });
    }

    private async void NetworkProbesClick(object sender,RoutedEventArgs e)
    {
        if(!RequireDeveloperMode())return;
        if(_guidedActionRunning||_controller.Snapshot?.NetworkChecks is not {} checks||
            !ViewFreshness.IsFresh(checks.AtUtc,DateTimeOffset.UtcNow))return;
        var enable=!checks.Enabled;
        if(Messages.Show(this,T("NetworkChecksConfirm",T(enable?"NetworkEnableChecks":"NetworkDisableChecks")),
            T("WinGroupNetwork"),MessageBoxButton.OKCancel)!=MessageBoxResult.OK)return;
        await RunGuidedAction(async ()=>
        {
            using var child=DashboardCommands.ConfigureNetworkProbes(enable)??throw new InvalidOperationException();
            await child.WaitForExitAsync(_closing.Token);
            if(child.ExitCode!=0){SetWindowsActionStatus("NetworkSettingUnverified");return;}
            await Refresh();
            SetWindowsActionStatus(_controller.Snapshot?.NetworkChecks?.Enabled==enable
                ?"NetworkSettingVerified":"NetworkSettingUnverified");
        });
    }

    private async Task RunGuidedAction(Func<Task> action)
    {
        if(!RequireDeveloperMode())return;
        _guidedActionRunning=true;
        RenderWindowsDiagnosis(_renderedView);
        try{await action();}
        catch(OperationCanceledException) when(_closing.IsCancellationRequested){}
        catch(Exception error) when(error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {SetWindowsActionStatus("WinActionUnverified");}
        finally{_guidedActionRunning=false;RenderWindowsDiagnosis(_renderedView);}
    }

    private void SetWindowsActionStatus(string key,params object?[] args)
    {
        _windowsActionText=()=>T(key,args);
        WindowsActionStatus.Text=_windowsActionText();
    }
}
