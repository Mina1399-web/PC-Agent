using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class SituationSubsystemViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly ViewDataState Available = new("collector", Now, "available", null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Keyboard_outline_remains_visible_and_independent_of_map_and_list_selection(bool dark) =>
        StaTest.RunAsync(() =>
        {
            var loc = TestLocalization.CzechStandard();
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 800, Height = 650, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.ApplyToDialog(window, null);
            OrbitTheme.SetPalette(window, dark);
            try
            {
                view.Render(Snapshot(), loc, Now);
                window.Show();
                window.Activate();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var map = Choices(view, "Map");
                var list = Choices(view, "SubsystemList");
                var selectedMap = map[0];
                var nextMap = map[1];
                var selectedList = list[0];
                var nextList = list[1];
                var card = Assert.IsType<SolidColorBrush>(window.FindResource("CardBrush")).Color;

                Assert.True(selectedMap.Focus());
                AssertChoice(selectedMap, true, true, card);
                Assert.False(selectedList.IsVisible);
                RaisePreviewKey(selectedMap, Key.Right);
                AssertChoice(selectedMap, true, false, card);
                AssertChoice(nextMap, false, true, card);

                Find<ToggleButton>(view, "UseList").IsChecked = true;
                window.UpdateLayout();
                Assert.False(nextMap.IsVisible);
                Assert.Same(nextList, Keyboard.FocusedElement);
                AssertChoice(nextList, false, true, card);
                AssertChoice(selectedList, true, false, card);

                var title = Find<TextBlock>(view, "DetailTitle");
                var broughtIntoView = false;
                title.RequestBringIntoView += (_, _) => broughtIntoView = true;
                RaisePreviewKey(nextList, Key.Enter);
                Assert.Same(title, Keyboard.FocusedElement);
                Assert.True(broughtIntoView);
                AssertChoice(nextList, true, false, card);
                Assert.True(nextMap.IsChecked == true);
                var detail = Find<Border>(view, "Detail");
                window.UpdateLayout();
                var close = Assert.Single(VisualDescendants(detail).OfType<Button>());
                Assert.True(close.Focus());
                AssertChoice(nextList, true, false, card);
                RaisePreviewKey(close, Key.Escape);
                Assert.Equal(Visibility.Collapsed, detail.Visibility);
                Assert.Same(nextList, Keyboard.FocusedElement);
                AssertChoice(nextList, true, true, card);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("cs-CZ", false)]
    [InlineData("cs-CZ", true)]
    [InlineData("en", false)]
    [InlineData("en", true)]
    [InlineData("de", false)]
    [InlineData("de", true)]
    public Task Shared_detail_keeps_selection_and_publishes_controls_in_both_layouts(string language, bool dark) =>
        StaTest.RunAsync(() =>
        {
            using var preferences = new DesktopLocalizationTests.PreferencesFixture();
            var loc = new DesktopLocalization(preferences.Preferences, CultureInfo.GetCultureInfo(language));
            var view = new SituationSubsystemView();
            var window = new Window { Content = view, Width = 800, Height = 650, ShowInTaskbar = false };
            loc.Apply(window);
            OrbitTheme.SetPalette(window, dark);
            try
            {
                view.Render(Snapshot(), loc, Now);
                window.Show();
                window.UpdateLayout();
                var detail = Find<Border>(view, "Detail");
                Assert.Equal(Visibility.Collapsed, detail.Visibility);
                var map = Choices(view, "Map");
                var list = Choices(view, "SubsystemList");
                AssertEightIdentities(map, list);
                string[] labels = ["CPU", "RAM", "GPU", loc.Text("OrbitAreaDisksAndStorage"), loc.Text("Network"),
                    loc.Text("ProcessesAndServices"), loc.Text("OrbitAreaHardwareAndDevices"), loc.Text("OrbitAreaSecurityAndSystem")];
                Assert.Equal(labels, map.Select(System.Windows.Automation.AutomationProperties.GetName));
                Assert.Equal(labels, list.Select(System.Windows.Automation.AutomationProperties.GetName));
                var peer = new WindowAutomationPeer(window);
                Assert.Contains(Descendants(peer), item => item.GetAutomationControlType() == AutomationControlType.RadioButton &&
                    item.GetAutomationId() == "MapMemory" && item.GetName() == "RAM");

                var memoryMap = map[1];
                var memoryList = list[1];
                var cpuList = list[0];
                var memoryPeer = new RadioButtonAutomationPeer(memoryMap);
                Assert.IsAssignableFrom<ISelectionItemProvider>(memoryPeer.GetPattern(PatternInterface.SelectionItem)).Select();
                Assert.True(memoryList.IsChecked == true);
                Assert.Equal("RAM", Text(view, "DetailTitle"));
                Assert.Contains("0 %", Text(view, "DetailValue"));
                Assert.Equal(1, Grid.GetColumn(detail));

                window.Width = 500;
                window.UpdateLayout();
                Assert.Same(detail, Find<Border>(view, "Detail"));
                Assert.Equal(0, Grid.GetColumn(detail));
                Assert.Equal(1, Grid.GetRow(detail));
                Assert.Equal(2, Find<UniformGrid>(view, "SubsystemList").Columns);
                Assert.All(map, choice => Assert.False(choice.IsVisible));
                Assert.All(list, choice => Assert.True(choice.IsVisible));
                view.Render(null, loc, Now);
                Assert.True(memoryMap.IsChecked == true && memoryList.IsChecked == true);
                Assert.Equal(loc.Text("DataTrustUnknown"), Text(view, "DetailStatus"));
                Assert.Equal(loc.Text("SubsystemNoCurrentValue"), Text(view, "DetailValue"));
                view.Render(Snapshot(), loc, Now);
                cpuList.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(map[0].IsChecked == true);
                Assert.Equal("CPU", Text(view, "DetailTitle"));
                var toggle = Find<ToggleButton>(view, "ShowDetail");
                toggle.IsChecked = false;
                Assert.Equal(Visibility.Collapsed, detail.Visibility);
                toggle.IsChecked = true;
                Assert.Equal(Visibility.Visible, detail.Visibility);
                Assert.Equal("CPU", Text(view, "DetailTitle"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Source_status_controls_values_empty_lists_and_provenance() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView();
        var snapshot = Snapshot();
        var data = snapshot.DataState!;
        var missing = loc.Text("SubsystemNoCurrentValue");
        var valueName = "DetailValue";
        var statusName = "DetailStatus";

        view.Render(snapshot with { DataState = null }, loc, Now);
        Assert.Equal(loc.Text("DataTrustUnknown"), Text(view, statusName));
        Assert.Equal(missing, Text(view, valueName));
        view.Render(snapshot, loc, Now);
        Assert.Contains("0 %", Text(view, valueName));
        view.Render(snapshot with { Cpu = new(Now.AddSeconds(-1), 98) }, loc, Now);
        Assert.Equal(missing, Text(view, valueName));
        Assert.Contains(loc.Text("DataTrustInvalid"), Text(view, statusName));

        var denied = new ViewDataState("cpu-memory", Now.AddMinutes(-4), "unavailable", "access_denied");
        view.Render(snapshot with { DataState = data with { Cpu = denied } }, loc, Now);
        Assert.Contains(loc.Text("DataTrustAccessDenied"), Text(view, statusName));
        Assert.Contains("cpu-memory", Text(view, statusName));
        Assert.Equal(missing, Text(view, valueName));
        view.Render(snapshot with { DataState = data with { Cpu = Available with { AtUtc = Now.AddMinutes(-4) } } }, loc, Now);
        Assert.Contains(loc.Text("DataTrustStale"), Text(view, statusName));
        Assert.Equal(missing, Text(view, valueName));
        view.Render(snapshot with { DataState = data with { Cpu = Available with { AtUtc = Now.AddSeconds(1) } } }, loc, Now);
        Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, statusName));
        Assert.Equal(missing, Text(view, valueName));

        var list = Choices(view, "SubsystemList");
        list[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        view.Render(snapshot, loc, Now);
        Assert.Equal(loc.Text("DataTrustEmpty"), Text(view, valueName));
        var partial = Available with { Status = "partial", Reason = "incomplete_sample" };
        view.Render(snapshot with { DataState = data with { Disks = partial } }, loc, Now);
        Assert.Contains(loc.Text("DataTrustPartial"), Text(view, statusName));
        Assert.Equal(missing, Text(view, valueName));
        view.Render(snapshot with { DataState = data with { Disks = partial }, Disks = [new("C:", 0, 1024, Now)] }, loc, Now);
        Assert.Contains(loc.Text("SubsystemExcerpt"), Text(view, valueName));
        Assert.Contains("C:", Text(view, valueName));
        Assert.Contains("0 B", Text(view, valueName));
        Assert.Contains("1 KiB", Text(view, valueName));
        list[4].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(loc.Text("NetworkActiveAdaptersThisDoesNotVerifyInternetAccess", 0), Text(view, valueName));
        list[5].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Contains(loc.Text("DataTrustEmpty"), Text(view, valueName));
        Assert.Contains(loc.Text("WinInventoryProcesses"), Text(view, statusName));
        Assert.Contains(loc.Text("WinToolServices"), Text(view, statusName));
        view.Render(snapshot with { DataState = data with { Processes = denied } }, loc, Now);
        Assert.Contains(loc.Text("DataTrustAccessDenied"), Text(view, statusName));
        Assert.Contains(loc.Text("SubsystemNoCurrentValue"), Text(view, valueName));
    });

    [Fact]
    public Task Short_viewport_uses_all_eight_list_choices_and_preserves_the_open_detail() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView();
        var viewport = new ScrollViewer { Content = view, Height = 565 };
        var window = new Window { Content = viewport, Width = 900, Height = 650, ShowInTaskbar = false };
        loc.Apply(window);
        OrbitTheme.SetPalette(window, false);
        try
        {
            view.Render(Snapshot(), loc, Now);
            window.Show();
            window.Activate();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var map = Choices(view, "Map");
            var list = Choices(view, "SubsystemList");
            var detail = Find<Border>(view, "Detail");
            AssertEightIdentities(map, list);
            Assert.All(map, choice => Assert.True(choice.IsVisible));
            Assert.True(map[7].Focus());
            RaisePreviewKey(map[7], Key.Space);
            var title = Find<TextBlock>(view, "DetailTitle");
            Assert.Same(title, Keyboard.FocusedElement);
            Assert.Equal(1, Grid.GetColumn(detail));

            viewport.Height = 300;
            window.UpdateLayout();
            Assert.All(map, choice => Assert.False(choice.IsVisible));
            Assert.All(list, choice => Assert.True(choice.IsVisible));
            Assert.Same(detail, Find<Border>(view, "Detail"));
            Assert.Equal(Visibility.Visible, detail.Visibility);
            Assert.Equal(0, Grid.GetColumn(detail));
            Assert.Equal(1, Grid.GetRow(detail));
            Assert.True(list[7].IsChecked == true);
            Assert.Equal(loc.Text("OrbitAreaSecurityAndSystem"), Text(view, "DetailTitle"));
            Assert.Same(title, Keyboard.FocusedElement);
            view.Render(Snapshot(), loc, Now);
            Assert.Same(title, Keyboard.FocusedElement);

            RaisePreviewKey(title, Key.Escape);
            Assert.Equal(Visibility.Collapsed, detail.Visibility);
            Assert.Same(list[7], Keyboard.FocusedElement);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Unsupported_areas_and_stale_summary_remain_explicitly_unknown() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView();
        var snapshot = Snapshot();
        view.Render(snapshot, loc, Now);
        Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "CenterAgent"));
        Assert.Contains(loc.Text("DataTrustPartial"), Text(view, "CenterCollection"));
        Assert.DoesNotContain("0", Text(view, "CenterCollection"));

        var list = Choices(view, "SubsystemList");
        foreach (var index in new[] { 2, 6, 7 })
        {
            list[index].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(loc.Text("DataTrustUnknown"), Text(view, "DetailStatus"));
            Assert.Equal(loc.Text("SubsystemNoCurrentValue"), Text(view, "DetailValue"));
        }

        view.Render(snapshot with { GeneratedAtUtc = Now.AddMinutes(-4) }, loc, Now);
        Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "CenterCollection"));
    });

    [Fact]
    public Task Collection_summary_requires_a_usable_value_with_matching_provenance() => StaTest.RunAsync(() =>
    {
        var loc = TestLocalization.CzechStandard();
        var view = new SituationSubsystemView();
        var unknown = new ViewDataState("collector", null, "unknown", "missing_sample");
        var snapshot = Snapshot() with
        {
            DataState = new(Available, unknown, unknown, unknown, unknown, unknown, unknown)
        };
        var cpu = Choices(view, "SubsystemList")[0];

        view.Render(snapshot with { Cpu = new(Now, 101) }, loc, Now);
        Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "CenterCollection"));
        Assert.Equal(loc.Text("DataTrustUnavailable"), cpu.Tag);
        view.Render(snapshot with { Cpu = new(Now.AddSeconds(-1), 0) }, loc, Now);
        Assert.Contains(loc.Text("DataTrustUnknown"), Text(view, "CenterCollection"));
        Assert.Equal(loc.Text("DataTrustUnavailable"), cpu.Tag);
        view.Render(snapshot, loc, Now);
        Assert.Contains(loc.Text("DataTrustPartial"), Text(view, "CenterCollection"));
        Assert.Equal(loc.Text("DataTrustAvailable"), cpu.Tag);
    });

    private static RadioButton[] Choices(SituationSubsystemView view, string panel) =>
        Find<Panel>(view, panel).Children.OfType<RadioButton>().ToArray();

    private static void AssertEightIdentities(RadioButton[] map, RadioButton[] list)
    {
        string[] ids = ["Cpu", "Memory", "Gpu", "Disks", "Network", "Processes", "Hardware", "Security"];
        Assert.Equal(ids.Select(id => "Map" + id), map.Select(System.Windows.Automation.AutomationProperties.GetAutomationId));
        Assert.Equal(ids.Select(id => "SubsystemList" + id), list.Select(System.Windows.Automation.AutomationProperties.GetAutomationId));
    }

    private static DashboardSnapshot Snapshot() => new(Now, "Shadow", true, false,
        new(Now, 0), new(Now, 0), null, [], [], [], 0, [], [], [], [])
    {
        DataState = new(Available, Available, Available, Available, Available, Available, Available)
    };

    private static T Find<T>(SituationSubsystemView view, string name) => Assert.IsAssignableFrom<T>(view.FindName(name));
    private static string Text(SituationSubsystemView view, string name) => Find<TextBlock>(view, name).Text;

    private static IEnumerable<AutomationPeer> Descendants(AutomationPeer peer) =>
        (peer.GetChildren() ?? []).SelectMany(child => new[] { child }.Concat(Descendants(child)));

    private static void RaisePreviewKey(UIElement target, Key key)
    {
        var source = Assert.IsAssignableFrom<PresentationSource>(PresentationSource.FromVisual(target));
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });
    }

    private static void AssertChoice(RadioButton choice, bool selected, bool focused, Color card)
    {
        choice.UpdateLayout();
        Assert.Equal(selected, choice.IsChecked == true);
        var outline = Assert.Single(VisualDescendants(choice).OfType<Control>(),
            control => control.Name == "KeyboardFocusOutline");
        Assert.Equal(focused, outline.IsVisible);
        if (!focused) return;

        var shape = Assert.Single(VisualDescendants(outline).OfType<Rectangle>());
        Assert.True(shape.IsVisible && shape.RenderSize.Width > 0 && shape.RenderSize.Height > 0);
        Assert.True(shape.StrokeThickness >= 2 && shape.StrokeDashArray.Count > 0);
        var stroke = Assert.IsType<SolidColorBrush>(shape.Stroke);
        Assert.Equal(byte.MaxValue, stroke.Color.A);
        Assert.Equal(1, stroke.Opacity);
        Assert.True(Contrast(stroke.Color, card) >= 4.5, "Focus outline must contrast with its card.");
    }

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in VisualDescendants(child)) yield return descendant;
        }
    }

    private static double Contrast(Color a, Color b)
    {
        static double Linear(byte value)
        {
            var channel = value / 255d;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color color) => 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        var first = Luminance(a);
        var second = Luminance(b);
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }
}
