using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HostAgent.Desktop;
using HostAgent.Core.Dashboard;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class WindowsAdministrationTests
{
    [Fact]
    public void Application_rows_collapse_only_equivalent_displayed_identities()
    {
        WindowsInventoryRow R(string name, string publisher, string version) =>
            new(name, publisher, "", version, "WindowsApplicationsReadOnly");
        var rows = new[]
        {
            R("Beta", "", ""),
            R("Alpha", "Publisher", "1.0"),
            R("alpha", "publisher", "1.0"),
            R("Alpha", "Publisher", "1.0.0"),
            R("Alpha", "Other", "1.0"),
            R("Alpha", "", "1.0"),
            R("Alpha", "Publisher", "")
        };

        var result = WindowsAdministration.NormalizeApplicationRows(rows);

        Assert.Equal(6, result.Length);
        Assert.Contains(result, row => row.Name == "Alpha" && row.Detail == "Publisher" && row.Value == "1.0");
        Assert.Contains(result, row => row.Name == "Alpha" && row.Detail == "Publisher" && row.Value == "1.0.0");
        Assert.Contains(result, row => row.Name == "Alpha" && row.Detail == "Other" && row.Value == "1.0");
        Assert.Contains(result, row => row.Name == "Alpha" && row.Detail == "" && row.Value == "1.0");
        Assert.Contains(result, row => row.Name == "Alpha" && row.Detail == "Publisher" && row.Value == "");
        Assert.DoesNotContain(result, row => row.Name == "alpha");
        Assert.All(result.Where(row => row.Name == "Alpha"), row =>
        {
            Assert.Equal("", row.State);
            Assert.Equal("WindowsApplicationsReadOnly", row.StateKey);
        });
    }

    [Fact]
    public void Application_rows_sort_displayed_identities_deterministically()
    {
        WindowsInventoryRow R(string name, string publisher, string version) =>
            new(name, publisher, "", version);
        var rows = new[]
        {
            R("Zulu", "Publisher", "1"),
            R("alpha", "B", "2"),
            R("Alpha", "b", "1"),
            R("alpha", "A", "1"),
            R("Beta", "", "")
        };

        var result = WindowsAdministration.NormalizeApplicationRows(rows);
        var reversed = WindowsAdministration.NormalizeApplicationRows(rows.Reverse());

        Assert.Equal(new[] { "alpha|A|1", "Alpha|b|1", "alpha|B|2", "Beta||", "Zulu|Publisher|1" },
            result.Select(row => $"{row.Name}|{row.Detail}|{row.Value}"));
        Assert.Equal(result, reversed);
    }

    [Fact]
    public Task User_Run_items_show_reversible_action_while_other_sources_stay_read_only() => StaTest.RunAsync(() =>
    {
        var target = new StartupEntryTarget("S-1-test", "Example", Microsoft.Win32.RegistryValueKind.ExpandString, @"%LOCALAPPDATA%\Example.exe");
        var disabledTarget = target with { Name = "Paused", Data = "paused.exe", IsDisabled = true };
        var manager = new FakeStartupEntryManager();
        string? preview = null;
        var window = new MainWindow(new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "unavailable"))),
            TestLocalization.CzechStandard(), null, area => area == WindowsArea.Startup
                ? new([new("Example", "Current user", "Enabled", target.Data, StartupTarget: target),
                    new("Machine item", "All users", "Enabled", "Run entry", "WindowsStartupReadOnly"),
                    new("Paused", "Current user", "Disabled", disabledTarget.Data, "WinStartupDisabled", StartupTarget: disabledTarget)])
                : new([]), startupEntryManager: manager, confirmStartupChange: text => { preview = text; return false; });
        try
        {
            window.Show();
            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected = true;
            var area = (ComboBox)window.FindName("WindowsInventoryArea");
            area.SelectedIndex = 6;
            var grid = (DataGrid)window.FindName("WindowsInventoryGrid");
            PumpUntil(() => grid.Items.Count == 3);
            var action = (Button)window.FindName("StartupEntryActionButton");
            grid.SelectedItem = grid.Items.Cast<WindowsInventoryRow>().Single(row => row.Name == "Example");
            Assert.Equal(Visibility.Visible, action.Visibility);
            Assert.Equal(window.Localization.Text("WinStartupDisable"), action.Content);
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains(target.Name, preview, StringComparison.Ordinal);
            Assert.Contains(target.Data, preview, StringComparison.Ordinal);
            Assert.Equal(0, manager.DisableCount);
            grid.SelectedItem = grid.Items.Cast<WindowsInventoryRow>().Single(row => row.Name == "Machine item");
            Assert.Equal(Visibility.Collapsed, action.Visibility);
            grid.SelectedItem = grid.Items.Cast<WindowsInventoryRow>().Single(row => row.Name == "Paused");
            Assert.Equal(Visibility.Visible, action.Visibility);
            Assert.Equal(window.Localization.Text("WinStartupRestore"), action.Content);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Standard_mode_confirmation_runs_disable_and_restore_for_current_user_entries() => StaTest.RunAsync(() =>
    {
        var target = new StartupEntryTarget("S-1-test", "Example", Microsoft.Win32.RegistryValueKind.ExpandString, @"%LOCALAPPDATA%\Example.exe");
        var disabledTarget = target with { Name = "Paused", Data = "paused.exe", IsDisabled = true };
        var manager = new FakeStartupEntryManager();
        var window = new MainWindow(new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "unavailable"))),
            TestLocalization.CzechStandard(), null, area => area == WindowsArea.Startup
                ? new([new("Example", "Current user", "Enabled", target.Data, StartupTarget: target),
                    new("Paused", "Current user", "Disabled", disabledTarget.Data, "WinStartupDisabled", StartupTarget: disabledTarget)])
                : new([]), startupEntryManager: manager, confirmStartupChange: _ => true);
        try
        {
            window.Show();
            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected = true;
            var area = (ComboBox)window.FindName("WindowsInventoryArea");
            area.SelectedIndex = 6;
            var grid = (DataGrid)window.FindName("WindowsInventoryGrid");
            PumpUntil(() => grid.Items.Count == 2);
            var action = (Button)window.FindName("StartupEntryActionButton");

            grid.SelectedItem = grid.Items.Cast<WindowsInventoryRow>().Single(row => row.Name == "Example");
            Assert.Equal(window.Localization.Text("WinStartupDisable"), action.Content);
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => manager.DisableCount == 1 && grid.Items.Count == 2 && ((TextBlock)window.FindName("StartupEntryReceipt")).Text.Contains(window.Localization.Text("WinStartupVerifiedDisable")));

            grid.SelectedItem = grid.Items.Cast<WindowsInventoryRow>().Single(row => row.Name == "Paused");
            Assert.Equal(window.Localization.Text("WinStartupRestore"), action.Content);
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => manager.RestoreCount == 1 && grid.Items.Count == 2 && ((TextBlock)window.FindName("StartupEntryReceipt")).Text.Contains(window.Localization.Text("WinStartupVerifiedRestore")));
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Malformed_recovery_keeps_startup_receipt_truthful_without_escaping_dispatcher(bool duringMutation) => StaTest.RunAsync(() =>
    {
        var target = new StartupEntryTarget("S-1-test", "Example", Microsoft.Win32.RegistryValueKind.String, "example.exe");
        var manager = new FakeStartupEntryManager
        {
            MalformedRecoveryDuringMutation = duringMutation,
            MalformedRecoveryDuringReadback = !duringMutation
        };
        var window = new MainWindow(new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "unavailable"))),
            TestLocalization.CzechStandard(), null, area => area == WindowsArea.Startup
                ? new([new("Example", "Current user", "Enabled", target.Data, StartupTarget: target)])
                : new([]), startupEntryManager: manager, confirmStartupChange: _ => true);
        try
        {
            window.Show();
            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected = true;
            ((ComboBox)window.FindName("WindowsInventoryArea")).SelectedIndex = 6;
            var grid = (DataGrid)window.FindName("WindowsInventoryGrid");
            PumpUntil(() => grid.Items.Count == 1);
            grid.SelectedIndex = 0;
            var action = (Button)window.FindName("StartupEntryActionButton");
            var receipt = (TextBlock)window.FindName("StartupEntryReceipt");
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var expected = window.Localization.Text(duringMutation ? "WinStartupUncertain" : "WinStartupExecutedUnverified");
            PumpUntil(() => manager.DisableCount == 1 && receipt.Text.Contains(expected) && grid.Items.Count == 1 &&
                (duringMutation ? action.IsEnabled : action.Visibility == Visibility.Collapsed));
            grid.SelectedIndex = 0;
            PumpUntil(() => action.IsEnabled);
            Assert.Contains(window.Localization.Text(duringMutation ? "WinStartupStageUncertain" : "WinStartupStageExecuted"), receipt.Text);
            Assert.DoesNotContain(window.Localization.Text("WinStartupVerifiedDisable"), receipt.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Applications_inventory_opens_the_windows_installed_apps_page_without_claiming_a_change() => StaTest.RunAsync(() =>
    {
        string? launched = null;
        var window = new MainWindow(new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "unavailable"))),
            TestLocalization.CzechStandard(), null, area => area == WindowsArea.Applications
                ? new([new("Example app", "Publisher", "", "1.0", "WindowsApplicationsReadOnly")])
                : new([]), launchExternalUri: uri => launched = uri);
        try
        {
            window.Show();
            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected = true;
            var area = (ComboBox)window.FindName("WindowsInventoryArea");
            area.SelectedIndex = 5;
            var action = (Button)window.FindName("ApplicationsSettingsButton");
            PumpUntil(() => action.Visibility == Visibility.Visible);
            Assert.Equal(window.Localization.Text("WinAppsSettingsOpen"), action.Content);
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("ms-settings:appsfeatures", launched);
            Assert.Equal(window.Localization.Text("WinAppsSettingsLaunchRequested"),
                ((TextBlock)window.FindName("WindowsToolStatus")).Text);
            Assert.Equal(window.Localization.Text("WinInventoryApplicationsReadOnly"),
                ((TextBlock)window.FindName("WindowsAreaCapabilityText")).Text);
            area.SelectedIndex = 6;
            PumpUntil(() => action.Visibility == Visibility.Collapsed);
            Assert.Equal(Visibility.Collapsed, action.Visibility);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Applications_settings_launch_failure_is_reported_without_claiming_an_app_change() => StaTest.RunAsync(() =>
    {
        var window = new MainWindow(new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "unavailable"))),
            TestLocalization.CzechStandard(), null, area => area == WindowsArea.Applications ? new([]) : new([]),
            launchExternalUri: _ => throw new InvalidOperationException("test launcher failure"));
        try
        {
            window.Show();
            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected = true;
            ((ComboBox)window.FindName("WindowsInventoryArea")).SelectedIndex = 5;
            var action = (Button)window.FindName("ApplicationsSettingsButton");
            PumpUntil(() => action.Visibility == Visibility.Visible);
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(window.Localization.Text("WinAppsSettingsLaunchFailed"),
                ((TextBlock)window.FindName("WindowsToolStatus")).Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Inventory_is_visible_and_filterable_inside_the_dashboard_when_monitor_is_offline() => StaTest.RunAsync(() =>
    {
        var dashboard = new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "unavailable")));
        var language = TestLocalization.Czech();
        var window = new MainWindow(dashboard, language, null, area => area switch
        {
            WindowsArea.Processes => new([new("Example", "42", "", "30 MiB"), new("Other", "57", "", "50 MiB")]),
            WindowsArea.Services => new([new("HostAgent", "Monitor", "Running", "")]),
            WindowsArea.Applications => new([new("Example app", "Publisher", "", "1.0", "WindowsApplicationsReadOnly")]),
            WindowsArea.Startup => new([new("Example startup", "Current user", "Enabled", "Run entry", "WindowsStartupReadOnly")]),
            _ => new([])
        });
        try
        {
            window.Show();
            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected = true;
            var grid = (DataGrid)window.FindName("WindowsInventoryGrid");
            PumpUntil(() => grid.Items.Count == 2);
            Assert.Null(dashboard.Snapshot);
            Assert.Contains("Monitor", ((TextBlock)window.FindName("WindowsDiagnosis")).Text);
            var search = (TextBox)window.FindName("WindowsInventorySearch");
            search.Text = "57";
            Assert.Equal("Other", Assert.Single(grid.Items.OfType<WindowsInventoryRow>()).Name);
            var status=(TextBlock)window.FindName("WindowsToolStatus");
            ((ComboBox)window.FindName("WindowsInventoryArea")).SelectedIndex = 1;
            PumpUntil(() => search.Text.Length == 0 && grid.Items.Count == 1 && grid.Items[0] is WindowsInventoryRow { Name: "HostAgent" });
            Assert.Equal(language.Text("WinInventoryLoaded"),status.Text);
            language.SelectLanguage("de");
            Assert.Equal("Gestartet", Assert.Single(grid.Items.OfType<WindowsInventoryRow>()).State);
            var area=(ComboBox)window.FindName("WindowsInventoryArea");
            area.SelectedIndex=5;
            PumpUntil(()=>((TextBlock)window.FindName("WindowsAreaCapabilityText")).Text.Contains("Installation",StringComparison.OrdinalIgnoreCase));
            Assert.Contains("Installation",((TextBlock)window.FindName("WindowsAreaCapabilityText")).Text);
            Assert.Equal("Example app", Assert.Single(grid.Items.OfType<WindowsInventoryRow>()).Name);
            Assert.Equal("Schreibgeschützt", Assert.Single(grid.Items.OfType<WindowsInventoryRow>()).State);
            area.SelectedIndex=6;
            PumpUntil(()=>((TextBlock)window.FindName("WindowsAreaCapabilityText")).Text==language.Text("WinInventoryStartupReadOnly"));
            Assert.Equal(language.Text("WinInventoryStartupReadOnly"),((TextBlock)window.FindName("WindowsAreaCapabilityText")).Text);
            Assert.Equal("Example startup", Assert.Single(grid.Items.OfType<WindowsInventoryRow>()).Name);
            Assert.Equal("Schreibgeschützt", Assert.Single(grid.Items.OfType<WindowsInventoryRow>()).State);
            area.SelectedIndex=1;
            PumpUntil(()=>grid.Items.Count==1&&grid.Items[0] is WindowsInventoryRow {Name:"HostAgent"});
            grid.SelectedIndex=0;
            var prepare=(Button)window.FindName("PrepareServiceActionButton");
            Assert.Equal(Visibility.Visible,prepare.Visibility);
            prepare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(4,((TabControl)window.FindName("DashboardTabs")).SelectedIndex);
            Assert.Equal("",((TextBox)window.FindName("AliasInput")).Text);
            Assert.Equal(-1,((ComboBox)window.FindName("OperationChoice")).SelectedIndex);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Process_preparation_prefills_exact_identity_without_choosing_action_or_alias() => StaTest.RunAsync(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var incident = new ViewIncident(Guid.NewGuid().ToString("N"), "Active", "service_crash", 90, "High", now, 1);
        var snapshot = ConfirmationSnapshot(now, incident);
        var window = new MainWindow(new DashboardController((_, _) =>
                ValueTask.FromResult(AdminProtocol.Reply(true, "overview", snapshot))),
            TestLocalization.Czech(), null, area => area == WindowsArea.Processes
                ? new([new("Example", "42", "", "30 MiB", ProcessId: 42, ProcessStartTimeUtcTicks: 100)])
                : new([]));
        try
        {
            window.Show();
            var incidents = (DataGrid)window.FindName("IncidentsGrid");
            PumpUntil(() => incidents.Items.Count == 1 && ((Button)window.FindName("RefreshButton")).IsEnabled);
            incidents.SelectedIndex = 0;
            var summary = (TextBlock)window.FindName("OperationIncidentSummary");
            PumpUntil(() => summary.Text != window.Localization.Text("NoIncidentSelected"));

            var choice = (ComboBox)window.FindName("OperationChoice");
            var alias = (TextBox)window.FindName("AliasInput");
            var pid = (TextBox)window.FindName("PidInput");
            var ticks = (TextBox)window.FindName("TicksInput");
            choice.SelectedIndex = 3;
            alias.Text = "stale-alias";
            pid.Text = "999";
            ticks.Text = "999";

            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected = true;
            var grid = (DataGrid)window.FindName("WindowsInventoryGrid");
            PumpUntil(() => grid.Items.Count == 1 && grid.Items[0] is WindowsInventoryRow { Name: "Example" });
            grid.SelectedIndex = 0;
            var prepare = (Button)window.FindName("PrepareProcessActionButton");
            Assert.Equal(Visibility.Visible, prepare.Visibility);
            prepare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Equal(4, ((TabControl)window.FindName("DashboardTabs")).SelectedIndex);
            Assert.Equal("42", pid.Text);
            Assert.Equal("100", ticks.Text);
            Assert.Equal(-1, choice.SelectedIndex);
            Assert.Equal("", alias.Text);
            Assert.Equal(Visibility.Collapsed, ((StackPanel)window.FindName("ProcessIdentityPanel")).Visibility);
            var operation = (Button)window.FindName("OperationButton");
            Assert.False(operation.IsEnabled);
            Assert.Equal(window.Localization.Text("SelectActionAfterReviewingEvidence"),
                ((TextBlock)window.FindName("OperationHintText")).Text);
            Assert.NotEqual(window.Localization.Text("NoIncidentSelected"), summary.Text);

            choice.SelectedIndex = 3;
            Assert.Equal(Visibility.Visible, ((StackPanel)window.FindName("ProcessIdentityPanel")).Visibility);
            Assert.False(operation.IsEnabled);
            alias.Text = "process-alias";
            Assert.True(operation.IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Service_preparation_does_not_infer_the_registered_alias_or_choose_an_action() => StaTest.RunAsync(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var incident = new ViewIncident(Guid.NewGuid().ToString("N"), "Active", "service_crash", 90, "High", now, 1);
        var snapshot = ConfirmationSnapshot(now, incident);
        var window = new MainWindow(new DashboardController((_, _) =>
                ValueTask.FromResult(AdminProtocol.Reply(true, "overview", snapshot))),
            TestLocalization.Czech(), null, area => area == WindowsArea.Services
                ? new([new("HostAgent", "Monitor", "Running", "")])
                : new([]));
        try
        {
            window.Show();
            var incidents = (DataGrid)window.FindName("IncidentsGrid");
            PumpUntil(() => incidents.Items.Count == 1 && ((Button)window.FindName("RefreshButton")).IsEnabled);
            incidents.SelectedIndex = 0;
            var summary = (TextBlock)window.FindName("OperationIncidentSummary");
            PumpUntil(() => summary.Text != window.Localization.Text("NoIncidentSelected"));

            var choice = (ComboBox)window.FindName("OperationChoice");
            var alias = (TextBox)window.FindName("AliasInput");
            var pid = (TextBox)window.FindName("PidInput");
            var ticks = (TextBox)window.FindName("TicksInput");
            choice.SelectedIndex = 3;
            alias.Text = "stale-alias";
            pid.Text = "999";
            ticks.Text = "999";

            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected = true;
            ((ComboBox)window.FindName("WindowsInventoryArea")).SelectedIndex = 1;
            var grid = (DataGrid)window.FindName("WindowsInventoryGrid");
            PumpUntil(() => grid.Items.Count == 1 && grid.Items[0] is WindowsInventoryRow { Name: "HostAgent" });
            grid.SelectedIndex = 0;
            var prepare = (Button)window.FindName("PrepareServiceActionButton");
            Assert.Equal(Visibility.Visible, prepare.Visibility);
            prepare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Equal(4, ((TabControl)window.FindName("DashboardTabs")).SelectedIndex);
            Assert.Equal("", pid.Text);
            Assert.Equal("", ticks.Text);
            Assert.Equal(-1, choice.SelectedIndex);
            Assert.Equal("", alias.Text);
            var operation = (Button)window.FindName("OperationButton");
            Assert.False(operation.IsEnabled);
            Assert.Equal(window.Localization.Text("SelectActionAfterReviewingEvidence"),
                ((TextBlock)window.FindName("OperationHintText")).Text);
            Assert.NotEqual(window.Localization.Text("NoIncidentSelected"), summary.Text);

            choice.SelectedIndex = 2;
            Assert.False(operation.IsEnabled);
            alias.Text = "HostAgent";
            Assert.True(operation.IsEnabled);
        }
        finally { window.Close(); }
    });

    private static void PumpUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(8);
        while (!condition() && DateTime.UtcNow < until)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(20);
        }
        Assert.True(condition());
    }

    private sealed class FakeStartupEntryManager : IStartupEntryManager
    {
        internal int DisableCount { get; private set; }
        internal int RestoreCount { get; private set; }
        public IReadOnlyList<StartupEntryTarget> DisabledEntries() => Array.Empty<StartupEntryTarget>();
        internal bool MalformedRecoveryDuringMutation { get; set; }
        internal bool MalformedRecoveryDuringReadback { get; set; }
        public StartupReadback Observe(StartupEntryTarget target)
        {
            if (MalformedRecoveryDuringReadback) throw new InvalidDataException("Malformed recovery document.");
            return target.IsDisabled ? StartupReadback.ExactPresent : StartupReadback.AbsentWithRecovery;
        }
        public StartupEntryChange Disable(StartupEntryTarget target)
        {
            DisableCount++;
            if (MalformedRecoveryDuringMutation) throw new InvalidDataException("Malformed recovery document.");
            return StartupEntryChange.Disabled;
        }
        public StartupEntryChange Restore(StartupEntryTarget target) { RestoreCount++; return StartupEntryChange.Restored; }
    }

    [Fact]
    public Task Filter_empty_inventory_preserves_partial_collection_state() => StaTest.RunAsync(() =>
    {
        var window=new MainWindow(new DashboardController((_,_)=>ValueTask.FromResult(AdminProtocol.Reply(false,"unavailable"))),
            TestLocalization.Czech(),null,area=>area switch
            {
                WindowsArea.Processes=>new([new("Example","42","","30 MiB")]),
                WindowsArea.Services=>new([new("HostAgent","Monitor","Running","")],true),
                _=>new([])
            });
        try
        {
            window.Show();
            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected=true;
            var search=(TextBox)window.FindName("WindowsInventorySearch");
            var area=(ComboBox)window.FindName("WindowsInventoryArea");
            var status=(TextBlock)window.FindName("WindowsToolStatus");
            var grid=(DataGrid)window.FindName("WindowsInventoryGrid");
            PumpUntil(()=>grid.Items.Count==1);
            search.Text="not-present";
            Assert.Empty(grid.Items);
            area.SelectedIndex=1;
            PumpUntil(()=>search.Text.Length==0&&grid.Items.Count==1&&status.Text==window.Localization.Text("WinInventoryPartial"));
            search.Text="not-present";
            Assert.Equal(window.Localization.Text("WinInventoryFilterEmptyPartial"),status.Text);
            Assert.Empty(grid.Items);
            search.Clear();
            PumpUntil(()=>grid.Items.Count==1&&status.Text==window.Localization.Text("WinInventoryPartial"));
            Assert.Equal("HostAgent",Assert.Single(grid.Items.OfType<WindowsInventoryRow>()).Name);
        }
        finally{window.Close();}
    });

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public Task Scope_change_clears_stale_filter_and_empty_source_copy_is_localized(string culture) => StaTest.RunAsync(() =>
    {
        using var preferences = new DesktopLocalizationTests.PreferencesFixture();
        var window=new MainWindow(new DashboardController((_,_)=>ValueTask.FromResult(AdminProtocol.Reply(false,"unavailable"))),
            new DesktopLocalization(preferences.Preferences,System.Globalization.CultureInfo.GetCultureInfo(culture)),null,area=>area switch
            {
                WindowsArea.Processes=>new([new("Example","42","","30 MiB")]),
                WindowsArea.Services=>new([new("HostAgent","Monitor","Running","")]),
                WindowsArea.Network=>new([]),
                _=>new([])
            });
        try
        {
            window.Show();
            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected=true;
            var search=(TextBox)window.FindName("WindowsInventorySearch");
            var area=(ComboBox)window.FindName("WindowsInventoryArea");
            var status=(TextBlock)window.FindName("WindowsToolStatus");
            var grid=(DataGrid)window.FindName("WindowsInventoryGrid");
            PumpUntil(()=>grid.Items.Count==1);
            search.Text="not-present";
            area.SelectedIndex=1;
            PumpUntil(()=>search.Text.Length==0&&grid.Items.Count==1);
            Assert.Equal(window.Localization.Text("WinInventoryLoaded"),status.Text);
            area.SelectedIndex=3;
            PumpUntil(()=>grid.Items.Count==0&&status.Text==window.Localization.Text("WinInventoryEmpty"));
            Assert.Equal(window.Localization.Text("WinInventoryEmpty"),status.Text);
            Assert.NotEqual(window.Localization.Text("WinInventoryFilterEmpty"),status.Text);
        }
        finally{window.Close();}
    });

    [Fact]
    public Task Findings_offer_cleanup_for_the_temp_volume_and_explain_dns_failure() => StaTest.RunAsync(() =>
    {
        var now=DateTimeOffset.UtcNow;
        var language=TestLocalization.Czech();
        var drive=Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))!.TrimEnd('\\');
        var view=new DashboardSnapshot(now,"Confirmation",false,false,null,null,null,
            [new(drive,5,100,now)],[],[],1,
            [new(Guid.NewGuid().ToString("N"),"Active","service_stopped",88,"High",now,1){AffectedService="Spooler"}],[],[],[])
        {
            NetworkChecks=new(now,true,[new("Gateway","Succeeded"),new("InternetIp","Succeeded"),new("DnsResolution","TimedOut")])
        };
        var dashboard=new DashboardController((_,_)=>ValueTask.FromResult(AdminProtocol.Reply(true,"overview",view)));
        var window=new MainWindow(dashboard,language,null,_=>new([]), utcNow: () => now);
        try
        {
            window.Show();
            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected=true;
            var finding=(TextBlock)window.FindName("WindowsDiagnosis");
            PumpUntil(()=>finding.Text.Contains("překlad názvů selhal",StringComparison.Ordinal));
            Assert.Contains("Samotné zastavení neprokazuje pád",finding.Text);
            Assert.Contains(language.Text("NetworkCheckSavedSampleFresh",string.Format(language.Culture, "{0:G} {0:zzz}", now.ToLocalTime()),"0"),finding.Text);
            Assert.Equal(Visibility.Visible,((Button)window.FindName("DiskCleanupAction")).Visibility);
            Assert.Equal(Visibility.Collapsed,((Button)window.FindName("ServiceRecoveryAction")).Visibility);
            Assert.Equal("Vypnout kontroly sítě",((Button)window.FindName("NetworkProbesAction")).Content);
        }
        finally{window.Close();}
    });

    [Theory]
    [InlineData(-30,"cs-CZ")]
    [InlineData(-30,"en")]
    [InlineData(-30,"de")]
    [InlineData(5,"cs-CZ")]
    public Task Cached_network_summary_labels_stale_or_future_measurements_without_showing_probe_results(int offsetMinutes,string culture) => StaTest.RunAsync(() =>
    {
        var now=DateTimeOffset.UtcNow;
        var checks=new ViewNetworkChecks(now.AddMinutes(offsetMinutes),true,
            [new("Gateway","Failed"),new("InternetIp","Failed"),new("DnsResolution","Failed")]);
        var view=Snapshot(now) with {NetworkChecks=checks};
        var dashboard=new DashboardController((_,_)=>ValueTask.FromResult(AdminProtocol.Reply(true,"overview",view)));
        var language=TestLocalization.Czech();
        language.SelectLanguage(culture);
        var window=new MainWindow(dashboard,language,null,_=>new([]));
        try
        {
            window.Show();
            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected=true;
            var finding=(TextBlock)window.FindName("WindowsDiagnosis");
            var sampleTime=string.Format(language.Culture, "{0:G} {0:zzz}", checks.AtUtc.ToLocalTime());
            var expectedKey=offsetMinutes<0?"NetworkCheckSavedSampleStale":"NetworkCheckSavedSampleUnknown";
            var expected=offsetMinutes<0
                ?language.Text(expectedKey,sampleTime,"AGE").Split("AGE",StringSplitOptions.None)[0]
                :language.Text(expectedKey,sampleTime);
            PumpUntil(()=>finding.Text.Contains(expected,StringComparison.Ordinal));
            Assert.Contains(expected,finding.Text);
            Assert.DoesNotContain(window.Localization.Text("NetworkProbeSummary",
                window.Localization.Text("NetworkProbeFailed"),window.Localization.Text("NetworkProbeFailed"),
                window.Localization.Text("NetworkProbeFailed")),finding.Text);
            Assert.DoesNotContain(window.Localization.Text("NetworkFindingGateway"),finding.Text);
        }
        finally{window.Close();}
    });

    [Fact]
    public Task Missing_saved_network_checks_are_not_described_as_a_healthy_connection() => StaTest.RunAsync(() =>
    {
        var now=DateTimeOffset.UtcNow;
        var view=Snapshot(now);
        var dashboard=new DashboardController((_,_)=>ValueTask.FromResult(AdminProtocol.Reply(true,"overview",view)));
        var window=new MainWindow(dashboard,TestLocalization.Czech(),null,_=>new([]));
        try
        {
            window.Show();
            ((TabItem)window.FindName("WindowsAdministrationTab")).IsSelected=true;
            var finding=(TextBlock)window.FindName("WindowsDiagnosis");
            PumpUntil(()=>finding.Text.Contains(window.Localization.Text("NetworkCheckNoSavedResult"),StringComparison.Ordinal));
            Assert.DoesNotContain(window.Localization.Text("NetworkFindingHealthy"),finding.Text);
            Assert.DoesNotContain(window.Localization.Text("NetworkProbeSummary",
                window.Localization.Text("NetworkProbePassed"),window.Localization.Text("NetworkProbePassed"),
                window.Localization.Text("NetworkProbePassed")),finding.Text);
        }
        finally{window.Close();}
    });

    private static DashboardSnapshot Snapshot(DateTimeOffset now) => new(now,"Confirmation",true,false,null,null,null,
        [],[],[],0,[],[],[],[]);

    private static DashboardSnapshot ConfirmationSnapshot(DateTimeOffset now, ViewIncident incident) => new(now,"Confirmation",false,false,
        new(now,10),new(now,20),new(now,60),[],[],[],1,[incident],[],[],[]);
}
