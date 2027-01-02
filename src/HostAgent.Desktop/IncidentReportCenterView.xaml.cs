using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using HostAgent.Core.Dashboard;
using HostAgent.IncidentReportCenter;
using HostAgent.IncidentReportCenter.Dashboard;

namespace HostAgent.Desktop;

public partial class IncidentReportCenterView : UserControl
{
    private static readonly ResourceManager TextCatalog = new(
        "HostAgent.Desktop.Resources.IncidentReportText", typeof(IncidentReportCenterView).Assembly);
    private DesktopLocalization? _localization;
    private IncidentReportPreview? _preview;
    private DateTimeOffset? _previewEvaluatedAtUtc;
    private ViewIncidentDetail? _selectedDetail;
    private string? _selectedIncidentId;
    private bool _selectionChanged;
    private bool _previewUnavailable;
    private Window? _ownerWindow;
    private bool _exportOwnerClosing;

    public IncidentReportCenterView()
    {
        InitializeComponent();
        BuildPreviewButton.Content = Text("BuildPreview");
        PreviewStatusText.Text = Text("StatusNotGenerated");
        IsVisibleChanged += ExportVisibilityChanged;
        RenderPreview();
        RenderText();
        RenderExport();
    }

    internal IncidentReportPreview? CurrentPreview => _preview;

    internal static bool SameExportData(ViewIncidentDetail? left, ViewIncidentDetail? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        try { return string.Equals(JsonSerializer.Serialize(left), JsonSerializer.Serialize(right), StringComparison.Ordinal); }
        catch { return false; }
    }

    internal void SetSelectedIncident(string? incidentId, ViewIncidentDetail? detail)
    {
        var changed = !string.Equals(_selectedIncidentId, incidentId, StringComparison.Ordinal)
            || !SameExportData(_selectedDetail, detail);
        if (changed) InvalidatePendingExport();
        _selectedIncidentId = incidentId;
        if (changed)
        {
            _selectedDetail = detail;
            _preview = null;
            _previewEvaluatedAtUtc = null;
            _selectionChanged = true;
            _previewUnavailable = false;
        }
        RenderPreview();
        RenderExport();
    }

    internal void BindLocalization(DesktopLocalization localization)
    {
        InvalidatePendingExport();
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
        RefreshLocalizedPreview();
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
        var owner = Window.GetWindow(this);
        if (!ReferenceEquals(_ownerWindow, owner))
        {
            if (_ownerWindow is not null)
            {
                _ownerWindow.Closing -= OwnerClosing;
                _ownerWindow.StateChanged -= OwnerStateChanged;
            }
            _ownerWindow = owner;
            if (_ownerWindow is not null)
            {
                _ownerWindow.Closing += OwnerClosing;
                _ownerWindow.StateChanged += OwnerStateChanged;
            }
        }
        _exportOwnerClosing = false;
        if (owner is MainWindow mainWindow)
        {
            BindLocalization(mainWindow.Localization);
            BindExportController(new IncidentExportController(new IncidentExportLocalUiAdapter(mainWindow.IncidentExportClock)),
                new IncidentExportDestinationDialog(this, key => Text(key)), mainWindow.IsCurrentIncidentExportContext,
                () => IsLoaded && IsVisible && !_exportOwnerClosing && _ownerWindow is { IsVisible: true, WindowState: not WindowState.Minimized },
                mainWindow.IncidentExportClock, mainWindow.CaptureIncidentExportAuthority);
        }
        RenderExport();
    }

