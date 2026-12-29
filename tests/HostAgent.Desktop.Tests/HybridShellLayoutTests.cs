using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using System.Windows.Media;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Desktop;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Desktop.Tests;

// Hybrid shell nav bar, Situation tiles and route gating; fake dashboard reply only.
public sealed class HybridShellLayoutTests
{
    private static readonly DesktopRoute[] Routes =
    [DesktopRoute.Situation, DesktopRoute.Events, DesktopRoute.Recommendations,
     DesktopRoute.System, DesktopRoute.Maintenance, DesktopRoute.WindowsTools];

    private static readonly string[] ShellButtons =
    ["ShellNavSituationButton", "ShellNavEventsButton", "ShellNavRecommendationsButton",
     "ShellNavSystemButton", "ShellNavMaintenanceButton", "ShellNavWindowsToolsButton"];

    private static readonly string[] TileButtons =
    ["SituationActionSituation", "SituationActionEvents", "SituationActionRecommendations",
     "SituationActionSystem", "SituationActionMaintenance", "SituationActionWindowsTools"];

    [Fact]
    public Task Shell_nav_and_situation_tiles_expose_the_six_routes_with_localized_names() =>
        WithWindow((window, _) =>
    {
        var shell = Assert.IsType<WrapPanel>(window.FindName("ShellNavigation"));
        var tiles = Assert.IsType<WrapPanel>(window.FindName("SituationActions"));
        var tabs = Tabs(window);
        AssertButtons(shell, ShellButtons, tabs);
        AssertButtons(tiles, TileButtons, tabs);
        var dashboard = Assert.IsType<StackPanel>(tiles.Parent);
        var metrics = Assert.IsType<UniformGrid>(window.FindName("MetricsGrid"));
        var subsystem = Assert.IsType<SituationSubsystemView>(window.FindName("SubsystemView"));
        var metricsIndex = dashboard.Children.IndexOf(metrics);
        var tileIndex = dashboard.Children.IndexOf(tiles);
        var subsystemIndex = dashboard.Children.IndexOf(subsystem);
        Assert.True(metricsIndex >= 0 && metricsIndex < tileIndex && tileIndex < subsystemIndex);
    });

    [Fact]
    public Task Shell_nav_buttons_share_the_tab_gating_and_select_the_active_route() =>
        WithWindow((window, _) =>
    {
        var tabs = Tabs(window);
        var buttons = ShellButtons.Select(name => Assert.IsType<Button>(window.FindName(name))).ToArray();
        var tiles = TileButtons.Select(name => Assert.IsType<Button>(window.FindName(name))).ToArray();
        var items = tabs.Items.Cast<TabItem>().ToArray();
        Assert.Equal(Routes.Length, items.Length);
        for (var index = 0; index < items.Length; index++)
        {
            Assert.Equal(Routes[index], Assert.IsType<DesktopRoute>(items[index].Tag));
            Assert.Equal(items[index].IsEnabled, buttons[index].IsEnabled);
            Assert.Equal(items[index].IsEnabled, tiles[index].IsEnabled);
        }
        Assert.False(buttons[4].IsEnabled);
        buttons[4].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Drain();
        Assert.Equal(0, tabs.SelectedIndex);

        // Every Standard-accessible route remains reachable; Maintenance remains gated.
        foreach (var routeIndex in new[] { 1, 2, 3, 5, 0 })
        {
            Assert.True(buttons[routeIndex].IsEnabled);
            buttons[routeIndex].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => tabs.SelectedIndex == routeIndex);
            Drain();
            Assert.True(items[routeIndex].IsSelected);
            var selectedBrush = Assert.IsType<SolidColorBrush>(window.FindResource("SelectedBrush"));
            Assert.Equal(selectedBrush.Color, Assert.IsType<SolidColorBrush>(buttons[routeIndex].Background).Color);
            Assert.Single(items, item => item.IsSelected);
        }
    });

    [Fact]
    public Task Enabled_situation_tile_navigates_and_disabled_tile_does_not() =>
        WithWindow((window, _) =>
    {
        var tabs = Tabs(window);
        var eventsTile = Assert.IsType<Button>(window.FindName("SituationActionEvents"));
        Assert.True(eventsTile.IsEnabled);
        eventsTile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Drain();
        Assert.Equal(1, tabs.SelectedIndex);

        var maintenanceTile = Assert.IsType<Button>(window.FindName("SituationActionMaintenance"));
        Assert.False(maintenanceTile.IsEnabled);
        Assert.True(maintenanceTile.Focusable);
        maintenanceTile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Drain();
        Assert.Equal(1, tabs.SelectedIndex);
    });

    private static TabControl Tabs(MainWindow window) =>
        Assert.IsType<TabControl>(window.FindName("DashboardTabs"));

    private static void AssertButtons(WrapPanel panel, string[] names, TabControl tabs)
    {
        var items = tabs.Items.Cast<TabItem>().ToArray();
        Assert.Equal(Routes.Length, panel.Children.Count);
        for (var index = 0; index < names.Length; index++)
        {
            var button = Assert.IsType<Button>(panel.Children[index]);
            Assert.Equal(names[index], button.Name);
            Assert.Equal(Routes[index], Assert.IsType<DesktopRoute>(button.Tag));
            var label = AutomationProperties.GetName(button);
            Assert.False(string.IsNullOrWhiteSpace(label));
            Assert.Equal(AutomationProperties.GetName(items[index]), label);
            Assert.True(button.Focusable);
        }
    }

    private static Task WithWindow(Action<MainWindow, FakeView> check) => StaTest.RunAsync(() =>
    {
        MainWindow? window = null;
        try
        {
            var view = new FakeView();
            window = new MainWindow(new DashboardController(view.Send), TestLocalization.CzechStandard(), null,
                _ => new WindowsInventory([]), () => true);
            window.Show();
            PumpUntil(() => ((TextBlock)window.FindName("CpuText")).Text.Contains("42"));
            check(window, view);
        }
        finally { window?.Close(); }
    });

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The shell did not render in time.");
            Drain();
        }
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

    private sealed class FakeView
    {
        public ViewIncident Incident { get; } = new(Guid.NewGuid().ToString("N"), "Active", "memory_pressure", 80, "High", DateTimeOffset.UtcNow, 1);
        public DashboardSnapshot Snapshot { get; }

        public FakeView()
        {
            var now = DateTimeOffset.UtcNow;
            Snapshot = new(now, "Shadow", true, false, new(now, 42), new(now, 64), new(now, 7200), [],
                [new(42, "OriginalInstance", 0, 1024) { StartTimeUtcTicks = 100 }], [], 1, [Incident], [], [], []);
        }

        public ValueTask<byte[]> Send(byte[] bytes, CancellationToken token)
        {
            var request = ViewProtocol.Parse(bytes);
            if (request.Command is "disk-history" or "network-diagnostics" or "investigate")
                return new(new TaskCompletionSource<byte[]>().Task);
            return ValueTask.FromResult(request.Command switch
            {
                "overview" => AdminProtocol.Reply(true, "overview", Snapshot),
                "process-load" => AdminProtocol.Reply(false, "view_unavailable"),
                "history" => AdminProtocol.Reply(true, "history", System.Array.Empty<ViewMetric>()),
                "defender-status" => AdminProtocol.Reply(false, "view_unavailable"),
                "firewall-posture" => AdminProtocol.Reply(false, "view_unavailable"),
                _ => AdminProtocol.Reply(false, "view_unavailable")
            });
        }
    }
}
