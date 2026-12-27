using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HostAgent.AutomationCenter.Demo;

public partial class MainWindow : Window
{
    private readonly AutomationLocalization _localization;
    private readonly SystemClock _clock;
    private readonly SyntheticSimulationAdapter _adapter;
    private readonly AutomationCenterSimulator _simulator;
    private RuleConfigurationSet _configurations;
    private SyntheticScenarioBundle _scenarioBundle;
    private EvaluationReport? _evaluationReport;
    private RuleId _selectedRuleId;
    private SyntheticScenarioKind _selectedScenario;
    private SimulationPreview? _preview;
    private SimulationReceipt? _lastReceipt;
    private CancellationTokenSource? _cancellation;
    private bool _isRunning;
    private bool _isRefreshing;

    public MainWindow()
    {
        _clock = new SystemClock();
        _adapter = new SyntheticSimulationAdapter(_clock, SyntheticActionScript.VerifiedSuccess(TimeSpan.Zero));
        _simulator = new AutomationCenterSimulator(_clock, _adapter);
        _localization = new AutomationLocalization(CultureInfo.CurrentUICulture);
        _configurations = RuleConfigurationSet.CreateDefault();
        _selectedScenario = SyntheticScenarioKind.LowFreeSpaceNeed;
        _selectedRuleId = RuleId.LowFreeSpaceMaintenancePreview;
        _scenarioBundle = SyntheticScenarioCatalog.Create(_selectedScenario, _clock.UtcNow);

        InitializeComponent();
        InitializeSelectors();
        LoadScenario(resetHistory: true);
        RefreshAll(reloadEditor: true);
    }

    private void InitializeSelectors()
    {
        var wasRefreshing = _isRefreshing;
        _isRefreshing = true;
        try
        {
            var languages = AutomationLocalization.Languages.Select(language => new LanguageOption(language.Code, language.NativeName)).ToArray();
            LanguageCombo.ItemsSource = languages;
            LanguageCombo.SelectedItem = languages.FirstOrDefault(language => language.Code == _localization.LanguageCode);
        }
        finally
        {
            _isRefreshing = wasRefreshing;
        }
    }

    private void LoadScenario(bool resetHistory)
    {
        _selectedRuleId = SyntheticScenarioCatalog.Get(_selectedScenario).SuggestedRule;
        _scenarioBundle = SyntheticScenarioCatalog.Create(_selectedScenario, _clock.UtcNow);
        _adapter.Script = _scenarioBundle.ActionScript;
        _simulator.ClearLedger();
        _scenarioBundle.SeedLedger(_simulator.Ledger);
        _preview = null;
        _lastReceipt = null;
        ConfirmCheckBox.IsChecked = false;
        if (resetHistory)
        {
            _simulator.ClearHistory();
        }

        EvaluateCurrentScenario();
    }

    private void EvaluateCurrentScenario()
    {
        _evaluationReport = _simulator.Evaluate(_scenarioBundle.Snapshot, _configurations);
        if (_evaluationReport.Find(_selectedRuleId) is null)
        {
            _selectedRuleId = _scenarioBundle.Definition.SuggestedRule;
        }
    }

