using System.Globalization;
using System.Windows;

namespace HostAgent.AutomationCenter.Demo;

public partial class MainWindow
{
    private void RefreshAll(bool reloadEditor)
    {
        var wasRefreshing = _isRefreshing;
        _isRefreshing = true;
        try
        {
            ApplyLocalization();
            RefreshScenarioOptions();
            RefreshScenarioDescription();
            RefreshRuleOverview();
            RefreshSelectedRuleOverview();
            RefreshDetail();
            if (reloadEditor)
            {
                LoadEditorFromConfiguration();
            }
            else
            {
                RefreshEditorLabels();
            }

            RefreshPreviewAndResult();
            RefreshHistory();
            UpdateCommandStates();
        }
        finally
        {
            _isRefreshing = wasRefreshing;
        }
    }

    private void RefreshScenarioOptions()
    {
        var options = SyntheticScenarioCatalog.All
            .Select(definition => new ScenarioOption(definition.Kind, _localization.Describe(definition.Kind)))
            .ToArray();
        var wasRefreshing = _isRefreshing;
        _isRefreshing = true;
        try
        {
            ScenarioCombo.ItemsSource = options;
            ScenarioCombo.SelectedItem = options.First(option => option.Kind == _selectedScenario);
        }
        finally
        {
            _isRefreshing = wasRefreshing;
        }
    }

    private void RefreshScenarioDescription()
    {
        var definition = SyntheticScenarioCatalog.Get(_selectedScenario);
        ScenarioDescriptionText.Text = $"{_localization.Text(definition.DescriptionKey)} [{AutomationConstants.SimulationLabel}]";
    }

