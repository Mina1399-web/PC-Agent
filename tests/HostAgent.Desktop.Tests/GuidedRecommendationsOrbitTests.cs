using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using HostAgent.Desktop;
using HostAgent.GuidedRecommendations;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class GuidedRecommendationsOrbitTests
{
    [Theory]
    [InlineData(GuidedLanguage.Czech)]
    [InlineData(GuidedLanguage.English)]
    [InlineData(GuidedLanguage.German)]
    public async Task Synthetic_preview_receipt_is_localized_and_never_claims_product_action(GuidedLanguage language)
    {
        await StaTest.RunAsync(() =>
        {
            var window = new GuidedRecommendationsWindow(language);
            try
            {
                window.Show();
                Assert.Equal(GuidedTextCatalog.Text(language, "app.title"), window.Title);

                var simulate = Assert.IsType<Button>(window.FindName("SimulateButton"));
                Assert.True(simulate.IsEnabled);
                simulate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                var receiptPanel = Assert.IsType<Border>(window.FindName("ReceiptPanel"));
                Assert.Equal(Visibility.Visible, receiptPanel.Visibility);
                Assert.Equal(GuidedTextCatalog.Text(language, "receipt.safety"),
                    Assert.IsType<TextBlock>(window.FindName("ReceiptSafety")).Text);
                Assert.Equal(string.Format(CultureInfo.CurrentCulture,
                        GuidedTextCatalog.Text(language, "receipt.productAction"),
                        GuidedTextCatalog.Text(language, "value.no")),
                    Assert.IsType<TextBlock>(window.FindName("ReceiptProductAction")).Text);
                Assert.Equal(string.Format(CultureInfo.CurrentCulture,
                        GuidedTextCatalog.Text(language, "receipt.repair"),
                        GuidedTextCatalog.Text(language, "value.no")),
                    Assert.IsType<TextBlock>(window.FindName("ReceiptRepair")).Text);
            }
            finally
            {
                window.Close();
            }
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Orbit_button_opens_guided_preview_without_replacing_existing_recommendations_route()
    {
        await StaTest.RunAsync(() =>
        {
            var view = new SituationSubsystemView();
            var guidedRequests = 0;
            DesktopRoute? requestedRoute = null;
            view.GuidedRecommendationsRequested = () => guidedRequests++;
            view.OrbitCenterRequested = route => requestedRoute = route;

            Assert.IsType<Button>(view.FindName("OrbitGuidedRecommendationsAction"));
            Assert.IsType<Button>(view.FindName("OrbitCenterRecommendationsAction"));
            Assert.IsType<Button>(view.FindName("OrbitCenterIncidentsAction"));

            Assert.IsType<Button>(view.FindName("OrbitGuidedRecommendationsAction"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Equal(1, guidedRequests);
            Assert.Null(requestedRoute);

            Assert.IsType<Button>(view.FindName("OrbitCenterRecommendationsAction"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(DesktopRoute.Recommendations, requestedRoute);
            Assert.Equal(1, guidedRequests);
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Changing_language_preserves_selected_recommendation_and_updates_its_detail()
    {
        await StaTest.RunAsync(() =>
        {
            var window = new GuidedRecommendationsWindow(GuidedLanguage.English);
            try
            {
                window.Show();
                var codeBefore = Assert.IsType<TextBlock>(window.FindName("CodeValue")).Text;
                Assert.Equal(GuidedTextCatalog.Text(GuidedLanguage.English, "narrative.sustained_cpu.title"),
                    Assert.IsType<TextBlock>(window.FindName("SelectedTitle")).Text);

                Assert.IsType<ComboBox>(window.FindName("LanguageSelector")).SelectedIndex = (int)GuidedLanguage.German;

                Assert.Equal(codeBefore, Assert.IsType<TextBlock>(window.FindName("CodeValue")).Text);
                Assert.Equal(GuidedTextCatalog.Text(GuidedLanguage.German, "narrative.sustained_cpu.title"),
                    Assert.IsType<TextBlock>(window.FindName("SelectedTitle")).Text);
            }
            finally
            {
                window.Close();
            }
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void Orbit_button_label_is_available_in_each_supported_language(string language)
    {
        var text = DesktopLocalization.Text(CultureInfo.GetCultureInfo(language), "OrbitOpenGuidedRecommendations");
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.NotEqual("OrbitOpenGuidedRecommendations", text);
    }
}