    private void ApplyLocalization()
    {
        Title = _localization.Text(AutomationTextKeys.AppTitle);
        HeaderSimulationBadgeText.Text = $"{AutomationConstants.SimulationLabel} · {_localization.Text(AutomationTextKeys.AppSimulationBadge)}";
        AppTitleText.Text = _localization.Text(AutomationTextKeys.AppTitle);
        BannerText.Text = _localization.Text(AutomationTextKeys.AppSimulationBanner);
        ScenarioLabelText.Text = _localization.Text(AutomationTextKeys.LabelScenario);
        LanguageLabelText.Text = _localization.Text(AutomationTextKeys.LanguageLabel);
        SetButtonText(ResetScenarioButton, AutomationTextKeys.ButtonResetScenario);
        SetButtonText(EvaluateButton, AutomationTextKeys.ButtonEvaluate);
        KillSwitchCheckBox.Content = _localization.Text(AutomationTextKeys.KillSwitchLabel);
        AutomationProperties.SetName(KillSwitchCheckBox, _localization.Text(AutomationTextKeys.KillSwitchLabel));

        OverviewTitleText.Text = _localization.Text(AutomationTextKeys.OverviewHeader);
        OverviewSimulationBadgeText.Text = AutomationConstants.SimulationLabel;
        OverviewCountsLabelText.Text = _localization.Text(AutomationTextKeys.OverviewCounts);
        RulesHeaderText.Text = _localization.Text(AutomationTextKeys.RulesHeader);
        RulesEmptyText.Text = _localization.Text(AutomationTextKeys.RulesEmpty);
        OverviewSelectedRuleLabelText.Text = _localization.Text(AutomationTextKeys.OverviewSelectedRule);
        OverviewLastRunLabelText.Text = _localization.Text(AutomationTextKeys.OverviewLastRun);
        OverviewSuggestionLabelText.Text = _localization.Text(AutomationTextKeys.OverviewSuggestion);

        DetailTab.Header = _localization.Text(AutomationTextKeys.TabDetail);
        EditorTab.Header = _localization.Text(AutomationTextKeys.TabEditor);
        PreviewTab.Header = _localization.Text(AutomationTextKeys.TabPreview);
        HistoryTab.Header = _localization.Text(AutomationTextKeys.TabHistory);

        DetailTitleText.Text = _localization.Text(AutomationTextKeys.DetailHeader);
        DetailSimulationBadgeText.Text = AutomationConstants.SimulationLabel;
        DetailSimulationNoteText.Text = _localization.Text(AutomationTextKeys.DetailSimulationNote);
        DetailEvidenceHeaderText.Text = _localization.Text(AutomationTextKeys.DetailEvidenceHeader);
        DetailInferenceHeaderText.Text = _localization.Text(AutomationTextKeys.DetailInferenceHeader);
        DetailMissingEvidenceHeaderText.Text = _localization.Text(AutomationTextKeys.DetailMissingEvidence);
        DetailNoEvidenceText.Text = _localization.Text(AutomationTextKeys.DetailNoEvidence);
        DetailNoMissingEvidenceText.Text = _localization.Text(AutomationTextKeys.DetailNoMissingEvidence);

        EditorTitleText.Text = _localization.Text(AutomationTextKeys.EditorHeader);
        EditorSimulationBadgeText.Text = AutomationConstants.SimulationLabel;
        EditorSimulationNoteText.Text = _localization.Text(AutomationTextKeys.EditorSimulationNote);
        EditorEnabledCheckBox.Content = _localization.Text(AutomationTextKeys.EditorEnabled);
        EditorMaxEvidenceAgeLabelText.Text = _localization.Text(AutomationTextKeys.EditorMaxEvidenceAge);
        EditorCooldownLabelText.Text = _localization.Text(AutomationTextKeys.EditorCooldown);
        EditorMaxAttemptsLabelText.Text = _localization.Text(AutomationTextKeys.EditorMaxAttempts);
        EditorMaxExecutionsLabelText.Text = _localization.Text(AutomationTextKeys.EditorMaxExecutions);
        EditorRateWindowLabelText.Text = _localization.Text(AutomationTextKeys.EditorRateWindow);
        EditorPreviewLifetimeLabelText.Text = _localization.Text(AutomationTextKeys.EditorPreviewLifetime);
        SetButtonText(ApplyEditorButton, AutomationTextKeys.EditorApply);
        SetButtonText(ResetEditorButton, AutomationTextKeys.EditorReset);

        PreviewTitleText.Text = _localization.Text(AutomationTextKeys.PreviewHeader);
        PreviewSimulationBadgeText.Text = AutomationConstants.SimulationLabel;
        PreviewSimulationNoteText.Text = _localization.Text(AutomationTextKeys.PreviewSimulationNote);
        ConfirmCheckBox.Content = _localization.Text(AutomationTextKeys.PreviewConfirmation);
        AutomationProperties.SetName(ConfirmCheckBox, _localization.Text(AutomationTextKeys.PreviewConfirmation));
        SetButtonText(CreatePreviewButton, AutomationTextKeys.ButtonCreatePreview);
        SetButtonText(ConfirmSimulateButton, AutomationTextKeys.ButtonConfirmSimulate);
        SetButtonText(CancelSimulationButton, AutomationTextKeys.ButtonCancelSimulation);
        SetButtonText(DiscardPreviewButton, AutomationTextKeys.ButtonDiscardPreview);

        ResultTitleText.Text = _localization.Text(AutomationTextKeys.ResultHeader);
        ResultSimulationBadgeText.Text = AutomationConstants.SimulationLabel;
        ResultSimulationNoteText.Text = _localization.Text(AutomationTextKeys.ResultSimulationNote);
        ResultEmptyText.Text = _localization.Text(AutomationTextKeys.ResultEmpty);

        HistoryTitleText.Text = _localization.Text(AutomationTextKeys.HistoryHeader);
        HistorySimulationBadgeText.Text = AutomationConstants.SimulationLabel;
        HistorySimulationNoteText.Text = _localization.Text(AutomationTextKeys.HistorySimulationNote);
        HistoryBoundedNoteText.Text = _localization.Text(AutomationTextKeys.HistoryBoundedFormat, _simulator.History.MaxReceipts);
        HistoryEmptyText.Text = _localization.Text(AutomationTextKeys.HistoryEmpty);
        SetButtonText(ClearHistoryButton, AutomationTextKeys.ButtonClearHistory);

        EditorRuleNameText.Text = _localization.Text(AutomationTextKeys.EditorRuleNameFormat, _localization.Describe(_selectedRuleId));
        EditorPrimaryLabelText.Text = _localization.Text(AutomationTextKeys.RulePrimaryThreshold(_selectedRuleId));
        EditorSecondaryLabelText.Text = _localization.Text(AutomationTextKeys.RuleSecondaryThreshold(_selectedRuleId));
        RefreshKillSwitchStateText();
    }

