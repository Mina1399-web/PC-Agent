using System;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using HostAgent.AutomationCenter;

namespace HostAgent.Desktop;

public partial class AutomationSimulationWindow
{
    private static readonly SyntheticScenarioKind[] ScenarioKinds =
    [
        SyntheticScenarioKind.LowFreeSpaceNeed,
        SyntheticScenarioKind.ReversibleCacheReset
    ];

    private readonly AutomationLocalization _localization;
    private readonly SystemClock _clock = new();
    private readonly SyntheticSimulationAdapter _adapter;
    private readonly AutomationCenterSimulator _simulator;
    private SyntheticScenarioBundle _scenario;
    private SimulationPreview? _preview;
    private bool _closed;
    private CancellationTokenSource? _executionCancellation;
    private bool _executing;
    private readonly LocalAutomationCpuGuidanceView? _liveGuidance;
    private readonly LocalAutomationDiskSpaceRuleView? _lowFreeSpaceView;

    public AutomationSimulationWindow(AutomationLocalization localization)
        : this(localization, liveSourceProvider: null, utcNow: null)
    {
    }

    internal AutomationSimulationWindow(
        AutomationLocalization localization,
        Func<LocalCpuGuidanceSource>? liveSourceProvider,
        Func<DateTimeOffset>? utcNow)
        : this(localization, liveSourceProvider, utcNow, null, null, null, null, null)
    {
    }

    internal AutomationSimulationWindow(
        AutomationLocalization localization,
        Func<LocalCpuGuidanceSource>? liveSourceProvider,
        Func<DateTimeOffset>? utcNow,
        string? selectedVolume,
        Func<string, bool>? supportedDefaultVolume,
        Func<bool>? developerModeGate,
        Action<string>? reviewRoute,
        Func<LocalDiskSpaceSource>? diskSourceProvider,
        Action<AutomationMaintenanceReviewRequest>? scopedReviewRoute = null,
        AutomationMaintenanceSession? maintenanceSession = null)
    {
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _scenario = SyntheticScenarioCatalog.Create(ScenarioKinds[0], _clock.UtcNow);
        _adapter = new SyntheticSimulationAdapter(_clock, _scenario.ActionScript);
        _simulator = new AutomationCenterSimulator(_clock, _adapter);
        _simulator.SetKillSwitch(true);
        InitializeComponent();
        Closed += (_, _) =>
        {
            _closed = true;
            _executionCancellation?.Cancel();
            _liveGuidance?.Stop();
            _lowFreeSpaceView?.Stop();
        };
        ApplyText();
        ScenarioChoice.ItemsSource = Array.ConvertAll(ScenarioKinds,
            kind => new ScenarioItem(kind, _localization.Describe(kind)));
        ScenarioChoice.SelectedIndex = 0;
        SelectScenario(ScenarioKinds[0]);
        if (liveSourceProvider is null)
        {
            LiveGuidanceHost.Visibility = Visibility.Collapsed;
        }
        else
        {
            _liveGuidance = new LocalAutomationCpuGuidanceView(
                _localization, liveSourceProvider, utcNow ?? throw new ArgumentNullException(nameof(utcNow)));
            LiveGuidanceHost.Content = _liveGuidance;
        }

        if (diskSourceProvider is null || selectedVolume is null || supportedDefaultVolume is null ||
            developerModeGate is null)
        {
            LowFreeSpaceHost.Visibility = Visibility.Collapsed;
        }
        else
        {
            _lowFreeSpaceView = new LocalAutomationDiskSpaceRuleView(
                _localization, diskSourceProvider, utcNow ?? throw new ArgumentNullException(nameof(utcNow)),
                selectedVolume, supportedDefaultVolume, developerModeGate, reviewRoute, scopedReviewRoute, maintenanceSession);
            LowFreeSpaceHost.Content = _lowFreeSpaceView;
        }
    }

    internal bool KillSwitchActive => _simulator.KillSwitchActive;
    internal bool IsConfirmEnabled => ConfirmCheckBox.IsEnabled;
    internal bool IsChecked => ConfirmCheckBox.IsChecked == true;
    internal bool IsExecuteEnabled => ExecuteButton.IsEnabled;
    internal int AdapterExecuteCallCount => _adapter.ExecuteCallCount;

    internal bool IsScenarioEnabled => ScenarioChoice.IsEnabled;
    internal bool IsCreatePreviewEnabled => CreatePreviewButton.IsEnabled;
    internal bool IsCancelEnabled => CancelButton.IsEnabled;
    internal LocalAutomationCpuGuidanceView? LiveGuidance => _liveGuidance;
    internal bool HasLiveGuidance => _liveGuidance is not null;
    internal LocalAutomationDiskSpaceRuleView? LowFreeSpaceView => _lowFreeSpaceView;
    internal bool HasLowFreeSpaceView => _lowFreeSpaceView is not null;

    internal void SetConfirmedForTest(bool confirmed) => ConfirmCheckBox.IsChecked = confirmed;

