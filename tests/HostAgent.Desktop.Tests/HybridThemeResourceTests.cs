using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class HybridThemeResourceTests
{
    private static readonly string[] RequiredKeys =
    {
        "CanvasBrush", "CardBrush", "InkBrush", "MutedBrush", "AccentBrush", "AccentInkBrush",
        "LineBrush", "InputBorderBrush", "RailBrush", "RailTextBrush", "SelectedBrush",
        "HoverBrush", "AlternateBrush", "GreenBrush", "GreenSurfaceBrush", "WarningBrush",
        "WarningSurfaceBrush", "ErrorBrush", "ErrorSurfaceBrush", "InfoBrush", "InfoSurfaceBrush",
        "RamBrush"
    };

    private static readonly string[] StatusPaletteKeys =
    {
        "GreenBrush", "GreenSurfaceBrush", "WarningBrush", "WarningSurfaceBrush",
        "ErrorBrush", "ErrorSurfaceBrush", "InfoBrush", "InfoSurfaceBrush"
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Palette_exposes_every_contract_key_as_solid_brush(bool dark) =>
        StaTest.RunAsync(() =>
        {
            var palette = LoadPalette(dark);
            foreach (var key in RequiredKeys)
            {
                Assert.True(palette.Contains(key), $"{Name(dark)} is missing required brush key '{key}'.");
                Assert.IsType<SolidColorBrush>(palette[key]);
            }
        });

    [Fact]
    public Task Light_and_dark_palettes_have_identical_key_parity() =>
        StaTest.RunAsync(() =>
        {
            var light = LoadPalette(false).Keys.Cast<object>().Select(AsString).OrderBy(key => key, StringComparer.Ordinal).ToArray();
            var dark = LoadPalette(true).Keys.Cast<object>().Select(AsString).OrderBy(key => key, StringComparer.Ordinal).ToArray();
            Assert.Equal(light, dark);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Controls_dictionary_resolves_focus_ring_and_primary_button(bool dark) =>
        StaTest.RunAsync(() =>
        {
            var dictionary = LoadControls();
            Assert.IsType<Style>(dictionary["FocusRing"]);
            Assert.IsType<Style>(dictionary["PrimaryButton"]);

            // The palette a dialog inherits must resolve every DynamicResource the controls use.
            var palette = LoadPalette(dark);
            foreach (var key in new[] { "AccentBrush", "InkBrush", "AccentInkBrush", "CardBrush", "AlternateBrush", "LineBrush", "MutedBrush", "InputBorderBrush" })
                Assert.True(palette.Contains(key), $"Controls reference '{key}' which is absent from {Name(dark)}.");
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Status_colors_keep_distinct_hue_semantics(bool dark) =>
        StaTest.RunAsync(() =>
        {
            var palette = LoadPalette(dark);
            var fg = StatusPaletteKeys.Where(key => !key.EndsWith("SurfaceBrush", StringComparison.Ordinal))
                .ToDictionary(key => key, key => BrushColor(palette, key));
            var surface = StatusPaletteKeys.Where(key => key.EndsWith("SurfaceBrush", StringComparison.Ordinal))
                .ToDictionary(key => key, key => BrushColor(palette, key));

            // Success, warning, error and info must be visually distinguishable, not reuse one hue.
            var distinct = fg.Values.Select(color => color.ToString()).Distinct(StringComparer.Ordinal).Count();
            Assert.Equal(fg.Count, distinct);
            Assert.Equal(surface.Count, surface.Values.Select(color => color.ToString()).Distinct(StringComparer.Ordinal).Count());

            // Green reads greener than warning, warning reads redder than green, error is the red family, info is blue.
            Assert.True(Hue(fg["GreenBrush"]) is > 120 and < 190, "Success foreground is not green-dominant.");
            Assert.True(Hue(fg["WarningBrush"]) is >= 20 and < 60, "Warning foreground is not amber-dominant.");
            Assert.True(Blue(fg["InfoBrush"]) > Red(fg["InfoBrush"]), "Info foreground is not blue-dominant.");
            Assert.True(Red(fg["ErrorBrush"]) > Green(fg["ErrorBrush"]), "Error foreground is not red-dominant.");

            foreach (var key in fg.Keys)
                Assert.True(Contrast(fg[key], surface[key.Replace("Brush", "SurfaceBrush")]) >= 4.5,
                    $"{Name(dark)} {key} lacks 4.5:1 contrast against its status surface.");
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Primary_text_and_interactive_foregrounds_meet_contrast(bool dark) =>
        StaTest.RunAsync(() =>
        {
            var palette = LoadPalette(dark);
            var ink = BrushColor(palette, "InkBrush");
            var muted = BrushColor(palette, "MutedBrush");
            var accent = BrushColor(palette, "AccentBrush");
            var accentInk = BrushColor(palette, "AccentInkBrush");
            var card = BrushColor(palette, "CardBrush");
            var canvas = BrushColor(palette, "CanvasBrush");
            var selected = BrushColor(palette, "SelectedBrush");
            var railText = BrushColor(palette, "RailTextBrush");

            foreach (var background in new[] { card, canvas })
            {
                Assert.True(Contrast(ink, background) >= 7.0, $"{Name(dark)} primary text not high contrast.");
                Assert.True(Contrast(muted, background) >= 4.5, $"{Name(dark)} secondary text below 4.5:1.");
                Assert.True(Contrast(accent, background) >= 4.5, $"{Name(dark)} accent text below 4.5:1.");
            }

            // Selected rows/banners pair RailTextBrush over SelectedBrush.
            Assert.True(Contrast(railText, selected) >= 4.5, $"{Name(dark)} selected foreground unreadable.");
            // Primary button pairs AccentInkBrush over AccentBrush (AccentInkBrush is not body text).
            Assert.True(Contrast(accentInk, accent) >= 4.5, $"{Name(dark)} primary button ink below 4.5:1.");
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Light_and_dark_share_structural_roles_across_themes(bool dark) =>
        StaTest.RunAsync(() =>
        {
            var palette = LoadPalette(dark);
            var canvas = Luminance(BrushColor(palette, "CanvasBrush"));
            var card = Luminance(BrushColor(palette, "CardBrush"));
            if (dark)
            {
                Assert.True(canvas < 0.05, "Dark canvas should be a deep graphite base.");
                Assert.True(card > canvas, "Dark cards should sit above the base.");
            }
            else
            {
                Assert.True(canvas > 0.8, "Light canvas should be a bright ivory base.");
                Assert.True(card >= canvas, "Light cards should be at least as bright as the base.");
            }
        });

    [Fact]
    public Task TextBox_keeps_system_selection_and_updates_palette_in_same_window() =>
        StaTest.RunAsync(() =>
        {
            var window = new Window { Width = 260, Height = 110, ShowInTaskbar = false };
            try
            {
                OrbitTheme.ApplyToDialog(window, null);
                var box = new TextBox { Text = "Synthetic selection sample" };
                window.Content = box;
                window.Show();
                box.SelectAll();
                foreach (var dark in new[] { false, true, false })
                {
                    OrbitTheme.SetPalette(window, dark);
                    window.UpdateLayout();
                    var palette = window.Resources.MergedDictionaries.Single(dictionary =>
                        dictionary.Source?.OriginalString.EndsWith(dark ? "/OrbitDark.xaml" : "/OrbitLight.xaml", StringComparison.Ordinal) == true);
                    Assert.Equal(BrushColor(palette, "CardBrush"), Assert.IsType<SolidColorBrush>(box.Background).Color);
                    Assert.Equal(BrushColor(palette, "InkBrush"), Assert.IsType<SolidColorBrush>(box.Foreground).Color);
                    var selectionSource = DependencyPropertyHelper.GetValueSource(box, TextBoxBase.SelectionBrushProperty);
                    Assert.NotEqual(BaseValueSource.Style, selectionSource.BaseValueSource);
                    Assert.NotEqual(BaseValueSource.StyleTrigger, selectionSource.BaseValueSource);
                    Assert.Equal(box.Text, box.SelectedText);
                }
            }
            finally { window.Close(); }
        });
    private static ResourceDictionary LoadPalette(bool dark) => LoadViaWindow(dark, controls: false);

    private static ResourceDictionary LoadControls() => LoadViaWindow(dark: false, controls: true);

    private static ResourceDictionary LoadViaWindow(bool dark, bool controls)
    {
        var window = new Window();
        try
        {
            OrbitTheme.ApplyToDialog(window, null);
            OrbitTheme.SetPalette(window, dark);
            return window.Resources.MergedDictionaries.Single(dictionary =>
                dictionary.Source?.OriginalString.EndsWith(controls ? "/OrbitControls.xaml" : dark ? "/OrbitDark.xaml" : "/OrbitLight.xaml", StringComparison.Ordinal) == true);
        }
        finally { window.Close(); }
    }

    private static string Name(bool dark) => dark ? "OrbitDark" : "OrbitLight";

    private static string AsString(object key) => (string)key;

    private static Color BrushColor(ResourceDictionary dictionary, string key) =>
        Assert.IsType<SolidColorBrush>(dictionary[key]).Color;

    private static double Contrast(Color a, Color b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        var hi = Math.Max(la, lb);
        var lo = Math.Min(la, lb);
        return (hi + 0.05) / (lo + 0.05);
    }

    private static double Luminance(Color color) =>
        0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);

    private static double Channel(byte value)
    {
        var s = value / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    private static int Red(Color color) => color.R;
    private static int Green(Color color) => color.G;
    private static int Blue(Color color) => color.B;

    private static double Hue(Color color)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        if (delta == 0) return 0;
        double hue;
        if (max == r) hue = 60 * (((g - b) / delta) % 6);
        else if (max == g) hue = 60 * (((b - r) / delta) + 2);
        else hue = 60 * (((r - g) / delta) + 4);
        return hue < 0 ? hue + 360 : hue;
    }
}