    private void SetButtonText(Button button, string key)
    {
        var text = _localization.Text(key);
        button.Content = text;
        AutomationProperties.SetName(button, text);
    }

    private void SetStatus(string text, bool isError)
    {
        StatusText.Text = text;
        StatusText.Foreground = (Brush)FindResource(isError ? "ErrorBrush" : "MutedBrush");
    }

    private void RefreshKillSwitchStateText()
    {
        KillSwitchStateText.Text = _localization.Text(_simulator.KillSwitchActive ? AutomationTextKeys.KillSwitchActive : AutomationTextKeys.KillSwitchInactive);
        KillSwitchStateText.Foreground = (Brush)FindResource(_simulator.KillSwitchActive ? "WarningBrush" : "GreenBrush");
    }

    private void UpdateCommandStates()
    {
        var idle = !_isRunning;
        EvaluateButton.IsEnabled = idle;
        ResetScenarioButton.IsEnabled = idle;
        ScenarioCombo.IsEnabled = idle;
        LanguageCombo.IsEnabled = idle;
        EditorFormPanel.IsEnabled = idle;
        CreatePreviewButton.IsEnabled = idle;
        ConfirmCheckBox.IsEnabled = idle && _preview is not null;
        ConfirmSimulateButton.IsEnabled = idle && _preview is not null && ConfirmCheckBox.IsChecked == true && KillSwitchCheckBox.IsChecked != true;
        CancelSimulationButton.IsEnabled = !idle;
        DiscardPreviewButton.IsEnabled = idle && _preview is not null;
        ClearHistoryButton.IsEnabled = idle;
    }

    private void DiscardPreviewInternal()
    {
        _preview = null;
        ConfirmCheckBox.IsChecked = false;
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshing || LanguageCombo.SelectedItem is not LanguageOption option)
        {
            return;
        }

