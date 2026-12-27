using System.Collections.Immutable;
using Xunit;

namespace HostAgent.AutomationCenter.Tests;

public sealed class RuleEvaluatorTests
{
    [Fact]
    public void Evaluate_IsDeterministic_ForSameInputs()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var ledger = new ExecutionLedger();

        var first = evaluator.Evaluate(snapshot, configurations, ledger, killSwitchActive: false);
        var second = evaluator.Evaluate(snapshot, configurations, ledger, killSwitchActive: false);

        Assert.True(first.InputValid);
        Assert.True(first.IsSimulationOnly);
        Assert.Equal(first.SnapshotId, second.SnapshotId);
        Assert.Equal(first.EvaluatedAtUtc, second.EvaluatedAtUtc);
        Assert.Equal(first.Candidates.Length, second.Candidates.Length);
        for (var index = 0; index < first.Candidates.Length; index++)
        {
            var left = first.Candidates[index];
            var right = second.Candidates[index];
            Assert.Equal(left.RuleId, right.RuleId);
            Assert.Equal(left.Status, right.Status);
            Assert.Equal(left.BlockReason, right.BlockReason);
            Assert.Equal(left.InsufficientReason, right.InsufficientReason);
            Assert.Equal(left.CooldownReason, right.CooldownReason);
            Assert.Equal(left.CanExecuteSimulation, right.CanExecuteSimulation);
            Assert.Equal(left.StatusReasonKey, right.StatusReasonKey);
            Assert.Equal(left.EvidenceSummary.ToArray(), right.EvidenceSummary.ToArray());
        }
    }

    [Fact]
    public void Freshness_IsInclusiveAtMaxAge_AndStaleAfterBoundary()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);

        var exactBoundary = evaluator.Evaluate(TestData.LowSpaceSnapshot(measuredAt: TestData.Now - TimeSpan.FromMinutes(5)), configurations, null, false);
        var stale = evaluator.Evaluate(TestData.LowSpaceSnapshot(measuredAt: TestData.Now - TimeSpan.FromMinutes(5) - TimeSpan.FromTicks(1)), configurations, null, false);
        var future = evaluator.Evaluate(TestData.LowSpaceSnapshot(measuredAt: TestData.Now + TimeSpan.FromTicks(1)), configurations, null, false);

        var boundaryCandidate = Candidate(exactBoundary, RuleId.LowFreeSpaceMaintenancePreview);
        Assert.Equal(CandidateStatus.Actionable, boundaryCandidate.Status);
        Assert.True(boundaryCandidate.CanExecuteSimulation);

        var staleCandidate = Candidate(stale, RuleId.LowFreeSpaceMaintenancePreview);
        Assert.Equal(CandidateStatus.InsufficientEvidence, staleCandidate.Status);
        Assert.Equal(InsufficientReason.StaleEvidence, staleCandidate.InsufficientReason);
        Assert.False(staleCandidate.CanExecuteSimulation);

        var futureCandidate = Candidate(future, RuleId.LowFreeSpaceMaintenancePreview);
        Assert.Equal(CandidateStatus.InsufficientEvidence, futureCandidate.Status);
        Assert.Equal(InsufficientReason.FutureTimestamp, futureCandidate.InsufficientReason);
        Assert.False(futureCandidate.CanExecuteSimulation);
    }

    [Fact]
    public void TargetMismatchInEvidence_FailsClosed()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var snapshot = TestData.LowSpaceSnapshot();
        var mismatchedItem = snapshot.Items[0] with { TargetId = "synthetic://other-target" };
        var items = snapshot.Items.SetItem(0, mismatchedItem);

        var report = evaluator.Evaluate(snapshot with { Items = items }, TestData.EnabledAll(), null, false);

        Assert.False(report.InputValid);
        Assert.Equal(AutomationTextKeys.ValidationTargetMismatch, report.InputErrorKey);
        Assert.All(report.Candidates, candidate =>
        {
            Assert.Equal(CandidateStatus.Blocked, candidate.Status);
            Assert.Equal(BlockReason.InvalidTargetIdentity, candidate.BlockReason);
            Assert.False(candidate.CanExecuteSimulation);
        });
    }

    [Fact]
    public void InvalidTargetIdentity_FailsClosed()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var invalidTarget = new TargetIdentity("real-device-01", TargetKind.SyntheticWorkstation, "real-device-01");
        var snapshot = TestData.LowSpaceSnapshot(target: invalidTarget);

        var report = evaluator.Evaluate(snapshot, TestData.EnabledAll(), null, false);

        Assert.False(report.InputValid);
        Assert.Equal(AutomationTextKeys.ValidationInvalidTargetIdentity, report.InputErrorKey);
        Assert.All(report.Candidates, candidate =>
        {
            Assert.Equal(CandidateStatus.Blocked, candidate.Status);
            Assert.Equal(BlockReason.InvalidTargetIdentity, candidate.BlockReason);
            Assert.False(candidate.CanExecuteSimulation);
        });
    }

    [Fact]
    public void InvalidSnapshotAndNonUtcTimestamps_FailClosed()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var snapshot = TestData.LowSpaceSnapshot();

        var defaultItemsReport = evaluator.Evaluate(snapshot with { Items = default(ImmutableArray<EvidenceItem>) }, TestData.EnabledAll(), null, false);
        var nonUtcItems = snapshot.Items.Select(item => item with { MeasuredAtUtc = item.MeasuredAtUtc.ToOffset(TimeSpan.FromHours(1)) }).ToImmutableArray();
        var nonUtcReport = evaluator.Evaluate(snapshot with { Items = nonUtcItems }, TestData.EnabledAll(), null, false);
        var invalidItem = TestData.Number("ev-free-space", TestData.Workstation.Id, EvidenceSource.SyntheticCollector, EvidenceType.FreeSpacePercent, EvidenceStatus.Complete, TestData.Now, double.NaN);

        Assert.False(invalidItem.IsValid(out _));
        Assert.False(defaultItemsReport.InputValid);
        Assert.False(nonUtcReport.InputValid);
        Assert.All(defaultItemsReport.Candidates, candidate => Assert.Equal(BlockReason.InvalidInput, candidate.BlockReason));
        Assert.All(nonUtcReport.Candidates, candidate => Assert.Equal(BlockReason.InvalidInput, candidate.BlockReason));
    }

    [Fact]
    public void MissingRequiredEvidence_BlocksActionAndListsMissingType()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var snapshot = TestData.LowSpaceSnapshot(tempFootprint: null);

        var report = evaluator.Evaluate(snapshot, TestData.EnabledAll(), null, false);
        var candidate = Candidate(report, RuleId.LowFreeSpaceMaintenancePreview);

        Assert.Equal(CandidateStatus.InsufficientEvidence, candidate.Status);
        Assert.Equal(InsufficientReason.MissingEvidence, candidate.InsufficientReason);
        Assert.Contains(EvidenceType.TempFootprintBytes, candidate.MissingEvidence);
        Assert.Null(candidate.ProposedAction);
        Assert.False(candidate.CanExecuteSimulation);
    }

    [Theory]
    [InlineData(EvidenceStatus.Partial, InsufficientReason.PartialEvidence)]
    [InlineData(EvidenceStatus.Unavailable, InsufficientReason.UnavailableEvidence)]
    [InlineData(EvidenceStatus.Denied, InsufficientReason.DeniedEvidence)]
    [InlineData(EvidenceStatus.Uncertain, InsufficientReason.UncertainEvidence)]
    public void IncompleteEvidence_BlocksAction(EvidenceStatus status, InsufficientReason expectedReason)
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var snapshot = TestData.LowSpaceSnapshot(freeSpaceStatus: status);

        var report = evaluator.Evaluate(snapshot, TestData.EnabledAll(), null, false);
        var candidate = Candidate(report, RuleId.LowFreeSpaceMaintenancePreview);

        Assert.Equal(CandidateStatus.InsufficientEvidence, candidate.Status);
        Assert.Equal(expectedReason, candidate.InsufficientReason);
        Assert.Contains(EvidenceType.FreeSpacePercent, candidate.MissingEvidence);
        Assert.False(candidate.CanExecuteSimulation);
    }

    [Fact]
    public void IncompleteRiskEvidence_BlocksAction()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var snapshot = TestData.LowSpaceSnapshot();
        var items = snapshot.Items.Select(item => item.Type == EvidenceType.SecurityRisk
            ? item with { Status = EvidenceStatus.Uncertain, BooleanValue = null, Code = EvidenceCode.None }
            : item).ToImmutableArray();

        var report = evaluator.Evaluate(snapshot with { Items = items }, TestData.EnabledAll(), null, false);
        var candidate = Candidate(report, RuleId.LowFreeSpaceMaintenancePreview);

        Assert.Equal(CandidateStatus.InsufficientEvidence, candidate.Status);
        Assert.Equal(InsufficientReason.UncertainEvidence, candidate.InsufficientReason);
        Assert.Contains(EvidenceType.SecurityRisk, candidate.MissingEvidence);
        Assert.False(candidate.CanExecuteSimulation);
    }

    [Fact]
    public void ContradictoryEvidence_BlocksAllRules()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var snapshot = TestData.LowSpaceSnapshot(conflictingFreeSpace: 42);

        var report = evaluator.Evaluate(snapshot, TestData.EnabledAll(), null, false);

        Assert.False(report.InputValid);
        Assert.Equal(AutomationTextKeys.BlockReason(BlockReason.ConflictingEvidence), report.InputErrorKey);
        Assert.All(report.Candidates, candidate =>
        {
            Assert.Equal(CandidateStatus.Blocked, candidate.Status);
            Assert.Equal(BlockReason.ConflictingEvidence, candidate.BlockReason);
            Assert.False(candidate.CanExecuteSimulation);
        });
    }

    [Fact]
    public void HealthyEvidence_ProducesHealthyCandidatesWithoutActions()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);

        var report = evaluator.Evaluate(TestData.HealthySnapshot(), TestData.EnabledAll(), null, false);

        var lowSpace = Candidate(report, RuleId.LowFreeSpaceMaintenancePreview);
        var cpu = Candidate(report, RuleId.SustainedCpuLoadGuidance);
        Assert.Equal(CandidateStatus.AlreadyHealthy, lowSpace.Status);
        Assert.Equal(CandidateStatus.AlreadyHealthy, cpu.Status);
        Assert.Null(lowSpace.ProposedAction);
        Assert.Null(cpu.ProposedAction);
        Assert.All(report.Candidates, candidate => Assert.False(candidate.CanExecuteSimulation));
    }

    [Theory]
    [InlineData(EvidenceType.SecurityRisk, BlockReason.SecurityRisk)]
    [InlineData(EvidenceType.FirmwareRisk, BlockReason.FirmwareRisk)]
    [InlineData(EvidenceType.PrivilegeRisk, BlockReason.PrivilegeRisk)]
    [InlineData(EvidenceType.DestructiveIntent, BlockReason.DestructiveIntent)]
    [InlineData(EvidenceType.UnknownRisk, BlockReason.UnknownRisk)]
    public void RiskEvidence_BlocksAction(EvidenceType riskType, BlockReason expectedReason)
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var snapshot = TestData.LowSpaceSnapshot(presentRisk: riskType);

        var report = evaluator.Evaluate(snapshot, TestData.EnabledAll(), null, false);
        var candidate = Candidate(report, RuleId.LowFreeSpaceMaintenancePreview);

        Assert.Equal(CandidateStatus.Blocked, candidate.Status);
        Assert.Equal(expectedReason, candidate.BlockReason);
        Assert.Equal(Severity.Critical, candidate.Severity);
        Assert.Equal(Urgency.High, candidate.Urgency);
        Assert.Null(candidate.ProposedAction);
        Assert.False(candidate.CanExecuteSimulation);
    }

    [Fact]
    public void DefaultOff_BlocksExactRuleUntilExplicitOptIn()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var snapshot = TestData.LowSpaceSnapshot();

        var defaultReport = evaluator.Evaluate(snapshot, RuleConfigurationSet.CreateDefault(), null, false);
        var wrongRuleReport = evaluator.Evaluate(snapshot, TestData.Enabled(RuleId.SustainedCpuLoadGuidance), null, false);
        var enabledReport = evaluator.Evaluate(snapshot, TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview), null, false);

        var defaultCandidate = Candidate(defaultReport, RuleId.LowFreeSpaceMaintenancePreview);
        Assert.Equal(CandidateStatus.Blocked, defaultCandidate.Status);
        Assert.Equal(BlockReason.RuleDisabled, defaultCandidate.BlockReason);
        Assert.False(defaultCandidate.CanExecuteSimulation);
        Assert.NotNull(defaultCandidate.ProposedAction);

        var wrongRuleCandidate = Candidate(wrongRuleReport, RuleId.LowFreeSpaceMaintenancePreview);
        Assert.Equal(BlockReason.RuleDisabled, wrongRuleCandidate.BlockReason);
        Assert.False(wrongRuleCandidate.CanExecuteSimulation);

        var enabledCandidate = Candidate(enabledReport, RuleId.LowFreeSpaceMaintenancePreview);
        Assert.Equal(CandidateStatus.Actionable, enabledCandidate.Status);
        Assert.True(enabledCandidate.CanExecuteSimulation);
        Assert.True(enabledCandidate.RequiresExplicitConfirmation);
        Assert.Equal(ActionId.PreviewQuarantineCurrentUserTemp, enabledCandidate.ActionId);
        Assert.False(enabledCandidate.FreesDiskSpace);
        Assert.True(enabledCandidate.SupportsReversibleRecovery);
    }

    [Fact]
    public void SustainedCpuLoad_IsInformationalGuidanceOnly()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var snapshot = TestData.CpuSnapshot();

        var disabled = Candidate(evaluator.Evaluate(snapshot, RuleConfigurationSet.CreateDefault(), null, false), RuleId.SustainedCpuLoadGuidance);
        var enabled = Candidate(evaluator.Evaluate(snapshot, TestData.Enabled(RuleId.SustainedCpuLoadGuidance), null, false), RuleId.SustainedCpuLoadGuidance);

        Assert.Equal(CandidateStatus.Blocked, disabled.Status);
        Assert.Equal(BlockReason.RuleDisabled, disabled.BlockReason);
        Assert.Equal(CandidateStatus.Informational, enabled.Status);
        Assert.False(enabled.CanExecuteSimulation);
        Assert.False(enabled.RequiresExplicitConfirmation);
        Assert.Equal(ActionId.ShowCpuDiagnosticGuidance, enabled.ActionId);
        Assert.Equal(ActionId.ShowCpuDiagnosticGuidance, enabled.ProposedAction?.ActionId);
        Assert.True(enabled.IsSimulationOnly);
        Assert.False(enabled.FreesDiskSpace);
    }

    [Fact]
    public void LowSpaceRule_GuardsTemperatureFootprintAndReversibleCapability()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);

        var hot = Candidate(evaluator.Evaluate(TestData.LowSpaceSnapshot(temperature: 90), configurations, null, false), RuleId.LowFreeSpaceMaintenancePreview);
        var zeroFootprint = Candidate(evaluator.Evaluate(TestData.LowSpaceSnapshot(tempFootprint: 0), configurations, null, false), RuleId.LowFreeSpaceMaintenancePreview);
        var notReversible = Candidate(evaluator.Evaluate(TestData.LowSpaceSnapshot(reversible: false), configurations, null, false), RuleId.LowFreeSpaceMaintenancePreview);

        Assert.Equal(CandidateStatus.Blocked, hot.Status);
        Assert.Equal(BlockReason.RuleGuardFailed, hot.BlockReason);
        Assert.Equal(CandidateStatus.Blocked, zeroFootprint.Status);
        Assert.Equal(BlockReason.RuleGuardFailed, zeroFootprint.BlockReason);
        Assert.Equal(CandidateStatus.Blocked, notReversible.Status);
        Assert.Equal(BlockReason.UnsupportedCapability, notReversible.BlockReason);
        Assert.False(hot.CanExecuteSimulation);
        Assert.False(zeroFootprint.CanExecuteSimulation);
        Assert.False(notReversible.CanExecuteSimulation);
    }

    [Fact]
    public void CacheRule_RequiresMockTargetKindAndReversibleCapability()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var configurations = TestData.Enabled(RuleId.ReversibleSyntheticCacheReset);
        var cacheSnapshot = TestData.CacheSnapshot();
        var workstationItems = cacheSnapshot.Items.Select(item => item with { TargetId = TestData.Workstation.Id }).ToImmutableArray();
        var wrongTarget = cacheSnapshot with { Target = TestData.Workstation, Items = workstationItems };

        var mismatch = Candidate(evaluator.Evaluate(wrongTarget, configurations, null, false), RuleId.ReversibleSyntheticCacheReset);
        var success = Candidate(evaluator.Evaluate(cacheSnapshot, configurations, null, false), RuleId.ReversibleSyntheticCacheReset);
        var unsupported = Candidate(evaluator.Evaluate(TestData.CacheSnapshot(reversible: false), configurations, null, false), RuleId.ReversibleSyntheticCacheReset);

        Assert.Equal(CandidateStatus.Blocked, mismatch.Status);
        Assert.Equal(BlockReason.TargetKindMismatch, mismatch.BlockReason);
        Assert.Equal(CandidateStatus.Actionable, success.Status);
        Assert.True(success.CanExecuteSimulation);
        Assert.True(success.SupportsReversibleRecovery);
        Assert.False(success.FreesDiskSpace);
        Assert.Equal(ActionId.SimulateResetSyntheticCache, success.ActionId);
        Assert.Equal(CandidateStatus.Blocked, unsupported.Status);
        Assert.Equal(BlockReason.UnsupportedCapability, unsupported.BlockReason);
    }

    [Fact]
    public void Diagnosis_RemainsInferenceOnly_AndEvidenceStaysDistinct()
    {
        var clock = new ManualClock(TestData.Now);
        var evaluator = new RuleEvaluator(clock);
        var candidate = Candidate(
            evaluator.Evaluate(TestData.LowSpaceSnapshot(), TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview), null, false),
            RuleId.LowFreeSpaceMaintenancePreview);

        Assert.Equal(CauseCertainty.InferenceOnly, candidate.CauseCertainty);
        Assert.Equal(AutomationTextKeys.CauseCertainty(CauseCertainty.InferenceOnly), candidate.CauseCertaintyKey);
        Assert.NotEqual(candidate.ObservedSymptomKey, candidate.PossibleCauseKey);
        Assert.NotEmpty(candidate.EvidenceSummary);
        Assert.Contains(candidate.EvidenceSummary, item => item.Type == EvidenceType.FreeSpacePercent && item.NumericValue == 7);

        var english = new AutomationLocalization(new System.Globalization.CultureInfo("en"));
        var causeText = english.Text(candidate.PossibleCauseKey);
        Assert.Contains("Possible cause", causeText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("proven", causeText, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(nameof(CauseCertainty.InferenceOnly), english.Text(candidate.CauseCertaintyKey));
        Assert.NotEqual(candidate.PossibleCauseKey, candidate.ObservedSymptomKey);
    }

    private static RuleCandidate Candidate(EvaluationReport report, RuleId ruleId)
    {
        var candidate = report.Find(ruleId);
        Assert.NotNull(candidate);
        return candidate!;
    }
}
