using System;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using HostAgent.IncidentReportCenter;

namespace HostAgent.Desktop;

public partial class IncidentReportCenterView : UserControl
{
    private static readonly ResourceManager TextCatalog = new(
        "HostAgent.Desktop.Resources.IncidentReportText", typeof(IncidentReportCenterView).Assembly);
    private DesktopLocalization? _localization;
    private IncidentReportPreview? _preview;

    public IncidentReportCenterView()
    {
        InitializeComponent();
        BuildPreviewButton.Content = Text("BuildPreview");
        PreviewStatusText.Text = Text("StatusNotGenerated");
        RenderPreview();
    }

    internal IncidentReportPreview? CurrentPreview => _preview;

    internal void BindLocalization(DesktopLocalization localization)
    {
        if (ReferenceEquals(_localization, localization))
        {
            RenderText();
            RenderPreview();
            return;
        }

        if (_localization is not null) _localization.Changed -= LocalizationChanged;
        _localization = localization;
        _localization.Changed += LocalizationChanged;
        RenderText();
        RenderPreview();
    }

    private CultureInfo Culture => _localization?.Culture ?? CultureInfo.CurrentUICulture;

    private string Text(string key, params object?[] arguments)
    {
        var value = TextCatalog.GetString(key, Culture)
        ?? TextCatalog.GetString(key, CultureInfo.GetCultureInfo("en"))
        ?? throw new InvalidOperationException("incident_report_text_missing:" + key);
        return arguments.Length == 0 ? value : string.Format(Culture, value, arguments);
    }

    private ReportLanguage ReportLanguage => Culture.TwoLetterISOLanguageName switch
    {
        "cs" => ReportLanguage.Czech,
        "de" => ReportLanguage.German,
        _ => ReportLanguage.English
    };

    private void ViewLoaded(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow owner) BindLocalization(owner.Localization);
    }

    private void ViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (_localization is not null) _localization.Changed -= LocalizationChanged;
        _localization = null;
    }

    private void LocalizationChanged(object? sender, EventArgs e)
    {
        RenderText();
        RenderPreview();
    }

    private void RenderText()
    {
        HeadingText.Text = Text("Heading");
        IntroText.Text = Text("Intro");
        BuildPreviewButton.Content = Text("BuildPreview");
        ConfirmSimulationButton.Content = Text("ConfirmSimulation");
        CancelSimulationButton.Content = Text("CancelSimulation");
        JsonPreviewExpander.Header = Text("JsonPreviewHeading");
        JsonPreviewExpander.ToolTip = Text("JsonPreviewHelp");
        AutomationProperties.SetName(this, Text("Heading"));
        AutomationProperties.SetHelpText(BuildPreviewButton, Text("Intro"));
    }

    private void BuildPreviewClick(object sender, RoutedEventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        var synthetic = new IncidentReportSource(
            Kind: IncidentKind.ServiceUnavailable,
            Severity: IncidentSeverity.Warning,
            Confidence: ReportConfidence.Low,
            RecommendedAction: RecommendedAction.RunDiagnostics,
            Impact: ReportImpact.Moderate,
            OpenedAtUtc: now.AddMinutes(-8),
            ObservedAtUtc: now.AddMinutes(-3),
            Evidence:
            [
                new IncidentReportEvidence(EvidenceKind.ServiceState, EvidenceCoverage.Partial,
                    now.AddMinutes(-4), NumericValue: 0),
                new IncidentReportEvidence(EvidenceKind.MemoryCommit, EvidenceCoverage.Complete,
                    now.AddMinutes(-3), NumericValue: 68.2)
            ],
            UntrustedIncidentId: "SYNTHETIC-INCIDENT-ID-001",
            UntrustedCorrelationKey: "SYNTHETIC-CORRELATION-001",
            UntrustedMachineName: "SYNTHETIC-MACHINE-NAME",
            UntrustedUserName: "SYNTHETIC-USER-NAME",
            UntrustedRawDescription: "Synthetic-only raw description must be omitted.",
            UntrustedRawJson: "{\"syntheticOnlyRawData\":true}",
            UntrustedSourcePath: @"C:\synthetic\incident.json");

        _preview = IncidentReportPreviewBuilder.Build(synthetic, ReportLanguage, now);
        RenderPreview();
    }

    private void ConfirmSimulationClick(object sender, RoutedEventArgs e)
    {
        if (_preview?.SaveOutcome != SimulatedSaveOutcome.NotRun) return;
        _preview = _preview.Confirm(SimulatedSaveOutcome.Success);
        RenderPreview();
    }

    private void CancelSimulationClick(object sender, RoutedEventArgs e)
    {
        if (_preview?.SaveOutcome != SimulatedSaveOutcome.NotRun) return;
        _preview = _preview.Cancel();
        RenderPreview();
    }

    private void RenderPreview()
    {
        var preview = _preview;
        PreviewPanel.Visibility = preview is null ? Visibility.Collapsed : Visibility.Visible;
        PreviewStatusText.Text = preview is null ? Text("StatusNotGenerated") : Text("StatusSyntheticPreviewReady");
        ConfirmSimulationButton.IsEnabled = preview?.SaveOutcome == SimulatedSaveOutcome.NotRun;
        CancelSimulationButton.IsEnabled = preview?.SaveOutcome == SimulatedSaveOutcome.NotRun;
        if (preview is null)
        {
            DestinationText.Text = string.Empty;
            WhatHappenedText.Text = string.Empty;
            ObservedFactsText.Text = string.Empty;
            PossibleCauseText.Text = string.Empty;
            ConfidenceFreshnessText.Text = string.Empty;
            ReportTimeText.Text = string.Empty;
            LimitationsText.Text = string.Empty;
            IncludedFieldsText.Text = string.Empty;
            ExcludedFieldsText.Text = string.Empty;
            JsonPreviewText.Text = string.Empty;
            SimulationResultText.Text = string.Empty;
            return;
        }

        DestinationText.Text = Text("Destination") + " " + preview.DestinationDisplay;
        WhatHappenedText.Text = Text("WhatHappened") + " " + preview.Summary.WhatHappened;
        ObservedFactsText.Text = Text("ObservedFacts") + " " + preview.Summary.ObservedFacts;
        PossibleCauseText.Text = Text("PossibleCause") + " " + preview.Summary.InferredCause;
        ConfidenceFreshnessText.Text = Text("ConfidenceAndFreshness", preview.Summary.Confidence, preview.Summary.Freshness);
        ReportTimeText.Text = Text("ReportTime") + " " + preview.Summary.Time;
        LimitationsText.Text = Text("Limitations") + " " + preview.Summary.Limitations;
        IncludedFieldsText.Text = Text("IncludedFields") + Environment.NewLine
            + string.Join(Environment.NewLine, preview.IncludedFields.Select(field => $"• {field.Name}: {field.Value}"));
        ExcludedFieldsText.Text = Text("ExcludedFields") + Environment.NewLine
            + string.Join(Environment.NewLine, preview.ExcludedFields.Select(field => $"• {field.Name}: {field.Reason}"));
        JsonPreviewText.Text = preview.JsonPreview;
        SimulationResultText.Text = preview.ResultText;
    }
}