    private sealed record ScenarioItem(SyntheticScenarioKind Kind, string Name)
    {
        public override string ToString() => Name;
    }


    private void ApplyText()
    {
        Title = _localization.Text(AutomationTextKeys.AppTitle);
        AutomationProperties.SetName(this, Title);
        TitleText.Text = Title;
        SimulationBannerText.Text = _localization.Text(AutomationTextKeys.AppSimulationBanner);
        SimulationScopeText.Text = _localization.Text(AutomationTextKeys.AppScenarioScope);
        ScenarioGroup.Header = _localization.Text(AutomationTextKeys.LabelScenario);
        AutomationProperties.SetName(ScenarioChoice, (string)ScenarioGroup.Header);
        AutomationProperties.SetHelpText(ScenarioChoice, _localization.Text(AutomationTextKeys.ScenarioDescriptionLabel));
        PreviewGroup.Header = _localization.Text(AutomationTextKeys.PreviewHeader);
        PreviewStatusText.Text = _localization.Text(AutomationTextKeys.PreviewEmpty);
        CreatePreviewButton.Content = _localization.Text(AutomationTextKeys.ButtonCreatePreview);
        ConfirmationGroup.Header = _localization.Text(AutomationTextKeys.PreviewSimulationNote);
        ConfirmCheckBox.Content = _localization.Text(AutomationTextKeys.PreviewConfirmation);
        ExecuteButton.Content = _localization.Text(AutomationTextKeys.ButtonConfirmSimulate);
        CancelButton.Content = _localization.Text(AutomationTextKeys.ButtonCancelSimulation);
        KillSwitchGroup.Header = _localization.Text(AutomationTextKeys.KillSwitchLabel);
        KillSwitchCheckBox.Content = _localization.Text(AutomationTextKeys.KillSwitchActive);
        KillSwitchButton.Content = _localization.Text(AutomationTextKeys.NextStepDisableKillSwitch);
        ResultGroup.Header = _localization.Text(AutomationTextKeys.ResultHeader);
        ResultText.Text = _localization.Text(AutomationTextKeys.OverviewNoLastRun);
    }