    private void RefreshRuleOverview()
    {
        var history = _simulator.History.Snapshot();
        var items = new List<RuleOverviewItem>(RuleCatalog.All.Length);
        foreach (var definition in RuleCatalog.All)
        {
            var configuration = _configurations.Get(definition.RuleId);
            var candidate = _evaluationReport?.Find(definition.RuleId);
            var state = _localization.Text(
                AutomationTextKeys.RuleRowStatusFormat,
                _localization.Text(configuration.Enabled ? AutomationTextKeys.RuleEnabled : AutomationTextKeys.RuleDisabled),
                _localization.Describe(candidate?.Status ?? CandidateStatus.Blocked));
            var suggestion = candidate?.ProposedAction is { } action
                ? _localization.Text(AutomationTextKeys.RuleRowSuggestionFormat, _localization.Describe(action.ActionId), _localization.Describe(candidate.Status))
                : _localization.Text(AutomationTextKeys.OverviewNoSuggestion);
            var lastReceipt = history.FirstOrDefault(receipt => receipt.RuleId == definition.RuleId);
            var lastRun = lastReceipt is null
                ? _localization.Text(AutomationTextKeys.OverviewNoLastRun)
                : $"{_localization.FormatDateTime(lastReceipt.CompletedAtUtc)} · {_localization.Text(lastReceipt.OutcomeKey)}";
            items.Add(new RuleOverviewItem(definition.RuleId, _localization.Describe(definition.RuleId), state, suggestion, lastRun));
        }

        var enabledCount = _configurations.Configurations.Count(configuration => configuration.Enabled);
        OverviewCountsText.Text = _localization.Text(AutomationTextKeys.OverviewCountsFormat, enabledCount, _configurations.Configurations.Length - enabledCount);
        var wasRefreshing = _isRefreshing;
        _isRefreshing = true;
        try
        {
            RulesList.ItemsSource = items;
            RulesList.SelectedItem = items.FirstOrDefault(item => item.RuleId == _selectedRuleId);
        }
        finally
        {
            _isRefreshing = wasRefreshing;
        }

        RulesEmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshSelectedRuleOverview()
    {
        var selected = RulesList.SelectedItem as RuleOverviewItem;
        OverviewSelectedRuleText.Text = selected?.Name ?? _localization.Text(AutomationTextKeys.NoRuleSelected);
        OverviewLastRunText.Text = selected?.LastRun ?? _localization.Text(AutomationTextKeys.OverviewNoLastRun);
        OverviewSuggestionText.Text = selected?.Suggestion ?? _localization.Text(AutomationTextKeys.OverviewNoSuggestion);
    }

    private void RefreshDetail()
    {
        var report = _evaluationReport;
        var candidate = report?.Find(_selectedRuleId);
        if (report is null || candidate is null)
        {
            DetailRuleNameText.Text = _localization.Text(AutomationTextKeys.NoRuleSelected);
            DetailSummaryText.Text = string.Empty;
            DetailMetaText.Text = string.Empty;
            DetailEvidenceItems.ItemsSource = Array.Empty<DetailRow>();
            DetailInferenceItems.ItemsSource = Array.Empty<DetailRow>();
            DetailMissingItems.ItemsSource = Array.Empty<DetailRow>();
            DetailNoEvidenceText.Visibility = Visibility.Visible;
            DetailNoMissingEvidenceText.Visibility = Visibility.Visible;
            return;
        }

        var configuration = _configurations.Get(candidate.RuleId);
        var yes = _localization.Text(AutomationTextKeys.Yes);
        var no = _localization.Text(AutomationTextKeys.No);
        DetailRuleNameText.Text = _localization.Describe(candidate.RuleId);
        DetailSummaryText.Text = _localization.Text(
            AutomationTextKeys.DetailSummaryFormat,
            _localization.Describe(candidate.Status),
            configuration.Enabled ? yes : no,
            candidate.CanExecuteSimulation ? yes : no,
            _localization.Describe(candidate.Severity),
            _localization.Describe(candidate.Urgency));
        DetailMetaText.Text = _localization.Text(
            AutomationTextKeys.DetailMetaFormat,
            _scenarioBundle.Snapshot.Target.Id,
            report.SnapshotId,
            report.EvaluatedAtUtc,
            candidate.EvidenceSummary.Length);

        var evidenceRows = candidate.EvidenceSummary
            .Select(item => new DetailRow(item.EvidenceId, _localization.FormatEvidenceSummary(item)))
            .ToArray();
        DetailEvidenceItems.ItemsSource = evidenceRows;
        DetailNoEvidenceText.Visibility = evidenceRows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var proposalText = candidate.ProposedAction is { } proposal
            ? $"{_localization.Describe(proposal.ActionId)} · {_localization.Text(proposal.DescriptionKey)} · {AutomationConstants.SimulationLabel}"
            : _localization.Text(AutomationTextKeys.DetailNoProposedAction);
        var inferenceRows = new[]
        {
            new DetailRow(_localization.Text(AutomationTextKeys.DetailSymptom), _localization.Text(candidate.ObservedSymptomKey)),
            new DetailRow(_localization.Text(AutomationTextKeys.DetailPossibleCause), _localization.Text(candidate.PossibleCauseKey)),
            new DetailRow(_localization.Text(AutomationTextKeys.DetailCauseInference), $"{_localization.Describe(candidate.CauseCertainty)} · {_localization.Text(AutomationTextKeys.DetailCauseInference)}"),
            new DetailRow(_localization.Text(AutomationTextKeys.DetailNecessity), _localization.Text(candidate.NecessityKey)),
            new DetailRow(_localization.Text(AutomationTextKeys.DetailExpectedOutcome), _localization.Text(candidate.ExpectedOutcomeKey)),
            new DetailRow(_localization.Text(AutomationTextKeys.DetailImpactRisk), _localization.Text(candidate.ImpactRiskKey)),
            new DetailRow(_localization.Text(AutomationTextKeys.DetailPrerequisites), _localization.Text(candidate.PrerequisitesKey)),
            new DetailRow(_localization.Text(AutomationTextKeys.DetailVerificationPlan), _localization.Text(candidate.VerificationPlanKey)),
            new DetailRow(_localization.Text(AutomationTextKeys.DetailProposedAction), proposalText)
        };
        DetailInferenceItems.ItemsSource = inferenceRows;

        var missingRows = candidate.MissingEvidence
            .Select(type => new DetailRow(_localization.Describe(type), _localization.Describe(candidate.InsufficientReason)))
            .ToArray();
        DetailMissingItems.ItemsSource = missingRows;
        DetailNoMissingEvidenceText.Visibility = missingRows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshEditorLabels()
    {
        EditorRuleNameText.Text = _localization.Text(AutomationTextKeys.EditorRuleNameFormat, _localization.Describe(_selectedRuleId));
        EditorPrimaryLabelText.Text = _localization.Text(AutomationTextKeys.RulePrimaryThreshold(_selectedRuleId));
        EditorSecondaryLabelText.Text = _localization.Text(AutomationTextKeys.RuleSecondaryThreshold(_selectedRuleId));
        EditorEnabledCheckBox.Content = _localization.Text(AutomationTextKeys.EditorEnabled);
    }

    private void LoadEditorFromConfiguration()
    {
        var configuration = _configurations.Get(_selectedRuleId);
        EditorEnabledCheckBox.IsChecked = configuration.Enabled;
        EditorPrimaryTextBox.Text = FormatNumber(configuration.PrimaryThreshold);
        EditorSecondaryTextBox.Text = FormatNumber(configuration.SecondaryThreshold);
        EditorMaxEvidenceAgeTextBox.Text = FormatNumber(configuration.MaxEvidenceAge.TotalMinutes);
        EditorCooldownTextBox.Text = FormatNumber(configuration.Cooldown.TotalMinutes);
        EditorMaxAttemptsTextBox.Text = configuration.MaxAttemptsPerWindow.ToString(CultureInfo.InvariantCulture);
        EditorMaxExecutionsTextBox.Text = configuration.MaxExecutionsPerWindow.ToString(CultureInfo.InvariantCulture);
        EditorRateWindowTextBox.Text = FormatNumber(configuration.RateWindow.TotalMinutes);
        EditorPreviewLifetimeTextBox.Text = FormatNumber(configuration.PreviewLifetime.TotalMinutes);
        RefreshEditorLabels();
    }

    private void RefreshPreviewAndResult()
    {
        PreviewDetailsText.Text = _preview is null
            ? _localization.Text(AutomationTextKeys.PreviewEmpty)
            : _localization.Text(
                AutomationTextKeys.PreviewDetailsFormat,
                _preview.PreviewId,
                _localization.Describe(_preview.RuleId),
                _localization.Describe(_preview.ActionId),
                $"{_preview.Target.DisplayName} ({_preview.Target.Id})",
                _preview.CreatedAtUtc,
                _preview.ExpiresAtUtc,
                _preview.EvidenceFingerprint);

        if (_lastReceipt is null)
        {
            ResultSummaryText.Text = string.Empty;
            ResultEmptyText.Visibility = Visibility.Visible;
            ResultDetailsItems.ItemsSource = Array.Empty<DetailRow>();
            ResultDetailsItems.Visibility = Visibility.Collapsed;
        }
        else
        {
            ResultSummaryText.Text = _localization.Text(
                AutomationTextKeys.ReceiptSummaryFormat,
                _localization.FormatDateTime(_lastReceipt.CompletedAtUtc),
                _localization.Describe(_lastReceipt.RuleId),
                _lastReceipt.TargetId);
            ResultEmptyText.Visibility = Visibility.Collapsed;
            ResultDetailsItems.ItemsSource = BuildResultRows(_lastReceipt);
            ResultDetailsItems.Visibility = Visibility.Visible;
        }
    }

    private IReadOnlyList<DetailRow> BuildResultRows(SimulationReceipt receipt)
    {
        var yes = _localization.Text(AutomationTextKeys.Yes);
        var no = _localization.Text(AutomationTextKeys.No);
        var escalation = receipt.RequiresHumanEscalation
            ? $"{yes} · {_localization.Text(AutomationTextKeys.ResultHumanEscalationRequired)}"
            : no;
        var reversible = receipt.ReversibleRecoveryVerified
            ? _localization.Text(AutomationTextKeys.ResultReversibleVerified)
            : _localization.Text(AutomationTextKeys.ResultReversibleNotVerified);

        return new[]
        {
            new DetailRow(_localization.Text(AutomationTextKeys.ResultOutcome), _localization.Text(receipt.OutcomeKey)),
            new DetailRow(_localization.Text(AutomationTextKeys.ResultAction), $"{_localization.Describe(receipt.ActionId)} · {AutomationConstants.SimulationLabel}"),
            new DetailRow(_localization.Text(AutomationTextKeys.ResultReadback), FormatReadback(receipt.ReadbackResult)),
            new DetailRow(_localization.Text(AutomationTextKeys.ResultFailure), FormatFailure(receipt)),
            new DetailRow(_localization.Text(AutomationTextKeys.ResultNextStep), _localization.Text(receipt.NextStepKey)),
            new DetailRow(_localization.Text(AutomationTextKeys.ResultEscalation), escalation),
            new DetailRow(_localization.Text(AutomationTextKeys.ResultReversible), $"{(receipt.SupportsReversibleRecovery ? yes : no)} · {reversible}"),
            new DetailRow(_localization.Text(AutomationTextKeys.ResultDisk), _localization.Text(AutomationTextKeys.ResultDiskNotFreed))
        };
    }

    private void RefreshHistory()
    {
        var receipts = _simulator.History.Snapshot();
        HistoryItems.ItemsSource = receipts.Select(ToHistoryDisplayItem).ToArray();
        HistoryEmptyText.Visibility = receipts.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryBoundedNoteText.Text = _localization.Text(AutomationTextKeys.HistoryBoundedFormat, _simulator.History.MaxReceipts);
    }

    private HistoryDisplayItem ToHistoryDisplayItem(SimulationReceipt receipt)
    {
        var yes = _localization.Text(AutomationTextKeys.Yes);
        var no = _localization.Text(AutomationTextKeys.No);
        var escalation = _localization.Text(AutomationTextKeys.ResultEscalationFormat, receipt.RequiresHumanEscalation ? yes : no);
        if (receipt.RequiresHumanEscalation)
        {
            escalation += $" · {_localization.Text(AutomationTextKeys.ResultHumanEscalationRequired)}";
        }

        var reversible = receipt.ReversibleRecoveryVerified
            ? _localization.Text(AutomationTextKeys.ResultReversibleVerified)
            : _localization.Text(AutomationTextKeys.ResultReversibleNotVerified);
        return new HistoryDisplayItem(
            _localization.Text(AutomationTextKeys.HistoryEntrySimulation),
            _localization.Text(
                AutomationTextKeys.ReceiptSummaryFormat,
                _localization.FormatDateTime(receipt.CompletedAtUtc),
                _localization.Describe(receipt.RuleId),
                receipt.TargetId),
            $"{_localization.Text(AutomationTextKeys.ResultOutcome)}: {_localization.Text(receipt.OutcomeKey)}",
            $"{_localization.Text(AutomationTextKeys.ResultReadback)}: {FormatReadback(receipt.ReadbackResult)}",
            $"{_localization.Text(AutomationTextKeys.ResultFailure)}: {FormatFailure(receipt)}",
            _localization.Text(AutomationTextKeys.ReceiptNextStepFormat, _localization.Text(receipt.NextStepKey)),
            escalation,
            _localization.Text(AutomationTextKeys.ResultReversibleFormat, receipt.SupportsReversibleRecovery ? yes : no, reversible),
            _localization.Text(AutomationTextKeys.ResultDiskNotFreed));
    }

    private string FormatReadback(SimulatedReadbackResult? readback) =>
        readback is null
            ? _localization.Text(AutomationTextKeys.ReadbackNotRequested)
            : $"{_localization.Describe(readback.Outcome)} · {_localization.Text(readback.SummaryKey)}";

    private string FormatFailure(SimulationReceipt receipt) =>
        receipt.FailureKey == AutomationTextKeys.None
            ? _localization.Text(AutomationTextKeys.None)
            : _localization.Text(receipt.FailureKey);
}
