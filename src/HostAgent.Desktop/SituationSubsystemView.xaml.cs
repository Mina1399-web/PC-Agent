using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Security;
using HostAgent.Core.Models.Telemetry;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using HostAgent.NotificationCenter.Simulation;
using HostAgent.PowerDiagnostics;
using HostAgent.PowerDiagnostics.Localization;
using HostAgent.PowerDiagnostics.Models;

namespace HostAgent.Desktop;

internal sealed record OrbitRecommendationSummary
{
    private const int MaximumItems = 2;

    public DateTimeOffset? SnapshotAtUtc { get; }
    public DateTimeOffset EvaluatedAtUtc { get; }
    public string StatusText { get; }
    public int TotalCount { get; }
    public IReadOnlyList<OrbitRecommendationSummaryItem> Items { get; }

    public OrbitRecommendationSummary(DateTimeOffset? snapshotAtUtc, DateTimeOffset evaluatedAtUtc,
        string statusText, int totalCount, IEnumerable<OrbitRecommendationSummaryItem> items)
    {
        SnapshotAtUtc = snapshotAtUtc;
        EvaluatedAtUtc = evaluatedAtUtc;
        StatusText = statusText;
        TotalCount = Math.Max(0, totalCount);
        Items = Array.AsReadOnly(items.Take(MaximumItems).ToArray());
    }
}

internal sealed record OrbitRecommendationSummaryItem
{
    private const int MaximumTitleLength = 96;
    private const int MaximumEvidenceLength = 180;

    public string Title { get; }
    public string Evidence { get; }

    public OrbitRecommendationSummaryItem(string title, string evidence)
    {
        Title = Limit(title, MaximumTitleLength);
        Evidence = Limit(evidence, MaximumEvidenceLength);
    }

    private static string Limit(string value, int maximumLength) => value.Length <= maximumLength
        ? value
        : value[..(maximumLength - 1)] + "…";
}

internal sealed record OrbitPowerDiagnosticsLoad(PowerDiagnosticsSnapshot Snapshot, PowerPlanCatalogRead? PlanCatalog);

internal enum OrbitPowerPreviewKind
{
    Plan,
    AcSleep,
    DcSleep,
    AcDisplay,
    DcDisplay
}

internal sealed record OrbitPowerPreviewOption(
    OrbitPowerPreviewKind Kind,
    Guid? PlanGuid,
    string? TargetKey = null,
    PowerTimeoutOption? TimeoutOption = null,
    string? PlanName = null)
{
    public string Text { get; set; } = string.Empty;

    public PowerSettingTarget? Target => Kind switch
    {
        OrbitPowerPreviewKind.AcSleep => PowerSettingTarget.AcSleep,
        OrbitPowerPreviewKind.DcSleep => PowerSettingTarget.DcSleep,
        OrbitPowerPreviewKind.AcDisplay => PowerSettingTarget.AcDisplay,
        OrbitPowerPreviewKind.DcDisplay => PowerSettingTarget.DcDisplay,
        _ => null
    };

    public bool Matches(OrbitPowerPreviewOption other) => Kind == other.Kind
        && PlanGuid == other.PlanGuid
        && TargetKey == other.TargetKey
        && TimeoutOption == other.TimeoutOption;
}

internal static class OrbitRecommendationEvidenceAvailability
{
    internal static bool HasCurrentEvidence(DashboardSnapshot view, DateTimeOffset now)
    {
        var state = view.DataState;
        if (HasCurrentMetric(view.RecentCpu, state?.Cpu, now)
            || HasCurrentMetric(view.RecentMemory, state?.Memory, now))
            return true;

        if (view.Disks.Take(8).Any(disk => ViewFreshness.IsFresh(disk.AtUtc, now) && disk.LowSpaceStatus.HasValue))
            return true;

        return view.Incidents.Any(incident => incident.State is not ("Resolved" or "Failed")
            && incident.AtUtc <= now && now - incident.AtUtc <= TimeSpan.FromHours(24)
            && (incident.Code == "windows_bugcheck" || incident.Code.StartsWith("bugcheck_", StringComparison.Ordinal)));
    }

    private static bool HasCurrentMetric(IReadOnlyList<ViewMetric> metrics, ViewDataState? state, DateTimeOffset now) =>
        (state is null || state.HasCurrentData(now))
        && metrics.Any(metric => ViewFreshness.IsFresh(metric.AtUtc, now)
            && double.IsFinite(metric.Value) && metric.Value is >= 0 and <= 100);
}

public partial class SituationSubsystemView : UserControl
{
    private enum Subsystem { Cpu, Memory, Gpu, Disks, Network, Processes, Hardware, Security }
    private enum NotificationReadbackState { Unverified, Current, Stale }

    private const double WideWidth = 760;
    private const double WideHeight = 450;
    private const double SideBySideDetailWidth = WideWidth * 2;
    private static readonly TimeSpan NetworkRateFreshness = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DiskHealthFreshness = TimeSpan.FromMinutes(5);
    private static readonly (int Row, int Column)[] MapPositions =
        [(0, 1), (0, 2), (1, 2), (2, 2), (2, 1), (2, 0), (1, 0), (0, 0)];
    private readonly RadioButton[] _mapButtons;
    private readonly RadioButton[] _listButtons;
    private Subsystem _selected;
    private FrameworkElement? _opener;
    private DashboardSnapshot? _snapshot;
    private PowerDiagnosticsSnapshot? _powerDiagnostics;
    private PowerPlanCatalogRead? _powerPlanCatalog;
    private PowerPlanChangePreview? _powerPlanPreview;
    private PowerTimeoutChangePreview? _powerTimeoutPreview;
    private PowerControlPreviewDenialReason? _powerPreviewDenial;
    private bool _powerPreviewExpired;
    private bool _powerDiagnosticsLoading;
    private bool _updatingPowerPreviewChoices;
    private long _powerDiagnosticsLoadVersion;
    private System.Windows.Threading.DispatcherTimer? _powerPreviewExpiryTimer;
    private PowerDiagnosticsService? _powerDiagnosticsService;
    private OrbitRecommendationSummary? _recommendationSummary;
    private ViewDefenderStatus? _defenderStatus;
    private ViewFirewallPosture? _firewallPosture;
    private ViewSecureBootStatus? _secureBootStatus;
    private ViewTpmBitLockerStatus? _tpmBitLockerStatus;
    private ViewGpuEngineStatus? _gpuEngineStatus;
    private DesktopLocalization? _localization;
    private readonly NotificationCenterSimulation _notificationPreviewSimulation =
        new(SimulationConfigurationSeed.Normal());
    private NotificationPreferences _notificationPreferences = NotificationPreferences.DefaultOff;
    private NotificationPreferences _notificationDraft = NotificationPreferences.DefaultOff;
    private MinimalPayloadPreview[]? _notificationPreviews;
    private NotificationPreferenceTarget? _notificationTarget;
    private long _notificationRevision;
    private NotificationPreferenceCoordinator? _notificationPersistence;
    private NotificationReadbackState _notificationReadbackState;
    private long _notificationStateVersion;
    private bool _notificationSaving;
    private bool _notificationLoading;
    private bool _notificationNeedsReload;
    private string _notificationSettingsStatusKey = "OrbitNotificationPersistenceDefaultOff";
    private DateTimeOffset _now;
    private DateTimeOffset _securityNow;
    private DateTimeOffset? _networkDiagnosticsCompletedAt;
    private bool _syncingChoices;
    private bool _settingDetailState;
    private ViewMetric[] _ramHistory = [];
    private bool _ramHistoryLoaded;
    private ViewProcessLoad? _ramProcessLoad;
    private long _ramProcessRequestVersion;
    private ViewNetworkDiagnostics? _networkDiagnostics;
    private bool _networkDiagnosticsRequested, _networkDiagnosticsLoading;
    private long _networkDiagnosticsRequestVersion;
    private ViewDiskHistory? _orbitDiskHistory;
    private bool _orbitDiskHistoryRequested, _orbitDiskHistoryLoading;
    private long _orbitDiskHistoryRequestVersion;
    private bool _canOpenNetworkTools;
    private bool _canOpenDiskCleanup;
    private bool _showingOrbitIncidents;
    private string? _selectedOrbitIncidentId;
    private Window? _layoutWindow;
    private ScrollViewer? _viewport;

    internal Func<DashboardSnapshot, Task<ViewProcessLoad?>>? LoadRamProcessLoadAsync { get; set; }
    internal Func<DashboardSnapshot, Task<ViewNetworkDiagnostics?>>? LoadNetworkDiagnosticsAsync { get; set; }
    internal Func<Task<PowerDiagnosticsSnapshot>>? LoadPowerDiagnosticsAsync { get; set; }
    internal Func<Task<OrbitPowerDiagnosticsLoad>>? LoadOrbitPowerDiagnosticsAsync { get; set; }
    internal PowerDiagnosticsService? PowerDiagnosticsService
    {
        get => _powerDiagnosticsService;
        set
        {
            if (ReferenceEquals(_powerDiagnosticsService, value)) return;
            if (_powerDiagnosticsService is not null)
            {
                InvalidateOrbitPowerControlForPresentation();
                InvalidateOrbitPowerPreview();
            }
            _powerDiagnosticsService = value;
        }
    }
    internal Func<DateTimeOffset> OrbitPowerPreviewClock { get; set; } = static () => DateTimeOffset.UtcNow;
    internal Func<DateTimeOffset> NetworkRateClock { get; set; } = static () => DateTimeOffset.UtcNow;
    internal Func<Task<ViewDiskHistory?>>? LoadDiskHistoryAsync { get; set; }
    internal NotificationPreferenceCoordinator? NotificationPreferencePersistence
    {
        get => _notificationPersistence;
        set
        {
            _notificationPersistence = value;
            UpdateNotificationSaveAvailability();
            InvalidateLocalNotificationForCoordinatorChange();
            RequestLocalNotificationControllerRefresh();
        }
    }

    internal NotificationPreferenceTarget? NotificationPreferenceTarget
    {
        get => _notificationTarget;
        set
        {
            _notificationTarget = value;
            UpdateNotificationSaveAvailability();
            InvalidateLocalNotificationForTargetChange();
            RequestLocalNotificationControllerRefresh();
        }
    }
    internal Action<string?>? IncidentEvidenceRequested { get; set; }
    internal Action<GuidedAction>? GuidedActionRequested { get; set; }
    internal Action? NetworkToolsRequested { get; set; }
    internal Action? DiskMaintenanceRequested { get; set; }
    internal Func<string, Task>? DiskCleanupRequested { get; set; }
    internal Action<DesktopRoute>? OrbitCenterRequested { get; set; }
    internal Action<WindowsArea>? WindowsAreaRequested { get; set; }
    internal Action? HardwareManagementRequested { get; set; }
    internal Action? DeviceCenterRequested { get; set; }
    internal Action? AutomationSimulationRequested { get; set; }
    internal Action? GuidedRecommendationsRequested { get; set; }
    internal Action? HardwareInventoryReadRequested { get; set; }
    internal Action? SecurityDetailsRequested { get; set; }