    private void ViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (_localization is not null) _localization.Changed -= LocalizationChanged;
        _localization = null;
        if (_ownerWindow is not null)
        {
            _ownerWindow.Closing -= OwnerClosing;
            _ownerWindow.StateChanged -= OwnerStateChanged;
        }
        _ownerWindow = null;
        InvalidatePendingExport();
    }

    private void LocalizationChanged(object? sender, EventArgs e)
    {
        InvalidatePendingExport();
        RenderText();
        RefreshLocalizedPreview();
    }

    private void RefreshLocalizedPreview()
    {
        if (_preview is not null && _previewEvaluatedAtUtc is { } evaluatedAt)
            BuildPreview(evaluatedAt);
        else
            RenderPreview();
    }

    private void RenderText()
    {
        HeadingText.Text = Text("Heading");
        IntroText.Text = Text("Intro");
        BuildPreviewButton.Content = Text("BuildPreview");
        AutomationProperties.SetName(this, Text("Heading"));
        AutomationProperties.SetHelpText(BuildPreviewButton, Text("Intro"));
        ChooseDestinationButton.Content = Text("ChooseExportDestination");
        ExportConsentBoundaryText.Text = Text("ExportConsentBoundary");
        ConfirmExportButton.Content = Text("ConfirmExport");
        CancelExportButton.Content = Text("CancelExport");
        ExportJsonPreviewHeader.Text = Text("ExportJsonPreview");
        ExportReviewHeading.Text = Text("ExportReviewHeading");
        ExportDestinationLabel.Text = Text("ExportDestinationLabel");
        ExportDetailsExpander.Header = Text("ExportDetails");
        PreviewDetailsExpander.Header = Text("PreviewDetails");
        AutomationProperties.SetName(ChooseDestinationButton, Text("ChooseExportDestinationAutomationName"));
        AutomationProperties.SetName(ConfirmExportButton, Text("ConfirmExport"));
        AutomationProperties.SetHelpText(ConfirmExportButton, Text("ConfirmExportHelp"));
        AutomationProperties.SetName(CancelExportButton, Text("CancelExport"));
        ExportStatusText.Text = _lastExportStatusKey is { } statusKey ? Text(statusKey) : string.Empty;
    }

    private void ExportVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false) InvalidatePendingExport();
        else RenderExport();
    }

    private void OwnerStateChanged(object? sender, EventArgs e)
    {
        if (_ownerWindow?.WindowState == WindowState.Minimized) InvalidatePendingExport();
        else RenderExport();
    }

    private void OwnerClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _exportOwnerClosing = true;
        InvalidatePendingExport();
    }

    private void BuildPreviewClick(object sender, RoutedEventArgs e)
        => BuildPreview(_exportClock());

    internal void BuildPreview(DateTimeOffset nowUtc)
    {
        InvalidatePendingExport();
        IncidentReportPreview? preview = null;
        try
        {
            var source = IncidentDetailReportSourceAdapter.TryAdapt(_selectedIncidentId, _selectedDetail, nowUtc);
            if (source is not null) preview = IncidentReportPreviewBuilder.Build(source, ReportLanguage, nowUtc);
        }
        catch (ArgumentException)
        {
            preview = null;
        }
        _preview = preview;
        _previewEvaluatedAtUtc = preview is null ? null : nowUtc;
        _selectionChanged = false;
        _previewUnavailable = preview is null;
        if (!ExportWriteBusy) _lastExportStatusKey = preview is null
            ? "StatusExportIncidentInvalid"
            : "StatusExportSelectDestination";
        RenderPreview();
        RenderExport();
    }

    private void RenderPreview()
    {
        var preview = _preview;
        PreviewPanel.Visibility = preview is null ? Visibility.Collapsed : Visibility.Visible;
        PreviewStatusText.Text = preview switch
        {
            null when _previewUnavailable => Text("StatusPreviewUnavailable"),
            null when _selectionChanged => Text("StatusSelectionChanged"),
            null => Text("StatusNotGenerated"),
            _ => Text("StatusPreviewReady")
        };
        if (preview is null)
        {
            PreviewDetailsExpander.IsExpanded = false;
            WhatHappenedText.Text = string.Empty;
            ObservedFactsText.Text = string.Empty;
            PossibleCauseText.Text = string.Empty;
            ConfidenceFreshnessText.Text = string.Empty;
            ReportTimeText.Text = string.Empty;
            LimitationsText.Text = string.Empty;
            IncludedFieldsText.Text = string.Empty;
            ExcludedFieldsText.Text = string.Empty;
            return;
        }

        WhatHappenedText.Text = Text("WhatHappened") + " " + HumanWhatHappened(preview.Summary, preview.IncludedFields);
        ObservedFactsText.Text = Text("ObservedFacts") + " " + HumanEvidence(preview.IncludedFields);
        PossibleCauseText.Text = Text("PossibleCause") + " " + preview.Summary.InferredCause;
        ConfidenceFreshnessText.Text = HumanConfidenceAndFreshness(preview.IncludedFields);
        ReportTimeText.Text = HumanReportTime(preview.IncludedFields);
        LimitationsText.Text = Text("Limitations") + " " + preview.Summary.Limitations + " " + Text("EvidenceLimitations");
        IncludedFieldsText.Text = Text("IncludedFields") + Environment.NewLine
            + string.Join(Environment.NewLine, preview.IncludedFields.Select(field => $"• {field.Name}: " +
                (field.Code == "privacy.destination" ? Text("PreviewDestinationValue") : field.Value)));
        ExcludedFieldsText.Text = Text("ExcludedFields") + Environment.NewLine
            + string.Join(Environment.NewLine, preview.ExcludedFields.Select(field => $"• {field.Name}: {field.Reason}"));
    }

    private static string? FieldValue(IReadOnlyList<IncidentReportField> fields, string code)
        => fields.FirstOrDefault(field => field.Code == code)?.Value;

    private string HumanValue(string? value, string domain) => (domain, value) switch
    {
        ("severity", "Information") => Text("HumanInformation"),
        ("severity", "Warning") => Text("HumanWarning"),
        ("severity", "High") => Text("HumanHigh"),
        ("severity", "Critical") => Text("HumanCritical"),
        ("confidence", "Low") => Text("HumanLow"),
        ("confidence", "Medium") => Text("HumanMedium"),
        ("confidence", "High") => Text("HumanHigh"),
        ("coverage", "Complete") => Text("HumanComplete"),
        ("coverage", "Partial") => Text("HumanPartial"),
        ("freshness", "Fresh") => Text("HumanFresh"),
        ("freshness", "Stale") => Text("HumanStale"),
        _ => Text("HumanUnknown")
    };

    private string HumanWhatHappened(IncidentReportSummary summary, IReadOnlyList<IncidentReportField> fields)
        => summary.WhatHappened + " " +
            Text("HumanSeverity", HumanValue(FieldValue(fields, "incident.severity"), "severity"));

    private string HumanEvidence(IReadOnlyList<IncidentReportField> fields)
        => Text("HumanEvidence",
            int.TryParse(FieldValue(fields, "diagnosis.evidenceCount"), NumberStyles.None,
                CultureInfo.InvariantCulture, out var count) && count >= 0
                ? count.ToString(Culture) : Text("HumanUnknown"),
            HumanValue(FieldValue(fields, "diagnosis.coverage"), "coverage"));

    private string HumanConfidenceAndFreshness(IReadOnlyList<IncidentReportField> fields)
        => Text("HumanConfidenceAndFreshness",
            HumanValue(FieldValue(fields, "diagnosis.confidence"), "confidence"),
            HumanValue(FieldValue(fields, "diagnosis.freshness"), "freshness"));

    private string HumanReportTime(IReadOnlyList<IncidentReportField> fields)
    {
        string LocalTime(string field) => DateTimeOffset.TryParseExact(FieldValue(fields, field),
            "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
            ? DesktopLocalization.FormatLocalTimestamp(timestamp, Culture)
            : Text("HumanUnknown");
        return Text("HumanReportTime", LocalTime("incident.openedAtUtc"), LocalTime("incident.observedAtUtc"));
    }

    private string HumanExportSummary(IncidentExportDisplay display)
        => string.Join(Environment.NewLine, HumanWhatHappened(display.Summary, display.IncludedFields), HumanEvidence(display.IncludedFields),
            HumanConfidenceAndFreshness(display.IncludedFields), HumanReportTime(display.IncludedFields),
            display.Summary.InferredCause, Text("HumanExportPrivacy"));
}
