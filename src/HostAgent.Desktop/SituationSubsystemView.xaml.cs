using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
    private Window? _layoutWindow;
    private ScrollViewer? _viewport;

    public SituationSubsystemView()
    {
        InitializeComponent();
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
        _selected = id;
        _opener = opener;
        SyncChoices();
        RenderSelection();
        SetDetailToggle(true);
        Detail.Visibility = Visibility.Visible;
        ArrangeLayout();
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

        var reading = ReadArea(_selected, loc);
        DetailStatus.Text = DataTrustDisplay.Describe(loc, reading.State);
        DetailValue.Text = reading.Value ?? loc.Text("SubsystemNoCurrentValue");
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