    internal bool CanOpenNetworkTools
    {
        get => _canOpenNetworkTools;
        set
        {
            _canOpenNetworkTools = value;
            if (NetworkToolsAction is not null)
                NetworkToolsAction.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal bool CanOpenDiskCleanup
    {
        get => _canOpenDiskCleanup;
        set
        {
            if (_canOpenDiskCleanup == value) return;
            _canOpenDiskCleanup = value;
            if (_localization is not null)
                RenderOrbitDiskRecommendations(_localization, _now);
        }
    }

    public SituationSubsystemView()
    {
        InitializeComponent();
        InitializeLocalNotificationBinding();
        OrbitHardwareInventoryView.ReadRequested += (_, _) => HardwareInventoryReadRequested?.Invoke();
        Loaded += (_, _) => AttachOrbitPowerWindow();
        IsVisibleChanged += (_, _) => ObserveOrbitPowerControlContext();
        OrbitPowerDiagnosticsExpander.IsVisibleChanged += (_, _) => ObserveOrbitPowerControlContext();
        Unloaded += (_, _) =>
        {
            DetachOrbitPowerWindow();
            InvalidateOrbitPowerControlForPresentation();
            InvalidateOrbitPowerPreview();
        };
        RamHistoryChart.SizeChanged += (_, _) => RenderRamHistoryChart();
        _mapButtons = CreateChoices(Map, map: true);
        _listButtons = CreateChoices(SubsystemList, map: false);
        SyncChoices();
    }

    internal void PresentHardwareInventory(string current, string history, string historyHeader, bool hasHistory)
    {
        OrbitHardwareInventoryView.Present(current, history, historyHeader, hasHistory);
    }

    internal void SetRecommendationSummary(OrbitRecommendationSummary summary)
    {
        _recommendationSummary = summary;
        RenderRecommendationSummary(summary);
    }

    private void RenderRecommendationSummary(OrbitRecommendationSummary summary)
    {
        if (_localization is not { } loc) return;

        var snapshotAt = summary.SnapshotAtUtc.GetValueOrDefault();
        var snapshotIsCurrent = summary.SnapshotAtUtc.HasValue
            && ViewFreshness.IsFresh(snapshotAt, _now);
        OrbitRecommendationsSummaryStatusText.Text = snapshotIsCurrent
            ? summary.StatusText
            : loc.Text("OrbitRecommendationsSummaryUnavailable");
        OrbitRecommendationsSummaryTimeText.Text = snapshotIsCurrent
            ? loc.Text("OrbitRecommendationsSummarySnapshotTime", snapshotAt.ToLocalTime().ToString("G", loc.Culture))
            : loc.Text("OrbitRecommendationsSummaryNoSnapshotTime");
        OrbitRecommendationsSummaryItems.Children.Clear();
        foreach (var item in snapshotIsCurrent ? summary.Items : Array.Empty<OrbitRecommendationSummaryItem>())
        {
            var panel = new StackPanel { Margin = new Thickness(0, 3, 0, 3) };
            panel.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock
            {
                Text = item.Evidence,
                Style = TryFindResource("Caption") as Style,
                TextWrapping = TextWrapping.Wrap
            });
            OrbitRecommendationsSummaryItems.Children.Add(panel);
        }

        var omittedCount = snapshotIsCurrent ? Math.Max(0, summary.TotalCount - summary.Items.Count) : 0;
        OrbitRecommendationsSummaryMoreText.Text = omittedCount == 0
            ? string.Empty
            : loc.Text("OrbitRecommendationsSummaryMore", omittedCount);
        AutomationProperties.SetHelpText(OrbitCenterRecommendationsAction, loc.Text("OrbitRecommendationsSummaryFullListHelp"));
    }

    internal void SelectOrbitArea(int index)
    {
        if (index < 0 || index >= _mapButtons.Length) return;
        var choices = Map.Visibility == Visibility.Visible ? _mapButtons : _listButtons;
        Open((Subsystem)index, choices[index], focusDetail: true);
    }

    internal void FocusSelectedArea()
    {
        var choices = Map.Visibility == Visibility.Visible ? _mapButtons : _listButtons;
        if (choices.Length > (int)_selected) choices[(int)_selected].Focus();
    }

    private void OpenOrbitCenterIncidents(object sender, RoutedEventArgs e)
    {
        _showingOrbitIncidents = true;
        _opener = sender as FrameworkElement;
        RenderSelection();
        SetDetailToggle(true);
        Detail.Visibility = Visibility.Visible;
        ArrangeLayout();
        Detail.UpdateLayout();
        OrbitCenterOpenIncidentHistoryAction.Focus();
    }

    private void OpenOrbitCenterIncidentHistory(object sender, RoutedEventArgs e) =>
        OrbitCenterRequested?.Invoke(DesktopRoute.Events);

    private void OpenOrbitCenterRecommendations(object sender, RoutedEventArgs e) =>
        OrbitCenterRequested?.Invoke(DesktopRoute.Recommendations);

    private void OpenGuidedRecommendations(object sender, RoutedEventArgs e) =>
        GuidedRecommendationsRequested?.Invoke();

    private async void ReadOrbitPowerDiagnostics(object sender, RoutedEventArgs e) =>
        await ReadOrbitPowerDiagnosticsAsync();

    private async Task ReadOrbitPowerDiagnosticsAsync(Guid? intendedPlan = null, Guid? expectedPrior = null)
    {
        if (_powerConfirmationInFlight)
        {
            InvalidateOrbitPowerControlForPresentation();
            DiscardOrbitPowerEvidence();
            RenderOrbitPowerDiagnostics(_localization ?? DesktopLocalization.ForCurrentUser());
            return;
        }
        if (_powerDiagnosticsLoading) return;
        if (PowerDiagnosticsService is not null && !IsPowerControlPresentationAvailable()) return;
        if (PowerDiagnosticsService is not null && !IsPowerControlConnected())
        {
            DenyOrbitPowerControl(OrbitPowerControlAvailability.Disconnected);
            DiscardOrbitPowerEvidence();
            RenderOrbitPowerDiagnostics(_localization ?? DesktopLocalization.ForCurrentUser());
            return;
        }
        if (LoadOrbitPowerDiagnosticsAsync is null && LoadPowerDiagnosticsAsync is null) return;
        var version = ++_powerDiagnosticsLoadVersion;
        var service = PowerDiagnosticsService;
        InvalidateOrbitPowerControlForSelection();
        _powerDiagnosticsLoading = true;
        _powerDiagnostics = null;
        _powerPreviewDenial = null;
        _powerPreviewExpired = false;
        _powerPlanCatalog = null;
        _powerPlanPreview = null;
        _powerTimeoutPreview = null;
        ClearOrbitPowerPreviewChoices();
        RenderOrbitPowerDiagnostics(_localization ?? DesktopLocalization.ForCurrentUser());
        try
        {
            if (LoadOrbitPowerDiagnosticsAsync is { } load)
            {
                var result = await load();
                if (version != _powerDiagnosticsLoadVersion) return;
                _powerDiagnostics = result.Snapshot;
                _powerPlanCatalog = result.PlanCatalog;
            }
            else
            {
                var snapshot = await LoadPowerDiagnosticsAsync!();
                if (version != _powerDiagnosticsLoadVersion) return;
                _powerDiagnostics = snapshot;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (version != _powerDiagnosticsLoadVersion) return;
            _powerDiagnostics = PowerDiagnosticsEvaluator.Failed(OrbitPowerPreviewClock(), DiagnosticsRunState.Error,
                "provider_error", error.GetType().Name, "Windows power APIs", false);
            _powerPlanCatalog = null;
        }
        finally
        {
            if (version == _powerDiagnosticsLoadVersion)
            {
                _powerDiagnosticsLoading = false;
                var loc = _localization ?? DesktopLocalization.ForCurrentUser();
                RenderOrbitPowerDiagnostics(loc);

                // Selecting a plan is an explicit read-only intent. Only fresh evidence for the
                // same prior and target may become a new preview; confirmation remains separate.
                if (intendedPlan is { } target && version == _powerDiagnosticsLoadVersion)
                {
                    if (!ReferenceEquals(service, PowerDiagnosticsService) ||
                        !IsPowerControlPresentationAvailable() || !IsPowerControlConnected() || IsPowerKillSwitchActive())
                    {
                        // Do not retain an intent or its evidence across a dead presentation context.
                        ObserveOrbitPowerControlContext();
                    }
                    else if (_powerDiagnostics is { } fresh && _powerPlanCatalog is { } catalogRead)
                    {
                        if (expectedPrior is not { } prior || fresh.PowerPlan?.SchemeGuid != prior ||
                            catalogRead.Catalog.ActiveSchemeGuid != prior)
                            _powerPreviewDenial = PowerControlPreviewDenialReason.ConflictingActivePlan;
                        else
                        {
                            var matches = OrbitPowerPreviewChoice.Items.Cast<OrbitPowerPreviewOption>()
                                .Where(candidate => candidate.Kind == OrbitPowerPreviewKind.Plan &&
                                    candidate.PlanGuid == target).Take(2).ToArray();
                            var option = matches.Length == 1 ? matches[0] : null;
                            if (option is null)
                                _powerPreviewDenial = PowerControlPreviewDenialReason.SelectedPlanUnavailable;
                            else
                            {
                                _updatingPowerPreviewChoices = true;
                                try { OrbitPowerPreviewChoice.SelectedItem = option; }
                                finally { _updatingPowerPreviewChoices = false; }
                                var preview = PowerControlPreviewBuilder.PreparePlanChange(fresh, catalogRead, target, OrbitPowerPreviewClock());
                                _powerPlanPreview = preview.Preview;
                                _powerPreviewDenial = preview.DenialReason;
                            }
                        }
                    }
                    else _powerPreviewDenial = PowerControlPreviewDenialReason.MissingEvidence;

                    RenderOrbitPowerPreview(loc);
                    if (_powerPlanPreview is not null) StartOrbitPowerPreviewExpiry();
                }
            }
        }
    }

    private void RenderOrbitPowerDiagnostics(DesktopLocalization loc)
    {
        var now = OrbitPowerPreviewClock();
        OrbitPowerDiagnosticsReadAction.Content = loc.Text("OrbitPowerDiagnosticsRead");
        OrbitPowerDiagnosticsReadAction.IsEnabled = !_powerDiagnosticsLoading && !_powerConfirmationInFlight
            && (LoadOrbitPowerDiagnosticsAsync is not null || LoadPowerDiagnosticsAsync is not null);
        var sample = _powerDiagnostics;
        if (sample is null)
        {
            OrbitPowerDiagnosticsStatusText.Text = loc.Text(_powerDiagnosticsLoading
                ? "OrbitPowerDiagnosticsLoading" : "OrbitPowerDiagnosticsNotRead");
            OrbitPowerDiagnosticsAgeText.Text = string.Empty;
            OrbitPowerDiagnosticsSummaryText.Text = string.Empty;
            RenderOrbitPowerPreview(loc);
            return;
        }
        var state = PowerDiagnosticsState(sample, now);
        OrbitPowerDiagnosticsStatusText.Text = loc.Text(state switch
        {
            "available" => "OrbitPowerDiagnosticsAvailable",
            "partial" => "OrbitPowerDiagnosticsPartial",
            "stale" => "OrbitPowerDiagnosticsStale",
            "unknown" => "OrbitPowerDiagnosticsUnknown",
            _ => "OrbitPowerDiagnosticsUnavailable"
        });
        var age = now - sample.MeasuredAtUtc;
        OrbitPowerDiagnosticsAgeText.Text = loc.Text("OrbitPowerDiagnosticsMeasuredAge",
            age < TimeSpan.Zero ? "—" : loc.Text(age.TotalMinutes < 1 ? "OrbitPowerAgeUnderMinute"
                : "OrbitPowerAgeMinutes", Math.Max(1, (int)age.TotalMinutes)));
        if (state is "unknown" or "unavailable")
        {
            OrbitPowerDiagnosticsSummaryText.Text = loc.Text("OrbitPowerDiagnosticsNoDetails");
            RenderOrbitPowerPreview(loc, now);
            return;
        }
        var details = new List<string>();
        if (sample.PowerSupply.Availability != DataAvailability.Unavailable)
        {
            details.Add(loc.Text("OrbitPowerSource", loc.Text(sample.PowerSupply.Source switch
            {
                PowerSourceKind.Ac => "OrbitPowerSourceAc",
                PowerSourceKind.Battery => "OrbitPowerSourceBattery",
                _ => "OrbitPowerSourceUnknown"
            })));
            if (sample.PowerSupply.BatteryPercent is >= 0 and <= 100)
                details.Add(loc.Text("OrbitBatteryCharge", sample.PowerSupply.BatteryPercent.Value));
        }
        if (sample.PowerPlan.Availability != DataAvailability.Unavailable
            && !string.IsNullOrWhiteSpace(sample.PowerPlan.FriendlyName))
            details.Add(loc.Text("OrbitPowerPlan", sample.PowerPlan.FriendlyName));
        OrbitPowerDiagnosticsSummaryText.Text = details.Count == 0
            ? loc.Text("OrbitPowerDiagnosticsNoDetails") : string.Join(" · ", details);
        RenderOrbitPowerPreview(loc, now);
    }

    private void RenderOrbitPowerPreview(DesktopLocalization loc, DateTimeOffset? evaluatedAtUtc = null)
    {
        OrbitPowerPreviewHeadingText.Text = loc.Text("OrbitPowerPreviewHeading");
        OrbitPowerPreviewChoiceText.Text = loc.Text("OrbitPowerPreviewChoice");
        OrbitPowerPreviewClearAction.Content = loc.Text("OrbitPowerPreviewClear");

        var now = evaluatedAtUtc ?? OrbitPowerPreviewClock();
        RenderOrbitPowerPreviewEvidence(loc, now);
        var catalog = _powerPlanCatalog?.Catalog;
        var options = new List<OrbitPowerPreviewOption>();
        if (catalog is { Plans: not null } && _powerDiagnostics is { PowerPlan: not null } diagnostics)
        {
            foreach (var plan in catalog.Plans.Where(plan => plan is not null && !plan.IsActive
                && plan.Guid != Guid.Empty && !string.IsNullOrWhiteSpace(plan.Name) && plan.Name.Length <= 256))
                options.Add(new OrbitPowerPreviewOption(OrbitPowerPreviewKind.Plan, plan.Guid, PlanName: plan.Name));
            AddTimeoutChoice(options, PowerSettingTarget.AcSleep, "OrbitPowerTargetAcSleep",
                diagnostics.PowerPlan.AcSleepTimeout);
            AddTimeoutChoice(options, PowerSettingTarget.DcSleep, "OrbitPowerTargetDcSleep",
                diagnostics.PowerPlan.DcSleepTimeout);
            AddTimeoutChoice(options, PowerSettingTarget.AcDisplay, "OrbitPowerTargetAcDisplay",
                diagnostics.PowerPlan.AcDisplayTimeout);
            AddTimeoutChoice(options, PowerSettingTarget.DcDisplay, "OrbitPowerTargetDcDisplay",
                diagnostics.PowerPlan.DcDisplayTimeout);
        }

        foreach (var option in options)
        {
            option.Text = option.Kind == OrbitPowerPreviewKind.Plan
                ? loc.Text("OrbitPowerPreviewPlanChoice", FormatPlanName(option.PlanName, option.PlanGuid))
                : loc.Text("OrbitPowerPreviewTimeoutChoice", loc.Text(option.TargetKey!),
                    PowerDiagnosticsText.FormatTimeoutOption(option.TimeoutOption!, loc.LanguageCode));
        }

        var selected = OrbitPowerPreviewChoice.SelectedItem as OrbitPowerPreviewOption;
        _updatingPowerPreviewChoices = true;
        try
        {
            OrbitPowerPreviewChoice.ItemsSource = options;
            OrbitPowerPreviewChoice.SelectedItem = selected is not null
                ? options.FirstOrDefault(option => option.Matches(selected))
                : null;
            OrbitPowerPreviewChoice.IsEnabled = options.Count > 0 && !_powerDiagnosticsLoading && !_powerConfirmationInFlight;
        }
        finally
        {
            _updatingPowerPreviewChoices = false;
        }

        RenderOrbitPowerControlTargets(loc);
        OrbitPowerPreviewClearAction.IsEnabled = !_powerConfirmationInFlight && (_powerPlanPreview is not null || _powerTimeoutPreview is not null);
        if (_powerPlanPreview is { } planPreview && now >= planPreview.Evidence.PreparedAtUtc && now < planPreview.Evidence.ExpiresAtUtc)
        {
            OrbitPowerPreviewStatusText.Text = loc.Text("OrbitPowerPreviewReady");
            OrbitPowerPreviewDetailText.Text = FormatPlanPreviewForTesting(loc, planPreview);
            OrbitPowerPreviewExpiryText.Text = loc.Text("OrbitPowerPreviewExpires",
                planPreview.Evidence.ExpiresAtUtc.ToLocalTime().ToString("G", loc.Culture));
            return;
        }
        if (_powerTimeoutPreview is { } timeoutPreview && now >= timeoutPreview.Evidence.PreparedAtUtc && now < timeoutPreview.Evidence.ExpiresAtUtc)
        {
            OrbitPowerPreviewStatusText.Text = loc.Text("OrbitPowerPreviewReady");
            OrbitPowerPreviewDetailText.Text = loc.Text("OrbitPowerPreviewTimeout",
                loc.Text(TimeoutTargetKey(timeoutPreview.Target)),
                FormatExactTimeout(timeoutPreview.CurrentTimeout, loc.LanguageCode),
                FormatExactTimeout(timeoutPreview.RequestedTimeout, loc.LanguageCode));
            OrbitPowerPreviewExpiryText.Text = loc.Text("OrbitPowerPreviewExpires",
                timeoutPreview.Evidence.ExpiresAtUtc.ToLocalTime().ToString("G", loc.Culture));
            return;
        }

        if (_powerPlanPreview is not null || _powerTimeoutPreview is not null)
        {
            if (_powerConfirmationInFlight) InvalidateOrbitPowerControlForPresentation();
            _powerPlanPreview = null;
            _powerTimeoutPreview = null;
            OrbitPowerPreviewClearAction.IsEnabled = false;
            ResetOrbitPowerPreviewSelection();
            _powerPreviewExpired = true;
            _powerPreviewExpiryTimer?.Stop();
            OrbitPowerPreviewStatusText.Text = loc.Text("OrbitPowerPreviewExpired");
        }
        else
        {
            OrbitPowerPreviewStatusText.Text = _powerPreviewExpired ? loc.Text("OrbitPowerPreviewExpired")
                : _powerPreviewDenial is { } denial ? DenialText(loc, denial)
                : loc.Text(catalog is null ? "OrbitPowerPreviewUnavailable" : "OrbitPowerPreviewChoose");
        }
        OrbitPowerPreviewDetailText.Text = string.Empty;
        OrbitPowerPreviewExpiryText.Text = string.Empty;
        RenderOrbitPowerControlTargets(loc);
    }

    private void RenderOrbitPowerPreviewEvidence(DesktopLocalization loc, DateTimeOffset now)
    {
        if (_powerDiagnostics is not { } diagnostics || _powerPlanCatalog is not { } catalogRead)
        {
            OrbitPowerPreviewEvidenceText.Text = string.Empty;
            OrbitPowerPreviewFreshnessText.Text = string.Empty;
            return;
        }

        var measuredAt = diagnostics.MeasuredAtUtc;
        var catalogAt = catalogRead.CapturedAtUtc;
        string Age(DateTimeOffset captured) => captured == default || now < captured
            ? "-"
            : loc.Text("OrbitPowerPreviewAgeSeconds", (long)(now - captured).TotalSeconds);
        OrbitPowerPreviewEvidenceText.Text = loc.Text("OrbitPowerPreviewEvidence",
            Age(measuredAt), diagnostics.DataSource, Age(catalogAt), catalogRead.Catalog.DataSource);

        // Preview evidence has a shorter validity window than read-only diagnostics.
        // This is an explanatory hint, not an authorization check or a new provider read.
        var stale = measuredAt != default && catalogAt != default && now >= catalogAt && catalogAt >= measuredAt
            && (now - measuredAt >= PowerControlPreviewBuilder.MaximumEvidenceAge
                || now - catalogAt >= PowerControlPreviewBuilder.MaximumEvidenceAge);
        OrbitPowerPreviewFreshnessText.Text = loc.Text(stale
            ? "OrbitPowerPreviewDeniedStale" : "OrbitPowerPreviewFreshnessRule",
            (int)PowerControlPreviewBuilder.MaximumEvidenceAge.TotalSeconds);
    }

    private static void AddTimeoutChoice(List<OrbitPowerPreviewOption> options, PowerSettingTarget target,
        string targetKey, PowerTimeout current)
    {
        foreach (var choice in PowerControlOptions.TimeoutChoices)
        {
            var requested = choice.IsNever ? PowerTimeout.Never : PowerTimeout.Timed(TimeSpan.FromMinutes(choice.Minutes));
            if (requested == current) continue;
            options.Add(new OrbitPowerPreviewOption(
                target switch
                {
                    PowerSettingTarget.AcSleep => OrbitPowerPreviewKind.AcSleep,
                    PowerSettingTarget.DcSleep => OrbitPowerPreviewKind.DcSleep,
                    PowerSettingTarget.AcDisplay => OrbitPowerPreviewKind.AcDisplay,
                    _ => OrbitPowerPreviewKind.DcDisplay
                },
                null, targetKey, choice));
        }
    }

    private static string FormatPlanName(string? name, Guid? planGuid) =>
        planGuid is { } id ? $"{name} [{id:D}]" : name ?? string.Empty;

    internal static string FormatPlanPreviewForTesting(DesktopLocalization loc, PowerPlanChangePreview preview) =>
        loc.Text("OrbitPowerPreviewPlan",
            FormatPlanName(preview.Evidence.ActivePlanName, preview.Evidence.ActiveSchemeGuid),
            FormatPlanName(preview.SelectedPlanName, preview.SelectedSchemeGuid));

    private static string FormatExactTimeout(PowerTimeout timeout, string languageCode)
    {
        if (timeout.Kind != PowerTimeoutKind.Timed || timeout.Duration is not { } duration)
            return PowerDiagnosticsText.FormatTimeout(timeout, languageCode);

        var seconds = duration.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.GetCultureInfo(languageCode));
        return $"{seconds} {PowerDiagnosticsText.Get(languageCode, "UnitSecond")}";
    }

    private async void OrbitPowerPreviewChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingPowerPreviewChoices) return;
        InvalidateOrbitPowerControlForSelection();
        _powerPreviewDenial = null;
        _powerPreviewExpired = false;
        _powerPreviewExpiryTimer?.Stop();
        _powerPlanPreview = null;
        _powerTimeoutPreview = null;
        var loc = _localization ?? DesktopLocalization.ForCurrentUser();
        if (_powerConfirmationInFlight)
        {
            RenderOrbitPowerDiagnostics(loc);
            return;
        }
        if (OrbitPowerPreviewChoice.SelectedItem is not OrbitPowerPreviewOption choice
            || _powerDiagnostics is not { } diagnostics)
        {
            RenderOrbitPowerPreview(loc);
            return;
        }
        if (_powerPlanCatalog is not { } catalogRead)
        {
            RenderOrbitPowerPreview(loc);
            return;
        }

        var now = OrbitPowerPreviewClock();
        if (choice.Kind == OrbitPowerPreviewKind.Plan && choice.PlanGuid is { } planGuid)
        {
            if (PowerDiagnosticsService is { IsSimulated: false } && LoadOrbitPowerDiagnosticsAsync is not null)
            {
                await ReadOrbitPowerDiagnosticsAsync(planGuid, diagnostics.PowerPlan?.SchemeGuid);
                return;
            }
            var result = PowerControlPreviewBuilder.PreparePlanChange(diagnostics, catalogRead, planGuid, now);
            _powerPlanPreview = result.Preview;
            _powerPreviewDenial = result.DenialReason;
        }
        else if (choice.Target is { } target && choice.TimeoutOption is { } option)
        {
            var requested = option.IsNever ? PowerTimeout.Never : PowerTimeout.Timed(TimeSpan.FromMinutes(option.Minutes));
            var result = PowerControlPreviewBuilder.PrepareTimeoutChange(diagnostics, catalogRead, target, requested, now);
            _powerTimeoutPreview = result.Preview;
            _powerPreviewDenial = result.DenialReason;
        }
        else _powerPreviewDenial = PowerControlPreviewDenialReason.InvalidTimeoutTarget;

