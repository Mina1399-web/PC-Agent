using System;
using System.Globalization;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows;
using HostAgent.Desktop;
using HostAgent.IncidentReportCenter;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class IncidentReportCenterUiTests
{
    [Theory]
    [InlineData("en", "Incident report preview", "Simulated result: confirmed. No file was written.", "Cancelled. No file was written.")]
    [InlineData("cs-CZ", "Náhled hlášení incidentu", "Simulovaný výsledek: potvrzeno. Nebyl zapsán žádný soubor.", "Zrušeno. Nebyl zapsán žádný soubor.")]
    [InlineData("de", "Vorschau des Incident-Berichts", "Simuliertes Ergebnis: bestätigt. Es wurde keine Datei geschrieben.", "Abgebrochen. Es wurde keine Datei geschrieben.")]
    public Task Incident_report_center_shows_only_synthetic_minimized_preview_and_simulates_outcomes(
        string language, string expectedHeading, string expectedConfirmed, string expectedCancelled) =>
        StaTest.RunAsync(() =>
        {
            var localization = new DesktopLocalization(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            var view = new IncidentReportCenterView();
            view.BindLocalization(localization);

            Assert.Equal(expectedHeading, Find<TextBlock>(view, "HeadingText").Text);
            Assert.Equal(Visibility.Collapsed, Find<StackPanel>(view, "PreviewPanel").Visibility);
            Assert.False(Find<Button>(view, "ConfirmSimulationButton").IsEnabled);

            Find<Button>(view, "BuildPreviewButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            var preview = Assert.IsType<IncidentReportPreview>(view.CurrentPreview);
            Assert.Equal(IncidentReportPreviewBuilder.FormatVersion, preview.FormatVersion);
            Assert.Equal(SimulatedSaveOutcome.NotRun, preview.SaveOutcome);
            Assert.True(preview.ConfirmationRequired);
            Assert.Equal(Visibility.Visible, Find<StackPanel>(view, "PreviewPanel").Visibility);
            Assert.Contains("syntheticPreviewOnly", Find<TextBox>(view, "JsonPreviewText").Text, StringComparison.Ordinal);
            Assert.Contains(preview.Summary.InferredCause, Find<TextBlock>(view, "PossibleCauseText").Text, StringComparison.Ordinal);
            Assert.Contains(preview.IncludedFields[0].Name, Find<TextBlock>(view, "IncludedFieldsText").Text, StringComparison.Ordinal);
            Assert.Contains(preview.ExcludedFields[0].Name, Find<TextBlock>(view, "ExcludedFieldsText").Text, StringComparison.Ordinal);
            var inferredCauseField = preview.IncludedFields.Single(field => field.Code == "diagnosis.inferredCause");
            Assert.NotEqual(inferredCauseField.Code, inferredCauseField.Name);
            Assert.Contains(inferredCauseField.Name, Find<TextBlock>(view, "IncludedFieldsText").Text, StringComparison.Ordinal);
            var evidenceValueField = preview.IncludedFields.Single(field => field.Code == "evidence[].numericValue");
            Assert.NotEqual(evidenceValueField.Code, evidenceValueField.Name);
            Assert.Contains(evidenceValueField.Name, Find<TextBlock>(view, "IncludedFieldsText").Text, StringComparison.Ordinal);
            Assert.DoesNotContain("SYNTHETIC-INCIDENT-ID-001", preview.JsonPreview, StringComparison.Ordinal);
            Assert.DoesNotContain("SYNTHETIC-MACHINE-NAME", preview.JsonPreview, StringComparison.Ordinal);
            Assert.DoesNotContain("SYNTHETIC-USER-NAME", preview.JsonPreview, StringComparison.Ordinal);
            Assert.DoesNotContain("syntheticOnlyRawData", preview.JsonPreview, StringComparison.Ordinal);

            Find<Button>(view, "ConfirmSimulationButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(SimulatedSaveOutcome.Success, view.CurrentPreview!.SaveOutcome);
            Assert.Equal(expectedConfirmed, Find<TextBlock>(view, "SimulationResultText").Text);
            Assert.False(Find<Button>(view, "ConfirmSimulationButton").IsEnabled);

            Find<Button>(view, "BuildPreviewButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Find<Button>(view, "CancelSimulationButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(SimulatedSaveOutcome.Cancelled, view.CurrentPreview!.SaveOutcome);
            Assert.Equal(expectedCancelled, Find<TextBlock>(view, "SimulationResultText").Text);
        });

    private static T Find<T>(FrameworkElement view, string name) => Assert.IsAssignableFrom<T>(view.FindName(name));

    private sealed class TranslationPreferences(string language) : IDesktopPreferences
    {
        public string? ReadLanguage() => language;
        public void SaveLanguage(string value) { }
        public DesktopMode ReadDesktopMode() => DesktopMode.Standard;
        public void SaveDesktopMode(DesktopMode mode) { }
    }
}
