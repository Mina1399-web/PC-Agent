using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using HostAgent.Core.Dashboard;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class DialogThemeParityTests
{
    [Fact]
    public Task Automation_dialog_uses_owner_palette_and_updates_when_owner_switches() => StaTest.RunAsync(() =>
    {
        var owner = new MainWindow(
            new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "unavailable"))),
            TestLocalization.CzechStandard(), null, _ => new WindowsInventory([]));
        try
        {
            owner.Show();
            var themeButton = Assert.IsType<Button>(owner.FindName("ThemeButton"));
            // Toggle via the real owner route; the initial palette may be light or dark.
            if (!owner.Resources.MergedDictionaries.Any(dictionary =>
                    dictionary.Source?.OriginalString.EndsWith("/OrbitDark.xaml", StringComparison.Ordinal) == true))
                themeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains(owner.Resources.MergedDictionaries, dictionary =>
                dictionary.Source?.OriginalString.EndsWith("/OrbitDark.xaml", StringComparison.Ordinal) == true);
            var subsystem = Assert.IsType<SituationSubsystemView>(owner.FindName("SubsystemView"));
            Assert.IsType<Button>(subsystem.FindName("OrbitAutomationSimulationButton"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialog = Assert.Single(owner.OwnedWindows.OfType<AutomationSimulationWindow>());
            Assert.True(dialog.IsVisible);
            AssertAutomationPalette(owner, dialog);

            // ThemeClick must update the already open modeless dialog, not just future dialogs.
            var initial = ColorOf(owner.FindResource("CanvasBrush"));
            themeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.NotEqual(initial, ColorOf(owner.FindResource("CanvasBrush")));
            AssertAutomationPalette(owner, dialog);
            dialog.Close();
        }
        finally { owner.Close(); }
    });

    [Fact]
    public Task Dialog_grid_and_expander_update_semantic_brushes() => StaTest.RunAsync(() =>
    {
        var window = new Window { Width = 480, Height = 300, ShowInTaskbar = false };
        try
        {
            OrbitTheme.ApplyToDialog(window, null);
            var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, Height = 160 };
            grid.Columns.Add(new DataGridTextColumn { Header = "Synthetic", Binding = new System.Windows.Data.Binding(".") });
            grid.ItemsSource = new[] { "one", "two" };
            var heading = new Expander { Header = "Technical details" };
            var panel = new StackPanel();
            panel.Children.Add(heading);
            panel.Children.Add(grid);
            window.Content = panel;
            window.Show();
            foreach (var dark in new[] { false, true, false })
            {
                OrbitTheme.SetPalette(window, dark);
                grid.SelectedIndex = 0;
                window.UpdateLayout();
                AssertBrush(window, "InkBrush", heading.Foreground);
                AssertBrush(window, "InkBrush", grid.Foreground);
                AssertBrush(window, "CardBrush", grid.Background);
                AssertBrush(window, "CardBrush", grid.RowBackground);
                AssertBrush(window, "AlternateBrush", grid.AlternatingRowBackground);
                var header = Descendants<DataGridColumnHeader>(grid).First(h => Equals(h.Content, "Synthetic"));
                AssertBrush(window, "CanvasBrush", header.Background);
                AssertBrush(window, "MutedBrush", header.Foreground);
                var row = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));
                AssertBrush(window, "SelectedBrush", row.Background);
                AssertBrush(window, "RailTextBrush", row.Foreground);
            }
        }
        finally { window.Close(); }
    });

    private static void AssertAutomationPalette(Window owner, AutomationSimulationWindow dialog)
    {
        dialog.UpdateLayout();
        AssertBrush(owner, "CanvasBrush", dialog.Background);
        AssertBrush(owner, "InkBrush", dialog.Foreground);
        AssertBrush(owner, "CardBrush", Assert.IsType<Border>(dialog.FindName("AutomationHeader")).Background);
        AssertBrush(owner, "InkBrush", Assert.IsType<TextBlock>(dialog.FindName("TitleText")).Foreground);
        AssertBrush(owner, "InkBrush", Assert.IsType<GroupBox>(dialog.FindName("ResultGroup")).Foreground);
    }

    private static void AssertBrush(Window owner, string key, Brush actual) =>
        Assert.Equal(ColorOf(owner.FindResource(key)), ColorOf(actual));

    private static Color ColorOf(object value) => Assert.IsType<SolidColorBrush>(value).Color;

    private static System.Collections.Generic.IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T found) yield return found;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