        RenderOrbitPowerPreview(loc);
        if (_powerPlanPreview is not null || _powerTimeoutPreview is not null) StartOrbitPowerPreviewExpiry();
    }
    private void InvalidateOrbitPowerPreview()
    {
        _powerDiagnosticsLoadVersion++;
        _powerDiagnosticsLoading = false;
        _powerDiagnostics = null;
        _powerPlanCatalog = null;
        _powerPreviewDenial = null;
        _powerPreviewExpired = false;
        _powerPlanPreview = null;
        _powerTimeoutPreview = null;
        ClearOrbitPowerPreviewChoices();
        RenderOrbitPowerDiagnostics(_localization ?? DesktopLocalization.ForCurrentUser());
    }

    private void ClearOrbitPowerPreviewAction(object sender, RoutedEventArgs e)
    {
        InvalidateOrbitPowerControlForSelection();
        _powerPreviewDenial = null;
        _powerPreviewExpired = false;
        _powerPreviewExpiryTimer?.Stop();
        _powerPlanPreview = null;
        _powerTimeoutPreview = null;
        ResetOrbitPowerPreviewSelection();
        RenderOrbitPowerPreview(_localization ?? DesktopLocalization.ForCurrentUser());
    }

    private void ResetOrbitPowerPreviewSelection()
    {
        _updatingPowerPreviewChoices = true;
        try { OrbitPowerPreviewChoice.SelectedItem = null; }
        finally { _updatingPowerPreviewChoices = false; }
    }

    private void StartOrbitPowerPreviewExpiry()
    {
        _powerPreviewExpiryTimer ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _powerPreviewExpiryTimer.Tick -= OrbitPowerPreviewExpiryTick;
        _powerPreviewExpiryTimer.Tick += OrbitPowerPreviewExpiryTick;
        _powerPreviewExpiryTimer.Start();
    }

    private void OrbitPowerPreviewExpiryTick(object? sender, EventArgs e)
    {
        ObserveOrbitPowerControlContext();
        var now = OrbitPowerPreviewClock();
        var active = _powerPlanPreview is { } plan && now >= plan.Evidence.PreparedAtUtc && now < plan.Evidence.ExpiresAtUtc
            || _powerTimeoutPreview is { } timeout && now >= timeout.Evidence.PreparedAtUtc && now < timeout.Evidence.ExpiresAtUtc;
        if (!active)
        {
            _powerPreviewExpiryTimer?.Stop();
            if (_powerPlanPreview is not null || _powerTimeoutPreview is not null)
            {
                if (_powerConfirmationInFlight) InvalidateOrbitPowerControlForPresentation();
                _powerPlanPreview = null;
                _powerTimeoutPreview = null;
                _powerPreviewExpired = true;
                ResetOrbitPowerPreviewSelection();
                RenderOrbitPowerPreview(_localization ?? DesktopLocalization.ForCurrentUser());
            }
        }
    }

    private void ClearOrbitPowerPreviewChoices()
    {
        _powerPreviewExpiryTimer?.Stop();
        _updatingPowerPreviewChoices = true;
        try
        {
            OrbitPowerPreviewChoice.ItemsSource = null;
            OrbitPowerPreviewChoice.IsEnabled = false;
        }
        finally
        {
            _updatingPowerPreviewChoices = false;
        }
    }

    private static string TimeoutTargetKey(PowerSettingTarget target) => target switch
    {
        PowerSettingTarget.AcSleep => "OrbitPowerTargetAcSleep",
        PowerSettingTarget.DcSleep => "OrbitPowerTargetDcSleep",
        PowerSettingTarget.AcDisplay => "OrbitPowerTargetAcDisplay",
        _ => "OrbitPowerTargetDcDisplay"
    };

    private static string DenialText(DesktopLocalization loc, PowerControlPreviewDenialReason? reason) =>
        loc.Text(reason switch
        {
            PowerControlPreviewDenialReason.MissingEvidence => "OrbitPowerPreviewDeniedMissingEvidence",
            PowerControlPreviewDenialReason.MissingProvenance => "OrbitPowerPreviewDeniedMissingProvenance",
            PowerControlPreviewDenialReason.SimulatedEvidence => "OrbitPowerPreviewDeniedSimulated",
            PowerControlPreviewDenialReason.UnsuccessfulDiagnostics => "OrbitPowerPreviewDeniedUnsuccessful",
            PowerControlPreviewDenialReason.IncompletePlanEvidence => "OrbitPowerPreviewDeniedIncompletePlan",
            PowerControlPreviewDenialReason.UnsupportedPlanCatalog => "OrbitPowerPreviewDeniedCatalog",
            PowerControlPreviewDenialReason.InvalidPlanCatalog => "OrbitPowerPreviewDeniedCatalog",
            PowerControlPreviewDenialReason.ConflictingActivePlan => "OrbitPowerPreviewDeniedConflictingPlan",
            PowerControlPreviewDenialReason.ConflictingProvenance => "OrbitPowerPreviewDeniedConflictingProvenance",
            PowerControlPreviewDenialReason.ConflictingDataSource => "OrbitPowerPreviewDeniedConflictingSource",
            PowerControlPreviewDenialReason.EvidenceTimestampInvalid => "OrbitPowerPreviewDeniedTimestamp",
            PowerControlPreviewDenialReason.EvidenceStale => "OrbitPowerPreviewDeniedStale",
            PowerControlPreviewDenialReason.SelectedPlanUnavailable => "OrbitPowerPreviewDeniedPlanUnavailable",
            PowerControlPreviewDenialReason.NoChangeRequested => "OrbitPowerPreviewDeniedNoChange",
            PowerControlPreviewDenialReason.InvalidTimeoutTarget => "OrbitPowerPreviewDeniedTimeoutTarget",
            PowerControlPreviewDenialReason.BatteryEvidenceUnavailable => "OrbitPowerPreviewDeniedBattery",
            PowerControlPreviewDenialReason.TimeoutCurrentValueUnknown => "OrbitPowerPreviewDeniedTimeoutUnknown",
            PowerControlPreviewDenialReason.TimeoutChoiceUnsupported => "OrbitPowerPreviewDeniedTimeoutUnsupported",
            _ => "OrbitPowerPreviewDeniedUnavailable"
        });
    internal static string PowerDiagnosticsState(PowerDiagnosticsSnapshot sample, DateTimeOffset now)
    {
        if (sample.IsSimulated || sample.MeasuredAtUtc > now || string.IsNullOrWhiteSpace(sample.DataSource)) return "unknown";
        if (now - sample.MeasuredAtUtc > TimeSpan.FromMinutes(3)) return "stale";
        var available = sample.PowerSupply.Availability != DataAvailability.Unavailable
            || sample.PowerPlan.Availability != DataAvailability.Unavailable
            || sample.SleepCapabilities.Availability != DataAvailability.Unavailable
            || sample.BatteryHealth.Availability != DataAvailability.Unavailable;
        if (!available || sample.RunState != DiagnosticsRunState.Succeeded) return "unavailable";
        return sample.SectionFailures.Count == 0 ? "available" : "partial";
    }

    private void OpenProcessesManagement(object sender, RoutedEventArgs e) => WindowsAreaRequested?.Invoke(WindowsArea.Processes);
    private void OpenServicesManagement(object sender, RoutedEventArgs e) => WindowsAreaRequested?.Invoke(WindowsArea.Services);
    private void OpenApplicationsManagement(object sender, RoutedEventArgs e) => WindowsAreaRequested?.Invoke(WindowsArea.Applications);
    private void OpenStartupManagement(object sender, RoutedEventArgs e) => WindowsAreaRequested?.Invoke(WindowsArea.Startup);
    private void OpenHardwareManagement(object sender, RoutedEventArgs e) => HardwareManagementRequested?.Invoke();
    private void OpenDeviceCenter(object sender, RoutedEventArgs e) => DeviceCenterRequested?.Invoke();
    private void OpenAutomationSimulation(object sender, RoutedEventArgs e) => AutomationSimulationRequested?.Invoke();
    private void OpenSecurityDetails(object sender, RoutedEventArgs e) => SecurityDetailsRequested?.Invoke();

    private RadioButton[] CreateChoices(Panel panel, bool map) =>
        Enum.GetValues<Subsystem>().Select(id =>
        {
            var choice = new RadioButton();
            choice.Checked += (_, _) => { if (!_syncingChoices) Open(id, choice); };
            choice.Click += (_, _) => Open(id, choice);
            AutomationProperties.SetAutomationId(choice, panel.Name + id);
            if (map)
            {
                var (row, column) = MapPositions[(int)id];
                Grid.SetRow(choice, row);
                Grid.SetColumn(choice, column);
                choice.VerticalAlignment = VerticalAlignment.Center;
                choice.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            panel.Children.Add(choice);
            return choice;
        }).ToArray();

    internal void Render(DashboardSnapshot? snapshot, DesktopLocalization localization, DateTimeOffset now)
    {
        var snapshotChanged = !ReferenceEquals(_snapshot, snapshot);
        if (snapshotChanged)
        {
            _ramProcessLoad = null;
            if (_selected == Subsystem.Network)
            {
                _networkDiagnosticsRequestVersion++;
                _networkDiagnostics = null;
                _networkDiagnosticsCompletedAt = null;
                _networkDiagnosticsRequested = false;
                _networkDiagnosticsLoading = false;
            }
        }
        _snapshot = snapshot;
        _localization = localization;
        _now = now;
        _securityNow = now;
        ObserveOrbitPowerControlContext();
        RequestLocalNotificationControllerRefresh();
        foreach (var id in Enum.GetValues<Subsystem>())
        {
            var label = Label(id, localization);
            var status = localization.Text(AvailabilityKey(id, localization));
            foreach (var choice in new[] { _mapButtons[(int)id], _listButtons[(int)id] })
            {
                choice.Content = label;
                choice.Tag = status;
                AutomationProperties.SetName(choice, label);
                AutomationProperties.SetHelpText(choice, status);
            }
        }
        RenderProductComponents(localization);
        RenderCenter(localization);
        RenderNotificationHistory();
        RenderNotificationSettings();
        RenderOutboundLoadedConfiguration();
        RenderSelection();
        if (_recommendationSummary is { } recommendationSummary)
            RenderRecommendationSummary(recommendationSummary);
        RenderOrbitPowerDiagnostics(localization);
        if (snapshotChanged && _selected == Subsystem.Memory) RequestRamProcessLoad();
        if (snapshotChanged && _selected == Subsystem.Network) RequestNetworkDiagnostics();
    }

    private void RenderOutboundLoadedConfiguration()
    {
        if (_localization is not { } loc) return;
        var loaded = _snapshot?.OutboundLoadedConfiguration;
        if (loaded is not { EnablePushover: bool push, EnableHeartbeat: bool heartbeat } ||
            loaded.SampledAtUtc == default || loaded.SampledAtUtc.Offset != TimeSpan.Zero ||
            !ViewFreshness.IsFresh(loaded.SampledAtUtc, _now))
        {
            OrbitOutboundLoadedConfigurationText.Text = loc.Text("OrbitOutboundLoadedConfigurationUnknown");
            return;
        }
        OrbitOutboundLoadedConfigurationText.Text = loc.Text("OrbitOutboundLoadedConfigurationStatus",
            loc.Text(push ? "OrbitNotificationEnabled" : "OrbitNotificationDisabled"),
            loc.Text(heartbeat ? "OrbitNotificationEnabled" : "OrbitNotificationDisabled"),
            loaded.SampledAtUtc.ToLocalTime().ToString("G", loc.Culture));
    }
    private void RenderNotificationHistory()
    {
        if (_localization is not { } loc) return;
        var history = _snapshot?.NotificationDeliveryHistory;
        OrbitNotificationHistoryRows.Children.Clear();
        if (history is null)
        {
            OrbitNotificationHistoryStatusText.Text = loc.Text("NotificationDeliveryHistoryUnavailable");
            OrbitNotificationHistoryTimeText.Text = loc.Text("NotificationDeliveryHistoryNoTime");
            return;
        }

        var isFresh = ViewFreshness.IsFresh(history.SampledAtUtc, _now);
        var statusKey = !isFresh ? "NotificationDeliveryHistoryStale" : history.Status switch
        {
            "available" => "NotificationDeliveryHistoryAvailable",
            "empty" => "NotificationDeliveryHistoryEmpty",
            "partial" => "NotificationDeliveryHistoryPartial",
            _ => "NotificationDeliveryHistoryUnavailable"
        };
        OrbitNotificationHistoryStatusText.Text = loc.Text(statusKey);
        OrbitNotificationHistoryTimeText.Text = isFresh
            ? loc.Text("NotificationDeliveryHistorySampledAt", history.SampledAtUtc.ToLocalTime().ToString("G", loc.Culture))
            : loc.Text("NotificationDeliveryHistoryNoTime");
        if (!isFresh || history.Status is not ("available" or "partial")) return;

        foreach (var item in history.Events.Take(8))
        {
            static string StateKey(string? state) => state switch
            {
                "Local" => "NotificationDeliveryStateLocal",
                "Sent" => "NotificationDeliveryStateSent",
                "PendingAcknowledgement" => "NotificationDeliveryStatePending",
                "Acknowledged" => "NotificationDeliveryStateAcknowledged",
                "Expired" => "NotificationDeliveryStateExpired",
                "Failed" => "NotificationDeliveryStateFailed",
                "Uncertain" => "NotificationDeliveryStateUncertain",
                "Disabled" => "NotificationDeliveryStateDisabled",
                "Queued" => "NotificationDeliveryStateQueued",
                _ => "NotificationDeliveryStateUnknown"
            };
            OrbitNotificationHistoryRows.Children.Add(new TextBlock
            {
                Text = loc.Text("NotificationDeliveryHistoryRecordedEvent", loc.Text(StateKey(item.State)),
                    item.AtUtc.ToLocalTime().ToString("G", loc.Culture),
                    loc.Text(StateKey(item.CurrentRecordedState))),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 2)
            });
        }
    }

    private void RenderNotificationSettings()
    {
        if (_localization is not { } loc) return;
        var preferences = _notificationPreferences;
        OrbitNotificationSettingsStatusText.Text = loc.Text(_notificationSettingsStatusKey,
            _notificationRevision);
        OrbitNotificationReadbackText.Text = _notificationReadbackState switch
        {
            NotificationReadbackState.Current => loc.Text("OrbitNotificationPersistenceReadback",
                loc.Text(preferences.LocalInApp.Enabled ? "OrbitNotificationEnabled" : "OrbitNotificationDisabled"),
                loc.Text(preferences.PushoverPush.Enabled ? "OrbitNotificationEnabled" : "OrbitNotificationDisabled"),
                loc.Text(preferences.Heartbeat.Enabled ? "OrbitNotificationEnabled" : "OrbitNotificationDisabled"),
                _notificationRevision),
            NotificationReadbackState.Stale => loc.Text("OrbitNotificationPersistenceReadbackStale",
                loc.Text(preferences.LocalInApp.Enabled ? "OrbitNotificationEnabled" : "OrbitNotificationDisabled"),
                loc.Text(preferences.PushoverPush.Enabled ? "OrbitNotificationEnabled" : "OrbitNotificationDisabled"),
                loc.Text(preferences.Heartbeat.Enabled ? "OrbitNotificationEnabled" : "OrbitNotificationDisabled"),
                _notificationRevision),
            _ => loc.Text("OrbitNotificationPersistenceReadbackUnverified")
        };
        if (_notificationPreviews is null)
            OrbitNotificationPreviewStatusText.Text = loc.Text("OrbitNotificationPreviewNotReady");
    }

    internal async Task LoadNotificationPreferencesAsync(
        CancellationToken cancellationToken = default)
    {
        if (_notificationLoading || _notificationSaving) return;
        OnLocalNotificationPreferencesLoading();
        var target = _notificationTarget;
        var coordinator = _notificationPersistence;
        if (target is null || coordinator is null)
        {
            if (_notificationReadbackState == NotificationReadbackState.Current)
                _notificationReadbackState = NotificationReadbackState.Stale;
            _notificationSettingsStatusKey = "OrbitNotificationPersistenceDefaultOff";
            RenderNotificationSettings();
            return;
        }

        _notificationLoading = true;
        UpdateNotificationSaveAvailability();
        NotificationPreferenceLoadResult result;
        try
        {
            result = await coordinator.LoadAsync(target, cancellationToken);
        }
        catch
        {
            result = new(false, PersistenceCodes.Unavailable, null, null, null,
                NotificationPreferences.DefaultOff);
        }

        _notificationLoading = false;
        _notificationNeedsReload = !result.Succeeded;
        if (result.Succeeded)
        {
            ApplyNotificationPreferences(result.EffectivePreferences, result.Revision ?? 0);
            _notificationReadbackState = NotificationReadbackState.Current;
        }
        else if (_notificationReadbackState == NotificationReadbackState.Current)
        {
            _notificationReadbackState = NotificationReadbackState.Stale;
        }
        _notificationSettingsStatusKey = result.Succeeded
            ? "OrbitNotificationPersistenceLoaded"
            : StatusKeyForPersistenceCode(result.Code);
        RenderNotificationSettings();
        UpdateNotificationSaveAvailability();
        var localReadVerified = result.Succeeded && ReferenceEquals(coordinator, _notificationPersistence) &&
            Equals(target, _notificationTarget) && Equals(target, LocalNotificationPreferenceStoreInitializer.CurrentUserTarget) &&
            result.Revision is > 0 && result.Code == PersistenceCodes.Success && Equals(result.Target, target);
        if (localReadVerified) SetLocalNotificationRevisionFloor(result.Revision!.Value, result.EffectivePreferences);
        OnLocalNotificationPreferencesLoaded(localReadVerified);
    }

    private async void ReloadNotificationPreferences(object sender, RoutedEventArgs e) =>
        await LoadNotificationPreferencesAsync();

    private void ApplyNotificationPreferences(NotificationPreferences preferences, long revision)
    {
        _notificationStateVersion++;
        _notificationPreferences = preferences;
        _notificationDraft = preferences;
        _notificationRevision = revision;
        _notificationPreviews = null;
        OrbitNotificationLocalPreference.IsChecked = preferences.LocalInApp.Enabled;
        OrbitNotificationPushPreference.IsChecked = preferences.PushoverPush.Enabled;
        OrbitNotificationHeartbeatPreference.IsChecked = preferences.Heartbeat.Enabled;
        OrbitNotificationConfirmSimulation.IsChecked = false;
        OrbitNotificationConfirmSimulation.IsEnabled = false;
        OrbitNotificationPreviewRows.Children.Clear();
        OrbitNotificationPreviewStatusText.Text =
            _localization?.Text("OrbitNotificationPreviewNotReady") ?? string.Empty;
        UpdateNotificationSaveAvailability();
    }

    private void NotificationPreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (_localization is not { } loc) return;
        _notificationStateVersion++;
        _notificationDraft = _notificationDraft
            .WithEnabled(NotificationChannel.LocalInApp, OrbitNotificationLocalPreference.IsChecked == true)
            .WithEnabled(NotificationChannel.PushoverPush, OrbitNotificationPushPreference.IsChecked == true)
            .WithEnabled(NotificationChannel.Heartbeat, OrbitNotificationHeartbeatPreference.IsChecked == true);
        _notificationPreviews = null;
        OrbitNotificationConfirmSimulation.IsChecked = false;
        OrbitNotificationConfirmSimulation.IsEnabled = false;
        UpdateNotificationSaveAvailability();
        OrbitNotificationPreviewRows.Children.Clear();
        OrbitNotificationPreviewStatusText.Text = loc.Text("OrbitNotificationPreviewNotReady");
        _notificationSettingsStatusKey = "OrbitNotificationSettingsDraftChanged";
        OrbitNotificationSettingsStatusText.Text = loc.Text(_notificationSettingsStatusKey);
    }

    private void PreviewNotificationSettings(object sender, RoutedEventArgs e)
    {
        if (_localization is not { } loc) return;
        _notificationDraft = _notificationDraft
            .WithEnabled(NotificationChannel.LocalInApp, OrbitNotificationLocalPreference.IsChecked == true)
            .WithEnabled(NotificationChannel.PushoverPush, OrbitNotificationPushPreference.IsChecked == true)
            .WithEnabled(NotificationChannel.Heartbeat, OrbitNotificationHeartbeatPreference.IsChecked == true);
        var channels = new[] { NotificationChannel.LocalInApp, NotificationChannel.PushoverPush, NotificationChannel.Heartbeat }
            .Where(_notificationDraft.IsEnabled).ToArray();
        OrbitNotificationPreviewRows.Children.Clear();
        if (channels.Length == 0)
        {
            _notificationPreviews = [];
            OrbitNotificationConfirmSimulation.IsChecked = false;
            UpdateNotificationSaveAvailability();
            OrbitNotificationPreviewStatusText.Text = loc.Text("OrbitNotificationPreviewNoEnabledChannels");
            _notificationSettingsStatusKey = "OrbitNotificationPreviewNoEnabledChannels";
            OrbitNotificationSettingsStatusText.Text = loc.Text(_notificationSettingsStatusKey);
            return;
        }

        var payloads = new List<MinimalPayloadPreview>(channels.Length);
        foreach (var channel in channels)
        {
            var payloadResult = _notificationPreviewSimulation.BuildSamplePayload(channel);
            if (!payloadResult.Succeeded || payloadResult.Payload is not { SimulationOnly: true } payload)
            {
                _notificationPreviews = null;
                OrbitNotificationConfirmSimulation.IsChecked = false;
                OrbitNotificationConfirmSimulation.IsEnabled = false;
                OrbitNotificationSaveSimulationAction.IsEnabled = false;
                OrbitNotificationPreviewRows.Children.Clear();
                OrbitNotificationPreviewStatusText.Text = loc.Text("OrbitNotificationPreviewUnavailable");
                _notificationSettingsStatusKey = "OrbitNotificationPreviewUnavailable";
                OrbitNotificationSettingsStatusText.Text = loc.Text(_notificationSettingsStatusKey);
                return;
            }

            payloads.Add(payload);
            OrbitNotificationPreviewRows.Children.Add(new TextBlock
            {
                Text = FormatNotificationPreview(channel, payload, loc),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 3)
            });
        }

        _notificationPreviews = payloads.ToArray();
        OrbitNotificationConfirmSimulation.IsChecked = false;
        UpdateNotificationSaveAvailability();
        OrbitNotificationPreviewStatusText.Text = loc.Text("OrbitNotificationPreviewReady");
        _notificationSettingsStatusKey = "OrbitNotificationPreviewReady";
        OrbitNotificationSettingsStatusText.Text = loc.Text(_notificationSettingsStatusKey);
    }

    private void NotificationSimulationConfirmationChanged(object sender, RoutedEventArgs e)
    {
        if (_localization is not { } loc) return;
        var confirmed = OrbitNotificationConfirmSimulation.IsChecked == true;
        UpdateNotificationSaveAvailability();
        _notificationSettingsStatusKey = confirmed ? "OrbitNotificationConfirmationReady" :
            _notificationPreviews is null ? "OrbitNotificationSettingsDraftChanged" : "OrbitNotificationPreviewReady";
        OrbitNotificationSettingsStatusText.Text = loc.Text(_notificationSettingsStatusKey);
    }

    private async void SaveNotificationSimulation(object sender, RoutedEventArgs e) =>
        await SaveNotificationPreferencesAsync();

    internal Task SaveNotificationPreferencesAsync() =>
        SaveNotificationPreferencesAsync(CancellationToken.None);

    internal async Task SaveNotificationPreferencesAsync(CancellationToken cancellationToken)
    {
        if (_localization is not { } loc) return;
        var target = _notificationTarget;
        var coordinator = _notificationPersistence;
        if (_notificationSaving || _notificationLoading) return;
        if (_notificationNeedsReload || target is null || coordinator is null || _notificationRevision <= 0)
        {
            _notificationSettingsStatusKey = "OrbitNotificationPersistenceUnavailable";
            OrbitNotificationSettingsStatusText.Text = loc.Text(_notificationSettingsStatusKey);
            return;
        }

        var confirmed = OrbitNotificationConfirmSimulation.IsChecked == true;
        if (_notificationPreviews is null || !confirmed)
        {
            _notificationSettingsStatusKey = "OrbitNotificationConfirmationRequired";
            OrbitNotificationSettingsStatusText.Text = loc.Text(_notificationSettingsStatusKey);
            return;
        }

        var draft = _notificationDraft;
        var expectedRevision = _notificationRevision;
        var stateVersion = _notificationStateVersion;
        var encoded = NotificationPreferencesCodec.Serialize(draft);
        if (!encoded.Succeeded)
        {
            _notificationSettingsStatusKey = "OrbitNotificationPersistencePreferencesInvalid";
            OrbitNotificationSettingsStatusText.Text = loc.Text(_notificationSettingsStatusKey);
            return;
        }

        var request = new NotificationPreferencesCommitRequest(target, expectedRevision, draft);
        var confirmation = new NotificationPreferencesCommitConfirmation(
            target,
            expectedRevision,
            encoded.Bytes,
            Confirmed: true);
        _notificationSaving = true;
        InvalidateLocalNotificationOnCommitStart();
        UpdateNotificationSaveAvailability();
        _notificationSettingsStatusKey = "OrbitNotificationPersistenceSaving";
        OrbitNotificationSettingsStatusText.Text = loc.Text(_notificationSettingsStatusKey, expectedRevision);

        NotificationPreferenceCommitResult result;
        try
        {
            result = await coordinator.CommitAsync(request, confirmation, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            result = new(false, PersistenceCodes.PostCommitUncertain, NotificationPreferences.DefaultOff);
        }
        catch
        {
            result = new(false, PersistenceCodes.PostCommitUncertain, NotificationPreferences.DefaultOff);
        }
        finally
        {
            _notificationSaving = false;
        }

        if (stateVersion != _notificationStateVersion)
        {
            OnLocalNotificationSaveFailedOrUncertain();
            // No earlier confirmation can authorize another save after a stale completion.
            _notificationNeedsReload = true;
            if (_notificationReadbackState == NotificationReadbackState.Current)
                _notificationReadbackState = NotificationReadbackState.Stale;
            InvalidateNotificationPreview();
            _notificationSettingsStatusKey = "OrbitNotificationPersistenceStale";
            RenderNotificationSettings();
            UpdateNotificationSaveAvailability();
            return;
        }

        if (result.Succeeded)
        {
            var revision = result.Code == PersistenceCodes.NoChange
                ? expectedRevision
                : expectedRevision + 1;
            ApplyNotificationPreferences(result.EffectivePreferences, revision);
            _notificationReadbackState = NotificationReadbackState.Current;
            _notificationSettingsStatusKey = result.EffectivePreferences is
            {
                LocalInApp.Enabled: false, PushoverPush.Enabled: false, Heartbeat.Enabled: false
            } ? "OrbitNotificationPersistenceNoPayloadSaved" : "OrbitNotificationPersistenceSaved";
            RenderNotificationSettings();
            if (ReferenceEquals(coordinator, _notificationPersistence) && Equals(target, _notificationTarget) &&
                Equals(target, LocalNotificationPreferenceStoreInitializer.CurrentUserTarget))
            {
                SetLocalNotificationRevisionFloor(revision, result.EffectivePreferences);
                OnLocalNotificationSaveSucceeded();
            }
            else OnLocalNotificationSaveFailedOrUncertain();
            return;
        }

        OnLocalNotificationSaveFailedOrUncertain();
        _notificationNeedsReload = true;
        if (_notificationReadbackState == NotificationReadbackState.Current)
            _notificationReadbackState = NotificationReadbackState.Stale;
        InvalidateNotificationPreview();
        _notificationSettingsStatusKey = StatusKeyForPersistenceCode(result.Code);
        RenderNotificationSettings();
        UpdateNotificationSaveAvailability();
    }

    private void InvalidateNotificationPreview()
    {
        _notificationPreviews = null;
        OrbitNotificationConfirmSimulation.IsChecked = false;
        OrbitNotificationPreviewRows.Children.Clear();
        OrbitNotificationPreviewStatusText.Text = _localization?.Text("OrbitNotificationPreviewNotReady") ?? string.Empty;
    }

    private void UpdateNotificationSaveAvailability()
    {
        var canPersist = _notificationTarget is not null &&
            _notificationPersistence is not null &&
            _notificationRevision > 0 &&
            !_notificationSaving && !_notificationLoading && !_notificationNeedsReload;
        OrbitNotificationReloadAction.IsEnabled = _notificationTarget is not null &&
            _notificationPersistence is not null && !_notificationSaving && !_notificationLoading;
        OrbitNotificationLocalPreference.IsEnabled = !_notificationLoading;
        OrbitNotificationPushPreference.IsEnabled = !_notificationLoading;
        OrbitNotificationHeartbeatPreference.IsEnabled = !_notificationLoading;
        var previewReady = _notificationPreviews is not null;
        var confirmed = OrbitNotificationConfirmSimulation.IsChecked == true;
        OrbitNotificationConfirmSimulation.IsEnabled = canPersist && previewReady;
        OrbitNotificationSaveSimulationAction.IsEnabled = canPersist && previewReady && confirmed;
    }

    private static string StatusKeyForPersistenceCode(string code) => code switch
    {
        PersistenceCodes.Missing => "OrbitNotificationPersistenceMissing",
        PersistenceCodes.Corrupt or PersistenceCodes.Malformed or PersistenceCodes.InputEmpty or
            PersistenceCodes.InputTooLarge or PersistenceCodes.DuplicateProperty or
            PersistenceCodes.UnknownProperty or PersistenceCodes.PropertyMissing or
            PersistenceCodes.PropertyNull or PersistenceCodes.PropertyInvalid => "OrbitNotificationPersistenceCorrupt",
        PersistenceCodes.VersionUnknown => "OrbitNotificationPersistenceVersionUnknown",
        PersistenceCodes.Denied => "OrbitNotificationPersistenceDenied",
        PersistenceCodes.Uncertain => "OrbitNotificationPersistenceUncertain",
        PersistenceCodes.Unavailable => "OrbitNotificationPersistenceUnavailable",
        PersistenceCodes.Canceled => "OrbitNotificationPersistenceCanceled",
        PersistenceCodes.RevisionConflict => "OrbitNotificationPersistenceRevisionConflict",
        PersistenceCodes.PostCommitUncertain => "OrbitNotificationPersistencePostCommitUncertain",
        PersistenceCodes.PreferencesInvalid => "OrbitNotificationPersistencePreferencesInvalid",
        _ => "OrbitNotificationPersistenceUnavailable"
    };

    internal void ShowNotificationPreferenceInitializationFailure(string code)
    {
        OnLocalNotificationSaveFailedOrUncertain();
        _notificationNeedsReload = true;
        ApplyNotificationPreferences(NotificationPreferences.DefaultOff, 0);
        _notificationSettingsStatusKey = StatusKeyForPersistenceCode(code);
        RenderNotificationSettings();
    }

    private static string FormatNotificationPreview(NotificationChannel channel, MinimalPayloadPreview payload,
        DesktopLocalization localization)
    {
        var channelKey = channel switch
        {
            NotificationChannel.PushoverPush => "OrbitNotificationPushoverPush",
            NotificationChannel.Heartbeat => "OrbitNotificationHeartbeat",
            _ => "OrbitNotificationLocalInApp"
        };
        var details = channel == NotificationChannel.Heartbeat
            ? localization.Text("OrbitNotificationHeartbeatPayloadDetails",
                payload.HeartbeatState switch
                {
                    "healthy" => localization.Text("OrbitNotificationHeartbeatHealthy"),
                    "degraded" => localization.Text("OrbitNotificationHeartbeatDegraded"),
                    _ => localization.Text("OrbitNotificationHeartbeatUnknown")
                },
                payload.ObservedMinuteUtc?.ToLocalTime().ToString("G", localization.Culture) ??
                    localization.Text("OrbitNotificationNoSampleTime"))
            : localization.Text("OrbitNotificationPreviewDetails",
                payload.SyntheticEventCode ?? localization.Text("OrbitNotificationNoSyntheticEvent"),
                payload.Category ?? localization.Text("OrbitNotificationNotApplicable"),
                payload.Severity ?? localization.Text("OrbitNotificationNotApplicable"));
        var scopeKey = payload.LeavesDeviceIfLive
            ? "OrbitNotificationPreviewWouldBeOutbound"
            : "OrbitNotificationPreviewLocalOnly";
        return localization.Text("OrbitNotificationPreviewSynthetic") + " " +
            localization.Text("OrbitNotificationPreviewChannel", localization.Text(channelKey)) + " " + details + " " +
            localization.Text(scopeKey);
    }

    internal IReadOnlyList<MinimalPayloadPreview> NotificationPreviewsForTesting => _notificationPreviews ?? [];

    internal void SetSecuritySources(ViewDefenderStatus? defender, ViewFirewallPosture? firewall,
        ViewSecureBootStatus? secureBoot = null, ViewTpmBitLockerStatus? tpmBitLocker = null,
        DateTimeOffset? observedNow = null)
    {
        _securityNow = observedNow ?? _now;
        _defenderStatus = defender;
        _firewallPosture = firewall;
        _secureBootStatus = secureBoot;
        _tpmBitLockerStatus = tpmBitLocker;
        if (_localization is not { } loc) return;
        var help = loc.Text("OrbitSecuritySourceLimits");
        var status = loc.Text(AvailabilityKey(Subsystem.Security, loc));
        foreach (var choice in new[] { _mapButtons[(int)Subsystem.Security], _listButtons[(int)Subsystem.Security] })
        {
            choice.Tag = status;
            AutomationProperties.SetHelpText(choice, status + ". " + help);
        }
        RenderCenter(loc);
        if (_selected == Subsystem.Security) RenderSelection();
    }

    internal void SetGpuEngineStatus(ViewGpuEngineStatus? status)
    {
        _gpuEngineStatus = status;
        if (_localization is not { } loc) return;
        RenderCenter(loc);
        if (_selected == Subsystem.Gpu) RenderSelection();
    }

    internal void SetRamHistory(ViewMetric[] points, bool loaded)
    {
        _ramHistory = points ?? [];
        _ramHistoryLoaded = loaded;
        if (_selected == Subsystem.Memory) RenderRamDetails();
    }

    private static string Label(Subsystem id, DesktopLocalization loc) => id switch
    {
        Subsystem.Cpu => "CPU",
        Subsystem.Memory => "RAM",
        Subsystem.Gpu => "GPU",
        Subsystem.Disks => loc.Text("OrbitAreaDisksAndStorage"),
        Subsystem.Network => loc.Text("Network"),
        Subsystem.Processes => loc.Text("ProcessesAndServices"),
        Subsystem.Hardware => loc.Text("OrbitAreaHardwareAndDevices"),
        _ => loc.Text("OrbitAreaSecurityAndSystem")
    };

    private void SyncChoices()
    {
        _syncingChoices = true;
        _mapButtons[(int)_selected].IsChecked = true;
        _listButtons[(int)_selected].IsChecked = true;
        _syncingChoices = false;
    }

    private void Open(Subsystem id, FrameworkElement opener, bool focusDetail = false)
    {
        _showingOrbitIncidents = false;
        if (_selected != id) _ramProcessRequestVersion++;
        if (_selected != id) _networkDiagnosticsRequestVersion++;
        if (_selected != id && _selected == Subsystem.Disks)
        {
            _orbitDiskHistoryRequestVersion++;
            _orbitDiskHistory = null;
            _orbitDiskHistoryRequested = _orbitDiskHistoryLoading = false;
        }
        _selected = id;
        _opener = opener;
        SyncChoices();
        RenderSelection();
        SetDetailToggle(true);
        Detail.Visibility = Visibility.Visible;
        ArrangeLayout();
        if (id == Subsystem.Memory) RequestRamProcessLoad();
        if (id == Subsystem.Network) RequestNetworkDiagnostics();
        if (id == Subsystem.Disks) RequestOrbitDiskHistory();
        if (focusDetail)
        {
            Detail.UpdateLayout();
            DetailTitle.Focus();
            DetailTitle.BringIntoView();
        }
    }

    private void ToggleDetail(object sender, RoutedEventArgs e)
    {
        if (_settingDetailState) return;
        if (ShowDetail.IsChecked == true) Open(_selected, ShowDetail);
        else CollapseDetail();
    }

    private void SetDetailToggle(bool isOpen)
    {
        _settingDetailState = true;
        ShowDetail.IsChecked = isOpen;
        _settingDetailState = false;
    }

    private void CloseDetail(object sender, RoutedEventArgs e) => CollapseDetail();

    private void CollapseDetail(bool restoreFromComponent = false)
    {
        var restoreFocus = restoreFromComponent || Detail.IsKeyboardFocusWithin;
        _networkDiagnosticsRequestVersion++;
        _networkDiagnosticsLoading = false;
        if (_selected == Subsystem.Disks)
        {
            _orbitDiskHistoryRequestVersion++;
            _orbitDiskHistory = null;
            _orbitDiskHistoryRequested = _orbitDiskHistoryLoading = false;
        }
        SetDetailToggle(false);
        _showingOrbitIncidents = false;
        var visibleChoices = Map.Visibility == Visibility.Visible ? _mapButtons : _listButtons;
        if (restoreFocus && !(_opener is { IsVisible: true, IsEnabled: true } && _opener.Focus())
            && !visibleChoices[(int)_selected].Focus())
            ShowDetail.Focus();
        Detail.Visibility = Visibility.Collapsed;
        ArrangeLayout();
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Escape && Detail.IsVisible && IsKeyboardFocusWithin)
        {
            CollapseDetail(restoreFromComponent: true);
            e.Handled = true;
            return;
        }

        if (e.OriginalSource is not RadioButton choice) return;
        var choices = Map.Visibility == Visibility.Visible ? _mapButtons : _listButtons;
        var index = Array.IndexOf(choices, choice);
        if (index < 0) return;

        if (e.Key is Key.Left or Key.Up or Key.Right or Key.Down)
        {
            // Follow the same area order in both layouts. Exploration keeps the open selection.
            var step = e.Key is Key.Left or Key.Up ? -1 : 1;
            choices[(index + step + choices.Length) % choices.Length].Focus();
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Space)
        {
            Open((Subsystem)index, choice, focusDetail: true);
            e.Handled = true;
        }
    }

    private void AttachLayoutHost(object sender, RoutedEventArgs e)
    {
        _layoutWindow = Window.GetWindow(this);
        if (_layoutWindow is not null) _layoutWindow.SizeChanged += LayoutSizeChanged;
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollViewer scroll) continue;
            _viewport = scroll;
            _viewport.ScrollChanged += ViewportChanged;
            break;
        }
        ArrangeLayout();
    }

    private void DetachLayoutHost(object sender, RoutedEventArgs e)
    {
        if (_layoutWindow is not null) _layoutWindow.SizeChanged -= LayoutSizeChanged;
        if (_viewport is not null) _viewport.ScrollChanged -= ViewportChanged;
        _layoutWindow = null;
        _viewport = null;
    }

    private void LayoutSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeLayout();
    private void ListPreferenceChanged(object sender, RoutedEventArgs e) => ArrangeLayout();

    private void ViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportHeightChange != 0) ArrangeLayout();
    }

    private void ArrangeLayout()
    {
        // A wide window can still have a short scrolling viewport. Keep every
        // area reachable in the list and move the existing detail in place.
        var height = _viewport is { ViewportHeight: > 0 } viewport ? viewport.ViewportHeight
            : _layoutWindow is { ActualHeight: > 0 } window ? window.ActualHeight
            : 0;
        var mapFits = ActualWidth >= WideWidth && height >= WideHeight;
        UseList.Visibility = mapFits ? Visibility.Visible : Visibility.Collapsed;
        var showMap = mapFits && UseList.IsChecked != true;
        var source = showMap ? _listButtons : _mapButtons;
        var destination = showMap ? _mapButtons : _listButtons;
        var focusedIndex = Array.FindIndex(source, choice => choice.IsKeyboardFocused);
        if (showMap) Map.Visibility = Visibility.Visible;
        else SubsystemList.Visibility = Visibility.Visible;
        if (focusedIndex >= 0) destination[focusedIndex].Focus();
        // The center and orbit areas share auto-sized rows in map mode;
        // recommendations and translated text may grow beyond the minimum.
        // List mode keeps the same center card at full width outside Map.
        var centerParent = showMap ? Map : OrbitLayout;
        if (!ReferenceEquals(Center.Parent, centerParent))
        {
            var centerFocus = Center.IsKeyboardFocusWithin ? Keyboard.FocusedElement : null;
            ((Panel)Center.Parent).Children.Remove(Center);
            Grid.SetRow(Center, showMap ? 1 : 0);
            Grid.SetColumn(Center, showMap ? 1 : 0);
            centerParent.Children.Add(Center);
            if (centerFocus is not null) Keyboard.Focus(centerFocus);
        }
        Map.Visibility = MapHeading.Visibility = showMap ? Visibility.Visible : Visibility.Collapsed;
        SubsystemList.Visibility = ListHeading.Visibility = showMap ? Visibility.Collapsed : Visibility.Visible;
        SubsystemList.Columns = ActualWidth >= 360 ? 2 : 1;

        // A side-by-side detail halves the map width. Keep both columns at
        // least as wide as the map-fit threshold so the center card does not
        // collapse into narrow text fragments in a compact window.
        var sideBySide = showMap && Detail.Visibility == Visibility.Visible && ActualWidth >= SideBySideDetailWidth;
        DetailColumn.Width = sideBySide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(Detail, sideBySide ? 1 : 0);
        Grid.SetRow(Detail, sideBySide ? 0 : 1);
        Detail.Margin = sideBySide ? new Thickness(16, 0, 0, 0) : new Thickness(0, 12, 0, 0);
    }

    private void RenderProductComponents(DesktopLocalization loc)
    {
        var overview = _snapshot is { } view && ViewFreshness.IsFresh(view.GeneratedAtUtc, _now) ? view : null;
        var states = overview?.ProductServiceStates;
        var evidence = states?.Evidence;
        if (evidence is not null)
        {
            if (evidence.Source != ServiceStateCoverage.ServiceControllerSource || evidence.AtUtc > overview?.GeneratedAtUtc)
                evidence = null;
            else if (evidence.AtUtc is { } at && !ViewFreshness.IsFresh(at, _now))
                evidence = evidence with { Status = "stale", Reason = "sample_expired" };
        }

        string WindowsState(HostServiceStatus? state) => evidence?.Status switch
        {
            "available" when evidence.AtUtc is not null && evidence.Reason is null && state is { } known
                && known != HostServiceStatus.Unknown && Enum.IsDefined(known) => TechnicalText.Format(known.ToString(), loc.Culture),
            "access_denied" => loc.Text("DataTrustAccessDenied"),
            "stale" => loc.Text("DataTrustStale"),
            "unavailable" => loc.Text("DataTrustUnavailable"),
            _ => loc.Text(overview is null ? "DataTrustUnavailable" : "DataTrustUnknown")
        };

        OrbitProductServiceText.Text = loc.Text("OrbitProductServiceLine",
            loc.Text(overview is null ? "OrbitProductServiceUnavailable" : "OrbitProductServiceResponding"));
        OrbitProductHelperText.Text = loc.Text("OrbitProductHelperLine", WindowsState(states?.Helper));

        var noTime = loc.Text("DataTrustNoTime");
        OrbitProductServiceDetails.Text = ViewProductServiceStates.ServiceName + " · "
            + loc.Text("DataTrustMeta", "overview", overview?.GeneratedAtUtc.ToLocalTime().ToString("G", loc.Culture) ?? noTime)
            + "\n" + loc.Text("OrbitProductWindowsState", WindowsState(states?.Service));
        OrbitProductHelperDetails.Text = ViewProductServiceStates.HelperName + " · "
            + (evidence is null
                ? loc.Text("DataTrustMeta", ServiceStateCoverage.ServiceControllerSource, noTime)
                : DataTrustDisplay.Describe(loc, evidence.Status == "access_denied"
                    ? evidence with { Status = "unavailable" } : evidence));
    }

    private void RenderCenter(DesktopLocalization loc)
    {
        var snapshot = _snapshot;
        var agentStatus = "DataTrustUnknown";
        var collection = "DataTrustUnknown";
        if (snapshot is not null && ViewFreshness.IsFresh(snapshot.GeneratedAtUtc, _now))
        {
            if (snapshot.Health.Any(component => !string.IsNullOrWhiteSpace(component.Component)))
                agentStatus = snapshot.Degraded || snapshot.Health.Any(component => component.Degraded || component.Reasons is { Count: > 0 })
                    ? "DataTrustPartial" : "DataTrustAvailable";

            // The verified readings cover only part of the orbit. A source
            // status alone does not establish that its value is usable.
            if (Enum.GetValues<Subsystem>().Any(id => HasUsableReading(id, loc)))
                collection = "DataTrustPartial";
        }

        CenterAgent.Text = loc.Text("AgentComponentStatus") + " · " + loc.Text(agentStatus);
        CenterCollection.Text = loc.Text("DataCollection") + " · " + loc.Text(collection);
    }

    private bool HasUsableReading(Subsystem id, DesktopLocalization loc) =>
        id switch
        {
            Subsystem.Processes => ReadProcesses(loc).Value is not null || ReadServices(loc).Value is not null,
        Subsystem.Gpu => _gpuEngineStatus is { State: "available" or "partial" }
            && _gpuEngineStatus.Engines.Any(engine => engine.State == "available" && engine.UtilizationPercent.HasValue),
            Subsystem.Security => DefenderOrbitState(_defenderStatus, _securityNow) is "active" or "passive" or "disabled" or "partial"
                || FirewallOrbitState(_firewallPosture, _securityNow) is "available" or "partial"
                || SecureBootOrbitState(_secureBootStatus, _securityNow) is "enabled" or "disabled" or "unsupported"
                || TpmOrbitState(_tpmBitLockerStatus?.Tpm, _securityNow) is "available" or "partial"
                || BitLockerOrbitState(_tpmBitLockerStatus?.BitLocker, _securityNow) is "available" or "partial",
            _ => ReadArea(id, loc).Value is not null
        };

    private void RenderSelection()
    {
        if (_localization is not { } loc) return;
        DetailTitle.Text = _showingOrbitIncidents ? loc.Text("OrbitCenterIncidents") : Label(_selected, loc);
        var processesAreaSelected = _selected == Subsystem.Processes;
        var processesAreaActionVisibility = processesAreaSelected ? Visibility.Visible : Visibility.Collapsed;
        ProcessesManagementAction.Visibility = processesAreaActionVisibility;
        ServicesManagementAction.Visibility = processesAreaActionVisibility;
        ApplicationsManagementAction.Visibility = processesAreaActionVisibility;
        StartupManagementAction.Visibility = processesAreaActionVisibility;
        HardwareManagementAction.Visibility = _selected is Subsystem.Gpu or Subsystem.Hardware ? Visibility.Visible : Visibility.Collapsed;
        SecurityManagementAction.Visibility = _selected == Subsystem.Security ? Visibility.Visible : Visibility.Collapsed;
        WindowsEventsManagementAction.Visibility = _selected == Subsystem.Security ? Visibility.Visible : Visibility.Collapsed;
        HardwareContent.Visibility = _selected == Subsystem.Hardware ? Visibility.Visible : Visibility.Collapsed;
        GpuContent.Visibility = _selected == Subsystem.Gpu ? Visibility.Visible : Visibility.Collapsed;
        RamContent.Visibility = _selected == Subsystem.Memory ? Visibility.Visible : Visibility.Collapsed;
        NetworkContent.Visibility = _selected == Subsystem.Network ? Visibility.Visible : Visibility.Collapsed;
        SecurityContent.Visibility = _selected == Subsystem.Security ? Visibility.Visible : Visibility.Collapsed;
        DiskContent.Visibility = _selected == Subsystem.Disks ? Visibility.Visible : Visibility.Collapsed;
        TopicManagementActions.Visibility = Visibility.Visible;
        OrbitCenterIncidentSummaryContent.Visibility = _showingOrbitIncidents ? Visibility.Visible : Visibility.Collapsed;
        DetailValue.Visibility = _selected is Subsystem.Gpu or Subsystem.Memory or Subsystem.Network or Subsystem.Disks or Subsystem.Security
            ? Visibility.Collapsed : Visibility.Visible;
        if (_showingOrbitIncidents)
        {
            HardwareContent.Visibility = Visibility.Collapsed;
            GpuContent.Visibility = Visibility.Collapsed;
            RamContent.Visibility = Visibility.Collapsed;
            NetworkContent.Visibility = Visibility.Collapsed;
            SecurityContent.Visibility = Visibility.Collapsed;
            DiskContent.Visibility = Visibility.Collapsed;
            TopicManagementActions.Visibility = Visibility.Collapsed;
            ProcessesManagementAction.Visibility = Visibility.Collapsed;
            HardwareManagementAction.Visibility = Visibility.Collapsed;
            SecurityManagementAction.Visibility = Visibility.Collapsed;
            WindowsEventsManagementAction.Visibility = Visibility.Collapsed;
            DetailValue.Visibility = Visibility.Collapsed;
            DetailStatus.Text = string.Empty;
            RenderOrbitCenterIncidents(loc, _now);
            return;
        }
        if (_selected == Subsystem.Security)
        {
            DetailStatus.Text = loc.Text("OrbitSecurityScope");
            RenderSecurityDetails(loc, _securityNow);
            return;
        }
        if (_selected == Subsystem.Gpu)
        {
            DetailStatus.Text = string.Empty;
            RenderGpuEngineDetails(loc, _now);
            return;
        }
        if (_selected == Subsystem.Memory)
        {
            var ramReading = ReadArea(Subsystem.Memory, loc);
            DetailStatus.Text = DataTrustDisplay.Describe(loc, ramReading.State);
            DetailValue.Text = ramReading.Value ?? loc.Text("SubsystemNoCurrentValue");
            RenderRamDetails();
            return;
        }
        if (_selected == Subsystem.Processes)
        {
            var processes = ReadProcesses(loc);
            var services = ReadServices(loc);
            DetailStatus.Text = loc.Text("WinInventoryProcesses") + " · " + DataTrustDisplay.Describe(loc, processes.State)
                + "\n" + loc.Text("WinToolServices") + " · " + DataTrustDisplay.Describe(loc, services.State);
            DetailValue.Text = loc.Text("WinInventoryProcesses") + " · " + (processes.Value ?? loc.Text("SubsystemNoCurrentValue"))
                + "\n" + loc.Text("WinToolServices") + " · " + (services.Value ?? loc.Text("SubsystemNoCurrentValue"));
            return;
        }
        if (_selected == Subsystem.Network)
        {
            var networkReading = ReadArea(Subsystem.Network, loc);
            DetailStatus.Text = DataTrustDisplay.Describe(loc, networkReading.State);
            NetworkCurrentText.Text = networkReading.Value ?? loc.Text("SubsystemNoCurrentValue");
            RenderNetworkDetails();
            return;
        }
        if (_selected == Subsystem.Disks)
        {
            var disks = ReadArea(Subsystem.Disks, loc);
            DetailStatus.Text = DataTrustDisplay.Describe(loc, disks.State);
            DetailValue.Text = disks.Value ?? loc.Text("SubsystemNoCurrentValue");
            RenderOrbitDiskDetails();
            return;
        }

        if (_selected == Subsystem.Hardware)
        {
            RenderHardwareIncidents(loc, _now);
        }

        var reading = ReadArea(_selected, loc);
        DetailStatus.Text = DataTrustDisplay.Describe(loc, reading.State);
        DetailValue.Text = reading.Value ?? loc.Text("SubsystemNoCurrentValue");
    }

    private void RenderOrbitCenterIncidents(DesktopLocalization loc, DateTimeOffset now)
    {
        OrbitCenterIncidentRows.Children.Clear();
        OrbitCenterSelectedIncidentPanel.Visibility = Visibility.Collapsed;
        OrbitCenterOpenIncidentHistoryAction.Content = loc.Text("OrbitCenterIncidentHistory");
        OrbitCenterOpenSelectedIncidentEvidenceAction.Content = loc.Text("ReviewSavedEvidence");
        AutomationProperties.SetName(OrbitCenterOpenSelectedIncidentEvidenceAction, loc.Text("ReviewSavedEvidence"));
        AutomationProperties.SetHelpText(OrbitCenterIncidentRowsScroll, loc.Text("IncidentDetailsAndLimitedEvidence"));

        if (_snapshot is not { } snapshot)
        {
            OrbitCenterIncidentSnapshotStatusText.Text = loc.Text("OrbitCenterIncidentUnavailable");
            return;
        }

        var generatedAt = snapshot.GeneratedAtUtc;
        if (generatedAt == default || generatedAt > now)
        {
            OrbitCenterIncidentSnapshotStatusText.Text = loc.Text("OrbitCenterIncidentTimeUnknown");
            return;
        }

        var stale = !ViewFreshness.IsFresh(generatedAt, now);
        OrbitCenterIncidentSnapshotStatusText.Text = stale
            ? loc.Text("OrbitCenterIncidentStale", generatedAt.ToLocalTime().ToString("G", loc.Culture))
            : loc.Text("OrbitCenterIncidentSampled", generatedAt.ToLocalTime().ToString("G", loc.Culture));

        var incidents = (snapshot.Incidents ?? Array.Empty<ViewIncident>())
            .OrderByDescending(IncidentSortTime)
            .Take(5)
            .ToArray();
        if (incidents.Length == 0)
        {
            var empty = new TextBlock { Name = "OrbitCenterIncidentEmptyText", Text = loc.Text("OrbitCenterIncidentEmpty"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            OrbitCenterIncidentRows.Children.Add(empty);
            return;
        }

        foreach (var incident in incidents)
        {
            var incidentTime = IncidentSortTime(incident);
            var timeText = incidentTime == DateTimeOffset.MinValue || incidentTime > now
                ? loc.Text("OrbitCenterIncidentRowTimeUnknown")
                : loc.Text(incident.CreatedAtUtc is { } created && created <= now ? "OrbitCenterIncidentRowCreated" : "OrbitCenterIncidentRowObserved",
                    incidentTime.ToLocalTime().ToString("G", loc.Culture));
            var button = new Button
            {
                Content = $"{TechnicalText.Format(incident.Code, loc.Culture)} · {TechnicalText.Format(incident.State, loc.Culture)} · {timeText}",
                Tag = incident.Id,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 6, 0, 0),
                MinHeight = 36
            };
            AutomationProperties.SetName(button, loc.Text("IncidentSummary",
                TechnicalText.Format(incident.Code, loc.Culture), timeText) + " · " + loc.Text("IncidentDetailsAndLimitedEvidence"));
            button.Click += (_, _) => ShowOrbitIncidentDetails(incident, loc);
            OrbitCenterIncidentRows.Children.Add(button);
        }
        var selected = incidents.FirstOrDefault(incident => incident.Id == _selectedOrbitIncidentId);
        if (selected is not null) ShowOrbitIncidentDetails(selected, loc);
    }

    private void ShowOrbitIncidentDetails(ViewIncident incident, DesktopLocalization loc)
    {
        _selectedOrbitIncidentId = incident.Id;
        var lines = new List<string>
        {
            loc.Text("IncidentCodeStatusConfidence",
                loc.Text("IncidentSummary", TechnicalText.Format(incident.Code, loc.Culture), incident.AtUtc.ToUniversalTime().ToString("u")),
                TechnicalText.Format(incident.Code, loc.Culture),
                TechnicalText.Format(incident.State, loc.Culture), incident.Confidence),
            $"{loc.Text("DesignSeverity")}: {TechnicalText.Format(incident.Severity, loc.Culture)}",
            $"{loc.Text("Occurrences")}: {incident.Recurrences}"
        };
        if (incident.CreatedAtUtc is { } createdAt)
            lines.Add($"{loc.Text("IncidentHistoryCreated")}: {createdAt.ToUniversalTime():u}");
        if (incident.UpdatedAtUtc is { } updatedAt)
            lines.Add($"{loc.Text("IncidentHistoryUpdated")}: {updatedAt.ToUniversalTime():u}");
        if (!string.IsNullOrWhiteSpace(incident.AffectedService))
            lines.Add(loc.Text("AffectedService", incident.AffectedService));

        OrbitCenterSelectedIncidentText.Text = string.Join(Environment.NewLine, lines);
        OrbitCenterSelectedIncidentPanel.Visibility = Visibility.Visible;
    }

    private void OpenSelectedOrbitIncidentEvidence(object sender, RoutedEventArgs e) =>
        IncidentEvidenceRequested?.Invoke(_selectedOrbitIncidentId);

    private static DateTimeOffset IncidentSortTime(ViewIncident incident)
    {
        if (incident.CreatedAtUtc is { } created && created != default) return created;
        return incident.AtUtc == default ? DateTimeOffset.MinValue : incident.AtUtc;
    }

    private void RequestNetworkDiagnostics()
    {
        var load = LoadNetworkDiagnosticsAsync;
        var snapshot = _snapshot;
        if (_selected != Subsystem.Network || snapshot is null || load is null)
        {
            if (_selected == Subsystem.Network)
            {
                _networkDiagnosticsRequested = true;
                _networkDiagnosticsLoading = false;
                _networkDiagnostics = null;
                RenderNetworkDetails();
            }
            return;
        }

        if (_networkDiagnosticsLoading) return;

        var version = ++_networkDiagnosticsRequestVersion;
        _networkDiagnosticsRequested = _networkDiagnosticsLoading = true;
        _networkDiagnostics = null;
        _networkDiagnosticsCompletedAt = null;
        RenderNetworkDetails();
        _ = LoadNetworkDiagnosticsCore(load, snapshot, version);
    }

    private async Task LoadNetworkDiagnosticsCore(Func<DashboardSnapshot, Task<ViewNetworkDiagnostics?>> load,
        DashboardSnapshot snapshot, long version)
    {
        ViewNetworkDiagnostics? value;
        try { value = await load(snapshot); }
        catch { value = null; }
        if (version != _networkDiagnosticsRequestVersion || _selected != Subsystem.Network
            || !ReferenceEquals(snapshot, _snapshot)) return;
        _networkDiagnostics = value;
        _networkDiagnosticsCompletedAt = NetworkRateClock();
        _networkDiagnosticsLoading = false;
        RenderNetworkDetails();
    }

    private void RenderNetworkDetails()
    {
        if (_localization is not { } loc || _selected != Subsystem.Network) return;
        var now = _now;
        var checks = _snapshot?.NetworkChecks;
        var checksState = checks is null ? null : CurrentState(new ViewDataState("network", checks.AtUtc,
            checks.Enabled ? "available" : "partial", checks.Enabled ? null : "probe_disabled"), now);
        NetworkProbeSettingsText.Text = checksState?.Status switch
        {
            "available" => loc.Text("OrbitNetworkProbesEnabled", checks!.AtUtc.ToLocalTime().ToString("G", loc.Culture)),
            "partial" => loc.Text("OrbitNetworkProbesDisabled", checks!.AtUtc.ToLocalTime().ToString("G", loc.Culture)),
            "stale" => loc.Text("OrbitNetworkProbeSettingsStale", checks!.AtUtc.ToLocalTime().ToString("G", loc.Culture)),
            "unavailable" => DataTrustDisplay.Describe(loc, checksState),
            _ => loc.Text("OrbitNetworkProbeSettingsUnknown")
        };
        NetworkDiagnosticStateText.Text = !_networkDiagnosticsRequested
            ? loc.Text("DataTrustWaiting")
            : _networkDiagnosticsLoading
                ? loc.Text("NetDetailLoading")
                : _networkDiagnostics is null
                    ? loc.Text("NetDetailUnavailable")
                    : DataTrustDisplay.Describe(loc, CurrentState(_networkDiagnostics.Configuration, now));

        var report = _networkDiagnostics;
        RenderNetworkRates(report, loc, report is null ? now : NetworkRateClock(), _networkDiagnosticsCompletedAt);
        var configuration = CurrentState(report?.Configuration, now);
        if (report is null || configuration?.Status is not ("available" or "partial"))
            NetworkAdaptersText.Text = loc.Text("SubsystemNoCurrentValue");
        else if (report.Adapters.Count == 0 && configuration.Status == "available")
            NetworkAdaptersText.Text = loc.Text("NetDetailAdapterCount", 0) + "\n" + loc.Text("NetDetailEmpty");
        else if (report.Adapters.Count == 0)
            NetworkAdaptersText.Text = loc.Text("SubsystemNoCurrentValue");
        else
        {
            var lines = new List<string> { loc.Text("NetDetailAdapterCount", report.Adapters.Count) };
            for (var index = 0; index < report.Adapters.Count; index++)
            {
                var adapter = report.Adapters[index];
                var status = adapter.Status switch
                {
                    "Up" => "NetDetailUp", "Down" or "LowerLayerDown" => "NetDetailDown",
                    "Dormant" => "NetDetailDormant", "Testing" => "NetDetailTesting",
                    "NotPresent" => "NetDetailAbsent", _ => "DataTrustUnknown"
                };
                lines.Add(loc.Text("NetDetailAdapter", index + 1, loc.Text(status), Count(adapter.GatewayCount), Count(adapter.DnsCount)));
                lines.Add(loc.Text("NetDetailAddressFamilies", Count(adapter.Ipv4GatewayCount), Count(adapter.Ipv6GatewayCount),
                    Count(adapter.Ipv4DnsCount), Count(adapter.Ipv6DnsCount)));
            }
            if (report.AdapterLimitReached) lines.Add(loc.Text("NetDetailLimited"));
            NetworkAdaptersText.Text = string.Join("\n", lines);
        }

        var gateway = report?.Probes.FirstOrDefault(probe => probe.Kind == "Gateway");
        var internet = report?.Probes.FirstOrDefault(probe => probe.Kind == "InternetIp");
        NetworkIcmpText.Text = FormatProbe(gateway, "NetDetailGateway", icmp: true) + "\n"
            + FormatProbe(internet, "NetDetailInternet", icmp: true);
        NetworkDnsText.Text = FormatProbe(report?.Probes.FirstOrDefault(probe => probe.Kind == "DnsResolution"),
            "NetDetailDns", icmp: false);

        var incidentSnapshot = _snapshot;
        var incidents = incidentSnapshot?.Incidents.Where(item => item.AtUtc <= now).OrderByDescending(item => item.AtUtc).ToArray() ?? [];
        var currentCodes = new HashSet<string>(StringComparer.Ordinal)
            { "gateway_failure", "dns_failure", "internet_connectivity_failure" };
        var historicalCodes = new HashSet<string>(StringComparer.Ordinal)
            { "gateway_unreachable", "dns_resolution_failure", "internet_unreachable", "network_unavailable" };
        var currentIncidents = incidents.Where(item => currentCodes.Contains(item.Code)).ToArray();
        var historicalIncidents = incidents.Where(item => historicalCodes.Contains(item.Code)).ToArray();
        NetworkCurrentIncidentsText.Text = incidentSnapshot is null ? loc.Text("OrbitNetworkIncidentsUnavailable")
            : loc.Text(currentIncidents.Length == 0
                ? "OrbitNetworkNoStoredIncidents" : "OrbitNetworkStoredIncidentsCount", currentIncidents.Length);
        NetworkHistoricalIncidentsText.Text = incidentSnapshot is null ? loc.Text("OrbitNetworkIncidentsUnavailable")
            : loc.Text(historicalIncidents.Length == 0
                ? "OrbitNetworkNoLegacyIncidentRecords" : "OrbitNetworkLegacyIncidentRecordsCount", historicalIncidents.Length);
        NetworkCurrentIncidentLinks.Children.Clear();
        NetworkHistoricalIncidentLinks.Children.Clear();
        foreach (var incident in currentIncidents)
            AddIncidentLink(incident, NetworkCurrentIncidentLinks, "OrbitNetworkOpenIncidentEvidence");
        foreach (var incident in historicalIncidents)
            AddIncidentLink(incident, NetworkHistoricalIncidentLinks, "OrbitNetworkOpenIncidentEvidence");

        void AddIncidentLink(ViewIncident incident, Panel parent, string label)
        {
            var button = new Button
            {
                Content = loc.Text(label, incident.AtUtc.ToLocalTime().ToString("G", loc.Culture),
                    TechnicalText.Format(incident.Severity, loc.Culture)),
                Tag = incident.Id,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 0)
            };
            button.Click += (_, _) => IncidentEvidenceRequested?.Invoke(button.Tag as string);
            parent.Children.Add(button);
        }
        NetworkToolsAction.Visibility = CanOpenNetworkTools ? Visibility.Visible : Visibility.Collapsed;

        string Count(int? count) => count is >= 0 ? count.Value.ToString(loc.Culture) : loc.Text("DataTrustUnknown");

        string FormatProbe(ViewNetworkDiagnosticProbe? probe, string label, bool icmp)
        {
            if (probe is null) return loc.Text(label) + "\n" + loc.Text("NetDetailUnavailable");
            var state = CurrentState(probe.State, now);
            var text = loc.Text(label) + "\n" + DataTrustDisplay.Describe(loc, state);
            var reason = state?.Reason switch
            {
                "probe_disabled" => "NetDetailDisabled", "gateway_missing" => "NetDetailNoGateway",
                "response_loss" => "NetDetailPartialResponse", "read_timeout" => "NetDetailTimeout", _ => null
            };
            if (reason is not null) text += "\n" + loc.Text(reason);
            if (probe.Milliseconds is >= 0 and < double.PositiveInfinity
                && state?.Status is ("available" or "partial"))
                text += "\n" + loc.Text(icmp ? "NetDetailIcmpAverageRtt" : "NetDetailElapsed", probe.Milliseconds.Value);
            if (icmp && probe.PacketLossPercent is >= 0 and <= 100
                && state?.AtUtc is { } at && ViewFreshness.IsFresh(at, now))
                text += "\n" + loc.Text("NetDetailLoss", probe.PacketLossPercent.Value);
            return text;
        }
    }

    private void RenderNetworkRates(ViewNetworkDiagnostics? report, DesktopLocalization loc, DateTimeOffset now,
        DateTimeOffset? completedAt)
    {
        var state = report?.RateState;
        var rates = report?.Rates;
        var rows = new List<string>();
        var details = new List<string>();

        if (state is null || rates is null)
        {
            NetworkRateStateText.Text = loc.Text("OrbitNetworkRateUnavailable");
            NetworkRatesText.Text = loc.Text("SubsystemNoCurrentValue");
            NetworkRateDetailsText.Text = string.Empty;
            NetworkRateDetailsExpander.Visibility = Visibility.Collapsed;
            return;
        }

        NetworkRateDetailsExpander.Visibility = Visibility.Visible;
        details.Add(loc.Text("OrbitNetworkRateDetailSource", state.Source));
        details.Add(loc.Text("OrbitNetworkRateDetailCounter"));
        details.Add(loc.Text("OrbitNetworkRateDetailScope", report?.RateIdentityScope ?? loc.Text("DataTrustUnknown")));

        if (rates.Count == 0)
        {
            NetworkRateStateText.Text = RateReportState(state, now, completedAt);
            NetworkRatesText.Text = string.Empty;
        }
        else
        {
            var reportAge = state.AtUtc is { } reportAt ? now - reportAt : (TimeSpan?)null;
            var reportWasFutureAtCompletion = state.AtUtc is { } completedReportAt && completedAt is { } completed
                && completedReportAt > completed;
            var reportFresh = !reportWasFutureAtCompletion && reportAge is { } reportAgeValue
                && reportAgeValue >= TimeSpan.Zero && reportAgeValue <= NetworkRateFreshness;
            for (var index = 0; index < rates.Count; index++)
            {
                var rate = rates[index];
                var name = string.IsNullOrWhiteSpace(rate.Name)
                    ? loc.Text("OrbitNetworkRateAdapterFallback", index + 1)
                    : rate.Name;
                var age = now - rate.AtUtc;
                var fresh = reportFresh && age >= TimeSpan.Zero && age <= NetworkRateFreshness;
                var sampleWasFutureAtCompletion = completedAt is { } sampleCompletion && rate.AtUtc > sampleCompletion;
                var validRates = rate.Reason is null && !sampleWasFutureAtCompletion && fresh
                    && rate.ReceivedBytesPerSecond is >= 0 and < double.PositiveInfinity
                    && rate.SentBytesPerSecond is >= 0 and < double.PositiveInfinity;
                if (validRates)
                {
                    var observed = loc.Text("OrbitNetworkRateCurrent", FormatRateAge(age, loc));
                    rows.Add(loc.Text("OrbitNetworkRateAdapter", name,
                        FormatNetworkRate(rate.ReceivedBytesPerSecond!.Value, loc),
                        FormatNetworkRate(rate.SentBytesPerSecond!.Value, loc), observed));
                }
                else
                {
                    var reportIsFuture = reportAge is { } futureAge && futureAge < TimeSpan.Zero;
                    var reportIsStale = reportAge is { } staleAge && staleAge > NetworkRateFreshness;
                    var reason = reportAge is null || reportIsFuture || reportWasFutureAtCompletion
                        || sampleWasFutureAtCompletion || age < TimeSpan.Zero ? "unknown"
                        : reportIsStale || age > NetworkRateFreshness ? "stale" : rate.Reason;
                    var stateText = reason == "stale"
                        ? loc.Text("OrbitNetworkRateStale", FormatRateAge(reportIsStale ? reportAge!.Value : age, loc))
                        : RateReason(reason, loc);
                    rows.Add(loc.Text("OrbitNetworkRateAdapterState", name, stateText));
                }

                details.Add(loc.Text("OrbitNetworkRateDetailIdentity", rate.AdapterId ?? loc.Text("DataTrustUnknown"),
                    rate.InterfaceIndex?.ToString(loc.Culture) ?? loc.Text("DataTrustUnknown"), rate.Status));
                details.Add(loc.Text("OrbitNetworkRateDetailSample", rate.AtUtc.ToLocalTime().ToString("G", loc.Culture),
                    rate.Interval is { } interval ? FormatRateAge(interval, loc) : loc.Text("DataTrustUnknown")));
                details.Add(loc.Text("OrbitNetworkRateDetailValues",
                    FormatRawRate(rate.ReceivedBytesPerSecond, loc), FormatRawRate(rate.SentBytesPerSecond, loc)));
                if (rate.Reason is not null)
                    details.Add(loc.Text("OrbitNetworkRateDetailReason", rate.Reason));
            }

            NetworkRateStateText.Text = RateSummary(state, rates, loc, now);
            NetworkRatesText.Text = string.Join("\n", rows);
        }

        NetworkRateDetailsText.Text = string.Join("\n", details);

        string RateReportState(ViewDataState value, DateTimeOffset currentTime, DateTimeOffset? sampleCompletedAt)
        {
            if (value.AtUtc is not { } observedAt
                || sampleCompletedAt is { } completed && observedAt > completed)
                return loc.Text("OrbitNetworkRateUnknown");
            var age = currentTime - observedAt;
            if (age < TimeSpan.Zero) return loc.Text("OrbitNetworkRateUnknown");
            if (age > NetworkRateFreshness)
                return loc.Text("OrbitNetworkRateStale", FormatRateAge(age, loc));
            if (value.Reason == "no_interfaces") return loc.Text("OrbitNetworkRateEmpty");
            if (value.Reason == "access_denied") return loc.Text("OrbitNetworkRateDenied");
            return value.Status switch
            {
                "unavailable" => loc.Text("OrbitNetworkRateUnavailable"),
                "partial" => loc.Text("OrbitNetworkRatePartial"),
                _ => loc.Text("OrbitNetworkRateUnknown")
            };
        }

        string RateSummary(ViewDataState value, IReadOnlyList<ViewNetworkInterfaceRate> items,
            DesktopLocalization localization, DateTimeOffset currentTime)
        {
            if (value.AtUtc is not { } observedAt)
                return localization.Text("OrbitNetworkRateUnknown");
            var reportAge = currentTime - observedAt;
            if (reportAge < TimeSpan.Zero)
                return localization.Text("OrbitNetworkRateUnknown");
            if (reportAge > NetworkRateFreshness)
                return localization.Text("OrbitNetworkRateStale", FormatRateAge(reportAge, localization));
            var staleAge = items.Select(item => currentTime - item.AtUtc)
                .Where(age => age > NetworkRateFreshness).DefaultIfEmpty(TimeSpan.Zero).Max();
            if (staleAge > NetworkRateFreshness)
                return localization.Text("OrbitNetworkRateStale", FormatRateAge(staleAge, localization));
            if (items.Any(item => currentTime < item.AtUtc))
                return localization.Text("OrbitNetworkRateUnknown");
            if (value.Status == "unavailable")
                return localization.Text("OrbitNetworkRateUnavailable");
            if (value.Status == "unknown")
                return localization.Text("OrbitNetworkRateUnknown");
            if (report?.RateTruncated == true)
                return localization.Text("OrbitNetworkRatePartialOmitted", report.RateOmittedCount);
            if (items.All(item => item.Reason is "waiting_for_second_sample" or "invalid_interval"))
                return localization.Text("OrbitNetworkRateWaiting");
            if (items.Any(item => item.Reason == "access_denied"))
                return localization.Text("OrbitNetworkRateDenied");
            if (items.Any(item => item.Reason == "sample_expired"))
                return localization.Text("OrbitNetworkRateBaselineExpired");
            if (items.Any(item => item.Reason == "counter_decreased"))
                return localization.Text("OrbitNetworkRateReset");
            if (items.Any(item => item.Reason is not null) || value.Status == "partial")
                return localization.Text("OrbitNetworkRatePartial");
            if (value.Status != "available")
                return localization.Text("OrbitNetworkRateUnknown");
            return localization.Text("OrbitNetworkRateAvailable");
        }

        string RateReason(string? reason, DesktopLocalization localization) => reason switch
        {
            "waiting_for_second_sample" or "invalid_interval" or "interface_identity_changed" or "interface_state_changed"
                => localization.Text("OrbitNetworkRateWaiting"),
            "sample_expired" => localization.Text("OrbitNetworkRateBaselineExpired"),
            "access_denied" => localization.Text("OrbitNetworkRateDenied"),
            "interface_not_up" => localization.Text("OrbitNetworkRateNotConnected"),
            "counter_decreased" => localization.Text("OrbitNetworkRateReset"),
            "interface_identity_unavailable" or "interface_identity_ambiguous" or "unknown"
                => localization.Text("OrbitNetworkRateUnknown"),
            _ => localization.Text("OrbitNetworkRateUnavailable")
        };
    }

    private static string FormatNetworkRate(double bytesPerSecond, DesktopLocalization loc) =>
        ByteSizeConverter.Format(bytesPerSecond >= long.MaxValue ? long.MaxValue : (long)Math.Round(bytesPerSecond,
            MidpointRounding.AwayFromZero), loc.Culture) + "/s";

    private static string FormatRawRate(double? bytesPerSecond, DesktopLocalization loc) =>
        bytesPerSecond is >= 0 and < double.PositiveInfinity
            ? bytesPerSecond.Value.ToString("0.##", loc.Culture) : "—";

    private static string FormatRateAge(TimeSpan age, DesktopLocalization loc)
    {
        var value = Math.Max(0, (int)Math.Floor(age.TotalSeconds));
        return value < 60
            ? loc.Text("OrbitNetworkRateAgeSeconds", value)
            : loc.Text("OrbitNetworkRateAgeMinutes", Math.Max(1, value / 60));
    }

    private void OpenNetworkTools(object sender, RoutedEventArgs e) => NetworkToolsRequested?.Invoke();

    private void RequestOrbitDiskHistory()
    {
        if (_selected != Subsystem.Disks || _orbitDiskHistoryRequested) return;
        var load = LoadDiskHistoryAsync;
        var version = ++_orbitDiskHistoryRequestVersion;
        _orbitDiskHistoryRequested = true;
        _orbitDiskHistoryLoading = load is not null;
        _orbitDiskHistory = null;
        RenderOrbitDiskHistory();
        if (load is not null) _ = LoadOrbitDiskHistoryCore(load, version);
    }

    private async Task LoadOrbitDiskHistoryCore(Func<Task<ViewDiskHistory?>> load, long version)
    {
        ViewDiskHistory? value;
        try { value = await load(); }
        catch { value = null; }
        if (version != _orbitDiskHistoryRequestVersion || _selected != Subsystem.Disks) return;
        _orbitDiskHistory = ValidOrbitDiskHistory(value, DateTimeOffset.UtcNow) ? value : null;
        _orbitDiskHistoryLoading = false;
        RenderOrbitDiskHistory();
    }

    private static bool ValidOrbitDiskHistory(ViewDiskHistory? history, DateTimeOffset receivedAtUtc) =>
        history is { BucketMinutes: 15, Series.Count: 2 } && history.ThroughUtc - history.FromUtc == TimeSpan.FromHours(24)
        && history.ThroughUtc <= receivedAtUtc
        && history.Series.Select(row => row.Metric).SequenceEqual(new[] { "read", "write" })
        && history.Series.All(row => row.Unit == "B/s" && row.Values.Count == 96 && row.CurrentState is not null
            && row.Values.All(value => value is null || value is >= 0 and < double.PositiveInfinity));

    private void RenderOrbitDiskDetails()
    {
        if (_localization is not { } loc || _selected != Subsystem.Disks) return;
        RenderOrbitDiskCapacity(loc, _now);
        RenderOrbitDiskHistory();
        RenderOrbitDiskHealth(loc, _now);
        RenderOrbitDiskIncidents(loc, _now);
        RenderOrbitDiskRecommendations(loc, _now);
    }

    private void RenderOrbitDiskCapacity(DesktopLocalization loc, DateTimeOffset now)
    {
        var state = CurrentState(_snapshot?.DataState?.Disks, now);
        IReadOnlyList<ViewDisk> source = _snapshot?.Disks ?? Array.Empty<ViewDisk>();
        var valid = source.Where(disk => disk is not null && !string.IsNullOrWhiteSpace(disk.Drive)
                && disk.CapacityBytes > 0 && disk.FreeBytes is >= 0 && disk.FreeBytes <= disk.CapacityBytes
                && state?.AtUtc is { } at && disk.AtUtc == at)
            .OrderBy(disk => disk.Drive, StringComparer.OrdinalIgnoreCase).ToArray();
        var invalidRows = source.Any(disk => disk is null || string.IsNullOrWhiteSpace(disk.Drive)
            || disk.CapacityBytes <= 0 || disk.FreeBytes < 0 || disk.FreeBytes > disk.CapacityBytes
            || state?.AtUtc is not { } at || disk.AtUtc != at);
        if (state?.Status == "available" && invalidRows)
            state = state with { Status = "unavailable", Reason = "invalid_sample" };

        var lines = new List<string> { DataTrustDisplay.Describe(loc, state) };
        if (state?.HasCurrentData(now) != true)
        {
            lines.Add(loc.Text("OrbitDiskCapacityUnavailable"));
        }
        else if (valid.Length == 0)
        {
            lines.Add(loc.Text(state.Status == "available" ? "DataTrustEmpty" : "OrbitDiskCapacityPartialEmpty"));
        }
        else
        {
            foreach (var disk in valid)
            {
                var freePercent = 100d * disk.FreeBytes / disk.CapacityBytes;
                lines.Add(loc.Text("OrbitDiskCapacityVolume", disk.Drive,
                    ByteSizeConverter.Format(disk.FreeBytes, loc.Culture),
                    ByteSizeConverter.Format(disk.CapacityBytes, loc.Culture),
                    freePercent.ToString("0.#", loc.Culture)));
            }
        }
        DiskCapacityText.Text = string.Join("\n", lines);
    }

    private void RenderOrbitDiskHistory()
    {
        if (_localization is not { } loc || _selected != Subsystem.Disks) return;
        OrbitDiskHistoryChart.Children.Clear();
        var history = _orbitDiskHistory;
        if (history is null)
        {
            OrbitDiskHistoryText.Text = loc.Text(_orbitDiskHistoryLoading ? "DiskHistoryLoading"
                : _orbitDiskHistoryRequested ? "OrbitDiskHistoryUnavailable" : "DataTrustWaiting");
            return;
        }

        var width = Math.Max(1, OrbitDiskHistoryChart.ActualWidth - 8);
        var height = Math.Max(1, OrbitDiskHistoryChart.ActualHeight - 8);
        var maximum = history.Series.SelectMany(row => row.Values).Where(IsOrbitDiskValue)
            .Select(value => value.GetValueOrDefault()).DefaultIfEmpty(0).Max();
        foreach (var fraction in new[] { 0d, .5, 1d })
        {
            var y = 4 + height * fraction;
            OrbitDiskHistoryChart.Children.Add(new Line { X1 = 4, X2 = width + 4, Y1 = y, Y2 = y,
                Stroke = (Brush)FindResource("LineBrush"), StrokeDashArray = new DoubleCollection { 4, 4 } });
        }

        var descriptions = new List<string>(history.Series.Count);
        for (var seriesIndex = 0; seriesIndex < history.Series.Count; seriesIndex++)
        {
            var row = history.Series[seriesIndex];
            var color = (Brush)FindResource(seriesIndex == 1 ? "RamBrush" : "AccentBrush");
            Polyline? line = null;
            for (var index = 0; index < row.Values.Count; index++)
            {
                var value = row.Values[index];
                if (!IsOrbitDiskValue(value)) { line = null; continue; }
                var fraction = maximum > 0 ? value!.Value / maximum : 0d;
                var point = new Point(4 + width * (index + .5) / row.Values.Count, 4 + height * (1 - fraction));
                if (line is null)
                {
                    line = new Polyline { Stroke = color, StrokeThickness = 2 };
                    if (row.Metric == "write") line.StrokeDashArray = new DoubleCollection { 3, 2 };
                    OrbitDiskHistoryChart.Children.Add(line);
                }
                line.Points.Add(point);
                var dot = new Ellipse { Width = 4, Height = 4, Fill = color };
                Canvas.SetLeft(dot, point.X - 2);
                Canvas.SetTop(dot, point.Y - 2);
                OrbitDiskHistoryChart.Children.Add(dot);
            }
            var coverage = row.CoverageReason == "history_capacity" ? loc.Text("DiskHistoryCapacity")
                : DataTrustDisplay.Describe(loc, new ViewDataState(row.Source, null, row.Coverage, row.CoverageReason));
            var latest = row.LatestValidSampleAtUtc is { } at && at >= history.FromUtc && at <= history.ThroughUtc
                ? at.ToLocalTime().ToString("G", loc.Culture) : loc.Text("DataTrustUnknown");
            var currentState = CurrentState(row.CurrentState, _now);
            var currentStateText = DataTrustDisplay.Describe(loc, currentState);
            var current = currentState?.HasCurrentData(_now) == true && row.Current is { } currentPoint
                && currentPoint.AtUtc == currentState.AtUtc && IsOrbitDiskValue(currentPoint.Value)
                ? loc.Text("OrbitDiskHistoryRate", FormatOrbitDiskRate(currentPoint.Value, loc.Culture)) + " · " + currentStateText
                : currentStateText + " · " + loc.Text("OrbitDiskHistoryCurrentUnavailable");
            descriptions.Add(loc.Text("OrbitDiskHistorySeries", loc.Text(row.Metric == "read" ? "DiskHistoryRead" : "DiskHistoryWrite"),
                row.Values.Count(IsOrbitDiskValue), row.Values.Count, coverage.Replace("\n", " · "), current,
                loc.Text("DiskHistoryLastSample", latest)));
        }
        var hasValues = history.Series.Any(row => row.Values.Any(IsOrbitDiskValue));
        var windowText = hasValues
            ? loc.Text("DiskHistoryWindow", history.FromUtc.ToLocalTime(), history.ThroughUtc.ToLocalTime(),
                maximum, history.Series[0].Unit)
            : loc.Text("DiskHistoryWindowEmpty", history.FromUtc.ToLocalTime(), history.ThroughUtc.ToLocalTime());
        OrbitDiskHistoryText.Text = windowText
            + "\n" + string.Join("\n", descriptions);
        AutomationProperties.SetName(OrbitDiskHistoryChart, loc.Text("OrbitDiskHistoryHeading") + ". " + OrbitDiskHistoryText.Text);
    }

    private static bool IsOrbitDiskValue(double? value) => value is >= 0 and < double.PositiveInfinity;

    private static string FormatOrbitDiskRate(double value, System.Globalization.CultureInfo culture) =>
        ByteSizeConverter.Format(value >= long.MaxValue ? long.MaxValue : (long)value, culture) + "/s";

    private void RenderOrbitDiskHealth(DesktopLocalization loc, DateTimeOffset now)
    {
        var state = CurrentState(_snapshot?.DiskHealthState, now);
        var rows = _snapshot?.DiskHealth;
        var lines = new List<string> { DataTrustDisplay.Describe(loc, state) };
        if (state?.Status is not ("available" or "partial") || state.HasCurrentData(now) != true
            || state.AtUtc is not { } sampleAt || rows is null)
        {
            lines.Add(loc.Text("OrbitDiskHealthUnavailable"));
            lines.Add(loc.Text("OrbitDiskHealthNotPerVolume"));
        }
        else
        {
            // Partial samples may still contain useful, current per-device evidence. Keep the
            // partial banner, but count only unique physical devices with their own fresh sample.
            // Invalid, duplicate, stale and future rows stay unknown and never imply health.
            var currentGroups = rows.Where(row => IsCanonicalPhysicalDrive(row.DeviceId)
                    && row.ObservedAtUtc is { } at && at <= now && at <= sampleAt
                    && now - at <= DiskHealthFreshness)
                .GroupBy(row => row.DeviceId, StringComparer.Ordinal)
                .ToArray();
            var currentRows = currentGroups.Where(group => group.Count() == 1)
                .Select(group => group.Single()).ToArray();
            var predictedRows = currentRows.Where(row => row.Status == "FailurePredicted"
                && row.FailureCode == "smart_failure_predicted").ToArray();
            var noPrediction = currentRows.Count(row => row.Status == "NoFailurePredicted" && row.FailureCode is null);
            var unknown = currentGroups.Length - predictedRows.Length - noPrediction;
            var predicted = predictedRows.Length;
            if (currentGroups.Length == 0)
            {
                lines.Add(loc.Text("OrbitDiskHealthNoKnownPredictions"));
                lines.Add(loc.Text("OrbitDiskHealthNotPerVolume"));
            }
            else
            {
                lines.Add(loc.Text("OrbitDiskHealthCounts", predicted, noPrediction, unknown));
                foreach (var row in predictedRows)
                    lines.Add(loc.Text("OrbitDiskHealthFailure", row.DeviceId,
                        row.ObservedAtUtc!.Value.ToLocalTime().ToString("G", loc.Culture)));
                if (predicted > 0) lines.Add(loc.Text("OrbitDiskHealthNextStep"));
                if (noPrediction > 0) lines.Add(loc.Text("OrbitDiskHealthNoPrediction", noPrediction));
                lines.Add(loc.Text("OrbitDiskHealthScope"));
            }
        }
        OrbitDiskHealthText.Text = string.Join("\n", lines);
    }

    private void RenderOrbitDiskIncidents(DesktopLocalization loc, DateTimeOffset now)
    {
        OrbitDiskIncidentLinks.Children.Clear();
        var incidents = _snapshot?.Incidents.Where(item => item.AtUtc <= now
                && (item.Code.StartsWith("disk_capacity:", StringComparison.Ordinal)
                    || item.Code == "disk_failure_predicted" && IsCanonicalPhysicalDrive(item.AffectedDisk)))
            .OrderByDescending(item => item.AtUtc).ToArray() ?? [];
        var currentDrives = new HashSet<string>(_snapshot?.Disks.Select(disk => NormalizeDiskRoot(disk.Drive))
            .OfType<string>() ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        incidents = incidents.Where(item => item.Code == "disk_failure_predicted"
            ? IsCanonicalPhysicalDrive(item.AffectedDisk)
            : currentDrives.Contains(item.Code["disk_capacity:".Length..])).ToArray();
        OrbitDiskIncidentsText.Text = _snapshot is null ? loc.Text("OrbitDiskIncidentsUnavailable")
            : loc.Text(incidents.Length == 0 ? "OrbitDiskIncidentsEmpty" : "OrbitDiskIncidentsCount", incidents.Length);
        foreach (var incident in incidents)
        {
            var buttonText = incident.Code == "disk_failure_predicted"
                ? loc.Text("OrbitDiskFailureIncidentEvidence", incident.AffectedDisk!,
                    incident.AtUtc.ToLocalTime().ToString("G", loc.Culture), TechnicalText.Format(incident.Severity, loc.Culture))
                : loc.Text("OrbitDiskOpenIncidentEvidence",
                    incident.AtUtc.ToLocalTime().ToString("G", loc.Culture), TechnicalText.Format(incident.Severity, loc.Culture));
            var button = new Button { Content = buttonText,
                Tag = incident.Id, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
            button.Click += (_, _) => IncidentEvidenceRequested?.Invoke(button.Tag as string);
            OrbitDiskIncidentLinks.Children.Add(button);
        }
    }

    private void RenderHardwareIncidents(DesktopLocalization loc, DateTimeOffset now)
    {
        OrbitHardwareIncidentLinks.Children.Clear();
        var snapshot = _snapshot;
        if (snapshot is null)
        {
            OrbitHardwareIncidentsText.Text = loc.Text("OrbitHardwareIncidentsUnavailable");
            return;
        }
        if (!ViewFreshness.IsFresh(snapshot.GeneratedAtUtc, now))
        {
            OrbitHardwareIncidentsText.Text = loc.Text("OrbitHardwareIncidentsStale");
            return;
        }

        var incidents = snapshot.Incidents.Where(item => item.AtUtc <= now
                && item.Code == "device_health_problem")
            .OrderByDescending(item => item.AtUtc).Take(20).ToArray();
        OrbitHardwareIncidentsText.Text = incidents.Length == 0
            ? loc.Text("OrbitHardwareIncidentsEmpty")
            : loc.Text("OrbitHardwareIncidentsCount", incidents.Length);
        foreach (var incident in incidents)
        {
            var button = new Button
            {
                Content = loc.Text("OrbitHardwareOpenIncidentEvidence",
                    incident.AtUtc.ToLocalTime().ToString("G", loc.Culture),
                    TechnicalText.Format(incident.Severity, loc.Culture)),
                Tag = incident.Id,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 0)
            };
            button.Click += (_, _) => IncidentEvidenceRequested?.Invoke(button.Tag as string);
            OrbitHardwareIncidentLinks.Children.Add(button);
        }
    }

    private void RenderOrbitDiskRecommendations(DesktopLocalization loc, DateTimeOffset now)
    {
        OrbitDiskRecommendationLinks.Children.Clear();
        var snapshot = _snapshot;
        var recommendations = snapshot is null ? Array.Empty<Recommendation>() : new RecommendationEngine().Evaluate(snapshot, now)
            .Where(card => card.Code.StartsWith("disk_space:", StringComparison.Ordinal))
            .ToArray();
        OrbitDiskRecommendationsText.Text = snapshot is null ? loc.Text("OrbitDiskRecommendationsUnavailable")
            : loc.Text(recommendations.Length == 0 ? "OrbitDiskRecommendationsEmpty" : "OrbitDiskRecommendationsCount", recommendations.Length);
        if (snapshot is null) return;
        foreach (var recommendation in recommendations)
        {
            var drive = recommendation.Code["disk_space:".Length..];
            if (NormalizeDiskRoot(drive) is not { } normalized) continue;
            var disk = snapshot.Disks.FirstOrDefault(item => string.Equals(NormalizeDiskRoot(item.Drive), normalized,
                StringComparison.OrdinalIgnoreCase));
            if (disk is null) continue;
            var localized = RecommendationText.Localize(recommendation, snapshot, loc);
            var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            panel.Children.Add(new TextBlock { Text = localized.Title + "\n" + localized.Evidence + "\n"
                + localized.Benefit + "\n" + localized.Impact + "\n" + localized.Rollback, TextWrapping = TextWrapping.Wrap });
            if (recommendation.Action == GuidedAction.Storage)
            {
                var button = new Button { Content = loc.Text("OrbitDiskOpenStorageTools"), Tag = recommendation.Action,
                    HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
                button.Click += (_, _) =>
                {
                    if (button.Tag is GuidedAction action) GuidedActionRequested?.Invoke(action);
                };
                panel.Children.Add(button);

                var canTargetCleanup = MaintenanceWindow.MatchesDefaultVolume(normalized);
                if (!canTargetCleanup)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = loc.Text("OrbitDiskCleanupUnsupportedVolume", normalized),
                        Style = TryFindResource("Caption") as Style,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 4, 0, 0)
                    });
                }
                else if (_canOpenDiskCleanup)
                {
                    var cleanupButton = new Button
                    {
                        Content = loc.Text("OrbitDiskMaintenancePreviewForVolume", normalized),
                        Tag = drive,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(0, 4, 0, 0)
                    };
                    cleanupButton.Click += async (_, _) =>
                    {
                        if (cleanupButton.Tag is string target && DiskCleanupRequested is { } request)
                            await request(target);
                    };
                    panel.Children.Add(cleanupButton);
                }
                else
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = loc.Text("OrbitDiskCleanupDeveloperRequired"),
                        Style = TryFindResource("Caption") as Style,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 4, 0, 0)
                    });
                }
            }
            OrbitDiskRecommendationLinks.Children.Add(panel);
        }
    }

    private static string? NormalizeDiskRoot(string drive)
    {
        if (string.IsNullOrWhiteSpace(drive)) return null;
        var normalized = drive.Trim().Replace('/', '\\').TrimEnd('\\').ToUpperInvariant();
        return normalized.Length == 2 && normalized[1] == ':' ? normalized : null;
    }

    private static bool IsCanonicalPhysicalDrive(string? value)
    {
        const string prefix = "PhysicalDrive";
        if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var suffix = value.AsSpan(prefix.Length);
        return suffix.Length is 1 or 2 && suffix.IndexOfAnyExceptInRange('0', '9') < 0
            && (suffix.Length == 1 || suffix[0] != '0')
            && int.TryParse(suffix, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var index)
            && index is >= 0 and < 64;
    }

    private void OpenDiskMaintenance(object sender, RoutedEventArgs e) => DiskMaintenanceRequested?.Invoke();
    private void OpenStorageInventory(object sender, RoutedEventArgs e) => WindowsAreaRequested?.Invoke(WindowsArea.Disks);
    private void OpenWindowsEvents(object sender, RoutedEventArgs e) => WindowsAreaRequested?.Invoke(WindowsArea.Events);

    private void OrbitDiskHistoryChartSizeChanged(object sender, SizeChangedEventArgs e) => RenderOrbitDiskHistoryChart();

    private void RenderOrbitDiskHistoryChart()
    {
        if (_selected == Subsystem.Disks) RenderOrbitDiskHistory();
    }

    private void RequestRamProcessLoad()
    {
        var load = LoadRamProcessLoadAsync;
        var snapshot = _snapshot;
        if (_selected != Subsystem.Memory || snapshot is null || load is null) return;
        var version = ++_ramProcessRequestVersion;
        _ = LoadRamProcessLoadCore(load, snapshot, version);
    }

    private async Task LoadRamProcessLoadCore(Func<DashboardSnapshot, Task<ViewProcessLoad?>> load,
        DashboardSnapshot snapshot, long version)
    {
        ViewProcessLoad? value;
        try { value = await load(snapshot); }
        catch { value = null; }
        // A slow response from another area, or an older overview instance,
        // must never replace the currently selected RAM detail.
        if (version != _ramProcessRequestVersion || _selected != Subsystem.Memory
            || !ReferenceEquals(snapshot, _snapshot)) return;
        _ramProcessLoad = value;
        RenderRamDetails();
    }

    private void RenderRamDetails()
    {
        if (_localization is not { } loc || _selected != Subsystem.Memory) return;
        var now = _now;
        var memory = ReadArea(Subsystem.Memory, loc);
        var current = memory.State is { } currentState && currentState.HasCurrentData(now)
            && _snapshot?.Memory is { Value: >= 0 and <= 100 } point
            && point.AtUtc == currentState.AtUtc ? point.Value : (double?)null;
        var physical = _snapshot?.PhysicalMemory;
        var physicalValid = physical is { TotalBytes: > 0, AvailableBytes: >= 0 } p
            && p.AvailableBytes <= p.TotalBytes && p.AtUtc == memory.State?.AtUtc
            && memory.State?.HasCurrentData(now) == true;
        var capacityState = memory.State is { Status: "stale" } staleState
            ? staleState
            : physicalValid
                ? (memory.State!) with { Source = "cpu-memory", AtUtc = physical!.AtUtc }
                : new ViewDataState("cpu-memory", physical?.AtUtc, physical is null ? "unknown" : "unavailable",
                    physical is null ? "legacy_sample" : "invalid_sample");
        var capacity = physicalValid && capacityState.HasCurrentData(now) && physical is { TotalBytes: > 0, AvailableBytes: >= 0 } valid
            && valid.AvailableBytes <= valid.TotalBytes && valid.AtUtc == capacityState.AtUtc
            ? loc.Text("RamCapacityLine", ByteSizeConverter.Format(valid.TotalBytes, loc.Culture),
                ByteSizeConverter.Format(valid.AvailableBytes, loc.Culture),
                ByteSizeConverter.Format(valid.TotalBytes - valid.AvailableBytes, loc.Culture))
            : loc.Text("RamCapacityUnavailable") + " · " + DataTrustDisplay.Describe(loc, capacityState);
        RamCapacityText.Text = (current is { } percent
            ? loc.Text("RamCurrentPercent", percent.ToString("0.#", loc.Culture)) + "\n" : "") + capacity;

        RenderRamHistory(loc, now);
        RenderRamProcesses(loc, now);
        RenderRamIncidents(loc, now);
        RenderRamRecommendation(loc, now);
    }

    private void RenderRamHistory(DesktopLocalization loc, DateTimeOffset now)
    {
        var valid = _ramHistory.Where(point => point is not null && double.IsFinite(point.Value)
                && point.Value is >= 0 and <= 100 && point.AtUtc <= now && now - point.AtUtc <= TimeSpan.FromHours(24))
            .OrderBy(point => point.AtUtc).ToArray();
        var latest = valid.LastOrDefault();
        string stateKey;
        string text;
        if (!_ramHistoryLoaded)
        {
            stateKey = "DataTrustUnavailable";
            text = loc.Text("RamHistoryUnavailable");
        }
        else if (valid.Length == 0)
        {
            stateKey = "DataTrustEmpty";
            text = loc.Text("RamHistoryEmpty");
        }
        else if (now - latest!.AtUtc > TimeSpan.FromMinutes(3))
        {
            stateKey = "DataTrustStale";
            text = loc.Text("RamHistoryStale", latest.AtUtc.ToLocalTime().ToString("G", loc.Culture));
        }
        else
        {
            var gaps = CountHistoryGaps(valid);
            stateKey = gaps == 0 ? "DataTrustAvailable" : "DataTrustPartial";
            text = gaps == 0
                ? loc.Text("RamHistoryCoverage", valid.Length, latest.AtUtc.ToLocalTime().ToString("G", loc.Culture))
                : loc.Text("RamHistoryGaps", valid.Length, gaps, latest.AtUtc.ToLocalTime().ToString("G", loc.Culture));
        }
        RamHistoryText.Text = loc.Text("RamHistoryState", loc.Text(stateKey)) + "\n" + text;
        RenderRamHistoryChart(valid);
    }

    internal static int CountHistoryGaps(IReadOnlyList<ViewMetric> points)
    {
        var gaps = 0;
        for (var index = 1; index < points.Count; index++)
            if (points[index].AtUtc - points[index - 1].AtUtc > TimeSpan.FromMinutes(20)) gaps++;
        return gaps;
    }

    private void RenderRamHistoryChart() => RenderRamHistoryChart(_ramHistory.Where(point => point is not null
        && double.IsFinite(point.Value) && point.Value is >= 0 and <= 100 && point.AtUtc <= _now
        && _now - point.AtUtc <= TimeSpan.FromHours(24)).OrderBy(point => point.AtUtc).ToArray());

    private void RenderRamHistoryChart(IReadOnlyList<ViewMetric> points)
    {
        RamHistoryChart.Children.Clear();
        var width = RamHistoryChart.ActualWidth;
        var height = RamHistoryChart.ActualHeight;
        if (width <= 1 || height <= 1 || points.Count == 0) return;
        var start = _now.AddHours(-24);
        var segments = new System.Collections.Generic.List<Polyline>();
        Polyline? segment = null;
        ViewMetric? previous = null;
        foreach (var point in points)
        {
            if (previous is { } before && point.AtUtc - before.AtUtc > TimeSpan.FromMinutes(20)) segment = null;
            if (segment is null)
            {
                segment = new Polyline { Stroke = (Brush)FindResource("AccentBrush"), StrokeThickness = 2 };
                segments.Add(segment);
            }
            var x = Math.Clamp((point.AtUtc - start).TotalHours / 24d, 0, 1) * width;
            var y = (100 - point.Value) / 100d * height;
            segment.Points.Add(new Point(x, y));
            previous = point;
        }
        foreach (var line in segments)
            if (line.Points.Count >= 2) RamHistoryChart.Children.Add(line);
            else if (line.Points.Count == 1)
                RamHistoryChart.Children.Add(new Ellipse { Width = 5, Height = 5,
                    Fill = (Brush)FindResource("AccentBrush"), Margin = new Thickness(line.Points[0].X - 2.5, line.Points[0].Y - 2.5, 0, 0) });
    }

    private void RenderRamProcesses(DesktopLocalization loc, DateTimeOffset now)
    {
        var load = _ramProcessLoad;
        var state = CurrentState(load?.RamState, now);
        RamTopStateText.Text = DataTrustDisplay.Describe(loc, state);
        if (state?.HasCurrentData(now) != true)
        {
            RamTopProcessesText.Text = loc.Text("RamTopUnavailable");
            return;
        }
        var rows = load?.TopRam.Where(row => row is not null && row.MemoryBytes is >= 0
                && row.Name is { Length: > 0 }).OrderByDescending(row => row.MemoryBytes).Take(10).ToArray() ?? [];
        RamTopProcessesText.Text = rows.Length == 0 ? loc.Text("RamTopEmpty")
            : string.Join("\n", rows.Select(row => row.Name + " · " + ByteSizeConverter.Format(row.MemoryBytes!.Value, loc.Culture)));
    }

    private void RenderRamIncidents(DesktopLocalization loc, DateTimeOffset now)
    {
        RamIncidentLinks.Children.Clear();
        var incidents = _snapshot?.Incidents.Where(item => item.Code == "memory_pressure"
                && item.AtUtc <= now && now - item.AtUtc <= TimeSpan.FromHours(24))
            .OrderByDescending(item => item.AtUtc).ToArray() ?? [];
        RamIncidentsText.Text = incidents.Length == 0 ? loc.Text("RamNoIncidents")
            : loc.Text("RamIncidentCount", incidents.Length);
        foreach (var incident in incidents)
        {
            var button = new Button { Content = loc.Text("RamOpenIncidentEvidence", incident.AtUtc.ToLocalTime().ToString("G", loc.Culture),
                TechnicalText.Format(incident.Severity, loc.Culture)), Tag = incident.Id,
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
            button.Click += (_, _) => IncidentEvidenceRequested?.Invoke(button.Tag as string);
            RamIncidentLinks.Children.Add(button);
        }
    }

    private void RenderRamRecommendation(DesktopLocalization loc, DateTimeOffset now)
    {
        RamRecommendationAction.Visibility = Visibility.Collapsed;
        if (_snapshot is not { } snapshot)
        {
            RamRecommendationText.Text = loc.Text("RamNoCurrentRecommendation");
            return;
        }
        var recommendation = new RecommendationEngine().Evaluate(snapshot, now)
            .FirstOrDefault(card => card.Code == "sustained_memory");
        if (recommendation is null)
        {
            RamRecommendationText.Text = loc.Text("RamNoCurrentRecommendation");
            return;
        }
        var localized = RecommendationText.Localize(recommendation, snapshot, loc);
        RamRecommendationText.Text = localized.Title + "\n" + localized.Evidence + "\n"
            + localized.Benefit + "\n" + localized.Impact + "\n" + localized.Rollback;
        if (localized.Action == GuidedAction.Apps)
        {
            RamRecommendationAction.Visibility = Visibility.Visible;
            RamRecommendationAction.Tag = localized.Action;
        }
        else RamRecommendationText.Text += "\n" + loc.Text("RamNoSafeAction");
    }

    private void OpenRamRecommendation(object sender, RoutedEventArgs e)
    {
        if (RamRecommendationAction.Tag is GuidedAction action) GuidedActionRequested?.Invoke(action);
    }

    private string AvailabilityKey(Subsystem id, DesktopLocalization loc)
    {
        if (id == Subsystem.Security)
        {
            var states = new[]
            {
                DefenderOrbitState(_defenderStatus, _securityNow),
                FirewallOrbitState(_firewallPosture, _securityNow),
                SecureBootOrbitState(_secureBootStatus, _securityNow),
                TpmOrbitState(_tpmBitLockerStatus?.Tpm, _securityNow),
                BitLockerOrbitState(_tpmBitLockerStatus?.BitLocker, _securityNow)
            };
            if (states.Any(state => state is "active" or "passive" or "disabled" or "available" or "partial" or "enabled" or "unsupported"))
                return "DataTrustPartial";
            if (states.Any(state => state == "stale")) return "DataTrustStale";
            if (states.Any(state => state == "access_denied")) return "DataTrustAccessDenied";
            if (states.Any(state => state == "unavailable")) return "DataTrustUnavailable";
            return "DataTrustUnknown";
        }
        if (id != Subsystem.Processes) return DataTrustDisplay.StatusKey(ReadArea(id, loc).State);
        var processes = ReadProcesses(loc).State;
        var services = ReadServices(loc).State;
        if (processes?.Status == services?.Status)
            return DataTrustDisplay.StatusKey(processes);
        return processes?.HasCurrentData(_now) == true || services?.HasCurrentData(_now) == true
            ? "DataTrustPartial" : "DataTrustUnknown";
    }

    private void RenderGpuEngineDetails(DesktopLocalization loc, DateTimeOffset now)
    {
        var status = _gpuEngineStatus ?? new ViewGpuEngineStatus(ViewGpuEngineStatus.SourceName,
            "unavailable", null, "waiting_for_sample", []);
        if (status.ObservedAtUtc is { } observedAt && observedAt > now)
            status = WithoutGpuValues(status, "unknown", "invalid_sample_time");
        else if (status.ObservedAtUtc is { } sampledAt && now - sampledAt > TimeSpan.FromMinutes(15))
            status = WithoutGpuValues(status, "stale", "sample_expired");

        GpuEngineStatusText.Text = DataTrustDisplay.Describe(loc,
            new ViewDataState(status.Source, status.ObservedAtUtc, status.State, status.Reason));
        if (status.Engines.Count == 0)
        {
            GpuEngineRowsText.Text = loc.Text("OrbitGpuEngineNoRows");
            GpuEngineDetailsText.Text = loc.Text("OrbitGpuEngineNoRows") + " · " + (status.Reason ?? status.State);
            return;
        }

        var rows = new List<string>(status.Engines.Count);
        var details = new List<string>(status.Engines.Count);
        for (var index = 0; index < status.Engines.Count; index++)
        {
            var engine = status.Engines[index];
            var rowState = new ViewDataState(status.Source, status.ObservedAtUtc, engine.State, engine.Reason);
            if (engine.State == "available" && engine.UtilizationPercent is >= 0 and <= 100
                && double.IsFinite(engine.UtilizationPercent.Value))
                rows.Add(loc.Text("OrbitGpuEngineRow", index + 1,
                    engine.UtilizationPercent.Value.ToString("F1", loc.Culture)));
            else
                rows.Add(loc.Text("OrbitGpuEngineRowUnavailable", index + 1,
                    loc.Text(DataTrustDisplay.StatusKey(rowState))));

            details.Add(loc.Text("OrbitGpuEngineTechnicalRow", index + 1,
                engine.ProviderKey, loc.Text(DataTrustDisplay.StatusKey(rowState)),
                engine.Reason ?? string.Empty));
        }
        GpuEngineRowsText.Text = string.Join(Environment.NewLine, rows);
        GpuEngineDetailsText.Text = string.Join(Environment.NewLine, details);
    }

    private static ViewGpuEngineStatus WithoutGpuValues(ViewGpuEngineStatus value, string state, string reason) => value with
    {
        State = state,
        Reason = reason,
        Engines = value.Engines.Select(engine => engine with
        {
            State = state,
            Reason = reason,
            UtilizationPercent = null
        }).ToArray()
    };

    private void RenderSecurityDetails(DesktopLocalization loc, DateTimeOffset now)
    {
        var defender = _defenderStatus;
        var defenderState = DefenderOrbitState(defender, now);
        OrbitSecurityDefenderStatusText.Text = FormatSecuritySourceStatus(loc,
            DefenderOrbitStatusKey(defenderState), defender?.ObservedAtUtc, defender?.Reason,
            DefenderOrbitReasonKey, now);
        OrbitSecurityDefenderDetailsText.Text = defender is null
            ? loc.Text("DefenderEvidenceUnavailable")
            : loc.Text("DefenderEvidenceMeta", defender.Source,
                defender.ObservedAtUtc?.ToLocalTime().ToString("G", loc.Culture) ?? loc.Text("DataTrustNoTime"),
                defender.Reason is null ? "" : loc.Text("DefenderStatusReason", loc.Text(DefenderOrbitReasonKey(defender.Reason))));

        var secureBoot = _secureBootStatus;
        var secureBootState = SecureBootOrbitState(secureBoot, now);
        OrbitSecuritySecureBootStatusText.Text = FormatSecuritySourceStatus(loc,
            SecureBootOrbitStatusKey(secureBootState), secureBoot?.ObservedAtUtc, secureBoot?.Reason,
            SecureBootOrbitReasonKey, now);
        OrbitSecuritySecureBootDetailsText.Text = secureBoot is null
            ? loc.Text("SecureBootEvidenceUnavailable")
            : loc.Text("SecureBootEvidenceTechnicalValues", secureBoot.Source,
                loc.Text(SecureBootEvidenceStateKey(secureBoot.State)),
                loc.Text(SecureBootOrbitReasonKey(secureBoot.Reason ?? "none")),
                loc.Text(SecureBootEvidenceBooleanKey(secureBoot.Enabled)),
                loc.Text(SecureBootEvidenceBooleanKey(secureBoot.Capable)),
                secureBoot.ObservedAtUtc?.ToLocalTime().ToString("G", loc.Culture) ?? loc.Text("DataTrustNoTime"));

        var firewall = _firewallPosture;
        var firewallState = FirewallOrbitState(firewall, now);
        OrbitSecurityFirewallStatusText.Text = FormatSecuritySourceStatus(loc,
            FirewallOrbitStatusKey(firewallState), firewall?.ObservedAtUtc, firewall?.Reason,
            FirewallOrbitReasonKey, now);
        var profilesAreCurrent = firewall?.ObservedAtUtc is { } sampledAt
            && sampledAt <= now && now - sampledAt <= TimeSpan.FromMinutes(15)
            && firewallState is "available" or "partial";
        OrbitSecurityFirewallProfilesText.Text = profilesAreCurrent && firewall!.Profiles.Count > 0
            ? string.Join(Environment.NewLine, firewall.Profiles.Select(profile =>
                loc.Text("FirewallProfileLine", loc.Text("FirewallProfile_" + profile.Profile),
                    profile.Reason == "access_denied" ? loc.Text("FirewallProfileAccessDenied") :
                    profile.LocalEnabled is true ? loc.Text("FirewallProfileEnabled") :
                    profile.LocalEnabled is false ? loc.Text("FirewallProfileDisabled") :
                    loc.Text("FirewallProfileUnknown"))))
            : loc.Text("FirewallProfilesUnavailable");
        OrbitSecurityFirewallDetailsText.Text = firewall is null
            ? loc.Text("FirewallEvidenceUnavailable")
            : loc.Text("FirewallEvidenceMeta", firewall.Source, firewall.Scope,
                firewall.ObservedAtUtc?.ToLocalTime().ToString("G", loc.Culture) ?? loc.Text("DataTrustNoTime"),
                firewall.Reason is null ? "" : loc.Text("FirewallStatusReason", loc.Text(FirewallOrbitReasonKey(firewall.Reason))));

        var tpm = _tpmBitLockerStatus?.Tpm;
        var tpmState = TpmOrbitState(tpm, now);
        OrbitSecurityTpmStatusText.Text = loc.Text(TpmStatusKey(tpmState));
        OrbitSecurityTpmDetailsText.Text = tpm is null || (tpm.Source == TpmStatusEvidence.TbsSource && tpmState != "version_only")
            ? loc.Text("TpmEvidenceUnavailable")
            : loc.Text("TpmEvidenceDetails", tpm.Source,
                loc.Text(SecureBootEvidenceBooleanKey(tpm.Enabled)),
                loc.Text(SecureBootEvidenceBooleanKey(tpm.Activated)),
                loc.Text(SecureBootEvidenceBooleanKey(tpm.Owned)),
                string.IsNullOrEmpty(tpm.SpecVersion) ? loc.Text("SecureBootEvidenceBooleanUnknown") : tpm.SpecVersion,
                tpm.ObservedAtUtc?.ToLocalTime().ToString("G", loc.Culture) ?? loc.Text("DataTrustNoTime"));

        var bitLocker = _tpmBitLockerStatus?.BitLocker;
        var bitLockerState = BitLockerOrbitState(bitLocker, now);
        OrbitSecurityBitLockerStatusText.Text = loc.Text(BitLockerStatusKey(bitLockerState));
        var bitLockerCurrent = bitLocker?.ObservedAtUtc is { } bitLockerAt
            && bitLockerAt <= now && now - bitLockerAt <= BitLockerStatusEvidence.MaximumAge
            && bitLockerState is "available" or "partial";
        OrbitSecurityBitLockerVolumesText.Text = bitLockerCurrent && bitLocker!.Volumes.Count > 0
            ? string.Join(Environment.NewLine, bitLocker.Volumes.Select(volume =>
                volume.State is "available" or "partial"
                    ? loc.Text("BitLockerVolumeLine", volume.DriveLetter ?? loc.Text("BitLockerUnknownVolume"),
                        loc.Text(BitLockerProtectionKey(volume.ProtectionStatus)),
                        loc.Text(BitLockerConversionKey(volume.ConversionStatus)),
                        volume.EncryptionPercentage is { } percent ? loc.Text("BitLockerPercentage", percent)
                            : loc.Text("BitLockerValueUnknown"))
                    : loc.Text("BitLockerVolumeUnavailable", volume.DriveLetter ?? loc.Text("BitLockerUnknownVolume"),
                        loc.Text(BitLockerStatusKey(volume.State)))))
            : string.Empty;
        OrbitSecurityBitLockerDetailsText.Text = bitLocker is null
            ? loc.Text("BitLockerEvidenceUnavailable")
            : loc.Text("BitLockerEvidenceDetails", bitLocker.Source,
                bitLocker.ObservedAtUtc?.ToLocalTime().ToString("G", loc.Culture) ?? loc.Text("DataTrustNoTime"));
    }

    private static string TpmOrbitState(ViewTpmStatus? status, DateTimeOffset now)
    {
        if (status is null) return "unavailable";
        if (status.State == "stale") return "stale";
        if (status.State == "access_denied" || status.Reason == "access_denied") return "access_denied";
        if (status.ObservedAtUtc is not { } observed) return status.State == "unknown" ? "unknown" : "unavailable";
        if (observed > now || now - observed > TpmStatusEvidence.MaximumAge) return "stale";
        if (status.Source == TpmStatusEvidence.TbsSource)
            return status.State == "partial" && status.Reason == TpmStatusEvidence.TbsVersionOnlyReason
                && status.Enabled is null && status.Activated is null && status.Owned is null
                && status.SpecVersion is "1.2" or "2.0" ? "version_only" : "unknown";
        if (status.Source != TpmStatusEvidence.WmiSource) return "unknown";
        return status.State is "available" or "partial" or "unknown" or "unsupported" ? status.State : "unavailable";
    }

    private static string BitLockerOrbitState(ViewBitLockerStatus? status, DateTimeOffset now)
    {
        if (status is null) return "unavailable";
        if (status.State == "stale") return "stale";
        if (status.State == "access_denied" || status.Reason == "access_denied") return "access_denied";
        if (status.ObservedAtUtc is not { } observed) return status.State == "unknown" ? "unknown" : "unavailable";
        if (observed > now || now - observed > BitLockerStatusEvidence.MaximumAge) return "stale";
        if (status.Source != BitLockerStatusEvidence.WmiSource) return "unknown";
        return status.State is "available" or "partial" or "unknown" or "unsupported" ? status.State : "unavailable";
    }

    private static string TpmStatusKey(string state) => state switch
    {
        "available" => "TpmStatusAvailable",
        "partial" => "TpmStatusPartial",
        "version_only" => "TpmStatusVersionOnly",
        "access_denied" => "TpmStatusAccessDenied",
        "unsupported" => "TpmStatusUnsupported",
        "stale" => "TpmStatusStale",
        "unknown" => "TpmStatusUnknown",
        _ => "TpmStatusUnavailable"
    };

    private static string BitLockerStatusKey(string state) => state switch
    {
        "available" => "BitLockerStatusAvailable",
        "partial" => "BitLockerStatusPartial",
        "access_denied" => "BitLockerStatusAccessDenied",
        "unsupported" => "BitLockerStatusUnsupported",
        "stale" => "BitLockerStatusStale",
        "unknown" => "BitLockerStatusUnknown",
        _ => "BitLockerStatusUnavailable"
    };

    private static string BitLockerProtectionKey(int? value) => value switch
    {
        0 => "BitLockerProtectionOff",
        1 => "BitLockerProtectionOn",
        2 => "BitLockerProtectionUnknown",
        _ => "BitLockerProtectionUnknown"
    };

    private static string BitLockerConversionKey(int? value) => value switch
    {
        0 => "BitLockerConversionDecrypted",
        1 => "BitLockerConversionEncrypted",
        2 => "BitLockerConversionEncrypting",
        3 => "BitLockerConversionDecrypting",
        4 => "BitLockerConversionEncryptionPaused",
        5 => "BitLockerConversionDecryptionPaused",
        _ => "BitLockerValueUnknown"
    };

    internal static string DefenderOrbitState(ViewDefenderStatus? status, DateTimeOffset now)
    {
        if (status is null) return "unavailable";
        if (status.State == "stale") return "stale";
        if (status.State == "access_denied" || status.Reason == "access_denied") return "access_denied";
        if (status.State == "unknown") return "unknown";
        if (status.ObservedAtUtc is not { } observed) return "unavailable";
        if (observed > now || now - observed > TimeSpan.FromMinutes(15)) return "stale";
        return status.State is "active" or "passive" or "disabled" or "partial"
            ? status.State : "unavailable";
    }

    internal static string FirewallOrbitState(ViewFirewallPosture? posture, DateTimeOffset now)
    {
        if (posture is null) return "unavailable";
        if (posture.State == "stale") return "stale";
        if (posture.State == "access_denied" || posture.Reason == "access_denied") return "access_denied";
        if (posture.State == "unknown") return "unknown";
        if (posture.ObservedAtUtc is not { } observed) return "unavailable";
        if (observed > now || now - observed > TimeSpan.FromMinutes(15)) return "stale";
        return posture.State is "available" or "partial" ? posture.State : "unavailable";
    }

    private static string SecureBootOrbitState(ViewSecureBootStatus? status, DateTimeOffset now)
    {
        if (status is null) return "unavailable";
        if (status.State == "stale") return "stale";
        if (status.ObservedAtUtc is { } observed && (observed > now || now - observed > SecureBootStatusEvidence.MaximumAge))
            return "stale";
        if (status.State == "access_denied" || status.Reason == "access_denied") return "access_denied";
        if (status.State == "unknown") return "unknown";
        if (status.Source != SecureBootStatusEvidence.RegistrySource) return "unknown";
        if (status.ObservedAtUtc is null) return "unavailable";
        if (status.State != "available") return "unavailable";
        if (status.Reason is not null) return "unknown";
        if (status.Capable == true && status.Enabled == true) return "enabled";
        if (status.Capable == true && status.Enabled == false) return "disabled";
        if (status.Capable == false && status.Enabled != true) return "unsupported";
        return "unknown";
    }

    private string FormatSecuritySourceStatus(DesktopLocalization loc, string statusKey,
        DateTimeOffset? observedAtUtc, string? reason, Func<string, string> reasonKey, DateTimeOffset now)
    {
        var text = loc.Text(statusKey);
        if (observedAtUtc is { } observed && observed <= now)
            text += " · " + loc.Text("OrbitSecuritySampledAt", observed.ToLocalTime().ToString("G", loc.Culture));
        if (reason is not null) text += loc.Text(reasonKey(reason));
        return text;
    }

    private static string DefenderOrbitStatusKey(string state) => state switch
    {
        "active" => "DefenderStatusActive",
        "passive" => "DefenderStatusPassive",
        "disabled" => "DefenderStatusDisabled",
        "partial" => "DefenderStatusPartial",
        "access_denied" => "DefenderStatusAccessDenied",
        "stale" => "DefenderStatusStale",
        "unknown" => "OrbitSecurityUnknown",
        _ => "DefenderStatusUnavailable"
    };

    private static string FirewallOrbitStatusKey(string state) => state switch
    {
        "available" => "FirewallStatusAvailable",
        "partial" => "FirewallStatusPartial",
        "access_denied" => "FirewallStatusAccessDenied",
        "stale" => "FirewallStatusStale",
        "unknown" => "FirewallStatusUnknown",
        _ => "FirewallStatusUnavailable"
    };

    private static string SecureBootOrbitStatusKey(string state) => state switch
    {
        "enabled" => "SecureBootStatusEnabled",
        "disabled" => "SecureBootStatusDisabled",
        "unsupported" => "SecureBootStatusNotSupported",
        "access_denied" => "SecureBootStatusAccessDenied",
        "stale" => "SecureBootStatusStale",
        "unknown" => "SecureBootStatusUnknown",
        _ => "SecureBootStatusUnavailable"
    };

    private static string SecureBootEvidenceStateKey(string state) => state switch
    {
        "available" => "SecureBootEvidenceStateAvailable",
        "stale" => "SecureBootEvidenceStateStale",
        "access_denied" => "SecureBootEvidenceStateAccessDenied",
        _ => "SecureBootEvidenceStateUnavailable"
    };

    private static string SecureBootEvidenceBooleanKey(bool? value) => value switch
    {
        true => "SecureBootEvidenceBooleanTrue",
        false => "SecureBootEvidenceBooleanFalse",
        _ => "SecureBootEvidenceBooleanUnknown"
    };

    private static string SecureBootOrbitReasonKey(string reason) => reason switch
    {
        "none" => "SecureBootEvidenceReasonNone",
        "waiting_for_sample" => "SecureBootEvidenceReasonWaiting",
        "sample_expired" => "SecureBootEvidenceReasonExpired",
        "invalid_sample" => "SecureBootEvidenceReasonInvalid",
        "access_denied" => "SecureBootEvidenceReasonDenied",
        _ => "SecureBootEvidenceReasonUnavailable"
    };

    private static string DefenderOrbitReasonKey(string reason) => reason switch
    {
        "sample_expired" => "DefenderReasonSampleExpired",
        "invalid_sample" => "DefenderReasonInvalidSample",
        "protection_not_enabled" => "DefenderReasonProtectionNotEnabled",
        "status_fields_missing_or_invalid" => "DefenderReasonFieldsInvalid",
        "access_denied" => "DefenderReasonAccessDenied",
        "waiting_for_sample" => "DefenderReasonWaitingForSample",
        "read_timeout" or "timeout" => "DefenderReasonReadTimeout",
        _ => "DefenderReasonUnavailable"
    };

    private static string FirewallOrbitReasonKey(string reason) => reason switch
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
    };

    private (ViewDataState? State, string? Value) ReadProcesses(DesktopLocalization loc) =>
        ReadDetail(_snapshot?.DataState?.Processes, (view, state) =>
            view.Processes.Any(process => string.IsNullOrWhiteSpace(process.Name))
                ? null : Excerpt(view.Processes.Select(process => process.Name).ToArray(), state, loc));

    private (ViewDataState? State, string? Value) ReadServices(DesktopLocalization loc) =>
        ReadDetail(_snapshot?.DataState?.Services, (view, state) =>
            view.Services.Any(service => string.IsNullOrWhiteSpace(service.Name))
                ? null : Excerpt(view.Services.Select(service => service.Name + " · " + TechnicalText.Format(service.State, loc.Culture)).ToArray(), state, loc));

    private (ViewDataState? State, string? Value) ReadArea(Subsystem id, DesktopLocalization loc)
    {
        var data = _snapshot?.DataState;
        return ReadDetail(id switch
        {
            Subsystem.Cpu => data?.Cpu,
            Subsystem.Memory => data?.Memory,
            Subsystem.Disks => data?.Disks,
            Subsystem.Network => data?.Network,
            _ => null
        }, (view, state) => CurrentValue(id, view, state, loc));
    }

    private (ViewDataState? State, string? Value) ReadDetail(ViewDataState? state,
        Func<DashboardSnapshot, ViewDataState, string?> read)
    {
        state = CurrentState(state, _now);
        if (state?.HasCurrentData(_now) != true || _snapshot is not { } view) return (state, null);
        var value = read(view, state);
        if (value is null && state.Status == "available")
            state = state with { Status = "unavailable", Reason = "invalid_sample" };
        return (state, value);
    }

    internal static ViewDataState? CurrentState(ViewDataState? state, DateTimeOffset now)
    {
        if (state is not { Status: "available" or "partial" }) return state;
        if (state.AtUtc is not { } at || at > now || string.IsNullOrWhiteSpace(state.Source))
            return state with { Status = "unknown", Reason = "invalid_sample" };
        return ViewFreshness.IsFresh(at, now) ? state : state with { Status = "stale", Reason = "sample_expired" };
    }

    private static string? CurrentValue(Subsystem id, DashboardSnapshot view, ViewDataState state, DesktopLocalization loc)
    {
        string? Percent(ViewMetric? point, string label) =>
            point is { Value: >= 0 and <= 100 } && point.AtUtc == state.AtUtc
                ? loc.Text(label) + ": " + point.Value.ToString("0.#", loc.Culture) + " %" : null;

        return id switch
        {
            Subsystem.Cpu => Percent(view.Cpu, "TotalCPUUtilization"),
            Subsystem.Memory => Percent(view.Memory, "PhysicalMemoryUsage"),
            Subsystem.Network => view.ConnectedAdapters is >= 0
                ? loc.Text("NetworkActiveAdaptersThisDoesNotVerifyInternetAccess", view.ConnectedAdapters) : null,
            Subsystem.Disks => view.Disks.Any(d => d.AtUtc != state.AtUtc ||
                string.IsNullOrWhiteSpace(d.Drive) || d.CapacityBytes <= 0 || d.FreeBytes < 0 || d.FreeBytes > d.CapacityBytes)
                ? null : Excerpt(view.Disks.Select(d => loc.Text("SubsystemDiskLine", d.Drive,
                    ByteSizeConverter.Format(d.FreeBytes, loc.Culture), ByteSizeConverter.Format(d.CapacityBytes, loc.Culture))).ToArray(), state, loc),
            _ => null
        };
    }

    private static string? Excerpt(string[] entries, ViewDataState state, DesktopLocalization loc) =>
        entries.Length > 0 ? loc.Text("SubsystemExcerpt") + "\n" + string.Join("\n", entries)
            : state.Status == "available" ? loc.Text("DataTrustEmpty") : null;
}

