using System;
using System.Globalization;
using System.Linq;
using System.Resources;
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

    public IncidentReportCenterView()
    {
        InitializeComponent();
        BuildPreviewButton.Content = Text("BuildPreview");
        PreviewStatusText.Text = Text("StatusNotGenerated");
        RenderPreview();
    }

    internal IncidentReportPreview? CurrentPreview => _preview;

    internal void SetSelectedIncident(string? incidentId, ViewIncidentDetail? detail)
    {
        var changed = !string.Equals(_selectedIncidentId, incidentId, StringComparison.Ordinal)
            || !ReferenceEquals(_selectedDetail, detail);
        _selectedIncidentId = incidentId;
        _selectedDetail = detail;
        if (changed)
        {
            _preview = null;
            _previewEvaluatedAtUtc = null;
            _selectionChanged = true;
            _previewUnavailable = false;
        }
        RenderPreview();
    }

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
    }

    private void BuildPreviewClick(object sender, RoutedEventArgs e)
        => BuildPreview(DateTimeOffset.UtcNow);

    internal void BuildPreview(DateTimeOffset nowUtc)
    {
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
        RenderPreview();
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

        WhatHappenedText.Text = Text("WhatHappened") + " " + preview.Summary.WhatHappened + " " + preview.Summary.Severity;
        ObservedFactsText.Text = Text("ObservedFacts") + " " + preview.Summary.ObservedFacts;
        PossibleCauseText.Text = Text("PossibleCause") + " " + preview.Summary.InferredCause;
        ConfidenceFreshnessText.Text = preview.Summary.Confidence + ". " + preview.Summary.Freshness + ".";
        ReportTimeText.Text = Text("ReportTime") + " " + preview.Summary.Time;
        LimitationsText.Text = Text("Limitations") + " " + preview.Summary.Limitations + " " + Text("EvidenceLimitations");
        IncludedFieldsText.Text = Text("IncludedFields") + Environment.NewLine
            + string.Join(Environment.NewLine, preview.IncludedFields.Select(field => $"• {field.Name}: " +
                (field.Code == "privacy.destination" ? Text("PreviewDestinationValue") : field.Value)));
        ExcludedFieldsText.Text = Text("ExcludedFields") + Environment.NewLine
            + string.Join(Environment.NewLine, preview.ExcludedFields.Select(field => $"• {field.Name}: {field.Reason}"));
    }
}
