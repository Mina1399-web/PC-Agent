using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using HostAgent.IncidentReportCenter;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class IncidentReportCenterUiTests
{
    private const string IncidentId = "0123456789abcdef0123456789abcdef";
    private const string OtherId = "fedcba9876543210fedcba9876543210";
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("en", "Incident report preview",
        "This read-only preview uses the selected incident detail already loaded by HostAgent. It is privacy-minimized and does not save, send, or export anything.",
        "Read-only preview ready. Review the included fields, omitted fields, and limitations. Local export requires separate confirmation; sending is unavailable.")]
    [InlineData("cs-CZ", "Náhled hlášení incidentu",
        "Tento náhled jen pro čtení používá údaje vybraného incidentu, které HostAgent už načetl. Je minimalizovaný z hlediska soukromí a nic neukládá, neodesílá ani neexportuje.",
        "Náhled jen pro čtení je připraven. Zkontrolujte zahrnutá a vynechaná pole a omezení. Místní export vyžaduje samostatné potvrzení; odesílání není dostupné.")]
    [InlineData("de", "Vorschau des Incident-Berichts",
        "Diese schreibgeschützte Vorschau verwendet die bereits geladenen Details des ausgewählten Incidents. Sie ist datenschutzminimiert und speichert, sendet oder exportiert nichts.",
        "Schreibgeschützte Vorschau bereit. Prüfen Sie enthaltene und ausgelassene Felder sowie Einschränkungen. Lokaler Export erfordert eine separate Bestätigung; Senden ist nicht verfügbar.")]
    public Task Incident_report_center_localizes_read_only_selected_detail_preview(
        string language, string expectedHeading, string expectedIntro, string expectedStatus) =>
        StaTest.RunAsync(() =>
        {
            var view = CreateView(language);

            Assert.Equal(expectedHeading, Find<TextBlock>(view, "HeadingText").Text);
            Assert.Equal(expectedIntro, Find<TextBlock>(view, "IntroText").Text);
            Assert.Equal(Visibility.Collapsed, Find<StackPanel>(view, "PreviewPanel").Visibility);

            view.SetSelectedIncident(IncidentId, CreateDetail());
            view.BuildPreview(Now);

            Assert.Equal(expectedStatus, Find<TextBlock>(view, "PreviewStatusText").Text);
            Assert.Equal(Visibility.Visible, Find<StackPanel>(view, "PreviewPanel").Visibility);
            Assert.NotNull(view.CurrentPreview);
        });

    [Fact]
    public Task Incident_report_center_builds_supported_selected_detail_without_save_actions() =>
        StaTest.RunAsync(() =>
        {
            var view = CreateView("en");
            view.SetSelectedIncident(IncidentId, CreateDetail());
            view.BuildPreview(Now);

            var preview = Assert.IsType<IncidentReportPreview>(view.CurrentPreview);
            Assert.Equal(IncidentReportPreviewBuilder.FormatVersion, preview.FormatVersion);
            Assert.Equal(SimulatedSaveOutcome.NotRun, preview.SaveOutcome);
            Assert.True(preview.ConfirmationRequired);
            Assert.Equal(new[]
            {
                "formatVersion",
                "incident.kind",
                "incident.severity",
                "incident.openedAtUtc",
                "incident.observedAtUtc",
                "diagnosis.inferredCause",
                "diagnosis.confidence",
                "diagnosis.coverage",
                "diagnosis.freshness",
                "diagnosis.evidenceCount",
                "privacy.includedFields[]",
                "privacy.excludedFields[].code",
                "privacy.excludedFields[].reason",
                "privacy.destination"
            },
            preview.IncludedFields.Select(field => field.Code).ToArray());
            Assert.Contains("Low free disk space was observed.", Find<TextBlock>(view, "WhatHappenedText").Text, StringComparison.Ordinal);
            Assert.Contains(preview.IncludedFields, x => x.Code == "incident.kind" && x.Value == "DiskPressure");
            Assert.Contains("Warning", Find<TextBlock>(view, "WhatHappenedText").Text, StringComparison.Ordinal);
            Assert.Contains("The preview includes 0 evidence items", Find<TextBlock>(view, "ObservedFactsText").Text, StringComparison.Ordinal);
            Assert.Contains("Confidence: Low. Freshness: Unknown", Find<TextBlock>(view, "ConfidenceFreshnessText").Text, StringComparison.Ordinal);
            Assert.Contains("Opened (local time): " + DesktopLocalization.FormatLocalTimestamp(Now.AddMinutes(-20), CultureInfo.GetCultureInfo("en")), Find<TextBlock>(view, "ReportTimeText").Text, StringComparison.Ordinal);
            Assert.Contains("observed: " + DesktopLocalization.FormatLocalTimestamp(Now.AddMinutes(-5), CultureInfo.GetCultureInfo("en")), Find<TextBlock>(view, "ReportTimeText").Text, StringComparison.Ordinal);
            Assert.Contains("Evidence limitations: timestamps in the exported JSON are UTC; confidence, coverage, freshness and evidence count may be unknown or limited. No cause is inferred.", Find<TextBlock>(view, "LimitationsText").Text, StringComparison.Ordinal);
            Assert.Contains("No cause is inferred from the selected evidence", Find<TextBlock>(view, "PossibleCauseText").Text, StringComparison.Ordinal);
            Assert.Contains("Incident identifier", Find<TextBlock>(view, "ExcludedFieldsText").Text, StringComparison.Ordinal);
            Assert.Contains("Correlation key", Find<TextBlock>(view, "ExcludedFieldsText").Text, StringComparison.Ordinal);
            Assert.Contains("Machine name", Find<TextBlock>(view, "ExcludedFieldsText").Text, StringComparison.Ordinal);
            Assert.Contains("User name", Find<TextBlock>(view, "ExcludedFieldsText").Text, StringComparison.Ordinal);
            Assert.Contains("Raw description", Find<TextBlock>(view, "ExcludedFieldsText").Text, StringComparison.Ordinal);
            Assert.Contains("Arbitrary JSON", Find<TextBlock>(view, "ExcludedFieldsText").Text, StringComparison.Ordinal);
            Assert.Contains("Source path", Find<TextBlock>(view, "ExcludedFieldsText").Text, StringComparison.Ordinal);
            Assert.Contains("Evidence raw message", Find<TextBlock>(view, "ExcludedFieldsText").Text, StringComparison.Ordinal);
            Assert.Contains("Always omitted: raw identifier", Find<TextBlock>(view, "ExcludedFieldsText").Text, StringComparison.Ordinal);
            Assert.Contains("Preview destination", Find<TextBlock>(view, "IncludedFieldsText").Text, StringComparison.Ordinal);
            Assert.Contains("Read-only in-memory preview; no filesystem path", Find<TextBlock>(view, "IncludedFieldsText").Text, StringComparison.Ordinal);

            Assert.Null(view.FindName("ConfirmSimulationButton"));
            Assert.Null(view.FindName("CancelSimulationButton"));
            Assert.Null(view.FindName("SimulationResultText"));
            Assert.Null(view.FindName("JsonPreviewText"));
        });

    [Fact]
    public Task Incident_report_center_redacts_identifiers_paths_and_raw_content() =>
        StaTest.RunAsync(() =>
        {
            var view = CreateView("en");
            view.SetSelectedIncident(IncidentId, CreateDetail());
            view.BuildPreview(Now);

            var visibleText = string.Join(Environment.NewLine, new[]
            {
                Find<TextBlock>(view, "HeadingText").Text,
                Find<TextBlock>(view, "IntroText").Text,
                Find<TextBlock>(view, "PreviewStatusText").Text,
                Find<TextBlock>(view, "WhatHappenedText").Text,
                Find<TextBlock>(view, "ObservedFactsText").Text,
                Find<TextBlock>(view, "PossibleCauseText").Text,
                Find<TextBlock>(view, "ConfidenceFreshnessText").Text,
                Find<TextBlock>(view, "ReportTimeText").Text,
                Find<TextBlock>(view, "LimitationsText").Text,
                Find<TextBlock>(view, "IncludedFieldsText").Text,
                Find<TextBlock>(view, "ExcludedFieldsText").Text
            });

            Assert.DoesNotContain(IncidentId, visibleText, StringComparison.Ordinal);
            Assert.DoesNotContain("SENTINEL_SOURCE", visibleText, StringComparison.Ordinal);
            Assert.DoesNotContain("SENTINEL_DISK", visibleText, StringComparison.Ordinal);
            Assert.DoesNotContain("42.5", visibleText, StringComparison.Ordinal);
            Assert.DoesNotContain("SYNTHETIC", visibleText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("syntheticPreviewOnly", visibleText, StringComparison.Ordinal);
            Assert.DoesNotContain(IncidentId, view.CurrentPreview!.JsonPreview, StringComparison.Ordinal);
            Assert.DoesNotContain("SENTINEL_SOURCE", view.CurrentPreview.JsonPreview, StringComparison.Ordinal);
            Assert.DoesNotContain("SENTINEL_DISK", view.CurrentPreview.JsonPreview, StringComparison.Ordinal);
            Assert.DoesNotContain("42.5", view.CurrentPreview.JsonPreview, StringComparison.Ordinal);
        });

    [Fact]
    public Task Incident_report_center_fails_closed_for_empty_unsupported_malformed_and_wrong_id() =>
        StaTest.RunAsync(() =>
        {
            var view = CreateView("en");
            var expectedStatus = "No safe preview can be built for the selected incident. The previous preview is not shown.";

            view.SetSelectedIncident(null, null);
            view.BuildPreview(Now);
            AssertUnavailable(view, expectedStatus);

            view.SetSelectedIncident(IncidentId, CreateDetail(code: "unsupported_code"));
            view.BuildPreview(Now);
            AssertUnavailable(view, expectedStatus);

            view.SetSelectedIncident(IncidentId, CreateDetail(truncated: true));
            view.BuildPreview(Now);
            AssertUnavailable(view, expectedStatus);

            view.SetSelectedIncident(OtherId, CreateDetail());
            view.BuildPreview(Now);
            AssertUnavailable(view, expectedStatus);
        });

    [Fact]
    public Task Incident_report_center_clears_stale_preview_when_selection_changes() =>
        StaTest.RunAsync(() =>
        {
            var view = CreateView("en");
            view.SetSelectedIncident(IncidentId, CreateDetail());
            view.BuildPreview(Now);
            Assert.Equal(Visibility.Visible, Find<StackPanel>(view, "PreviewPanel").Visibility);

            view.SetSelectedIncident(OtherId, null);

            Assert.Null(view.CurrentPreview);
            Assert.Equal(Visibility.Collapsed, Find<StackPanel>(view, "PreviewPanel").Visibility);
            Assert.Equal("The selected incident changed. The previous preview was cleared.",
                Find<TextBlock>(view, "PreviewStatusText").Text);
            Assert.Equal(string.Empty, Find<TextBlock>(view, "WhatHappenedText").Text);
            Assert.Equal(string.Empty, Find<TextBlock>(view, "IncludedFieldsText").Text);
            Assert.Equal(string.Empty, Find<TextBlock>(view, "ExcludedFieldsText").Text);
        });

    [Fact]
    public Task Incident_preview_relocalizes_without_changing_selected_evidence() =>
        StaTest.RunAsync(() =>
        {
            var view = new IncidentReportCenterView();
            var localization = new DesktopLocalization(new TranslationPreferences("en"), CultureInfo.GetCultureInfo("en"));
            view.BindLocalization(localization);
            view.SetSelectedIncident(IncidentId, CreateDetail());
            view.BuildPreview(Now);
            var english = Find<TextBlock>(view, "PossibleCauseText").Text;
            localization.SelectLanguage("de");
            Assert.NotEqual(english, Find<TextBlock>(view, "PossibleCauseText").Text);
            Assert.NotNull(view.CurrentPreview);
            Assert.Contains(DesktopLocalization.FormatLocalTimestamp(Now.AddMinutes(-20), CultureInfo.GetCultureInfo("de")), Find<TextBlock>(view, "ReportTimeText").Text, StringComparison.Ordinal);
        });

    private static void AssertUnavailable(IncidentReportCenterView view, string expectedStatus)
    {
        Assert.Null(view.CurrentPreview);
        Assert.Equal(Visibility.Collapsed, Find<StackPanel>(view, "PreviewPanel").Visibility);
        Assert.Equal(expectedStatus, Find<TextBlock>(view, "PreviewStatusText").Text);
        Assert.Equal(string.Empty, Find<TextBlock>(view, "WhatHappenedText").Text);
        Assert.Equal(string.Empty, Find<TextBlock>(view, "IncludedFieldsText").Text);
    }

    private static IncidentReportCenterView CreateView(string language)
    {
        var view = new IncidentReportCenterView();
        view.BindLocalization(new DesktopLocalization(
            new TranslationPreferences(language), CultureInfo.GetCultureInfo(language)));
        return view;
    }

    private static ViewIncidentDetail CreateDetail(
        string code = "disk_capacity", bool truncated = false) =>
        new(new ViewIncident(
                IncidentId, "Active", code, 72, "Warning", Now.AddMinutes(-5), 2)
            {
                AffectedDisk = @"C:\SENTINEL_DISK.vhdx",
                OccurrenceStartedAtUtc = Now.AddMinutes(-20),
                CreatedAtUtc = Now.AddMinutes(-25)
            },
            "probable_cause_estimate",
            [new ViewEvidence("SENTINEL_SOURCE", 42.5, Now.AddMinutes(-4))],
            truncated);

    private static T Find<T>(FrameworkElement view, string name) => Assert.IsAssignableFrom<T>(view.FindName(name));

    private sealed class TranslationPreferences(string language) : IDesktopPreferences
    {
        public string? ReadLanguage() => language;
        public void SaveLanguage(string value) { }
        public DesktopMode ReadDesktopMode() => DesktopMode.Standard;
        public void SaveDesktopMode(DesktopMode mode) { }
    }
}
