using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

public partial class SituationSubsystemView : UserControl
{
    private enum Subsystem { Cpu, Memory, Gpu, Disks, Network, Processes, Hardware, Security }

    private const double WideWidth = 760;
    private const double WideHeight = 450;
    private static readonly (int Row, int Column)[] MapPositions =
        [(0, 1), (0, 2), (1, 2), (2, 2), (2, 1), (2, 0), (1, 0), (0, 0)];
    private readonly RadioButton[] _mapButtons;
    private readonly RadioButton[] _listButtons;
    private Subsystem _selected;
    private FrameworkElement? _opener;
    private DashboardSnapshot? _snapshot;
    private DesktopLocalization? _localization;
    private DateTimeOffset _now;
    private bool _syncingChoices;
    private bool _settingDetailState;
    private ViewMetric[] _ramHistory = [];
    private bool _ramHistoryLoaded;
    private ViewProcessLoad? _ramProcessLoad;
    private long _ramProcessRequestVersion;
    private ViewNetworkDiagnostics? _networkDiagnostics;
    private bool _networkDiagnosticsRequested, _networkDiagnosticsLoading;
    private long _networkDiagnosticsRequestVersion;
    private bool _canOpenNetworkTools;
    private Window? _layoutWindow;
    private ScrollViewer? _viewport;

    internal Func<DashboardSnapshot, Task<ViewProcessLoad?>>? LoadRamProcessLoadAsync { get; set; }
    internal Func<DashboardSnapshot, Task<ViewNetworkDiagnostics?>>? LoadNetworkDiagnosticsAsync { get; set; }
    internal Action<string?>? IncidentEvidenceRequested { get; set; }
    internal Action<GuidedAction>? GuidedActionRequested { get; set; }
    internal Action? NetworkToolsRequested { get; set; }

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

    public SituationSubsystemView()
    {
        InitializeComponent();
        RamHistoryChart.SizeChanged += (_, _) => RenderRamHistoryChart();
        _mapButtons = CreateChoices(Map, map: true);
        _listButtons = CreateChoices(SubsystemList, map: false);
        SyncChoices();
    }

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
                _networkDiagnosticsRequested = false;
                _networkDiagnosticsLoading = false;
            }
        }
        _snapshot = snapshot;
        _localization = localization;
        _now = now;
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
        RenderCenter(localization);
        RenderSelection();
        if (snapshotChanged && _selected == Subsystem.Memory) RequestRamProcessLoad();
        if (snapshotChanged && _selected == Subsystem.Network) RequestNetworkDiagnostics();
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
        if (_selected != id) _ramProcessRequestVersion++;
        if (_selected != id) _networkDiagnosticsRequestVersion++;
        _selected = id;
        _opener = opener;
        SyncChoices();
        RenderSelection();
        SetDetailToggle(true);
        Detail.Visibility = Visibility.Visible;
        ArrangeLayout();
        if (id == Subsystem.Memory) RequestRamProcessLoad();
        if (id == Subsystem.Network) RequestNetworkDiagnostics();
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
        SetDetailToggle(false);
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
        Map.Visibility = MapHeading.Visibility = showMap ? Visibility.Visible : Visibility.Collapsed;
        SubsystemList.Visibility = ListHeading.Visibility = showMap ? Visibility.Collapsed : Visibility.Visible;
        SubsystemList.Columns = ActualWidth >= 360 ? 2 : 1;
        Center.MaxWidth = showMap ? 120 : double.PositiveInfinity;
        Center.HorizontalAlignment = showMap ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;

        var sideBySide = showMap && Detail.Visibility == Visibility.Visible;
        DetailColumn.Width = sideBySide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(Detail, sideBySide ? 1 : 0);
        Grid.SetRow(Detail, sideBySide ? 0 : 1);
        Detail.Margin = sideBySide ? new Thickness(16, 0, 0, 0) : new Thickness(0, 12, 0, 0);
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
        id == Subsystem.Processes
            ? ReadProcesses(loc).Value is not null || ReadServices(loc).Value is not null
            : ReadArea(id, loc).Value is not null;

    private void RenderSelection()
    {
        if (_localization is not { } loc) return;
        DetailTitle.Text = Label(_selected, loc);
        RamContent.Visibility = _selected == Subsystem.Memory ? Visibility.Visible : Visibility.Collapsed;
        NetworkContent.Visibility = _selected == Subsystem.Network ? Visibility.Visible : Visibility.Collapsed;
        DetailValue.Visibility = _selected is Subsystem.Memory or Subsystem.Network ? Visibility.Collapsed : Visibility.Visible;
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

        var reading = ReadArea(_selected, loc);
        DetailStatus.Text = DataTrustDisplay.Describe(loc, reading.State);
        DetailValue.Text = reading.Value ?? loc.Text("SubsystemNoCurrentValue");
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

        var version = ++_networkDiagnosticsRequestVersion;
        _networkDiagnosticsRequested = _networkDiagnosticsLoading = true;
        _networkDiagnostics = null;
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
        var configuration = CurrentState(report?.Configuration, now);
        if (report is null || configuration?.Status is not ("available" or "partial"))
            NetworkAdaptersText.Text = loc.Text("SubsystemNoCurrentValue");
        else if (report.Adapters.Count == 0 && configuration.Status == "available")
            NetworkAdaptersText.Text = loc.Text("NetDetailEmpty");
        else if (report.Adapters.Count == 0)
            NetworkAdaptersText.Text = loc.Text("SubsystemNoCurrentValue");
        else
        {
            var lines = new List<string>();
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

    private void OpenNetworkTools(object sender, RoutedEventArgs e) => NetworkToolsRequested?.Invoke();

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
        if (id != Subsystem.Processes) return DataTrustDisplay.StatusKey(ReadArea(id, loc).State);
        var processes = ReadProcesses(loc).State;
        var services = ReadServices(loc).State;
        if (processes?.Status == services?.Status)
            return DataTrustDisplay.StatusKey(processes);
        return processes?.HasCurrentData(_now) == true || services?.HasCurrentData(_now) == true
            ? "DataTrustPartial" : "DataTrustUnknown";
    }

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
            "incomplete_sample" => "DataTrustIncomplete", "legacy_sample" => "DataTrustLegacy", _ => null
        };
        if (reason is not null) status += " · " + loc.Text(reason);
        if (state is null) return status;
        return status + "\n" + loc.Text("DataTrustMeta", state.Source,
            state.AtUtc?.ToLocalTime().ToString("G", loc.Culture) ?? loc.Text("DataTrustNoTime"));
    }
}
