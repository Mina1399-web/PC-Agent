using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private bool _darkTheme;
    private string? _triageIncidentId;

    private void InitializeDesign()
    {
        PreviewKeyDown += DesignKeyDown;
        OperationChoice.SelectionChanged += (_, _) => UpdateProcessFields();
        UpdateProcessFields();
        UpdateThemeLabel();
        SubsystemView.Render(null, Localization, DateTimeOffset.UtcNow);
    }

    private void DesignKeyDown(object sender, KeyEventArgs e)
    {
        if (IsRefreshShortcut(e.Key, Keyboard.Modifiers))
        {
            RefreshClick(sender, e);
            e.Handled = true;
        }
        else if (IsLegacyTabShortcut(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
        }
        else if (OrbitAreaForShortcut(e.Key, Keyboard.Modifiers) is {} area)
        {
            NavigateTo(DesktopRoute.Situation, focus: false);
            SubsystemView.SelectOrbitArea(area);
            e.Handled = true;
        }
    }

    internal static bool IsRefreshShortcut(Key key, ModifierKeys modifiers) =>
        key == Key.F5 && modifiers == ModifierKeys.None;

    internal static bool IsLegacyTabShortcut(Key key, ModifierKeys modifiers) =>
        key == Key.Tab &&
        (modifiers == ModifierKeys.Control || modifiers == (ModifierKeys.Control | ModifierKeys.Shift));

    internal static int? OrbitAreaForShortcut(Key key, ModifierKeys modifiers) =>
        modifiers == ModifierKeys.Control && key >= Key.D1 && key <= Key.D8
            ? (int)key - (int)Key.D1 : null;

    private TabItem? FindTab(DesktopRoute route) =>
        DashboardTabs.Items.OfType<TabItem>().FirstOrDefault(tab => Equals(tab.Tag, route));

    private void NavigateTo(DesktopRoute route, bool focus = true)
    {
        if (!DesktopModePolicy.CanNavigateTo(route, _desktopMode) || FindTab(route) is not {} tab) return;
        DashboardTabs.SelectedItem = tab;
        UpdateShellNavigation(route);
        if (focus && route != DesktopRoute.Situation)
        {
            Dispatcher.BeginInvoke(new Action(() => RouteTitleText.Focus()),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void UpdateShellNavigation(DesktopRoute? route = null)
    {
        route ??= (DashboardTabs.SelectedItem as TabItem)?.Tag as DesktopRoute?;
        if (route is null) return;
        OrbitHomeButton.Visibility = route == DesktopRoute.Situation ? Visibility.Collapsed : Visibility.Visible;
        RouteTitleText.Text = T(route.Value switch
        {
            DesktopRoute.Situation => "DesignNavSituation",
            DesktopRoute.Events or DesktopRoute.Recommendations => "OrbitCenterTitle",
            DesktopRoute.System => "OrbitAreaSecurityAndSystem",
            DesktopRoute.Maintenance => "DesignNavMaintenance",
            DesktopRoute.WindowsTools => "WinAdminTitle",
            _ => "DesignNavSituation"
        });
    }

    private void OrbitHomeClick(object sender, RoutedEventArgs e)
    {
        NavigateTo(DesktopRoute.Situation);
        SubsystemView.FocusSelectedArea();
    }

    private void OpenHardwareDetails()
    {
        NavigateTo(DesktopRoute.System, focus: false);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            SystemHardwareInventoryView.BringIntoView();
            SystemHardwareInventoryView.FocusReadButton();
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OpenSecurityDetails() => NavigateToSystemAndFocus(DefenderStatusText);

    private void NavigateToSystemAndFocus(FrameworkElement target)
    {
        NavigateTo(DesktopRoute.System, focus: false);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            target.BringIntoView();
            target.Focus();
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void TriageActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (button.Tag is "refresh")
        {
            RefreshClick(sender, e);
            return;
        }
        if (button.Tag is not DesktopRoute route) return;
        NavigateTo(route);
        if (route != DesktopRoute.Events) return;
        SelectIncidentFromTriage(_triageIncidentId);
    }

    private void ThemeClick(object sender, RoutedEventArgs e)
    {
        _darkTheme = !_darkTheme;
        OrbitTheme.SetPalette(this, _darkTheme);
        if (_automationSimulationWindow is { IsVisible: true } automationWindow)
            OrbitTheme.SetPalette(automationWindow, _darkTheme);
        UpdateThemeLabel();
        if (_hasRefreshed) RenderSnapshot(_renderedView, false);
        DrawChart();
    }

    private void UpdateThemeLabel() => ThemeButton.Content = T(_darkTheme ? "DesignLightTheme" : "DesignDarkTheme");

    private void RenderDesignMetrics(DashboardSnapshot? view)
    {
        var now=DateTimeOffset.UtcNow;
        SetMeter(CpuMeter, CurrentDisplayMetric(view?.Cpu,view?.DataState?.Cpu,now));
        SetMeter(MemoryMeter, CurrentDisplayMetric(view?.Memory,view?.DataState?.Memory,now,allowLegacyZero:false));
        SubsystemView.Render(view, Localization, now);
        RenderTriage(view);
    }

    private void UpdateProcessFields() => ProcessIdentityPanel.Visibility =
        OperationChoice.SelectedItem is ComboBoxItem { Tag: "TerminateProcess" } ? Visibility.Visible : Visibility.Collapsed;

    private void RenderTriage(DashboardSnapshot? view)
    {
        var now = DateTimeOffset.UtcNow;
        if (view is null || !ViewFreshness.IsFresh(view.GeneratedAtUtc, now))
        {
            _triageIncidentId = null;
            TriageIncidentText.Text = T("DesignEvidenceUnavailable");
            TriageActionText.Text = T("DesignRefreshFirst");
            TriageEvidenceMetaText.Text = T("DesignEvidenceSourceUnavailable");
            TriageActionButton.Content = T("DesignRefreshMeasurementsButton");
            TriageActionButton.Tag = "refresh";
            System.Windows.Automation.AutomationProperties.SetName(TriageActionButton, (string)TriageActionButton.Content);
            TriageDiskText.Text = "";
            TriageDiskText.Visibility = Visibility.Collapsed;
            return;
        }
        // This is a ranking of retained records, never proof that a historical fault is still occurring.
        static int Rank(string severity) => severity switch { "Critical" => 4, "High" => 3, "Warning" => 2, "Information" => 1, _ => 0 };
        var incident = view.Incidents.Where(x => x.State is not ("Resolved" or "Failed") && x.AtUtc <= now)
            .OrderByDescending(x => Rank(x.Severity)).ThenByDescending(x => x.AtUtc).FirstOrDefault();
        _triageIncidentId = incident?.Id;
        TriageIncidentText.Text = incident is null ? T("DesignNoOpenEvidence") : T("DesignRecordedIncident",
            TechnicalText.Format(incident.Code, Localization.Culture), TechnicalText.Format(incident.Severity, Localization.Culture),
            incident.AtUtc.ToUniversalTime(), Math.Max(0, (int)(now - incident.AtUtc).TotalMinutes));
        TriageActionText.Text = incident is null ? T("DesignReviewRecommendations") : T("DesignReviewRecordedEvidence");
        TriageEvidenceMetaText.Text = T("DesignEvidenceSourceAndTime", view.GeneratedAtUtc.ToLocalTime());
        TriageActionButton.Content = T(incident is null ? "DesignReviewRecommendationsButton" : "DesignReviewEvidenceButton");
        TriageActionButton.Tag = incident is null ? DesktopRoute.Recommendations : DesktopRoute.Events;
        System.Windows.Automation.AutomationProperties.SetName(TriageActionButton, (string)TriageActionButton.Content);
        var disk = view.Disks.Where(x => ViewFreshness.IsFresh(x.AtUtc, now) && x.LowSpaceStatus == true)
            .OrderBy(x => (double)x.FreeBytes / x.CapacityBytes).FirstOrDefault();
        TriageDiskText.Text = disk is null ? "" : T("DesignLowDisk", disk.Drive, 100d * disk.FreeBytes / disk.CapacityBytes);
        TriageDiskText.Visibility = disk is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void SetMeter(ProgressBar meter, ViewMetric? metric)
    {
        var available = metric is { Value: >= 0 and <= 100 } && ViewFreshness.IsFresh(metric.AtUtc,DateTimeOffset.UtcNow);
        meter.Visibility = available ? Visibility.Visible : Visibility.Hidden;
        meter.Value = available ? metric!.Value : 0;
    }
}

