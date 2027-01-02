using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Diagnosis;
using HostAgent.Core.Models.Inventory;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Desktop;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class DashboardInteractionTests
{
    [Fact]
    public Task Orbit_is_the_only_visible_navigation_and_reaches_existing_routes() => WithWindow((window, view) =>
    {
        var tabs = Assert.IsType<TabControl>(window.FindName("DashboardTabs"));
        tabs.ApplyTemplate();
        var headerPanel = Assert.IsType<TabPanel>(tabs.Template.FindName("HeaderPanel", tabs));
        Assert.Equal(0, headerPanel.Height);
        Assert.Equal(0, headerPanel.Opacity);
        Assert.False(headerPanel.IsHitTestVisible);
        Assert.All(tabs.Items.OfType<TabItem>(), tab =>
        {
            Assert.False(tab.IsTabStop);
            Assert.False(tab.Focusable);
        });

        Assert.Null(window.FindName("OrbitHomeButton"));
        var orbitHome = Assert.IsType<Button>(window.FindName("ShellNavSituationButton"));
        Assert.Equal(Visibility.Visible, orbitHome.Visibility);
        var AssertRoute = (DesktopRoute route) =>
        {
            Assert.Same(tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, route)), tabs.SelectedItem);
            Assert.Equal(Visibility.Visible, orbitHome.Visibility);
        };
        var ReturnToOrbit = () =>
        {
            orbitHome.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Same(tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Situation)), tabs.SelectedItem);
            Assert.Equal(Visibility.Visible, orbitHome.Visibility);
        };

        var subsystem = Assert.IsType<SituationSubsystemView>(window.FindName("SubsystemView"));
        subsystem.SelectOrbitArea(7);
        ((Button)subsystem.FindName("SecurityManagementAction")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        AssertRoute(DesktopRoute.System);
        ReturnToOrbit();

        ((Button)subsystem.FindName("OrbitCenterIncidentsAction")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ((Button)subsystem.FindName("OrbitCenterOpenIncidentHistoryAction")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        AssertRoute(DesktopRoute.Events);
        ReturnToOrbit();

        ((Button)subsystem.FindName("OrbitCenterRecommendationsAction")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        AssertRoute(DesktopRoute.Recommendations);
        ReturnToOrbit();

        subsystem.SelectOrbitArea(5);
        ((Button)subsystem.FindName("ProcessesManagementAction")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        AssertRoute(DesktopRoute.WindowsTools);
        Assert.Equal("Processes", ((System.Windows.Controls.ComboBoxItem)
            ((System.Windows.Controls.ComboBox)window.FindName("WindowsInventoryArea")).SelectedItem).Tag);
        ReturnToOrbit();
    });

    [Fact]
    public Task System_card_renders_truthful_Defender_states() => WithWindow((window, view) =>
    {
        var text = (TextBlock)window.FindName("DefenderStatusText");
        var refresh = (Button)window.FindName("RefreshButton");
        PumpUntil(() => refresh.IsEnabled && text.Text.Contains("Aktivní"));
        view.DefenderStatus = new("WMI", "passive", DateTimeOffset.UtcNow, null, "passive", true, false, false);
        Refresh(window);
        PumpUntil(() => refresh.IsEnabled && text.Text == "Pasivní režim");
        view.DefenderStatus = new("WMI", "access_denied", DateTimeOffset.UtcNow, "access_denied", null, null, null, null);
        Refresh(window);
        PumpUntil(() => refresh.IsEnabled && text.Text.Contains("odepřen"));
        Assert.Contains(window.Localization.Text("DefenderReasonAccessDenied"),
            ((TextBlock)window.FindName("DefenderEvidenceMetaText")).Text);
        Assert.DoesNotContain("access_denied",
            ((TextBlock)window.FindName("DefenderEvidenceMetaText")).Text);
        view.DefenderStatus = new("WMI", "stale", DateTimeOffset.UtcNow.AddMinutes(-20), "sample_expired", null, true, true, true);
        Refresh(window);
        PumpUntil(() => refresh.IsEnabled && text.Text.Contains("zastaralý"));
        Assert.DoesNotContain("Aktivní", text.Text);
        Assert.Contains(window.Localization.Text("DefenderReasonSampleExpired"),
            ((TextBlock)window.FindName("DefenderEvidenceMetaText")).Text);
    });

    [Fact]
    public Task System_card_renders_local_firewall_profile_evidence() => WithWindow((window, view) =>
    {
        view.FirewallPosture = new("FW", "local_settings", DateTimeOffset.UtcNow, "partial",
            "profile_read_incomplete", 5,
            [new("domain", true, "available", null), new("public", false, "available", null),
             new("private", null, "unavailable", "access_denied")]);
        Refresh(window);
        var status = (TextBlock)window.FindName("FirewallStatusText");
        var profiles = (TextBlock)window.FindName("FirewallProfilesText");
        PumpUntil(() => ((Button)window.FindName("RefreshButton")).IsEnabled &&
            status.Text.Contains(window.Localization.Text("FirewallStatusPartial")));
        Assert.Contains("Doména: zapnuto", profiles.Text);
        Assert.Contains("Veřejný: vypnuto", profiles.Text);
        Assert.Contains(window.Localization.Text("FirewallProfileAccessDenied"), profiles.Text);
        Assert.Contains(window.Localization.Text("FirewallReasonProfileReadIncomplete"),
            ((TextBlock)window.FindName("FirewallEvidenceMetaText")).Text);
    });

    [Fact]
    public Task Security_panels_publish_late_samples_together_without_false_stale_state() => WithWindow((window, view) =>
    {
        var systemDefender = (TextBlock)window.FindName("DefenderStatusText");
        var systemFirewall = (TextBlock)window.FindName("FirewallStatusText");
        var orbit = (SituationSubsystemView)window.FindName("SubsystemView");
        orbit.SelectOrbitArea(7);
        var orbitDefender = (TextBlock)orbit.FindName("OrbitSecurityDefenderStatusText");
        var orbitFirewall = (TextBlock)orbit.FindName("OrbitSecurityFirewallStatusText");
        var button = (Button)window.FindName("RefreshButton");
        PumpUntil(() => button.IsEnabled);
        var pendingDefender = new TaskCompletionSource<byte[]>();
        var pendingFirewall = new TaskCompletionSource<byte[]>();
        view.PendingDefender = pendingDefender;
        view.PendingFirewall = pendingFirewall;
        var pendingGpu = new TaskCompletionSource<byte[]>();
        view.PendingGpu = pendingGpu;
        try
        {
            Refresh(window);
            PumpUntil(() => view.DefenderDelayed);
            var sample = DateTimeOffset.UtcNow;
            pendingDefender.SetResult(AdminProtocol.Reply(true, "defender-status", view.DefenderStatus with { ObservedAtUtc = sample }));
            PumpUntil(() => view.FirewallDelayed);
            Assert.Equal(window.Localization.Text("DefenderStatusUnavailable"), systemDefender.Text);
            Assert.Contains(window.Localization.Text("DefenderStatusUnavailable"), orbitDefender.Text);
            pendingFirewall.SetResult(AdminProtocol.Reply(true, "firewall-posture", view.FirewallPosture with { ObservedAtUtc = sample }));
            PumpUntil(() => view.GpuDelayed);
            Assert.Equal(window.Localization.Text("DefenderStatusUnavailable"), systemDefender.Text);
            Assert.Contains(window.Localization.Text("DefenderStatusUnavailable"), orbitDefender.Text);
            Assert.Equal(window.Localization.Text("FirewallStatusUnavailable"), systemFirewall.Text);
            pendingGpu.SetResult(AdminProtocol.Reply(false, "view_unavailable"));
            PumpUntil(() => button.IsEnabled);
            Assert.Equal(window.Localization.Text("DefenderStatusActive"), systemDefender.Text);
            Assert.Contains(systemDefender.Text, orbitDefender.Text);
            Assert.Equal(window.Localization.Text("FirewallStatusAvailable"), systemFirewall.Text);
            Assert.Contains(systemFirewall.Text, orbitFirewall.Text);
        }
        finally
        {
            pendingDefender.TrySetResult(AdminProtocol.Reply(false, "view_unavailable"));
            pendingFirewall.TrySetResult(AdminProtocol.Reply(false, "view_unavailable"));
            pendingGpu.TrySetResult(AdminProtocol.Reply(false, "view_unavailable"));
            Drain();
        }
    });

    [Fact]
    public Task Security_panels_preserve_explicit_denial_without_sample_time() => WithWindow((window, view) =>
    {
        var orbit = (SituationSubsystemView)window.FindName("SubsystemView");
        orbit.SelectOrbitArea(7);
        PumpUntil(() => ((Button)window.FindName("RefreshButton")).IsEnabled);
        view.DefenderStatus = view.DefenderStatus with { State = "access_denied", Reason = "access_denied", ObservedAtUtc = null };
        view.FirewallPosture = view.FirewallPosture with { State = "access_denied", Reason = "access_denied", ObservedAtUtc = null };
        Refresh(window);
        PumpUntil(() => ((Button)window.FindName("RefreshButton")).IsEnabled);
        var defender = window.Localization.Text("DefenderStatusAccessDenied");
        var firewall = window.Localization.Text("FirewallStatusAccessDenied");
        Assert.Equal(defender, ((TextBlock)window.FindName("DefenderStatusText")).Text);
        Assert.Contains(defender, ((TextBlock)orbit.FindName("OrbitSecurityDefenderStatusText")).Text);
        Assert.Equal(firewall, ((TextBlock)window.FindName("FirewallStatusText")).Text);
        Assert.Contains(firewall, ((TextBlock)orbit.FindName("OrbitSecurityFirewallStatusText")).Text);
        Assert.Equal(window.Localization.Text("FirewallProfilesUnavailable"), ((TextBlock)window.FindName("FirewallProfilesText")).Text);
    });

    [Fact]
    public Task System_card_hides_expired_firewall_profile_values() => WithWindow((window, view) =>
    {
        view.FirewallPosture = new("FW", "local_settings", DateTimeOffset.UtcNow.AddMinutes(-20), "available",
            null, 1, [new("domain", true, "available", null)]);
        Refresh(window);
        var profiles = (TextBlock)window.FindName("FirewallProfilesText");
        PumpUntil(() => ((Button)window.FindName("RefreshButton")).IsEnabled &&
            profiles.Text.Contains(window.Localization.Text("FirewallProfilesUnavailable")));
        Assert.DoesNotContain("zapnuto", profiles.Text);
    });

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Sustained_cpu_contributor_uses_plain_summary_and_collapsed_technical_details(string culture)
        => WithWindow((window, view) =>
    {
        window.Localization.SelectLanguage(culture);
        var now=DateTimeOffset.UtcNow;
        var intervalFrom=now.AddMinutes(-2);
        var intervalThrough=now.AddMinutes(-1);
        var contributor=new ProcessCpuContributorEvidenceDetail(
            ProcessCpuCoverage.WindowsProcessCpuSource,"available",42,
            "SyntheticWorker",now.AddHours(-2),31.4,intervalFrom,intervalThrough,
            now.AddMinutes(-1.5),now.AddSeconds(-20),50,48);
        view.IncidentDetail=new ViewIncidentDetail(view.Incident,"probable_cause_estimate",
        [new("process.cpu.concurrent_contributor",31.4,intervalThrough)
            {ProcessCpuContributor=contributor}],false);

        ((DataGrid)window.FindName("IncidentsGrid")).SelectedIndex=0;
        var detail=(TextBox)window.FindName("DetailText");
        var expected=window.Localization.Text("ConcurrentCpuProcessContributor","SyntheticWorker",
            contributor.CpuUsagePercent.ToString("F1",window.Localization.Culture),
            contributor.CpuIntervalThroughUtc.ToUniversalTime().ToString("g",window.Localization.Culture)+" UTC");
        PumpUntil(()=>detail.Text.Contains(expected,StringComparison.Ordinal));

        var expander=(Expander)window.FindName("ProcessCpuContributorDetailsExpander");
        var technical=(TextBlock)window.FindName("ProcessCpuContributorDetailsText");
        Assert.False(expander.IsExpanded);
        Assert.Equal(window.Localization.Text("ProcessCpuContributorDetails"),expander.Header);
        Assert.Equal(window.Localization.Text("ProcessCpuContributorDetails"),
            System.Windows.Automation.AutomationProperties.GetName(expander));
        Assert.DoesNotContain(ProcessCpuCoverage.WindowsProcessCpuSource,detail.Text,StringComparison.Ordinal);
        Assert.Contains(ProcessCpuCoverage.WindowsProcessCpuSource,technical.Text,StringComparison.Ordinal);
        Assert.Contains("42",technical.Text,StringComparison.Ordinal);
    });

    [Fact]
    public Task System_card_clears_previous_Defender_state_while_refresh_is_pending() => WithWindow((window, view) =>
    {
        var text = (TextBlock)window.FindName("DefenderStatusText");
        PumpUntil(() => text.Text.Contains("Aktivní"));
        view.PendingOverview = new TaskCompletionSource<byte[]>();
        try
        {
            Refresh(window);
            PumpUntil(() => view.OverviewDelayed);
            Assert.DoesNotContain("Aktivní", text.Text);
            Assert.Contains(window.Localization.Text("DefenderStatusUnavailable"), text.Text);
            view.PendingOverview!.SetResult(AdminProtocol.Reply(false, "view_unavailable"));
            PumpUntil(() => ((Button)window.FindName("RefreshButton")).IsEnabled);
            Assert.DoesNotContain("Aktivní", text.Text);
            Assert.Contains(window.Localization.Text("DefenderStatusUnavailable"), text.Text);
        }
        finally
        {
            if (view.PendingOverview is { Task.IsCompleted: false })
                view.PendingOverview.SetResult(AdminProtocol.Reply(false, "view_unavailable"));
            Drain();
        }
    });

    [Fact]
    public Task Triage_link_selects_the_ranked_record_instead_of_the_previous_row() => WithWindow((window, view) =>
    {
        var now=DateTimeOffset.UtcNow;
        var lower=view.Incident with{Id="newer-warning",Code="disk_capacity",Severity="Warning",AtUtc=now.AddMinutes(-1)};
        var highest=view.Incident with{Code="windows_bugcheck",Severity="High",AtUtc=now.AddHours(-1)};
        view.Snapshot=view.Snapshot with{Incidents=[lower,highest]};
        Refresh(window);
        var grid=(DataGrid)window.FindName("IncidentsGrid");
        grid.SelectedIndex=0;
        ((Button)window.FindName("TriageActionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(highest.Id,Assert.IsType<ViewIncident>(grid.SelectedItem).Id);
        Assert.Contains("UTC",((TextBlock)window.FindName("TriageIncidentText")).Text);
        Assert.Equal(1,((TabControl)window.FindName("DashboardTabs")).SelectedIndex);
    });

    [Fact]
    public Task Information_severity_ranks_above_unknown_and_preserves_unknown_detail() => WithWindow((window, view) =>
    {
        var now=DateTimeOffset.UtcNow;
        var unknown=view.Incident with{Id="unknown",Code="unknown_diagnostic",Severity="new-severity",AtUtc=now.AddMinutes(-1)};
        var information=view.Incident with{Severity="Information",AtUtc=now.AddMinutes(-2)};
        view.Snapshot=view.Snapshot with{Incidents=[unknown,information]};
        Refresh(window);
        ((Button)window.FindName("TriageActionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var grid=(DataGrid)window.FindName("IncidentsGrid");
        Assert.Equal(information.Id,Assert.IsType<ViewIncident>(grid.SelectedItem).Id);
        Assert.Contains("Informace",((TextBlock)window.FindName("TriageIncidentText")).Text);
        Assert.Contains(grid.Items.Cast<ViewIncident>(),x=>x.Id==unknown.Id && x.Severity=="new-severity");
    });

    [Fact]
    public Task Triage_surfaces_recorded_fault_and_current_disk_pressure_independently_of_collector_health() => WithWindow((window, view) =>
    {
        var now=DateTimeOffset.UtcNow;
        view.Snapshot=view.Snapshot with
        {
            Health=[new("cpu-memory","collector_healthy",false)],
            Incidents=[view.Incident with{Code="windows_bugcheck",AtUtc=now.AddHours(-1)}],
            Disks=[new("C:",2_147_483_648,42_949_672_960,now) { UsedPercent = 95 }]
        };
        Refresh(window);
        Assert.Contains("Pád Windows",((TextBlock)window.FindName("TriageIncidentText")).Text);
        Assert.Contains("před 60 min",((TextBlock)window.FindName("TriageIncidentText")).Text);
        Assert.Contains("neprokazuje",((TextBlock)window.FindName("TriageActionText")).Text);
        Assert.Contains("místní služby Host Agent",((TextBlock)window.FindName("TriageEvidenceMetaText")).Text);
        Assert.Contains("Prohlédnout uloženou událost",((Button)window.FindName("TriageActionButton")).Content.ToString());
        Assert.Contains("5 %",((TextBlock)window.FindName("TriageDiskText")).Text);
        Assert.True(view.Snapshot.Disks[0].LowSpaceStatus);
        view.Snapshot=view.Snapshot with { Disks=[new("C:",2_147_483_648,42_949_672_960,now) { UsedPercent = 94.99 }] };
        Refresh(window);
        Assert.Equal(Visibility.Collapsed,((TextBlock)window.FindName("TriageDiskText")).Visibility);
        Assert.Contains("0 z 1",((TextBlock)window.FindName("HealthSummaryText")).Text);
        view.Snapshot=view.Snapshot with{GeneratedAtUtc=now.AddHours(-1)};
        Refresh(window);
        Assert.DoesNotContain("Pád Windows",((TextBlock)window.FindName("TriageIncidentText")).Text);
        Assert.Equal("Obnovit měření",((Button)window.FindName("TriageActionButton")).Content.ToString());
        Assert.Equal("refresh",((Button)window.FindName("TriageActionButton")).Tag);
        Assert.Contains("Čas a zdroj měření",((TextBlock)window.FindName("TriageEvidenceMetaText")).Text);
        Assert.Equal(Visibility.Collapsed,((TextBlock)window.FindName("TriageDiskText")).Visibility);
    });

    [Fact]
    public Task Situation_uses_a_safe_recommendation_step_when_there_is_no_open_incident() => WithWindow((window, view) =>
    {
        view.Snapshot=view.Snapshot with{Incidents=[]};
        Refresh(window);
        var action=(Button)window.FindName("TriageActionButton");
        Assert.Equal("Zobrazit doporučené kroky",action.Content.ToString());
        Assert.Equal(DesktopRoute.Recommendations,action.Tag);
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(2,((TabControl)window.FindName("DashboardTabs")).SelectedIndex);
        Assert.False(((Button)window.FindName("OperationButton")).IsEnabled);
    });

    [Fact]
    public Task Empty_recommendations_offer_read_only_saved_evidence_review() => WithWindow((window, view) =>
    {
        view.Snapshot=view.Snapshot with{Incidents=[],Health=[new("cpu-memory","collector_healthy",false)]};
        Refresh(window);
        var panel=(StackPanel)window.FindName("RecommendationsPanel");
        var buttons=panel.Children.OfType<Border>().SelectMany(card=>(card.Child as StackPanel)?.Children.OfType<Button>()??Enumerable.Empty<Button>());
        Assert.Contains(buttons,button=>button.Content?.ToString()=="Prověřit uložené důkazy");
    });

    [Fact]
    public Task Manual_action_has_no_default_and_requires_an_explicit_choice() => WithWindow((window, view) =>
    {
        view.Snapshot=view.Snapshot with{Mode="Confirmation",ReadOnly=false};
        Refresh(window);
        var choice=(ComboBox)window.FindName("OperationChoice");
        var action=(Button)window.FindName("OperationButton");
        Assert.Contains("není doporučením opravy",((TextBlock)window.FindName("ActionRecommendationNotice")).Text);
        Assert.Equal(-1,choice.SelectedIndex);
        Assert.False(action.IsEnabled);
        choice.SelectedIndex=0;
        Assert.False(action.IsEnabled);
        Assert.Contains("událost",((TextBlock)window.FindName("OperationHintText")).Text,StringComparison.OrdinalIgnoreCase);
        ((DataGrid)window.FindName("IncidentsGrid")).SelectedIndex=0;
        Assert.Contains("alias",((TextBlock)window.FindName("OperationHintText")).Text,StringComparison.OrdinalIgnoreCase);
        ((TextBox)window.FindName("AliasInput")).Text="review-target";
        Assert.True(action.IsEnabled);
        choice.SelectedIndex=-1;
        Assert.False(action.IsEnabled);
    });

    [Fact]
    public void Standard_uses_localized_diagnostic_labels_and_developer_detail_can_show_codes()
    {
        var converter=new TechnicalTextConverter();
        var culture=CultureInfo.GetCultureInfo("cs-CZ");
        var diagnosis=converter.Convert("other_diagnosis",typeof(string),"Label",culture).ToString();
        var partial=converter.Convert("collectors_partial",typeof(string),"Label",culture).ToString();
        var unknown=converter.Convert("future_diagnostic",typeof(string),"Label",culture).ToString();
        var developer=converter.Convert("other_diagnosis",typeof(string),"Developer",culture).ToString();
        Assert.Contains("Zaznamenaný stav — příčina nezařazena",diagnosis);
        Assert.DoesNotContain("other_diagnosis",diagnosis);
        Assert.Contains("Částečná data",partial);
        Assert.DoesNotContain("collectors_partial",partial);
        Assert.DoesNotContain("future_diagnostic",unknown);
        Assert.Contains("other_diagnosis",developer);
    }

    [Fact]
    public Task Process_identity_fields_are_only_presented_for_process_actions() => WithWindow((window, view) =>
    {
        var fields=(StackPanel)window.FindName("ProcessIdentityPanel");
        var operation=(ComboBox)window.FindName("OperationChoice");
        Assert.Equal(Visibility.Collapsed,fields.Visibility);
        operation.SelectedIndex=3;
        Assert.Equal(Visibility.Visible,fields.Visibility);
        operation.SelectedIndex=0;
        Assert.Equal(Visibility.Collapsed,fields.Visibility);
    });

    [Fact]
    public Task Theme_switch_keeps_data_selection_and_approval_state() => WithWindow((window, view) =>
    {
        var process = (DataGrid)window.FindName("ProcessGrid");
        process.SelectedIndex = 0;
        var cpu = ((TextBlock)window.FindName("CpuText")).Text;
        var operationEnabled = ((Button)window.FindName("OperationButton")).IsEnabled;
        var theme = (Button)window.FindName("ThemeButton");
        theme.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("Světlý motiv", theme.Content);
        Assert.Equal(cpu, ((TextBlock)window.FindName("CpuText")).Text);
        Assert.Equal("42", ((TextBox)window.FindName("PidInput")).Text);
        Assert.Equal(operationEnabled, ((Button)window.FindName("OperationButton")).IsEnabled);
        window.Localization.SelectLanguage("de");
        Assert.Equal("Heller Modus", theme.Content);
        theme.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("Dunkler Modus", theme.Content);
        Assert.Equal(cpu, ((TextBlock)window.FindName("CpuText")).Text);
    });

    [Fact]
    public Task Primary_safe_step_navigates_to_evidence_without_requesting_a_repair() => WithWindow((window, view) =>
    {
        ((Button)window.FindName("TriageActionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, ((TabControl)window.FindName("DashboardTabs")).SelectedIndex);
        var incidentSummary=((TextBlock)window.FindName("OperationIncidentSummary")).Text;
        Assert.DoesNotContain(view.Incident.Id,incidentSummary);
        Assert.DoesNotContain("Není vybraná",incidentSummary);
        Assert.False(((Button)window.FindName("OperationButton")).IsEnabled);
    });

    [Fact]
    public Task Metric_meters_clear_when_current_measurements_are_missing() => WithWindow((window, view) =>
    {
        view.Snapshot = view.Snapshot with { Cpu = new(DateTimeOffset.UtcNow, 37) };
        Refresh(window);
        var meter = (ProgressBar)window.FindName("CpuMeter");
        Assert.Equal(37, meter.Value);
        Assert.Equal(Visibility.Visible, meter.Visibility);
        view.Snapshot = view.Snapshot with { Cpu = null };
        Refresh(window);
        Assert.Equal(0, meter.Value);
        Assert.Equal(Visibility.Hidden, meter.Visibility);
        Assert.Equal("—", ((TextBlock)window.FindName("CpuText")).Text);
    });

    [Fact]
    public Task Summary_reports_missing_measurements_and_clears_previous_health_on_disconnect() => WithWindow((window, view) =>
    {
        view.Snapshot = view.Snapshot with { Degraded = true, Cpu = null,
            Health = [new("cpu-memory", "collector_partial", true, ["process_cpu_time_access_denied"])] };
        Refresh(window);
        var text = (TextBlock)window.FindName("HealthSummaryText");
        Assert.Contains("1 z 1", text.Text);
        Assert.Contains("Chybí aktuální celkové měření CPU", text.Text);
        view.Snapshot = view.Snapshot with { GeneratedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-4) };
        Refresh(window);
        Assert.Contains("Aktuální souhrn není dostupný", text.Text);
        Assert.DoesNotContain("1 z 1", text.Text);
    });

    [Fact]
    public Task Empty_health_list_is_reported_as_missing_data() => WithWindow((window, view) =>
    {
        Assert.Contains("Stav komponent zatím nebyl předán", ((TextBlock)window.FindName("HealthSummaryText")).Text);
        view.Snapshot = view.Snapshot with { Degraded = true };
        Refresh(window);
        Assert.Contains("bez podrobných důvodů", ((TextBlock)window.FindName("HealthSummaryText")).Text);
    });

    [Fact]
    public Task Fresh_overview_does_not_hide_stale_or_future_metric_timestamps() => WithWindow((window, view) =>
    {
        view.Snapshot = view.Snapshot with { Cpu = new(DateTimeOffset.UtcNow.AddMinutes(-4), 12),
            Memory = new(DateTimeOffset.UtcNow.AddMinutes(2), 30) };
        Refresh(window);
        var text = ((TextBlock)window.FindName("HealthSummaryText")).Text;
        Assert.Contains("Chybí aktuální celkové měření CPU", text);
        Assert.Contains("Chybí aktuální celkové měření paměti", text);
    });

    [Fact]
    public Task Health_table_explains_partial_data_without_exposing_raw_codes() => WithWindow((window, view) =>
    {
        view.Snapshot = view.Snapshot with
        {
            Degraded = true,
            Health = [new("cpu-memory", "collector_partial", true,
                ["process_cpu_time_access_denied", "future_collector_reason"])]
        };
        Refresh(window);
        ((TabControl)window.FindName("DashboardTabs")).SelectedIndex = 3;
        var grid = (DataGrid)window.FindName("HealthGrid");
        grid.UpdateLayout();
        var row = grid.Items[0];
        var explanation = Assert.IsType<TextBlock>(grid.Columns[2].GetCellContent(row));
        Assert.Contains("Čas CPU některých procesů", explanation.Text);
        Assert.Contains("další omezení sběru dat", explanation.Text);
        Assert.DoesNotContain("future_collector_reason", explanation.Text);
        Assert.Equal(explanation.Text, explanation.ToolTip);
        var code=Assert.IsType<TextBlock>(grid.Columns[1].GetCellContent(row)).Text;
        Assert.Contains("Částečná data",code);
        Assert.DoesNotContain("collector_partial",code);
        Assert.True(Assert.IsType<ViewHealth>(row).Degraded);
    });

    [Fact]
    public Task Language_switch_during_an_inflight_refresh_preserves_selection_and_operation_identity()=>WithWindow((window,view)=>
    {
        var grid=(DataGrid)window.FindName("ProcessGrid");grid.SelectedIndex=0;
        view.PendingOverview=new TaskCompletionSource<byte[]>();
        try
        {
            Refresh(window);PumpUntil(()=>view.OverviewDelayed);
            window.Localization.SelectLanguage("de");Drain();
            Assert.IsType<ViewProcess>(grid.SelectedItem);
            Assert.Equal("42",((TextBox)window.FindName("PidInput")).Text);
            Assert.Equal("100",((TextBox)window.FindName("TicksInput")).Text);
        }
        finally{view.PendingOverview.SetResult(AdminProtocol.Reply(true,"overview",view.Snapshot));Drain();}
    });

    [Fact]
    public Task Language_choice_is_available_to_keyboard_and_accessibility_clients() => WithWindow((window, _) =>
    {
        var choice = Assert.IsType<ComboBox>(window.FindName("LanguageChoice"));
        Assert.True(choice.Focusable);
        Assert.False(string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(choice)));
        Assert.Equal(3, choice.Items.Count);
    });

    [Theory]
    [InlineData(-31, -14, 4)]
    [InlineData(-29, -1, 2)]
    public Task Chart_gaps_follow_missing_quarter_hour_buckets(int firstOffset, int secondOffset, int expectedSegments) => WithWindow((window, view) =>
    {
        var interval = TimeSpan.FromMinutes(15).Ticks;
        var bucket = new DateTimeOffset(DateTimeOffset.UtcNow.UtcTicks / interval * interval, TimeSpan.Zero);
        view.History = [new(bucket.AddMinutes(firstOffset), 40), new(bucket.AddMinutes(secondOffset), 50)];
        Refresh(window);
        Assert.Equal(expectedSegments, ((Canvas)window.FindName("Chart")).Children.OfType<System.Windows.Shapes.Polyline>().Count());
    });

    [Fact]
    public Task Refresh_preserves_only_the_exact_selected_process_instance() => WithWindow((window, view) =>
    {
        var grid = (DataGrid)window.FindName("ProcessGrid");
        grid.SelectedIndex = 0;
        view.Snapshot = view.Snapshot with { Processes = [new(42, "OriginalInstance", 15, 2048) { StartTimeUtcTicks = 100 }] };
        Refresh(window);
        Assert.IsType<ViewProcess>(grid.SelectedItem);
        Assert.Equal("42", ((TextBox)window.FindName("PidInput")).Text);
        Assert.Equal("100", ((TextBox)window.FindName("TicksInput")).Text);
    });

    [Fact]
    public Task A_reused_pid_clears_the_previous_instance_and_its_operation_fields() => WithWindow((window, view) =>
    {
        var grid = (DataGrid)window.FindName("ProcessGrid");
        grid.SelectedIndex = 0;
        view.Snapshot = view.Snapshot with { Processes = [new(42, "NewInstance", 0, 1024) { StartTimeUtcTicks = 200 }] };
        Refresh(window);
        Assert.Null(grid.SelectedItem);
        Assert.Equal("", ((TextBox)window.FindName("PidInput")).Text);
        Assert.Equal("", ((TextBox)window.FindName("TicksInput")).Text);
    });

    [Fact]
    public Task Deselecting_an_incident_clears_the_visible_detail_and_operation_target() => WithWindow((window, view) =>
    {
        var grid = (DataGrid)window.FindName("IncidentsGrid");
        grid.SelectedIndex = 0;
        PumpUntil(() => !((TextBlock)window.FindName("OperationIncidentSummary")).Text.Contains("Není vybraná"));
        grid.SelectedIndex = -1;
        Assert.DoesNotContain(view.Incident.Id, ((TextBox)window.FindName("DetailText")).Text);
        Assert.Contains("Není vybraná",((TextBlock)window.FindName("OperationIncidentSummary")).Text);
    });

    [Fact]
    public async Task New_profile_starts_standard_and_gates_developer_tabs_until_explicit_enable()
    {
        await StaTest.RunAsync(() =>
        {
            MainWindow? window=null;
            try
            {
                var view=new FakeView();var inventoryReads=0;
                window=new MainWindow(new DashboardController(view.Send),TestLocalization.CzechStandard(),null,
                    _=>{inventoryReads++;return new WindowsInventory([]);},()=>true);
                window.Show();PumpUntil(()=>((TextBlock)window.FindName("CpuText")).Text.Contains("42"));
                Assert.Equal(DesktopMode.Standard,window.CurrentDesktopMode);
                var tabs=(TabControl)window.FindName("DashboardTabs");
                Assert.All(tabs.Items.Cast<TabItem>(),tab=>Assert.Equal(Visibility.Visible,tab.Visibility));
                Assert.False(((TabItem)tabs.Items[4]).IsEnabled);
                Assert.True(((TabItem)tabs.Items[5]).IsEnabled);
                Assert.Contains("Standardní režim",((Button)window.FindName("DesktopModeButton")).Content.ToString());
                Assert.Equal(new[]{"Situace","Události","Doporučení","Systém","Údržba","Nástroje"},
                    tabs.Items.Cast<TabItem>().Select(System.Windows.Automation.AutomationProperties.GetName));
                Assert.True(DesktopModePolicy.CanNavigateTo(DesktopRoute.System,DesktopMode.Standard));
                Assert.False(DesktopModePolicy.CanNavigateTo(DesktopRoute.Maintenance,DesktopMode.Standard));
                Assert.True(DesktopModePolicy.CanNavigateTo(DesktopRoute.WindowsTools,DesktopMode.Standard));
                Assert.True(DesktopModePolicy.CanNavigateTo(DesktopRoute.WindowsTools,DesktopMode.Developer));
                Assert.Equal("Prohlédnout uloženou událost",((Button)window.FindName("TriageActionButton")).Content.ToString());
                tabs.SelectedIndex=5;Drain();
                Assert.Equal(5,tabs.SelectedIndex);Assert.True(inventoryReads>0);

                ((Button)window.FindName("DesktopModeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(DesktopMode.Developer,window.CurrentDesktopMode);
                Assert.Equal(DesktopMode.Developer,window.Localization.ReadDesktopMode());
                Assert.True(((TabItem)tabs.Items[4]).IsEnabled);
                Assert.True(((TabItem)tabs.Items[5]).IsEnabled);
                Assert.Contains("Vývojářský režim zapnutý",((Button)window.FindName("DesktopModeButton")).Content.ToString());
                tabs.SelectedIndex=5;Drain();
                Assert.True(inventoryReads>0);
                Assert.Equal("Shadow",view.Snapshot.Mode); // UI preference did not change service safety mode.

                ((Button)window.FindName("DesktopModeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(DesktopMode.Standard,window.CurrentDesktopMode);
                Assert.Equal(5,tabs.SelectedIndex);
                Assert.Equal("Shadow",view.Snapshot.Mode);
            }
            finally{window?.Close();}
        });
    }

    [Fact]
    public Task An_older_detail_reply_cannot_replace_a_newer_reply_for_the_same_incident() => WithWindow((window, view) =>
    {
        view.DelayDetails = true;
        var grid = (DataGrid)window.FindName("IncidentsGrid");
        grid.SelectedIndex = 0;
        PumpUntil(() => view.Details.Count == 1);
        grid.SelectedIndex = -1;
        grid.SelectedIndex = 0;
        PumpUntil(() => view.Details.Count == 2);
        view.Details[1].SetResult(view.Detail("newer_evidence"));
        PumpUntil(() => ((TextBox)window.FindName("DetailText")).Text.Contains("newer_evidence"));
        view.Details[0].SetResult(view.Detail("older_evidence"));
        Drain();
        Assert.Contains("newer_evidence", ((TextBox)window.FindName("DetailText")).Text);
        Assert.DoesNotContain("older_evidence", ((TextBox)window.FindName("DetailText")).Text);
    });

    [Fact]
    public async Task Sta_fixture_waits_for_window_cleanup_before_reporting_completion()
    {
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCleanup = new ManualResetEventSlim();
        var fixture = WithWindow((window, _) => window.Closed += (_, _) =>
        {
            cleanupEntered.TrySetResult();
            if (!releaseCleanup.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Synthetic window cleanup was not released.");
        });
        try
        {
            await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // A bounded negative observation while the fixture teardown is
            // deliberately blocked: completion cannot precede its release.
            var first = await Task.WhenAny(fixture, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.NotSame(fixture, first);
        }
        finally
        {
            releaseCleanup.Set();
            await fixture;
        }
    }

    [Theory]
    [InlineData("cs-CZ","access_denied","DataTrustAccessDenied")]
    [InlineData("en","access_denied","DataTrustAccessDenied")]
    [InlineData("de","access_denied","DataTrustAccessDenied")]
    [InlineData("cs-CZ","incomplete_sample","DataTrustIncomplete")]
    [InlineData("en","incomplete_sample","DataTrustIncomplete")]
    [InlineData("de","incomplete_sample","DataTrustIncomplete")]
    public Task Process_rankings_retain_only_the_same_instance_and_show_coverage(
        string culture,string processListReason,string expectedReasonKey) => WithWindow((window, view) =>
    {
        window.Localization.SelectLanguage(culture);
        var now=DateTimeOffset.UtcNow;
        var original=Assert.Single(view.Snapshot.Processes);
        var state=new ViewDataState("processes",now,"partial","incomplete_sample");
        var processListState=new ViewDataState("processes",now,"partial",processListReason);
        var available=new ViewDataState("test",now,"available",null);
        view.Snapshot=view.Snapshot with
        {
            DataState=new(available,available,available,available,processListState,available,available)
        };
        view.ProcessLoad=new([original],[original],14,1,12,state,state);
        Refresh(window);
        var grid=Assert.IsType<DataGrid>(window.FindName("ProcessGrid"));
        var choice=Assert.IsType<ComboBox>(window.FindName("ProcessRankingChoice"));
        var memoryDefinition=Assert.IsType<TextBlock>(window.FindName("ProcessMemoryMetricDefinition"));
        Assert.Equal(Visibility.Visible,memoryDefinition.Visibility);
        Assert.Equal(window.Localization.Text("ProcessMemoryMetricDefinition"),memoryDefinition.Text);
        grid.SelectedIndex=0;
        Assert.Equal(0,view.ProcessLoadRequests);
        choice.SelectedIndex=1;
        Assert.Equal(Visibility.Collapsed,memoryDefinition.Visibility);
        Assert.Equal(1,view.ProcessLoadRequests);
        Assert.Equal(original.StartTimeUtcTicks,Assert.IsType<ViewProcess>(grid.SelectedItem).StartTimeUtcTicks);
        var coverage=Assert.IsType<TextBlock>(window.FindName("ProcessRankingCoverage"));
        Assert.Equal(window.Localization.Text("ProcessRankingCoverage",1,14),coverage.Text);
        var listCoverage=Assert.IsType<TextBlock>(window.FindName("ProcessListCoverageNotice"));
        Assert.Contains(window.Localization.Text("ProcessListPartialCoverage"),listCoverage.Text,StringComparison.Ordinal);
        Assert.Contains(processListState.Source,listCoverage.Text,StringComparison.Ordinal);
        Assert.Contains(window.Localization.Text(expectedReasonKey),listCoverage.Text,StringComparison.Ordinal);

        var recycled=original with { StartTimeUtcTicks=original.StartTimeUtcTicks+1 };
        view.ProcessLoad=new([recycled],[original],14,1,12,state,state);
        Refresh(window);
        Assert.Null(grid.SelectedItem);
        Assert.Equal("",Assert.IsType<TextBox>(window.FindName("PidInput")).Text);
        Assert.Equal("",Assert.IsType<TextBox>(window.FindName("TicksInput")).Text);
    });

    [Theory]
    [InlineData("unavailable","access_denied","DataTrustAccessDenied")]
    [InlineData("unknown",null,"DataTrustUnknown")]
    public Task Process_rankings_hide_values_when_coverage_is_unavailable_or_unknown(
        string status,string? reason,string expectedTrustTextKey) => WithWindow((window,view) =>
    {
        var now=DateTimeOffset.UtcNow;
        var process=Assert.Single(view.Snapshot.Processes);
        var state=new ViewDataState("processes",now,status,reason);
        var available=new ViewDataState("test",now,"available",null);
        view.Snapshot=view.Snapshot with
        {
            DataState=new(available,available,available,available,state,available,available)
        };
        view.ProcessLoad=new([process],[process],1,0,0,state,state);

        Refresh(window);

        var grid=Assert.IsType<DataGrid>(window.FindName("ProcessGrid"));
        Assert.Empty(grid.Items.Cast<object>());
        var coverage=Assert.IsType<TextBlock>(window.FindName("ProcessRankingCoverage"));
        Assert.Equal(Visibility.Collapsed,coverage.Visibility);
        var statusText=Assert.IsType<TextBlock>(window.FindName("ProcessesEmptyText"));
        Assert.Contains(window.Localization.Text(expectedTrustTextKey),statusText.Text,StringComparison.Ordinal);
        Assert.DoesNotContain("0 of 0",coverage.Text,StringComparison.Ordinal);
    });

    private static Task WithWindow(Action<MainWindow, FakeView> check,
        Func<WindowsArea, WindowsInventory>? readWindowsInventory = null,
        Action<string>? launchExternalUri = null,
        Func<DateTimeOffset>? utcNow = null) => StaTest.RunAsync(() =>
    {
        MainWindow? window = null;
        try
        {
            var view = new FakeView();
            window = new MainWindow(new DashboardController(view.Send), TestLocalization.Czech(), null,
                readWindowsInventory ?? WindowsAdministration.Read, launchExternalUri: launchExternalUri, utcNow: utcNow);
            window.Show();
            PumpUntil(() => ((TextBlock)window.FindName("CpuText")).Text.Contains("42"));
            check(window, view);
        }
        finally { window?.Close(); }
    });

    private static string ResourcePrefix(MainWindow window, string key)
    {
        const string marker = "\u0001";
        var template = window.Localization.Text(key, marker);
        var markerAt = template.IndexOf(marker, StringComparison.Ordinal);
        return markerAt < 0 ? template : template[..markerAt];
    }

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in VisualDescendants(child)) yield return descendant;
        }
    }

    [Theory]
    [InlineData("cs-CZ",true,true)]
    [InlineData("cs-CZ",true,false)]
    [InlineData("cs-CZ",false,true)]
    [InlineData("cs-CZ",false,false)]
    [InlineData("en",true,true)]
    [InlineData("en",true,false)]
    [InlineData("en",false,true)]
    [InlineData("en",false,false)]
    [InlineData("de",true,true)]
    [InlineData("de",true,false)]
    [InlineData("de",false,true)]
    [InlineData("de",false,false)]
    public Task Chart_accessible_series_match_the_rendered_legend_in_both_themes(string language,bool hasCpu,bool hasRam) => WithWindow((window, view) =>
    {
        var at=DateTimeOffset.UtcNow.AddMinutes(-5);
        view.History=hasCpu ? [new(at,40)] : [];
        view.MemoryHistory=hasRam ? [new(at.AddMinutes(-1),60),new(at,65)] : [];
        window.Localization.SelectLanguage(language);
        Refresh(window);
        var chart=(Canvas)window.FindName("Chart");
        var theme=(Button)window.FindName("ThemeButton");
        var originalBrush=((TextBlock)window.FindName("CpuHistoryLegend")).Foreground;
        var summary=(GroupBox)window.FindName("ChartSummary");
        foreach(var dark in new[]{false,true})
        {
            if(dark)theme.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            var cpu=(TextBlock)window.FindName("CpuHistoryLegend");
            var ram=(TextBlock)window.FindName("RamHistoryLegend");
            var cpuLabel=((System.Windows.Documents.Run)cpu.Inlines.LastInline).Text;
            var ramLabel=((System.Windows.Documents.Run)ram.Inlines.LastInline).Text;
            var series=chart.Children.OfType<System.Windows.Shapes.Polyline>().ToArray();
            Assert.Equal((hasCpu?1:0)+(hasRam?1:0),series.Length);
            var descriptions=new List<string>();
            var height=Math.Max(1,chart.ActualHeight-2);
            var text=window.Localization;
            if(hasCpu)
            {
                var cpuLine=Assert.Single(series,line=>System.Windows.Automation.AutomationProperties.GetName(line)==cpuLabel);
                Assert.Same(cpu.Foreground,cpuLine.Stroke);
                Assert.Equal(1+height*0.60,Assert.Single(cpuLine.Points).Y,5);
                descriptions.Add(text.Text("HistorySeriesSavedPoints",cpuLabel,cpuLine.Points.Count));
            }
            if(hasRam)
            {
                var ramLine=Assert.Single(series,line=>System.Windows.Automation.AutomationProperties.GetName(line)==ramLabel);
                Assert.Same(ram.Foreground,ramLine.Stroke);
                Assert.Equal(2,ramLine.Points.Count);
                Assert.Equal(1+height*0.40,ramLine.Points[0].Y,5);
                Assert.Equal(1+height*0.35,ramLine.Points[1].Y,5);
                descriptions.Add(text.Text("HistorySeriesSavedPoints",ramLabel,ramLine.Points.Count));
            }
            if(dark)Assert.NotSame(originalBrush,cpu.Foreground);
            var root=new System.Windows.Automation.Peers.WindowAutomationPeer(window);
            var peer=FindPublishedPeer(root,summary);
            Assert.NotNull(peer);
            Assert.True(peer.IsControlElement());
            Assert.Equal(descriptions.Count==0 ? text.Text("CPUAndRAMHistoryIsUnavailable")
                : text.Text("CPUAndRAMHistoryOver24Hours")+" "+string.Join(" ",descriptions),peer.GetName());
        }
    });

    [Fact]
    public Task Device_health_is_opt_in_and_the_read_control_is_keyboard_accessible() => WithWindow((window, view) =>
    {
        Assert.Equal(0, view.DeviceHealthRequests);
        ((TabControl)window.FindName("DashboardTabs")).SelectedIndex = 3;
        window.UpdateLayout();
        var button = Assert.IsType<Button>(window.FindName("DeviceHealthRead"));
        var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
        Assert.True(peer.IsKeyboardFocusable());
        Assert.Equal(window.Localization.Text("DeviceHealthRead"), peer.GetName());
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, view.DeviceHealthRequests);
        var summary = Assert.IsType<TextBlock>(window.FindName("DeviceHealthSummary"));
        PumpUntil(() => summary.Text.Contains(window.Localization.Text("DeviceHealthPnPProblem")));
        Assert.Single(Assert.IsType<ItemsControl>(window.FindName("DeviceHealthFindings")).Items);
    });

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Device_health_shows_friendly_names_and_only_exposes_duplicate_references_for_distinction(string language) => WithWindow((window, view) =>
    {
        window.Localization.SelectLanguage(language);
        var at = DateTimeOffset.UtcNow;
        view.DeviceHealthReply = new("unhealthy", new("Windows PnP", at, "available", null), 2, 2,
        [
            new(null, 10, "unhealthy", "unhealthy", "USB keyboard", "pnp-0123456789abcdef0123456789abcdef", "identified"),
            new(null, 10, "unhealthy", "unhealthy", "USB keyboard", "pnp-fedcba9876543210fedcba9876543210", "identified")
        ]);

        ((TabControl)window.FindName("DashboardTabs")).SelectedIndex = 3;
        var button = (Button)window.FindName("DeviceHealthRead");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var items = (ItemsControl)window.FindName("DeviceHealthFindings");
        PumpUntil(() => items.Items.Count == 2);

        var rows = items.Items.Cast<object>().ToArray();
        var summaries = rows.Select(row => row.GetType().GetProperty("Summary")?.GetValue(row) as string).ToArray();
        Assert.All(summaries, summary => Assert.Contains("USB keyboard", Assert.IsType<string>(summary), StringComparison.OrdinalIgnoreCase));
        var duplicateReferences = rows.Select(row => row.GetType().GetProperty("DuplicateReferenceLabel")?.GetValue(row) as string).ToArray();
        Assert.All(duplicateReferences, reference => Assert.Contains("pnp-", Assert.IsType<string>(reference), StringComparison.Ordinal));
        Assert.NotEqual(duplicateReferences[0], duplicateReferences[1]);

        items.UpdateLayout();
        var expanders = items.ItemContainerGenerator.Items.Cast<object>()
            .Select((_, index) => items.ItemContainerGenerator.ContainerFromIndex(index))
            .OfType<DependencyObject>()
            .SelectMany(VisualDescendants)
            .OfType<Expander>()
            .ToArray();
        Assert.Equal(2, expanders.Length);
        Assert.All(expanders, expander => Assert.False(expander.IsExpanded));
        Assert.All(expanders, expander => Assert.Equal(window.Localization.Text("DeviceHealthTechnicalDetails"),
            System.Windows.Automation.AutomationProperties.GetName(expander)));
    });

    [Fact]
    public Task Hardware_inventory_is_read_only_bounded_and_accessible_from_system() => WithWindow((window, view) =>
    {
        var tabs = Assert.IsType<TabControl>(window.FindName("DashboardTabs"));
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.System));
        window.UpdateLayout();

        var systemView = Assert.IsType<HardwareInventoryView>(window.FindName("SystemHardwareInventoryView"));
        var orbitView = Assert.IsType<HardwareInventoryView>(Assert.IsType<SituationSubsystemView>(window.FindName("SubsystemView")).FindName("OrbitHardwareInventoryView"));
        var button = systemView.ReadButtonElement;
        var output = systemView.CurrentTextElement;
        var historyExpander = systemView.HistoryExpanderElement;
        var historyOutput = systemView.HistoryTextElement;
        var orbitOutput = orbitView.CurrentTextElement;
        Assert.True(button.IsVisible);
        Assert.Empty(view.HardwareInventoryRequests);
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Situation));
        var subsystemView = Assert.IsType<SituationSubsystemView>(window.FindName("SubsystemView"));
        subsystemView.SelectOrbitArea(6);
        var hardwareAction = (Button)subsystemView.FindName("HardwareManagementAction");
        hardwareAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(() => view.HardwareInventoryRequests.Count == 7);
        Assert.Equal(new[] { "cpu", "topology", "board", "bios", "firmware", "memory", "gpu" }, view.HardwareInventoryRequests);
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Situation));
        ((Button)window.FindName("ShellNavSystemButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Drain();
        Assert.Equal(7, view.HardwareInventoryRequests.Count);
        // Subsequent checks exercise explicit refresh independently of the single entry-cache batch.
        view.HardwareInventoryRequests.Clear();
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.System));
        window.UpdateLayout();
        var now = DateTimeOffset.UtcNow;
        const string rawGpuId = @"PCI\VEN_FF00\PRIVATE_GPU_INSTANCE";
        var slotHash = new string('a', 64);
        HardwareInventoryCategory? Reply(string category)
        {
            var state = new InventoryEvidence(HardwareInventorySources.ForCategory(category)!, now, "available", null);
            InventoryItem Item(params InventoryField[] fields) => new(null, state, state, fields);
            return category switch
            {
                "cpu" => new(category, state, [Item(new InventoryField("name", "Fixture CPU", null, state))], []),
                "topology" => new(category, state, [Item(new InventoryField("active_core_count", null, 4, state))], []),
                "board" => new(category, state with { Status = "unknown", AtUtc = null, Reason = "waiting_for_sample" }, [], []),
                "bios" => new(category, state with { Status = "unavailable", Reason = "access_denied" },
                    [Item(new InventoryField("manufacturer", "Invalid current BIOS", null, state))],
                    [Item(new InventoryField("manufacturer", "Earlier BIOS", null, state with { AtUtc = now.AddHours(-3) }))])
                    { PriorOmitted = 1 },
                "firmware" => new(category, state, [Item(new InventoryField("boot_firmware_type", "uefi", null, state))], []),
                "memory" => new(category, state with { Status = "partial", Reason = "incomplete_sample" },
                    [Item(new("capacity_bytes", null, 8L << 30, state),
                          new("configured_clock_mhz_reported", null, null,
                              state with { Status = "unknown", Reason = "missing_or_placeholder" }))], []),
                "gpu" => new(category, state,
                [
                    new InventoryItem(slotHash, state, state with { Status = "unknown" },
                    [
                        new("name", "Fixture GPU PCI", null, state),
                        new("pnp_enumeration", "pci_enumerated", null, state),
                        new("pnp_instance_id", rawGpuId, null, state)
                    ]),
                    Item(new("name", "Fixture GPU software", null, state),
                         new("pnp_enumeration", "software_enumerated", null, state))
                ], []),
                _ => throw new ArgumentOutOfRangeException(nameof(category))
            };
        }
        view.HardwareInventoryReply = Reply;
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Situation));
        subsystemView.SelectOrbitArea(6);
        window.UpdateLayout();
        var orbitReadButton = orbitView.ReadButtonElement;
        var pendingInventory = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        view.PendingHardwareInventory = pendingInventory;
        Assert.True(orbitReadButton.Focus());
        orbitReadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(new[] { "cpu" }, view.HardwareInventoryRequests);
        Assert.True(orbitReadButton.IsEnabled);
        Assert.True(orbitReadButton.IsKeyboardFocused);
        orbitReadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(new[] { "cpu" }, view.HardwareInventoryRequests);
        Assert.True(orbitReadButton.IsKeyboardFocused);
        pendingInventory.SetResult(AdminProtocol.Reply(true, "hardware-inventory", Reply("cpu")!));
        PumpUntil(() => view.HardwareInventoryRequests.Count == 7);
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.System));
        window.UpdateLayout();
        PumpUntil(() => output.Text.Contains("Fixture GPU software", StringComparison.Ordinal));
        Assert.Equal(new[] { "cpu", "topology", "board", "bios", "firmware", "memory", "gpu" }, view.HardwareInventoryRequests);
        Assert.Equal(output.Text, orbitOutput.Text);
        Assert.False(output.Text.Contains("Earlier BIOS", StringComparison.Ordinal));
        Assert.True(historyExpander.IsVisible);
        Assert.False(historyExpander.IsExpanded);
        Assert.True(historyExpander.Focusable);
        Assert.True(historyExpander.IsTabStop);
        Assert.Contains("Earlier BIOS", historyOutput.Text);
        Assert.Contains("Win32_BIOS", historyOutput.Text);
        Assert.Contains(now.AddHours(-3).ToLocalTime().ToString("d", window.Localization.Culture), historyOutput.Text);
        Assert.Contains(window.Localization.Text("HardwareInventoryPriorOmitted", 1), historyOutput.Text);
        Assert.Equal(window.Localization.Text("HardwareInventoryHistoryHeader", 2), historyExpander.Header);
        Assert.Contains("Fixture GPU PCI", output.Text);
        Assert.Contains("Win32_VideoController", output.Text);
        Assert.DoesNotContain(rawGpuId, output.Text);
        Assert.DoesNotContain(slotHash, output.Text);
        Assert.DoesNotContain("Invalid current BIOS", output.Text);
        Assert.Contains("UEFI", output.Text);
        Assert.Contains("Win32_PhysicalMemory", output.Text);
        var original = output.Foreground;
        foreach (var dark in new[] { false, true })
        {
            if (dark) ((Button)window.FindName("ThemeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            foreach (var language in new[] { "cs-CZ", "en", "de" })
            {
                window.Localization.SelectLanguage(language);
                window.UpdateLayout();
                var root = new System.Windows.Automation.Peers.WindowAutomationPeer(window);
                var buttonPeer = FindPublishedPeer(root, button);
                Assert.NotNull(buttonPeer);
                Assert.True(buttonPeer.IsKeyboardFocusable());
                Assert.Equal(window.Localization.Text("HardwareInventoryRead"), buttonPeer.GetName());
                var outputPeer = FindPublishedPeer(root, output);
                Assert.NotNull(outputPeer);
                Assert.Equal(window.Localization.Text("HardwareInventoryCurrentSnapshot"), outputPeer.GetName());
                var provider = Assert.IsAssignableFrom<System.Windows.Automation.Provider.IValueProvider>(
                    outputPeer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Value));
                Assert.True(provider.IsReadOnly);
                Assert.Contains(window.Localization.Text("DataTrustPartial"), provider.Value);
                Assert.Contains(window.Localization.Text("DataTrustUnknown"), provider.Value);
                Assert.Contains(window.Localization.Text("DataTrustUnavailable"), provider.Value);
                Assert.Contains(window.Localization.Text("DataTrustAccessDenied"), provider.Value);
                Assert.Contains(window.Localization.Text("HardwareInventoryGiB", 8), provider.Value);
                Assert.Contains(window.Localization.Text("HardwareInventoryGpuPhysicalUnknown"), provider.Value);
                Assert.Contains(window.Localization.Text("HardwareInventoryGpuPci"), provider.Value);
                Assert.Contains(window.Localization.Text("HardwareInventoryGpuSoftware"), provider.Value);
                Assert.DoesNotContain("Earlier BIOS", provider.Value);
                Assert.Equal(window.Localization.Text("HardwareInventoryHistoryHeader", 2), historyExpander.Header);
                Assert.Equal(window.Localization.Text("HardwareInventoryHistoryHeader", 2),
                    System.Windows.Automation.AutomationProperties.GetName(historyExpander));
                var historyPeer = FindPublishedPeer(root, historyExpander);
                Assert.NotNull(historyPeer);
                Assert.True(historyPeer.IsKeyboardFocusable());
                historyExpander.IsExpanded = true;
                window.UpdateLayout();
                var historyOutputPeer = FindPublishedPeer(root, historyOutput);
                Assert.NotNull(historyOutputPeer);
                Assert.Equal(window.Localization.Text("HardwareInventoryHistoryDetails"), historyOutputPeer.GetName());
                var historyProvider = Assert.IsAssignableFrom<System.Windows.Automation.Provider.IValueProvider>(
                    historyOutputPeer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Value));
                Assert.True(historyProvider.IsReadOnly);
                Assert.Contains("Earlier BIOS", historyProvider.Value);
                Assert.Contains("Win32_BIOS", historyProvider.Value);
                Assert.Contains(window.Localization.Text("HardwareInventoryPriorOmitted", 1), historyProvider.Value);
                historyExpander.IsExpanded = false;
                window.UpdateLayout();
            }
            if (dark) Assert.NotSame(original, output.Foreground);
        }

        window.Localization.SelectLanguage("cs-CZ");
        var staleAt = now.AddHours(-3);
        var staleEvidence = new InventoryEvidence(HardwareInventorySources.ForCategory("cpu")!, staleAt, "available", null);
        var staleCpu = new HardwareInventoryCategory("cpu", staleEvidence,
            [new InventoryItem(null, staleEvidence, staleEvidence,
                [new InventoryField("name", "Fixture CPU", null, staleEvidence)])], []);
        view.HardwareInventoryReply = category => category == "cpu" ? staleCpu : Reply(category);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(() => output.Text.Contains(window.Localization.Text("DataTrustStale"), StringComparison.Ordinal)
            && window.Localization.Text("HardwareInventoryHistoryHeader", 3).Equals(historyExpander.Header));
        Assert.DoesNotContain("Fixture CPU", output.Text);
        Assert.Contains("Fixture CPU", historyOutput.Text);
        Assert.Contains("Win32_Processor", historyOutput.Text);
        Assert.Contains(staleAt.ToLocalTime().ToString("d", window.Localization.Culture), historyOutput.Text);
        Assert.False(historyExpander.IsExpanded);

        view.HardwareInventoryReply = category => category == "gpu" ? null : Reply(category);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var unavailableGpu = window.Localization.Text("HardwareInventoryGpu")
            + Environment.NewLine + window.Localization.Text("DataTrustUnavailable");
        PumpUntil(() => output.Text.Contains(unavailableGpu, StringComparison.Ordinal));
        Assert.Contains("Fixture CPU", output.Text);
        Assert.DoesNotContain("Fixture GPU PCI", output.Text);
        Assert.Contains("Earlier BIOS", historyOutput.Text);

        view.HardwareInventoryReply = _ => null;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(() => view.HardwareInventoryRequests.Count == 28 && !output.Text.Contains("Fixture CPU"));
        Assert.DoesNotContain("Earlier BIOS", output.Text);
        Assert.DoesNotContain("Earlier BIOS", historyOutput.Text);
        Assert.Equal(Visibility.Collapsed, historyExpander.Visibility);
        Assert.Contains(window.Localization.Text("DataTrustUnavailable"), output.Text);
    });

    [Fact]
    public Task Read_only_inventory_links_publish_localized_names_and_open_the_intended_view() => WithWindow((window, _) =>
    {
        var tabs = Assert.IsType<TabControl>(window.FindName("DashboardTabs"));
        var maintenance = Assert.IsType<TabItem>(window.FindName("MaintenanceTab"));
        var windowsTools = Assert.IsType<TabItem>(window.FindName("WindowsAdministrationTab"));
        var area = Assert.IsType<ComboBox>(window.FindName("WindowsInventoryArea"));
        var applications = Assert.IsType<Button>(window.FindName("ApplicationsInventoryButton"));
        var startup = Assert.IsType<Button>(window.FindName("StartupInventoryButton"));
        tabs.SelectedItem = maintenance;

        foreach (var (language, appsLabel, startupLabel) in new[]
        {
            ("cs-CZ", "Nainstalované aplikace (pouze pro čtení)", "Položky po spuštění (pouze pro čtení)"),
            ("en", "Installed apps (read-only)", "Startup items (read-only)"),
            ("de", "Installierte Apps (schreibgeschützt)", "Autostarteinträge (schreibgeschützt)")
        })
        {
            window.Localization.SelectLanguage(language);
            window.UpdateLayout();
            CheckName(applications, appsLabel);
            CheckName(startup, startupLabel);
        }

        Open(applications, "Applications");
        Open(startup, "Startup");

        static void CheckName(Button button, string label)
        {
            var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
            Assert.Equal(label, Assert.IsType<string>(button.Content));
            Assert.Equal(label, peer.GetName());
            Assert.True(button.IsTabStop);
            Assert.True(peer.IsKeyboardFocusable());
        }

        void Open(Button button, string destination)
        {
            tabs.SelectedItem = maintenance;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Same(windowsTools, tabs.SelectedItem);
            Assert.Equal(destination, Assert.IsType<ComboBoxItem>(area.SelectedItem).Tag);
        }
    }, static _ => new WindowsInventory([]));

    [Theory]
    [InlineData("cs-CZ", "Spravovat aplikace po spuštění ve Windows")]
    [InlineData("en", "Manage startup apps in Windows")]
    [InlineData("de", "Autostart-Apps in Windows verwalten")]
    public Task Startup_settings_handoff_is_explicit_localized_and_reports_launch_outcome(string language, string expectedLabel)
    {
        var launched = new List<string>();
        var failLaunch = false;
        return WithWindow((window, _) =>
        {
            window.Localization.SelectLanguage(language);
            var tabs = Assert.IsType<TabControl>(window.FindName("DashboardTabs"));
            var area = Assert.IsType<ComboBox>(window.FindName("WindowsInventoryArea"));
            var startupTab = Assert.IsType<TabItem>(window.FindName("WindowsAdministrationTab"));
            var startupButton = Assert.IsType<Button>(window.FindName("StartupSettingsButton"));
            var help = Assert.IsType<TextBlock>(window.FindName("StartupSettingsHelp"));
            var refresh = Assert.IsType<Button>(window.FindName("WindowsInventoryRefreshButton"));
            tabs.SelectedItem = startupTab;
            area.SelectedItem = area.Items.Cast<ComboBoxItem>().Single(item => Equals(item.Tag, "Startup"));
            PumpUntil(() => startupButton.Visibility == Visibility.Visible && help.Visibility == Visibility.Visible);
            Assert.Equal(expectedLabel, startupButton.Content);
            Assert.Equal(expectedLabel, System.Windows.Automation.AutomationProperties.GetName(startupButton));
            Assert.Equal(window.Localization.Text("WinStartupSettingsHelp"),
                System.Windows.Automation.AutomationProperties.GetHelpText(startupButton));
            Assert.True(startupButton.IsTabStop);
            Assert.Contains(window.Localization.Text("WinStartupSettingsHelp"), help.Text, StringComparison.Ordinal);
            Assert.Empty(launched);

            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => refresh.IsEnabled && ((DataGrid)window.FindName("WindowsInventoryGrid")).Items.Count == 1);
            ((DataGrid)window.FindName("WindowsInventoryGrid")).SelectedIndex = 0;
            Assert.Empty(launched);

            startupButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { "ms-settings:startupapps" }, launched);
            Assert.Contains(window.Localization.Text("WinStartupSettingsLaunchRequested"),
                Assert.IsType<TextBlock>(window.FindName("WindowsToolStatus")).Text, StringComparison.Ordinal);

            failLaunch = true;
            startupButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(2, launched.Count);
            Assert.Contains(window.Localization.Text("WinStartupSettingsLaunchFailed"),
                Assert.IsType<TextBlock>(window.FindName("WindowsToolStatus")).Text, StringComparison.Ordinal);

            area.SelectedItem = area.Items.Cast<ComboBoxItem>().Single(item => Equals(item.Tag, "Applications"));
            PumpUntil(() => startupButton.Visibility == Visibility.Collapsed && help.Visibility == Visibility.Collapsed);
            Assert.Equal(2, launched.Count);
        }, static _ => new WindowsInventory([new("Example startup item", "Synthetic test row", "Available", "")]), uri =>
        {
            launched.Add(uri);
            if (failLaunch) throw new InvalidOperationException("synthetic launch failure");
        });
    }

    [Fact]
    public Task Network_detail_is_opt_in_and_keeps_the_newest_reply() => WithWindow((window, view) =>
    {
        ((TabControl)window.FindName("DashboardTabs")).SelectedItem = window.FindName("WindowsAdministrationTab");
        window.UpdateLayout();
        Assert.Equal(0, view.NetworkProbeRequests);
        var button = Assert.IsType<Button>(window.FindName("NetworkDiagnosticsButton"));
        var output = Assert.IsType<TextBlock>(window.FindName("NetworkDiagnosticsText"));
        Assert.Empty(view.NetworkRequests);
        var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
        Assert.True(peer.IsKeyboardFocusable());
        Assert.Equal(window.Localization.Text("NetDetailRead"), peer.GetName());
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(2, view.NetworkRequests.Count);
        Assert.Equal(0, view.NetworkProbeRequests);
        var now = DateTimeOffset.UtcNow;
        void Reply(int index, double latency) => view.NetworkRequests[index].SetResult(AdminProtocol.Reply(true,
            "network-diagnostics", new ViewNetworkDiagnostics(
                new("network", now, "available", null), [new("Up", 2, 3)], false,
                [new("Gateway", new("ICMP", now, "available", null), latency, 0),
                 new("InternetIp", new("ICMP", now, "unavailable", "probe_disabled"), null, null),
                 new("DnsResolution", new("DNS", now, "available", null), 17, null)])));
        Reply(1, 23);
        PumpUntil(() => output.Text.Contains(window.Localization.Text("NetDetailRtt", 23)));
        Reply(0, 99);
        Drain();
        Assert.DoesNotContain(window.Localization.Text("NetDetailRtt", 99), output.Text);
        Assert.Contains(window.Localization.Text("NetDetailElapsed", 17), output.Text);
        Assert.Contains(window.Localization.Text("NetDetailDisabled"), output.Text);
        var completionPrefix = window.Localization.Text("NetDetailQueryCompleted", "|").Split('|')[0];
        Assert.Contains(completionPrefix, output.Text);
        Assert.Contains(window.Localization.Text("NetDetailSampleTime", string.Format(window.Localization.Culture, "{0:G} {0:zzz}", now.ToLocalTime()),
            window.Localization.Text("NetDetailSampleAge", "0")), output.Text);
    });

    [Fact]
    public Task Network_detail_marks_old_cached_samples_stale_and_hides_their_measurements() => WithWindow((window, view) =>
    {
        ((TabControl)window.FindName("DashboardTabs")).SelectedItem = window.FindName("WindowsAdministrationTab");
        var button = Assert.IsType<Button>(window.FindName("NetworkDiagnosticsButton"));
        var output = Assert.IsType<TextBlock>(window.FindName("NetworkDiagnosticsText"));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var sampled = DateTimeOffset.UtcNow.AddMinutes(-20);
        view.NetworkRequests[0].SetResult(AdminProtocol.Reply(true, "network-diagnostics", new ViewNetworkDiagnostics(
            new("network", sampled, "available", null), [new("Up", 2, 3)], false,
            [new("Gateway", new("ICMP", sampled, "available", null), 42, 0),
             new("InternetIp", new("ICMP", sampled, "available", null), 41, 0),
             new("DnsResolution", new("DNS", sampled, "available", null), 12, null)])));
        PumpUntil(() => output.Text.Contains(window.Localization.Text("DataTrustStale"), StringComparison.Ordinal));
        Assert.Contains(window.Localization.Text("NetDetailSampleAge", "20"), output.Text);
        Assert.DoesNotContain(window.Localization.Text("NetDetailRtt", 42), output.Text);
        Assert.DoesNotContain(window.Localization.Text("NetDetailRtt", 41), output.Text);
        Assert.DoesNotContain(window.Localization.Text("NetDetailElapsed", 12), output.Text);
    });

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Saved_investigation_persists_partial_outcome_and_separates_query_from_event_times(string culture) => WithWindow((window, view) =>
    {
        window.Localization.SelectLanguage(culture);
        var tabs = Assert.IsType<TabControl>(window.FindName("DashboardTabs"));
        tabs.SelectedItem = window.FindName("WindowsAdministrationTab");
        var button = Assert.IsType<Button>(window.FindName("InvestigateButton"));
        var status = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationStatus"));
        var details = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationDetails"));
        var expander = Assert.IsType<Expander>(window.FindName("WindowsInvestigationDetailsExpander"));
        Assert.True(expander.IsTabStop);
        Assert.Equal(window.Localization.Text("InvestigationDetails"), System.Windows.Automation.AutomationProperties.GetName(expander));
        var now = DateTimeOffset.UtcNow;
        var queryAt = now.AddSeconds(-1);
        var eventSampleAt = now.AddMinutes(-2);
        var eventAt = now.AddHours(-2);

        Assert.Empty(view.InvestigationRequests);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Single(view.InvestigationRequests);
        PumpUntil(() => status.Text == window.Localization.Text("InvestigationLoading"));
        view.InvestigationRequests[0].SetResult(AdminProtocol.Reply(true, "investigate", new ViewInvestigation(
            queryAt, [new ViewEvent(41, 4202, eventAt, null, null)], [], "stored_metadata_only")
        {
            EventData = new("Windows Event Log", eventSampleAt, "partial", "incomplete_sample"),
            SystemData = new("System", now, "available", null)
        }));
        PumpUntil(() => status.Text.Contains(window.Localization.Text("InvestigationRecordsFoundPartial", 1,
            string.Format(window.Localization.Culture, "{0:G} {0:zzz}", queryAt.ToLocalTime()), ""), StringComparison.Ordinal));
        Assert.Equal(System.Windows.Automation.AutomationLiveSetting.Polite,
            System.Windows.Automation.AutomationProperties.GetLiveSetting(status));
        var statusPeer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(status);
        Assert.NotNull(statusPeer);
        Assert.Equal(status.Text, statusPeer!.GetName());
        Assert.Contains(window.Localization.Text("InvestigationQueryTime", string.Format(window.Localization.Culture, "{0:G} {0:zzz}", queryAt.ToLocalTime())), details.Text);
        Assert.Contains(window.Localization.Text("InvestigationEventSampleTime", string.Format(window.Localization.Culture, "{0:G} {0:zzz}", eventSampleAt.ToLocalTime()),
            window.Localization.Text("NetDetailSampleAge", "2")), details.Text);
        Assert.Contains(window.Localization.Text("InvestigationSavedEvent", 41, "4202",
            string.Format(window.Localization.Culture, "{0:G} {0:zzz}", eventAt.ToLocalTime()), window.Localization.Text("DataTrustUnknown")), details.Text);
        Assert.True(expander.Visibility == Visibility.Visible);
        Assert.False(expander.IsExpanded);
        Assert.DoesNotContain("stored_metadata_only", status.Text + details.Text);
        Assert.DoesNotContain("driver", status.Text, StringComparison.OrdinalIgnoreCase);
    }, static _ => new WindowsInventory([]));

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Saved_investigation_empty_result_does_not_claim_no_event_when_coverage_is_stale(string culture) => WithWindow((window, view) =>
    {
        window.Localization.SelectLanguage(culture);
        ((TabControl)window.FindName("DashboardTabs")).SelectedItem = window.FindName("WindowsAdministrationTab");
        var button = Assert.IsType<Button>(window.FindName("InvestigateButton"));
        var status = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationStatus"));
        var queryAt = DateTimeOffset.UtcNow;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        view.InvestigationRequests[0].SetResult(AdminProtocol.Reply(true, "investigate", new ViewInvestigation(
            queryAt, [], [], "stored_metadata_only")
        {
            EventData = new("Windows Event Log", DateTimeOffset.UtcNow.AddMinutes(-20), "available", null)
        }));
        PumpUntil(() => status.Text.StartsWith(ResourcePrefix(window, "InvestigationNoMatchesStale"), StringComparison.Ordinal));
        var queryTime = string.Format(window.Localization.Culture, "{0:G} {0:zzz}", queryAt.ToLocalTime());
        Assert.Contains(queryTime, status.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(ResourcePrefix(window, "InvestigationNoMatchesComplete"), status.Text, StringComparison.Ordinal);
        Assert.Equal(System.Windows.Automation.AutomationLiveSetting.Polite,
            System.Windows.Automation.AutomationProperties.GetLiveSetting(status));
        var statusPeer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(status);
        Assert.NotNull(statusPeer);
        Assert.Equal(status.Text, statusPeer!.GetName());
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Saved_investigation_ages_to_stale_without_another_request(bool refreshDashboard)
    {
        var now = DateTimeOffset.UtcNow;
        return WithWindow((window, view) =>
        {
            PumpUntil(() => ((Button)window.FindName("RefreshButton")).IsEnabled);
            var tabs = Assert.IsType<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem = window.FindName("WindowsAdministrationTab");
            var button = Assert.IsType<Button>(window.FindName("InvestigateButton"));
            var status = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationStatus"));

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Single(view.InvestigationRequests);
            view.InvestigationRequests[0].SetResult(AdminProtocol.Reply(true, "investigate", new ViewInvestigation(
                now, [], [], "stored_metadata_only")
            {
                EventData = new("Windows Event Log", now, "available", null)
            }));
            var queryTime = string.Format(window.Localization.Culture, "{0:G} {0:zzz}", now.ToLocalTime());
            var completeStatus = window.Localization.Text("InvestigationNoMatchesComplete", queryTime);
            PumpUntil(() => status.Text == completeStatus);
            Assert.Contains(queryTime, status.Text);

            now = now.AddMinutes(20);
            if (refreshDashboard)
            {
                Refresh(window);
                PumpUntil(() => ((Button)window.FindName("RefreshButton")).IsEnabled);
            }
            else
            {
                tabs.SelectedIndex = 0;
                tabs.SelectedItem = window.FindName("WindowsAdministrationTab");
                Drain();
            }

            Assert.Contains(ResourcePrefix(window, "InvestigationNoMatchesStale"), status.Text, StringComparison.Ordinal);
            Assert.Contains(queryTime, status.Text, StringComparison.Ordinal);
            Assert.Single(view.InvestigationRequests);
        }, readWindowsInventory: _ => new WindowsInventory([]), utcNow: () => now);
    }

    [Fact]
    public Task Saved_investigation_empty_partial_result_displays_query_time() => WithWindow((window, view) =>
    {
        var now = DateTimeOffset.UtcNow;
        var queryAt = now.AddSeconds(-7);
        ((TabControl)window.FindName("DashboardTabs")).SelectedItem = window.FindName("WindowsAdministrationTab");
        var button = Assert.IsType<Button>(window.FindName("InvestigateButton"));
        var status = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationStatus"));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        view.InvestigationRequests[0].SetResult(AdminProtocol.Reply(true, "investigate", new ViewInvestigation(
            queryAt, [], [], "stored_metadata_only")
        {
            EventData = new("Windows Event Log", now, "partial", "incomplete_sample")
        }));
        var queryTime = string.Format(window.Localization.Culture, "{0:G} {0:zzz}", queryAt.ToLocalTime());
        var expected = window.Localization.Text("InvestigationNoMatchesPartial", queryTime);
        PumpUntil(() => status.Text == expected);
        Assert.Contains(queryTime, status.Text);
    }, static _ => new WindowsInventory([]));

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Saved_investigation_empty_unavailable_result_is_unknown_and_timestamped(string culture) => WithWindow((window, view) =>
    {
        window.Localization.SelectLanguage(culture);
        ((TabControl)window.FindName("DashboardTabs")).SelectedItem = window.FindName("WindowsAdministrationTab");
        var button = Assert.IsType<Button>(window.FindName("InvestigateButton"));
        var status = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationStatus"));
        var details = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationDetails"));
        var queryAt = DateTimeOffset.UtcNow.AddSeconds(-5);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        view.InvestigationRequests[0].SetResult(AdminProtocol.Reply(true, "investigate", new ViewInvestigation(
            queryAt, [], [], "stored_metadata_only")
        {
            EventData = new("Windows Event Log", queryAt, "unavailable", "access_denied")
        }));

        PumpUntil(() => status.Text.StartsWith(ResourcePrefix(window, "InvestigationNoMatchesUnavailable"), StringComparison.Ordinal));
        Assert.Contains(string.Format(window.Localization.Culture, "{0:G} {0:zzz}", queryAt.ToLocalTime()), status.Text, StringComparison.Ordinal);
        Assert.Contains(window.Localization.Text("InvestigationEventCoverage", window.Localization.Text("DataTrustUnavailable")),
            details.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(ResourcePrefix(window, "InvestigationNoMatchesComplete"), status.Text, StringComparison.Ordinal);
    }, static _ => new WindowsInventory([]));

    [Fact]
    public Task Future_saved_investigation_sample_stays_unknown_after_clock_catches_up()
    {
        var now = DateTimeOffset.UtcNow;
        return WithWindow((window, view) =>
        {
            PumpUntil(() => ((Button)window.FindName("RefreshButton")).IsEnabled);
            ((TabControl)window.FindName("DashboardTabs")).SelectedItem = window.FindName("WindowsAdministrationTab");
            var button = Assert.IsType<Button>(window.FindName("InvestigateButton"));
            var status = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationStatus"));
            var futureSample = now.AddMinutes(1);

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            view.InvestigationRequests[0].SetResult(AdminProtocol.Reply(true, "investigate", new ViewInvestigation(
                now, [], [], "stored_metadata_only")
            {
                EventData = new("Windows Event Log", futureSample, "available", null)
            }));
            PumpUntil(() => status.Text.StartsWith(ResourcePrefix(window, "InvestigationNoMatchesUnknown"), StringComparison.Ordinal));
            var queryTime = string.Format(window.Localization.Culture, "{0:G} {0:zzz}", now.ToLocalTime());
            Assert.Contains(queryTime, status.Text, StringComparison.Ordinal);

            now = futureSample.AddMinutes(1);
            Refresh(window);
            PumpUntil(() => ((Button)window.FindName("RefreshButton")).IsEnabled);
            Assert.Contains(ResourcePrefix(window, "InvestigationNoMatchesUnknown"), status.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(ResourcePrefix(window, "InvestigationNoMatchesComplete"), status.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(ResourcePrefix(window, "InvestigationNoMatchesStale"), status.Text, StringComparison.Ordinal);
            Assert.Single(view.InvestigationRequests);
        }, readWindowsInventory: _ => new WindowsInventory([]), utcNow: () => now);
    }

    [Fact]
    public Task Saved_investigation_status_relocalizes_without_another_request()
    {
        var now = DateTimeOffset.UtcNow;
        return WithWindow((window, view) =>
        {
            ((TabControl)window.FindName("DashboardTabs")).SelectedItem = window.FindName("WindowsAdministrationTab");
            var button = Assert.IsType<Button>(window.FindName("InvestigateButton"));
            var status = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationStatus"));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            view.InvestigationRequests[0].SetResult(AdminProtocol.Reply(true, "investigate", new ViewInvestigation(
                now, [], [], "stored_metadata_only")
            {
                EventData = new("Windows Event Log", now, "available", null)
            }));
            var czechTemplate = window.Localization.Text("InvestigationNoMatchesComplete", "\u0001");
            PumpUntil(() => status.Text.StartsWith(czechTemplate[..czechTemplate.IndexOf('\u0001')], StringComparison.Ordinal));

            window.Localization.SelectLanguage("en");
            var englishTemplate = window.Localization.Text("InvestigationNoMatchesComplete", "\u0001");
            PumpUntil(() => status.Text.StartsWith(englishTemplate[..englishTemplate.IndexOf('\u0001')], StringComparison.Ordinal));

            window.Localization.SelectLanguage("de");
            var germanTemplate = window.Localization.Text("InvestigationNoMatchesComplete", "\u0001");
            PumpUntil(() => status.Text.StartsWith(germanTemplate[..germanTemplate.IndexOf('\u0001')], StringComparison.Ordinal));
            Assert.Single(view.InvestigationRequests);
        }, readWindowsInventory: _ => new WindowsInventory([]), utcNow: () => now);
    }

    [Fact]
    public Task Future_system_sample_remains_unknown_in_lifecycle_detail_after_clock_catches_up()
    {
        var now = DateTimeOffset.UtcNow;
        return WithWindow((window, view) =>
        {
            PumpUntil(() => ((Button)window.FindName("RefreshButton")).IsEnabled);
            ((TabControl)window.FindName("DashboardTabs")).SelectedItem = window.FindName("WindowsAdministrationTab");
            var button = Assert.IsType<Button>(window.FindName("InvestigateButton"));
            var details = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationDetails"));
            var futureSystemSample = now.AddMinutes(1);

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            view.InvestigationRequests[0].SetResult(AdminProtocol.Reply(true, "investigate", new ViewInvestigation(
                now, [], [], "stored_metadata_only")
            {
                EventData = new("Windows Event Log", now, "available", null),
                SystemData = new("System", futureSystemSample, "available", null)
            }));
            var unknownLifecycle = window.Localization.Text("InvestigationLastLifecycleEvent",
                window.Localization.Text("InvestigationLifecycleUnavailable", window.Localization.Text("DataTrustUnknown")));
            PumpUntil(() => details.Text.Contains(unknownLifecycle, StringComparison.Ordinal));

            now = futureSystemSample.AddMinutes(1);
            Refresh(window);
            PumpUntil(() => ((Button)window.FindName("RefreshButton")).IsEnabled);
            Assert.Contains(unknownLifecycle, details.Text);
            Assert.Single(view.InvestigationRequests);
        }, readWindowsInventory: _ => new WindowsInventory([]), utcNow: () => now);
    }

    [Fact]
    public Task Saved_investigation_transport_failure_remains_visible_without_a_result_dialog() => WithWindow((window, view) =>
    {
        ((TabControl)window.FindName("DashboardTabs")).SelectedItem = window.FindName("WindowsAdministrationTab");
        var button = Assert.IsType<Button>(window.FindName("InvestigateButton"));
        var status = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationStatus"));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        view.InvestigationRequests[0].SetException(new InvalidOperationException("synthetic transport failure"));
        PumpUntil(() => status.Text.StartsWith(window.Localization.Text("InvestigationFailed"), StringComparison.Ordinal));
        Assert.Contains(window.Localization.Text("InvestigationAttemptCompletedAt", "\u0001").Split('\u0001')[0], status.Text,
            StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic", status.Text);
    });

    [Fact]
    public Task Saved_investigation_rejection_is_unavailable_not_a_transport_failure() => WithWindow((window, view) =>
    {
        ((TabControl)window.FindName("DashboardTabs")).SelectedItem = window.FindName("WindowsAdministrationTab");
        var button = Assert.IsType<Button>(window.FindName("InvestigateButton"));
        var status = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationStatus"));
        var details = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationDetails"));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        view.InvestigationRequests[0].SetResult(AdminProtocol.Reply(false, "view_unavailable", null));
        PumpUntil(() => status.Text.StartsWith(window.Localization.Text("InvestigationUnavailable"), StringComparison.Ordinal));
        Assert.Contains(window.Localization.Text("InvestigationAttemptCompletedAt", "\u0001").Split('\u0001')[0], status.Text,
            StringComparison.Ordinal);
        Assert.Contains(window.Localization.Text("InvestigationUnavailableNextStep"), details.Text);
        Assert.DoesNotContain(window.Localization.Text("InvestigationFailed"), status.Text);
    });

    [Theory]
    [InlineData("cs-CZ", true)]
    [InlineData("cs-CZ", false)]
    [InlineData("en", true)]
    [InlineData("en", false)]
    [InlineData("de", true)]
    [InlineData("de", false)]
    public Task Saved_investigation_error_and_unavailable_states_include_attempt_time_and_accessible_outcome(
        string culture, bool failed)
    {
        var attemptAt = DateTimeOffset.UtcNow.AddSeconds(-7);
        return WithWindow((window, view) =>
        {
            window.Localization.SelectLanguage(culture);
            var tabs = Assert.IsType<TabControl>(window.FindName("DashboardTabs"));
            var toolStatus = Assert.IsType<TextBlock>(window.FindName("WindowsToolStatus"));
            var status = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationStatus"));
            var details = Assert.IsType<TextBlock>(window.FindName("WindowsInvestigationDetails"));
            var expander = Assert.IsType<Expander>(window.FindName("WindowsInvestigationDetailsExpander"));
            var attemptTime = string.Format(window.Localization.Culture, "{0:G} {0:zzz}", attemptAt.ToLocalTime());

            tabs.SelectedItem = window.FindName("WindowsAdministrationTab");
            PumpUntil(() => toolStatus.Text == window.Localization.Text("WinInventoryPartial"));
            Assert.Contains("Windows", toolStatus.Text, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(System.Windows.Automation.AutomationLiveSetting.Polite,
                System.Windows.Automation.AutomationProperties.GetLiveSetting(status));
            var button = Assert.IsType<Button>(window.FindName("InvestigateButton"));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (failed)
                view.InvestigationRequests[0].SetException(new InvalidOperationException("synthetic transport failure"));
            else
                view.InvestigationRequests[0].SetResult(AdminProtocol.Reply(false, "view_unavailable", null));

            var resultKey = failed ? "InvestigationFailed" : "InvestigationUnavailable";
            var expected = window.Localization.Text(resultKey) + Environment.NewLine
                + window.Localization.Text("InvestigationAttemptCompletedAt", attemptTime);
            PumpUntil(() => status.Text == expected);

            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(status);
            Assert.NotNull(peer);
            Assert.Equal(expected, peer!.GetName());
            Assert.Equal(window.Localization.Text("WinInventoryPartial"), toolStatus.Text);
            Assert.Equal(!failed, expander.Visibility == Visibility.Visible);
            if (!failed)
                Assert.Contains(window.Localization.Text("InvestigationUnavailableNextStep"), details.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(ResourcePrefix(window, "InvestigationNoMatchesComplete"), status.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("driver", status.Text + details.Text, StringComparison.OrdinalIgnoreCase);
        }, readWindowsInventory: _ => new WindowsInventory([new("synthetic inventory row", "test", "Available", "")], Partial: true),
            utcNow: () => attemptAt);
    }

    [Fact]
    public Task Disk_chart_is_opt_in_and_publishes_only_the_latest_selection() => WithWindow((window, view) =>
    {
        Assert.Empty(view.DiskRequests);
        var selector=Assert.IsType<ComboBox>(window.FindName("HistoryGroup"));
        var selectorPeer=new System.Windows.Automation.Peers.ComboBoxAutomationPeer(selector);
        Assert.True(selectorPeer.IsKeyboardFocusable());
        Assert.Equal(window.Localization.Text("PerformanceHistory"),selectorPeer.GetName());
        selector.SelectedIndex=1;
        selector.SelectedIndex=2;
        Assert.Equal(new[]{"throughput","latency"},view.DiskRequests.Select(request=>request.Group));
        var now=DateTimeOffset.UtcNow;
        ViewDiskHistorySeries Series(string key,string unit)
        {
            var points=new double?[96];
            points[0]=0;
            points[2]=1;
            return new(key,unit,"disk","partial","incomplete_sample",points,null,
                new("PDH",now,"unavailable","collector_unavailable"));
        }
        void Reply(int request,params ViewDiskHistorySeries[] series) =>
            view.DiskRequests[request].Reply.SetResult(AdminProtocol.Reply(true,"disk-history",
                new ViewDiskHistory(now.AddHours(-24),now,15,series)));
        var lastSample=now.AddHours(-23.5).AddSeconds(37);
        Reply(1,Series("latency","ms") with { LatestValidSampleAtUtc = lastSample });
        var chart=Assert.IsType<Canvas>(window.FindName("DiskHistoryChart"));
        var summary=Assert.IsType<GroupBox>(window.FindName("DiskHistorySummary"));
        PumpUntil(()=>chart.Children.OfType<System.Windows.Shapes.Polyline>().Count()==2);
        Reply(0,Series("read","B/s"),Series("write","B/s"));
        Drain();
        var lines=chart.Children.OfType<System.Windows.Shapes.Polyline>().ToArray();
        Assert.Equal(2,lines.Length);
        Assert.All(lines,line=>Assert.Single(line.Points));
        Assert.True(lines[0].Points[0].Y>lines[1].Points[0].Y);
        var peer=FindPublishedPeer(new System.Windows.Automation.Peers.WindowAutomationPeer(window),summary);
        Assert.NotNull(peer);
        Assert.Contains(window.Localization.Text("DiskHistoryLatency"),peer.GetName());
        Assert.Contains("ms",peer.GetName());
        Assert.DoesNotContain("B/s",peer.GetName());
        var status=Assert.IsType<TextBlock>(window.FindName("DiskHistoryStatus"));
        var historicalTime=window.Localization.Text("DiskHistoryLastSample",
            lastSample.ToLocalTime().ToString("G",window.Localization.Culture));
        Assert.Contains(historicalTime,status.Text);
        Assert.Contains(historicalTime,peer.GetName());

        selector.SelectedIndex=1;
        Reply(2,Series("read","B/s"),Series("write","B/s"));
        var unknownTime=window.Localization.Text("DiskHistoryLastSample",window.Localization.Text("DataTrustUnknown"));
        PumpUntil(()=>status.Text.Contains(unknownTime));
        Assert.DoesNotContain(historicalTime,status.Text);
        Assert.Contains(unknownTime,peer.GetName());

        selector.SelectedIndex=0;
        Assert.Equal(Visibility.Collapsed,((StackPanel)window.FindName("DiskHistoryPanel")).Visibility);
        Assert.True(((Canvas)window.FindName("Chart")).IsVisible);
    });

    private static System.Windows.Automation.Peers.AutomationPeer? FindPublishedPeer(
        System.Windows.Automation.Peers.AutomationPeer parent, FrameworkElement target)
    {
        foreach(var child in parent.GetChildren()??[])
        {
            if(child is System.Windows.Automation.Peers.FrameworkElementAutomationPeer element && ReferenceEquals(element.Owner,target))
                return child;
            if(FindPublishedPeer(child,target) is {} found)return found;
        }
        return null;
    }

    private static void Refresh(MainWindow window)
    {
        ((Button)window.FindName("RefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Drain();
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition() && DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(10); }
        Assert.True(condition());
    }

    private sealed class FakeView
    {
        public ViewIncident Incident { get; } = new(Guid.NewGuid().ToString("N"), "Active", "memory_pressure", 80, "High", DateTimeOffset.UtcNow, 1);
        public DashboardSnapshot Snapshot { get; set; }
        public bool DelayDetails { get; set; }
        public ViewMetric[] History { get; set; } = [];
        public ViewProcessLoad? ProcessLoad { get; set; }
        public int ProcessLoadRequests { get; private set; }
        public ViewMetric[]? MemoryHistory { get; set; }
        public ViewDefenderStatus DefenderStatus { get; set; } =
            new("WMI root\\Microsoft\\Windows\\Defender:MSFT_MpComputerStatus", "active", DateTimeOffset.UtcNow, null, "active", true, true, true);
        public ViewFirewallPosture FirewallPosture { get; set; } =
            new("windows_firewall_inetfwpolicy2", "local_settings", DateTimeOffset.UtcNow, "available", null, 1,
                [new("domain", true, "available", null)]);
        public List<TaskCompletionSource<byte[]>> Details { get; } = [];
        public ViewIncidentDetail? IncidentDetail { get; set; }
        public TaskCompletionSource<byte[]>? PendingOverview {get;set;}
        public bool OverviewDelayed {get;private set;}
        public TaskCompletionSource<byte[]>? PendingDefender { get; set; }
        public TaskCompletionSource<byte[]>? PendingFirewall { get; set; }
        public bool DefenderDelayed { get; private set; }
        public bool FirewallDelayed { get; private set; }
        public TaskCompletionSource<byte[]>? PendingGpu { get; set; }
        public bool GpuDelayed { get; private set; }
        public List<(string Group, TaskCompletionSource<byte[]> Reply)> DiskRequests { get; } = [];

        public List<string> HardwareInventoryRequests { get; } = [];
        public Func<string, HardwareInventoryCategory?>? HardwareInventoryReply { get; set; }
        public TaskCompletionSource<byte[]>? PendingHardwareInventory { get; set; }
        public int DeviceHealthRequests { get; private set; }
        public DeviceHealthReport? DeviceHealthReply { get; set; }
        public List<TaskCompletionSource<byte[]>> NetworkRequests { get; } = [];
        public int NetworkProbeRequests { get; private set; }
        public List<TaskCompletionSource<byte[]>> InvestigationRequests { get; } = [];

        public FakeView()
        {
            var now = DateTimeOffset.UtcNow;
            Snapshot = new(now, "Shadow", true, false, new(now, 42), new(now, 64), new(now, 7200), [],
                [new(42, "OriginalInstance", 0, 1024) { StartTimeUtcTicks = 100 }], [], 1, [Incident], [], [], []);
        }

        public ValueTask<byte[]> Send(byte[] bytes, CancellationToken token)
        {
            var request = ViewProtocol.Parse(bytes);
            if (request.Command == "network-probes") NetworkProbeRequests++;
            if(request.Command=="overview"&&PendingOverview is not null){OverviewDelayed=true;return new(PendingOverview.Task);}
            if(request.Command=="defender-status"&&PendingDefender is not null){DefenderDelayed=true;return new(PendingDefender.Task);}
            if(request.Command=="firewall-posture"&&PendingFirewall is not null){FirewallDelayed=true;return new(PendingFirewall.Task);}
            if(request.Command=="gpu-engine-status"&&PendingGpu is not null){GpuDelayed=true;return new(PendingGpu.Task);}
            if (request.Command == "hardware-inventory")
            {
                var category = request.Body.GetProperty("category").GetString()!;
                HardwareInventoryRequests.Add(category);
                if (PendingHardwareInventory is { } pending)
                {
                    PendingHardwareInventory = null;
                    return new(pending.Task);
                }
                return ValueTask.FromResult(HardwareInventoryReply?.Invoke(category) is { } reply
                    ? AdminProtocol.Reply(true, "hardware-inventory", reply)
                    : AdminProtocol.Reply(false, "view_unavailable"));
            }
            if (request.Command == "device-health")
            {
                DeviceHealthRequests++;
                return ValueTask.FromResult(AdminProtocol.Reply(true, "device-health",
                    DeviceHealthReply ?? new HostAgent.Core.Models.Inventory.DeviceHealthReport("unhealthy",
                        new("SetupAPI / Configuration Manager", DateTimeOffset.UtcNow, "available", null),
                        3, 3, [new(null, 10, "unhealthy", "unhealthy")])));
            }
            if (request.Command == "network-diagnostics")
            {
                var pending = new TaskCompletionSource<byte[]>();
                NetworkRequests.Add(pending);
                return new(pending.Task);
            }
            if (request.Command == "investigate")
            {
                var pending = new TaskCompletionSource<byte[]>();
                InvestigationRequests.Add(pending);
                return new(pending.Task);
            }
            if (request.Command == "disk-history")
            {
                var pending = new TaskCompletionSource<byte[]>();
                DiskRequests.Add((request.Body.GetProperty("group").GetString()!, pending));
                return new(pending.Task);
            }
            if (request.Command == "incident" && DelayDetails)
            {
                var pending = new TaskCompletionSource<byte[]>();
                Details.Add(pending);
                return new(pending.Task);
            }
            if(request.Command=="process-load") ProcessLoadRequests++;
            // A refresh deserializes new row objects, as the real pipe does.
            return ValueTask.FromResult(request.Command switch
            {
                "overview" => AdminProtocol.Reply(true, "overview", Snapshot),
                "process-load" => ProcessLoad is not null ? AdminProtocol.Reply(true, "process-load", ProcessLoad)
                    : AdminProtocol.Reply(false, "view_unavailable"),
                "history" => AdminProtocol.Reply(true, "history", request.Body.GetProperty("metric").GetString()=="memory" ? MemoryHistory??History : History),
                "defender-status" => AdminProtocol.Reply(true, "defender-status", DefenderStatus),
                "firewall-posture" => AdminProtocol.Reply(true, "firewall-posture", FirewallPosture),
                "incident" => Detail("current_evidence"),
                _ => AdminProtocol.Reply(false, "view_unavailable")
            });
        }

        public byte[] Detail(string source) => AdminProtocol.Reply(true, "incident",
            IncidentDetail ?? new ViewIncidentDetail(Incident, "probable_cause_estimate",
                [new(source, 1, DateTimeOffset.UtcNow)], false));
    }
}