        _localization.SelectLanguage(option.Code);
        RefreshAll(reloadEditor: true);
    }

    private void ScenarioCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshing || ScenarioCombo.SelectedItem is not ScenarioOption option)
        {
            return;
        }

        _selectedScenario = option.Kind;
        LoadScenario(resetHistory: false);
        RefreshAll(reloadEditor: true);
        SetStatus(string.Empty, isError: false);
    }

    private void RulesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshing || RulesList.SelectedItem is not RuleOverviewItem item || item.RuleId == _selectedRuleId)
        {
            return;
        }

        _selectedRuleId = item.RuleId;
        DiscardPreviewInternal();
        RefreshAll(reloadEditor: true);
    }

    private void EvaluateButton_Click(object sender, RoutedEventArgs e)
    {
        EvaluateCurrentScenario();
        RefreshAll(reloadEditor: false);
    }

    private void ResetScenarioButton_Click(object sender, RoutedEventArgs e)
    {
        LoadScenario(resetHistory: false);
        RefreshAll(reloadEditor: true);
        SetStatus(string.Empty, isError: false);
    }

    private void CreatePreviewButton_Click(object sender, RoutedEventArgs e)
    {
        EvaluateCurrentScenario();
        var result = _simulator.CreatePreview(_scenarioBundle.Snapshot, _configurations, _selectedRuleId);
        if (result.Created && result.Preview is not null)
        {
            _preview = result.Preview;
            ConfirmCheckBox.IsChecked = false;
            SetStatus(_localization.Text(AutomationTextKeys.PreviewCreated), isError: false);
        }
        else
        {
            _preview = null;
            SetStatus($"{_localization.Text(AutomationTextKeys.PreviewRejected)} {_localization.Text(result.ReasonKey)}", isError: true);
        }

        RefreshAll(reloadEditor: false);
    }

    private void ConfirmCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isRefreshing)
        {
            UpdateCommandStates();
        }
    }

    private async void ConfirmSimulateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || _preview is null || ConfirmCheckBox.IsChecked != true)
        {
            return;
        }

        var preview = _preview;
        _isRunning = true;
        _cancellation = new CancellationTokenSource();
        SetStatus(_localization.Text(AutomationTextKeys.PreviewProgress), isError: false);
        UpdateCommandStates();

        try
        {
            var receipt = await _simulator.ExecuteAsync(
                preview,
                _scenarioBundle.Snapshot,
                _configurations,
                userConfirmed: true,
                _cancellation.Token);
            _lastReceipt = receipt;
            _preview = null;
            ConfirmCheckBox.IsChecked = false;
            EvaluateCurrentScenario();
            SetStatus(_localization.Text(receipt.OutcomeKey), receipt.RequiresHumanEscalation || receipt.Outcome != SimulationReceiptOutcome.Succeeded);
        }
        catch (OperationCanceledException)
        {
            SetStatus(_localization.Text(AutomationTextKeys.ActionResultCancelled), isError: false);
        }
        catch (Exception)
        {
            SetStatus(_localization.Text(AutomationTextKeys.ActionResultUnexpectedError), isError: true);
        }
        finally
        {
            _isRunning = false;
            _cancellation?.Dispose();
            _cancellation = null;
            RefreshAll(reloadEditor: false);
        }
    }

    private void CancelSimulationButton_Click(object sender, RoutedEventArgs e)
    {
        RequestCancellation();
    }

    private void RequestCancellation()
    {
        if (!_isRunning)
        {
            return;
        }

        _cancellation?.Cancel();
        CancelSimulationButton.IsEnabled = false;
        SetStatus(_localization.Text(AutomationTextKeys.PreviewCancelRequested), isError: false);
    }

    private void DiscardPreviewButton_Click(object sender, RoutedEventArgs e)
    {
        DiscardPreviewInternal();
        RefreshAll(reloadEditor: false);
        SetStatus(string.Empty, isError: false);
    }

    private void ApplyEditorButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyEditor();
    }

    private void ResetEditorButton_Click(object sender, RoutedEventArgs e)
    {
        ResetEditor();
    }

    private void KillSwitchCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || !IsLoaded)
        {
            return;
        }

        _simulator.SetKillSwitch(KillSwitchCheckBox.IsChecked == true);
        EvaluateCurrentScenario();
        RefreshAll(reloadEditor: false);
        SetStatus(_localization.Text(_simulator.KillSwitchActive ? AutomationTextKeys.KillSwitchActive : AutomationTextKeys.KillSwitchInactive), isError: _simulator.KillSwitchActive);
    }

    private void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        _simulator.ClearHistory();
        RefreshAll(reloadEditor: false);
        SetStatus(string.Empty, isError: false);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isRunning)
        {
            RequestCancellation();
            e.Handled = true;
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _cancellation?.Cancel();
    }
}