    private void ScenarioChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        if (_executing || _closed || ScenarioChoice.SelectedItem is not ScenarioItem item) return;
        SelectScenario(item.Kind);
    }

    private void CreatePreview(object sender, RoutedEventArgs eventArgs)
    {
        if (_executing || _closed || KillSwitchActive) return;
        InvalidatePreview();
        _scenario = SyntheticScenarioCatalog.Create(_scenario.Definition.Kind, _clock.UtcNow);
        _adapter.Script = _scenario.ActionScript;
        var configurations = RuleConfigurationSet.CreateDefault()
            .WithEnabled(_scenario.Definition.SuggestedRule, true);
        var result = _simulator.CreatePreview(_scenario.Snapshot, configurations, _scenario.Definition.SuggestedRule);
        _preview = result.Created ? result.Preview : null;
        PreviewStatusText.Text = _preview is null
            ? BuildRejectionText(result)
            : _localization.Text(
                AutomationTextKeys.PreviewDetailsFormat,
                _preview.PreviewId,
                _localization.Describe(_preview.RuleId),
                _localization.Describe(_preview.ActionId),
                $"{_preview.Target.DisplayName} ({_preview.Target.Id})",
                _preview.CreatedAtUtc, _preview.ExpiresAtUtc, _preview.EvidenceFingerprint)
              + "\n" + _localization.Text(AutomationTextKeys.RulePossibleCause(_preview.RuleId))
              + "\n" + _localization.Text(AutomationTextKeys.DetailExpectedOutcome) + ": "
              + _localization.Text(AutomationTextKeys.RuleExpectedOutcome(_preview.RuleId));
        RefreshControls();
    }

    private void ConfirmationChanged(object sender, RoutedEventArgs eventArgs)
    {
        if (ExecuteButton is null || ConfirmCheckBox is null) return;
        if (!CanConfirm && ConfirmCheckBox.IsChecked == true)
            ConfirmCheckBox.IsChecked = false;
        ExecuteButton.IsEnabled = CanConfirm && ConfirmCheckBox.IsChecked == true;
    }

    private bool CanConfirm => !_closed && !_executing && !KillSwitchActive && _preview is not null;

    private void ExecuteSimulation(object sender, RoutedEventArgs eventArgs)
    {
        if (!CanConfirm || _preview is not { } preview || ConfirmCheckBox.IsChecked != true) return;
        _executing = true;
        var cancellation = new CancellationTokenSource();
        _executionCancellation = cancellation;
        InvalidatePreview();
        RefreshControls();
        ResultText.Text = $"{_localization.Text(AutomationTextKeys.AppSimulationBadge)}\n{_localization.Text(AutomationTextKeys.PreviewProgress)}";
        var configurations = RuleConfigurationSet.CreateDefault().WithEnabled(preview.RuleId, true);
        _ = RunSimulationAsync(preview, _scenario, configurations, cancellation);
    }

    private async System.Threading.Tasks.Task RunSimulationAsync(
        SimulationPreview preview,
        SyntheticScenarioBundle scenario,
        RuleConfigurationSet configurations,
        CancellationTokenSource cancellation)
    {
        try
        {
            var receipt = await _simulator.ExecuteAsync(preview, scenario.Snapshot, configurations,
                userConfirmed: true, cancellation.Token).ConfigureAwait(true);
            if (!_closed) ResultText.Text = BuildReceiptText(receipt);
        }
        catch (OperationCanceledException)
        {
            if (!_closed) ResultText.Text = _localization.Text(AutomationTextKeys.AppSimulationBadge) + "\n"
                + _localization.Text(AutomationTextKeys.ActionResultCancelled);
        }
        catch (Exception)
        {
            if (!_closed) ResultText.Text = _localization.Text(AutomationTextKeys.AppSimulationBadge) + "\n"
                + _localization.Text(AutomationTextKeys.ActionResultUnexpectedError);
        }
        finally
        {
            _executing = false;
            _executionCancellation = null;
            cancellation.Dispose();
            if (!_closed) RefreshControls();
        }
    }

    private void CancelExecution(object sender, RoutedEventArgs eventArgs)
    {
        if (_executing) _executionCancellation?.Cancel();
        RefreshControls();
    }

    private void ToggleKillSwitch(object sender, RoutedEventArgs eventArgs)
    {
        if (_closed) return;
        var active = !KillSwitchActive;
        _simulator.SetKillSwitch(active);
        InvalidatePreview();
        if (active && _executing) _executionCancellation?.Cancel();
        RefreshControls();
    }

    private void SelectScenario(SyntheticScenarioKind kind)
    {
        _scenario = SyntheticScenarioCatalog.Create(kind, _clock.UtcNow);
        _adapter.Script = _scenario.ActionScript;
        ScenarioDescriptionText.Text = _localization.Text(AutomationTextKeys.ScenarioDescription(kind));
        InvalidatePreview();
        RefreshControls();
    }

    private void InvalidatePreview()
    {
        _preview = null;
        ConfirmCheckBox.IsChecked = false;
        PreviewStatusText.Text = _localization.Text(AutomationTextKeys.PreviewEmpty);
    }

    private void RefreshControls()
    {
        KillSwitchCheckBox.IsChecked = KillSwitchActive;
        KillSwitchCheckBox.Content = _localization.Text(KillSwitchActive
            ? AutomationTextKeys.KillSwitchActive : AutomationTextKeys.KillSwitchInactive);
        KillSwitchButton.Content = _localization.Text(KillSwitchActive
            ? AutomationTextKeys.NextStepDisableKillSwitch : AutomationTextKeys.KillSwitchLabel);
        KillSwitchButton.IsEnabled = !_closed && (!_executing || !KillSwitchActive);
        ScenarioChoice.IsEnabled = !_closed && !_executing;
        CreatePreviewButton.IsEnabled = !_closed && !_executing && !KillSwitchActive;
        ConfirmCheckBox.IsEnabled = CanConfirm;
        ExecuteButton.IsEnabled = CanConfirm && ConfirmCheckBox.IsChecked == true;
        CancelButton.IsEnabled = !_closed && _executing
            && _executionCancellation is { IsCancellationRequested: false };
    }
    private string BuildRejectionText(PreviewCreationResult result) =>
        $"{_localization.Text(AutomationTextKeys.PreviewRejected)}\n{_localization.Text(result.ReasonKey)}";

    private string BuildReceiptText(SimulationReceipt receipt) =>
        $"{_localization.Text(AutomationTextKeys.AppSimulationBadge)}\n" +
        $"{_localization.Text(AutomationTextKeys.ResultSimulationNote)}\n" +
        $"{_localization.Text(AutomationTextKeys.ResultOutcome)}: {_localization.Describe(receipt.Outcome)}\n" +
        $"{_localization.Text(receipt.PossibleCauseKey)}\n" +
        $"{_localization.Text(AutomationTextKeys.DetailExpectedOutcome)}: {_localization.Text(AutomationTextKeys.RuleExpectedOutcome(receipt.RuleId))}\n" +
        $"{_localization.Text(AutomationTextKeys.ResultAction)}: {_localization.Describe(receipt.ActionId)}" +
        (string.IsNullOrEmpty(receipt.FailureKey) ? string.Empty :
            $"\n{_localization.Text(AutomationTextKeys.ResultFailure)}: {_localization.Text(receipt.FailureKey)}") +
        (receipt.ReadbackResult is null ? string.Empty :
            $"\n{_localization.Text(AutomationTextKeys.ResultReadback)}: " +
            (receipt.ReadbackResult.Outcome == ReadbackOutcome.Verified
                ? _localization.Text(AutomationTextKeys.ResultSyntheticMatch)
                : _localization.Describe(receipt.ReadbackResult.Outcome))) +
        (string.IsNullOrEmpty(receipt.NextStepKey) ? string.Empty :
            $"\n{_localization.Text(AutomationTextKeys.ResultNextStep)}: {_localization.Text(receipt.NextStepKey)}");
}
