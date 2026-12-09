using HostAgent.Desktop;
using System.Windows.Input;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class DesktopModePolicyTests
{
    [Theory]
    [InlineData(Key.D1, 0)]
    [InlineData(Key.D2, 1)]
    [InlineData(Key.D3, 2)]
    [InlineData(Key.D4, 3)]
    [InlineData(Key.D5, 4)]
    [InlineData(Key.D6, 5)]
    [InlineData(Key.D7, 6)]
    [InlineData(Key.D8, 7)]
    public void Control_digit_selects_orbit_areas_in_map_order(Key key, int areaIndex)
    {
        Assert.Equal<int?>(areaIndex, MainWindow.OrbitAreaForShortcut(key, ModifierKeys.Control));
        Assert.Null(MainWindow.OrbitAreaForShortcut(key, ModifierKeys.None));
    }

    [Theory]
    [InlineData(DesktopMode.Standard)]
    [InlineData(DesktopMode.Developer)]
    public void Routes_fail_closed_and_tab_keys_stay_with_Wpf(DesktopMode mode)
    {
        Assert.False(DesktopModePolicy.CanNavigateTo(null, mode));
        Assert.False(DesktopModePolicy.CanNavigateTo((DesktopRoute)999, mode));
        Assert.Null(MainWindow.OrbitAreaForShortcut(Key.Tab, ModifierKeys.None));
        Assert.Null(MainWindow.OrbitAreaForShortcut(Key.Tab, ModifierKeys.Shift));
        Assert.True(MainWindow.IsLegacyTabShortcut(Key.Tab, ModifierKeys.Control));
        Assert.True(MainWindow.IsLegacyTabShortcut(Key.Tab, ModifierKeys.Control | ModifierKeys.Shift));
        Assert.False(MainWindow.IsLegacyTabShortcut(Key.Tab, ModifierKeys.None));
        Assert.True(MainWindow.IsRefreshShortcut(Key.F5, ModifierKeys.None));
        Assert.False(MainWindow.IsRefreshShortcut(Key.F5, ModifierKeys.Control));
    }

    [Theory]
    [InlineData(true,false,false)]
    [InlineData(false,true,false)]
    [InlineData(false,false,true)]
    public void A_pending_cli_guided_action_or_maintenance_window_blocks_mode_change(
        bool cliPending,bool guidedAction,bool maintenanceOpen)
        =>Assert.False(DesktopModePolicy.CanChangeMode(cliPending,guidedAction,maintenanceOpen));

    [Fact]
    public void Mode_can_change_when_no_action_is_in_flight()
        =>Assert.True(DesktopModePolicy.CanChangeMode(false,false,false));

    [Fact]
    public void Maintenance_is_developer_only_but_windows_inventory_is_readable_in_standard_mode()
    {
        Assert.True(DesktopModePolicy.IsDeveloperTab(DesktopRoute.Maintenance));
        Assert.False(DesktopModePolicy.IsDeveloperTab(DesktopRoute.WindowsTools));
        Assert.False(DesktopModePolicy.CanNavigateTo(DesktopRoute.Maintenance,DesktopMode.Standard));
        Assert.True(DesktopModePolicy.CanNavigateTo(DesktopRoute.WindowsTools,DesktopMode.Standard));
    }

    [Theory]
    [InlineData(DesktopRoute.Situation)]
    [InlineData(DesktopRoute.Events)]
    [InlineData(DesktopRoute.Recommendations)]
    [InlineData(DesktopRoute.System)]
    public void Standard_read_only_dashboard_tabs_remain_available(DesktopRoute route)
        =>Assert.False(DesktopModePolicy.IsDeveloperTab(route));
}
