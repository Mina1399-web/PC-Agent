namespace HostAgent.AutomationCenter;

public sealed partial class AutomationCenterSimulator
{
    private readonly IClock _clock;
    private readonly RuleEvaluator _evaluator;
    private readonly ISimulatedActionAdapter _adapter;
    private readonly ExecutionLedger _ledger;
    private readonly SimulationHistory _history;
    private readonly IssuedPreviewStore _issuedPreviews;
    private readonly object _executionGate = new();
    private int _killSwitchActive;

    public AutomationCenterSimulator(
        IClock clock,
        ISimulatedActionAdapter adapter,
        int maxHistoryReceipts = AutomationConstants.DefaultMaxHistoryReceipts,
        int maxLedgerEvents = AutomationConstants.DefaultMaxLedgerEvents)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(adapter);
        _clock = clock;
        _evaluator = new RuleEvaluator(clock);
        _adapter = adapter;
        _ledger = new ExecutionLedger(maxLedgerEvents);
        _history = new SimulationHistory(maxHistoryReceipts);
        _issuedPreviews = new IssuedPreviewStore(AutomationConstants.DefaultMaxIssuedPreviews);
    }

    public ExecutionLedger Ledger => _ledger;

    public SimulationHistory History => _history;

    public bool KillSwitchActive => Volatile.Read(ref _killSwitchActive) != 0;

    public void SetKillSwitch(bool active)
    {
        lock (_executionGate)
        {
            Volatile.Write(ref _killSwitchActive, active ? 1 : 0);
        }
    }

    public void ClearHistory() => _history.Clear();

    public void ClearLedger() => _ledger.Clear();

    public EvaluationReport Evaluate(EvidenceSnapshot? snapshot, RuleConfigurationSet? configurations) =>
        _evaluator.Evaluate(snapshot, configurations, _ledger, KillSwitchActive);

    public PreviewCreationResult CreatePreview(EvidenceSnapshot? snapshot, RuleConfigurationSet? configurations, RuleId ruleId)
    {
        var report = Evaluate(snapshot, configurations);
        if (!report.InputValid || snapshot is null || configurations is null)
        {
            return new PreviewCreationResult(
                Created: false,
                Preview: null,
                CandidateStatus.Blocked,
                BlockReason.InvalidInput,
                InsufficientReason.None,
                CooldownReason.None,
                report.InputErrorKey ?? AutomationTextKeys.ValidationInvalidInput);
        }

        var candidate = report.Find(ruleId);
        if (candidate is null)
        {
            return new PreviewCreationResult(
                Created: false,
                Preview: null,
                CandidateStatus.Blocked,
                BlockReason.RuleGuardFailed,
                InsufficientReason.None,
                CooldownReason.None,
                AutomationTextKeys.ValidationUnsupportedRule);
        }

        if (candidate.Status != CandidateStatus.Actionable || !candidate.CanExecuteSimulation || candidate.ProposedAction is null)
        {
            return PreviewCreationResult.Rejected(candidate);
        }

        if (!RuleCatalog.TryGet(ruleId, out var definition) || !definition.ExecutableSimulation)
        {
            return PreviewCreationResult.Rejected(candidate);
        }

        var parameters = BuildParameters(definition, snapshot);
        if (parameters is null)
        {
            return new PreviewCreationResult(
                Created: false,
                Preview: null,
                CandidateStatus.Blocked,
                BlockReason.InvalidInput,
                InsufficientReason.None,
                CooldownReason.None,
                AutomationTextKeys.ValidationInvalidParameters);
        }

        if (!parameters.IsValid(out var parameterError))
        {
            return new PreviewCreationResult(
                Created: false,
                Preview: null,
                CandidateStatus.Blocked,
                BlockReason.InvalidInput,
                InsufficientReason.None,
                CooldownReason.None,
                parameterError);
        }

        var configuration = configurations.Get(ruleId);
        var nowUtc = _clock.UtcNow;
        var preview = new SimulationPreview(
            PreviewId: Guid.NewGuid().ToString("N"),
            ruleId,
            candidate.ActionId,
            snapshot.Target,
            snapshot.SnapshotId,
            CreatedAtUtc: nowUtc,
            ExpiresAtUtc: nowUtc + configuration.PreviewLifetime,
            EvidenceFingerprint: SimulationFingerprint.ForEvidence(snapshot),
            ConfigurationFingerprint: SimulationFingerprint.ForConfiguration(configuration),
            candidate.ProposedAction,
            parameters,
            IsSimulationOnly: true,
            SimulationLabel: AutomationConstants.SimulationLabel);

        if (!preview.IsValid(out var previewError))
        {
            return new PreviewCreationResult(
                Created: false,
                Preview: null,
                CandidateStatus.Blocked,
                BlockReason.InvalidInput,
                InsufficientReason.None,
                CooldownReason.None,
                previewError);
        }

        _issuedPreviews.Add(preview);
        return PreviewCreationResult.Success(preview);
    }
}