internal static class DataTrustDisplay
{
    internal static string StatusKey(ViewDataState? state) => state?.Status switch
    {
        "available" => "DataTrustAvailable", "partial" => "DataTrustPartial",
        "unavailable" => "DataTrustUnavailable", "stale" => "DataTrustStale", _ => "DataTrustUnknown"
    };

    internal static string Describe(DesktopLocalization loc, ViewDataState? state)
    {
        var status = loc.Text(StatusKey(state));
        var reason = state?.Reason switch
        {
            "access_denied" => "DataTrustAccessDenied", "invalid_sample" => "DataTrustInvalid",
            "missing_sample" => "DataTrustMissing", "sample_expired" => "DataTrustExpired",
            "collector_unavailable" or "read_timeout" => "DataTrustFailed", "waiting_for_sample" => "DataTrustWaiting",
            "incomplete_sample" or "provider_instance_limit" or "incomplete_counter_enumeration"
                or "incomplete_counter_sample" => "DataTrustIncomplete",
            "no_engine_counters" or "no_valid_engine_counters" => "DataTrustMissing",
            "no_device_responses_access_denied_observed" => "DataTrustSmartAccessDeniedNoResponses",
            "counter_provider_unavailable" or "counter_query_unavailable" or "counter_sample_unavailable"
                or "counter_instances_unavailable" or "counter_instance_unavailable" => "DataTrustFailed",
            "invalid_counter_sample" or "invalid_provider_instance" or "invalid_sample_time"
                or "duplicate_provider_key" => "DataTrustInvalid",
            "legacy_sample" => "DataTrustLegacy", _ => null
        };
        if (reason is not null) status += " · " + loc.Text(reason);
        if (state is null) return status;
        return status + "\n" + loc.Text("DataTrustMeta", state.Source,
            state.AtUtc?.ToLocalTime().ToString("G", loc.Culture) ?? loc.Text("DataTrustNoTime"));
    }
}
