using Xunit;

namespace HostAgent.AutomationCenter.Tests;

public sealed class SimulationPreviewAndExecutionTests
{
    [Fact]
    public void CreatePreview_RequiresEnabledExecutableActionAndValidInputs()
    {
        var clock = new ManualClock(TestData.Now);
        var adapter = new SyntheticSimulationAdapter(clock, SyntheticActionScript.VerifiedSuccess(TimeSpan.Zero));
        var simulator = new AutomationCenterSimulator(clock, adapter);
        var snapshot = TestData.LowSpaceSnapshot();
        var enabled = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var disabled = TestData.DefaultConfigurations();

        var disabledPreview = simulator.CreatePreview(snapshot, disabled, RuleId.LowFreeSpaceMaintenancePreview);
        var missingEvidencePreview = simulator.CreatePreview(TestData.LowSpaceSnapshot(tempFootprint: null), enabled, RuleId.LowFreeSpaceMaintenancePreview);
        var invalidSnapshotPreview = simulator.CreatePreview(snapshot, enabled, RuleId.SustainedCpuLoadGuidance);
        var created = simulator.CreatePreview(snapshot, enabled, RuleId.LowFreeSpaceMaintenancePreview);

        Assert.False(disabledPreview.Created);
        Assert.Equal(CandidateStatus.Blocked, disabledPreview.CandidateStatus);
        Assert.Equal(BlockReason.RuleDisabled, disabledPreview.BlockReason);
        Assert.Null(disabledPreview.Preview);
        Assert.False(missingEvidencePreview.Created);
        Assert.Equal(CandidateStatus.InsufficientEvidence, missingEvidencePreview.CandidateStatus);
        Assert.False(invalidSnapshotPreview.Created);
        Assert.True(created.Created);
        Assert.NotNull(created.Preview);
        Assert.Equal(TestData.Now, created.Preview!.CreatedAtUtc);
        Assert.Equal(TestData.Now.AddMinutes(5), created.Preview.ExpiresAtUtc);
        Assert.True(created.Preview.IsSimulationOnly);
        Assert.Equal(AutomationConstants.SimulationLabel, created.Preview.SimulationLabel);
        Assert.Equal(ActionId.PreviewQuarantineCurrentUserTemp, created.Preview.ActionId);
        Assert.Equal(ActionParameterProfile.LowFreeSpaceTempPreview, created.Preview.Parameters.Profile);
        Assert.True(created.Preview.Parameters.ReversibleRecoveryRequested);
        Assert.False(created.Preview.Parameters.FreesDiskSpaceClaimed);
        Assert.Equal(0, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
    }

    [Fact]
    public async Task Execute_WithoutExplicitConfirmation_DoesNotCallAdapter()
    {
        var (clock, adapter, simulator) = CreateSimulator();
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);

        var receipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: false, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.NotConfirmed, receipt.Outcome);
        Assert.False(receipt.Confirmation.Confirmed);
        Assert.Null(receipt.ConfirmedAtUtc);
        Assert.Equal(SimulationConfirmationSource.None, receipt.Confirmation.Source);
        Assert.Equal(AutomationTextKeys.BlockReason(BlockReason.NotConfirmed), receipt.FailureKey);
        Assert.Equal(AutomationTextKeys.NextStepConfirmExplicitly, receipt.NextStepKey);
        Assert.False(receipt.RequiresHumanEscalation);
        Assert.Null(receipt.ActionResult);
        Assert.Null(receipt.ReadbackResult);
        Assert.Equal(0, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
        Assert.Equal(0, simulator.Ledger.CountAttempts(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id, clock.UtcNow, TimeSpan.FromHours(1)));
        Assert.Equal(1, simulator.History.Count);
        Assert.False(clock.UtcNow == default);
    }

    [Fact]
    public async Task Execute_VerifiedReadback_RecordsSimulationOnlySuccess()
    {
        var (clock, adapter, simulator) = CreateSimulator();
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);

        var receipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.Succeeded, receipt.Outcome);
        Assert.Equal(AutomationTextKeys.SimulationReceiptOutcome(SimulationReceiptOutcome.Succeeded), receipt.OutcomeKey);
        Assert.True(receipt.IsSimulationOnly);
        Assert.Equal(AutomationConstants.SimulationLabel, receipt.SimulationLabel);
        Assert.True(receipt.Confirmation.Confirmed);
        Assert.Equal(SimulationConfirmationSource.SyntheticUser, receipt.Confirmation.Source);
        Assert.Equal(TestData.Now, receipt.ConfirmedAtUtc);
        Assert.NotNull(receipt.ActionResult);
        Assert.Equal(SimulationActionOutcome.Succeeded, receipt.ActionResult!.Outcome);
        Assert.NotNull(receipt.ReadbackResult);
        Assert.Equal(ReadbackOutcome.Verified, receipt.ReadbackResult!.Outcome);
        Assert.True(receipt.ReversibleRecoveryVerified);
        Assert.False(receipt.FreesDiskSpace);
        Assert.False(receipt.RequiresHumanEscalation);
        Assert.Equal(AutomationTextKeys.None, receipt.FailureKey);
        Assert.Equal(AutomationTextKeys.NextStepNone, receipt.NextStepKey);
        Assert.Equal(1, adapter.ExecuteCallCount);
        Assert.Equal(1, adapter.ReadbackCallCount);
        Assert.Equal(1, simulator.Ledger.CountAttempts(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id, clock.UtcNow, TimeSpan.FromHours(1)));
        Assert.Equal(1, simulator.Ledger.CountExecutions(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id, clock.UtcNow, TimeSpan.FromHours(1)));
        Assert.Equal(1, simulator.History.Count);
        Assert.Equal(receipt.ReceiptId, simulator.History.Snapshot()[0].ReceiptId);
        Assert.False(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
    }

    [Fact]
    public async Task Execute_CacheSimulation_UsesMockTargetAndNeverClaimsDiskSpace()
    {
        var (_, adapter, simulator) = CreateSimulator();
        var snapshot = TestData.CacheSnapshot();
        var configurations = TestData.Enabled(RuleId.ReversibleSyntheticCacheReset);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.ReversibleSyntheticCacheReset);

        var receipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(TargetKind.SyntheticMockTarget, preview.Target.Kind);
        Assert.Equal(ActionId.SimulateResetSyntheticCache, preview.ActionId);
        Assert.Equal(ActionParameterProfile.SyntheticCacheReset, preview.Parameters.Profile);
        Assert.Equal(SimulationReceiptOutcome.Succeeded, receipt.Outcome);
        Assert.True(receipt.ReversibleRecoveryVerified);
        Assert.False(receipt.FreesDiskSpace);
        Assert.False(receipt.ReadbackResult!.DiskSpaceFreedConfirmed);
        Assert.Equal(1, adapter.ExecuteCallCount);
        Assert.Equal(1, adapter.ReadbackCallCount);
    }

    [Fact]
    public void CpuGuidance_IsInformationalAndCannotCreatePreview()
    {
        var (_, adapter, simulator) = CreateSimulator();
        var snapshot = TestData.CpuSnapshot();
        var configurations = TestData.Enabled(RuleId.SustainedCpuLoadGuidance);

        var report = simulator.Evaluate(snapshot, configurations);
        var candidate = report.Find(RuleId.SustainedCpuLoadGuidance);
        var preview = simulator.CreatePreview(snapshot, configurations, RuleId.SustainedCpuLoadGuidance);

        Assert.NotNull(candidate);
        Assert.Equal(CandidateStatus.Informational, candidate!.Status);
        Assert.False(candidate.CanExecuteSimulation);
        Assert.Equal(ActionId.ShowCpuDiagnosticGuidance, candidate.ActionId);
        Assert.NotNull(candidate.ProposedAction);
        Assert.True(candidate.ProposedAction!.IsSimulationOnly);
        Assert.Equal(AutomationTextKeys.ReasonInformational, candidate.StatusReasonKey);
        Assert.False(preview.Created);
        Assert.Null(preview.Preview);
        Assert.Equal(0, adapter.ExecuteCallCount);
    }

    [Fact]
    public async Task Execute_RejectsPreviewWhenEvidenceConfigurationTargetKillSwitchOrExpiryChanged()
    {
        var (clock, adapter, simulator) = CreateSimulator();
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);

        var changedEvidence = await simulator.ExecuteAsync(preview, TestData.LowSpaceSnapshot(freeSpace: 8), configurations, userConfirmed: true, CancellationToken.None);
        var changedConfiguration = configurations.With(configurations.Get(RuleId.LowFreeSpaceMaintenancePreview) with { PrimaryThreshold = 11 });
        var changedConfigReceipt = await simulator.ExecuteAsync(preview, snapshot, changedConfiguration, userConfirmed: true, CancellationToken.None);
        var changedTargetReceipt = await simulator.ExecuteAsync(preview, TestData.CacheSnapshot(now: TestData.Now), configurations, userConfirmed: true, CancellationToken.None);

        simulator.SetKillSwitch(true);
        var killSwitchReceipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);
        simulator.SetKillSwitch(false);

        clock.Advance(TimeSpan.FromMinutes(5));
        var expiredReceipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.PreviewMismatch, changedEvidence.Outcome);
        Assert.Equal(AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.EvidenceChanged), changedEvidence.FailureKey);
        Assert.Equal(SimulationReceiptOutcome.PreviewMismatch, changedConfigReceipt.Outcome);
        Assert.Equal(AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.ConfigurationChanged), changedConfigReceipt.FailureKey);
        Assert.Equal(SimulationReceiptOutcome.PreviewMismatch, changedTargetReceipt.Outcome);
        Assert.Equal(AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.TargetMismatch), changedTargetReceipt.FailureKey);
        Assert.Equal(SimulationReceiptOutcome.KillSwitchActive, killSwitchReceipt.Outcome);
        Assert.Equal(AutomationTextKeys.BlockReason(BlockReason.KillSwitchActive), killSwitchReceipt.FailureKey);
        Assert.Equal(SimulationReceiptOutcome.PreviewExpired, expiredReceipt.Outcome);
        Assert.Equal(AutomationTextKeys.BlockReason(BlockReason.PreviewExpired), expiredReceipt.FailureKey);
        Assert.All(new[] { changedEvidence, changedConfigReceipt, changedTargetReceipt, killSwitchReceipt, expiredReceipt }, receipt =>
        {
            Assert.False(receipt.RequiresHumanEscalation);
            Assert.Null(receipt.ActionResult);
            Assert.Null(receipt.ReadbackResult);
            Assert.True(receipt.IsSimulationOnly);
        });
        Assert.Equal(0, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
        Assert.Equal(0, simulator.Ledger.EventCount);
    }

    [Fact]
    public async Task Execute_InvalidPreviewAndMissingInputs_FailClosedWithoutAdapterCall()
    {
        var (_, adapter, simulator) = CreateSimulator();
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);
        var tampered = preview with { SimulationLabel = "LIVE" };

        var tamperedReceipt = await simulator.ExecuteAsync(tampered, snapshot, configurations, userConfirmed: true, CancellationToken.None);
        var missingSnapshotReceipt = await simulator.ExecuteAsync(preview, currentSnapshot: null, configurations, userConfirmed: true, CancellationToken.None);
        var missingConfigReceipt = await simulator.ExecuteAsync(preview, snapshot, currentConfigurations: null, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.InvalidInput, tamperedReceipt.Outcome);
        Assert.Equal(SimulationReceiptOutcome.InvalidInput, missingSnapshotReceipt.Outcome);
        Assert.Equal(SimulationReceiptOutcome.InvalidInput, missingConfigReceipt.Outcome);
        Assert.All(new[] { tamperedReceipt, missingSnapshotReceipt, missingConfigReceipt }, receipt =>
        {
            Assert.True(receipt.IsSimulationOnly);
            Assert.Equal(AutomationConstants.SimulationLabel, receipt.SimulationLabel);
            Assert.False(receipt.RequiresHumanEscalation);
        });
        Assert.Equal(0, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
    }

    [Fact]
    public async Task Execute_LowSpacePreviewWithCacheParameters_IsRejectedBeforeAdapterDispatch()
    {
        var (_, adapter, simulator) = CreateSimulator();
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);
        var tampered = preview with
        {
            Parameters = SimulatedActionParameters.ForCacheReset(60, 32)
        };

        var receipt = await simulator.ExecuteAsync(tampered, snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.PreviewMismatch, receipt.Outcome);
        Assert.Equal(AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.ParametersChanged), receipt.FailureKey);
        Assert.False(receipt.RequiresHumanEscalation);
        Assert.Equal(ActionParameterProfile.LowFreeSpaceTempPreview, receipt.Proposal.Parameters.Profile);
        Assert.Equal(7, receipt.Proposal.Parameters.PrimaryValue);
        Assert.Equal(250_000_000, receipt.Proposal.Parameters.SecondaryValue);
        Assert.Null(receipt.ActionResult);
        Assert.Null(receipt.ReadbackResult);
        Assert.Equal(0, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
        Assert.Equal(0, simulator.Ledger.EventCount);
        Assert.False(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
    }

    [Fact]
    public async Task Execute_CachePreviewWithLowSpaceParameters_IsRejectedBeforeAdapterDispatch()
    {
        var (_, adapter, simulator) = CreateSimulator();
        var snapshot = TestData.CacheSnapshot();
        var configurations = TestData.Enabled(RuleId.ReversibleSyntheticCacheReset);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.ReversibleSyntheticCacheReset);
        var tampered = preview with
        {
            Parameters = SimulatedActionParameters.ForLowFreeSpace(7, 250_000_000)
        };

        var receipt = await simulator.ExecuteAsync(tampered, snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.PreviewMismatch, receipt.Outcome);
        Assert.Equal(AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.ParametersChanged), receipt.FailureKey);
        Assert.Equal(ActionParameterProfile.SyntheticCacheReset, receipt.Proposal.Parameters.Profile);
        Assert.Equal(0, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
        Assert.Equal(0, simulator.Ledger.EventCount);
    }

    [Fact]
    public async Task Execute_TamperedDescriptorSnapshotTargetOrExpiry_IsRejectedBeforeAdapterDispatch()
    {
        var (_, adapter, simulator) = CreateSimulator();
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);
        var cases = new (SimulationPreview Preview, SimulationReceiptOutcome Outcome, string FailureKey)[]
        {
            (
                preview with { ProposedAction = preview.ProposedAction with { FreesDiskSpace = true } },
                SimulationReceiptOutcome.PreviewMismatch,
                AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.ActionChanged)),
            (
                preview with { SnapshotId = "snap-other" },
                SimulationReceiptOutcome.PreviewMismatch,
                AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.SnapshotMismatch)),
            (
                preview with { Target = TestData.CacheTarget },
                SimulationReceiptOutcome.PreviewMismatch,
                AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.TargetMismatch)),
            (
                preview with { Target = preview.Target with { DisplayName = "tampered" } },
                SimulationReceiptOutcome.PreviewMismatch,
                AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.TargetMismatch)),
            (
                preview with { ExpiresAtUtc = preview.ExpiresAtUtc.AddMinutes(30) },
                SimulationReceiptOutcome.PreviewMismatch,
                AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.ExpiryChanged)),
            (
                preview with { ExpiresAtUtc = preview.ExpiresAtUtc.AddSeconds(-1) },
                SimulationReceiptOutcome.PreviewMismatch,
                AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.ExpiryChanged)),
            (
                preview with { PreviewId = "preview-not-issued" },
                SimulationReceiptOutcome.PreviewUnavailable,
                AutomationTextKeys.PreviewNotIssued)
        };

        foreach (var testCase in cases)
        {
            var receipt = await simulator.ExecuteAsync(testCase.Preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);
            Assert.Equal(testCase.Outcome, receipt.Outcome);
            Assert.Equal(testCase.FailureKey, receipt.FailureKey);
            Assert.False(receipt.RequiresHumanEscalation);
            Assert.Null(receipt.ActionResult);
            Assert.Null(receipt.ReadbackResult);
        }

        Assert.Equal(0, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
        Assert.Equal(0, simulator.Ledger.EventCount);
        Assert.False(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
    }

    [Fact]
    public async Task Execute_ShiftedCreatedAndExpiryTimes_AreRejectedByIssuanceBinding()
    {
        var (clock, adapter, simulator) = CreateSimulator();
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);
        clock.Advance(TimeSpan.FromMinutes(4));
        var shifted = preview with
        {
            CreatedAtUtc = preview.CreatedAtUtc.AddMinutes(1),
            ExpiresAtUtc = preview.ExpiresAtUtc.AddMinutes(1)
        };

        var rejected = await simulator.ExecuteAsync(shifted, snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.PreviewMismatch, rejected.Outcome);
        Assert.Equal(AutomationTextKeys.PreviewMismatchReason(PreviewMismatchReason.ExpiryChanged), rejected.FailureKey);
        Assert.Equal(0, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
        Assert.Equal(0, simulator.Ledger.EventCount);

        var original = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);
        Assert.Equal(SimulationReceiptOutcome.Succeeded, original.Outcome);
        Assert.Equal(1, adapter.ExecuteCallCount);
    }

    [Fact]
    public void Fingerprints_ChangeWhenEvidenceOrConfigurationChanges()
    {
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var configuration = configurations.Get(RuleId.LowFreeSpaceMaintenancePreview);

        var evidenceFingerprint = SimulationFingerprint.ForEvidence(snapshot);
        var sameEvidence = SimulationFingerprint.ForEvidence(TestData.LowSpaceSnapshot());
        var changedEvidence = SimulationFingerprint.ForEvidence(TestData.LowSpaceSnapshot(freeSpace: 8));
        var configFingerprint = SimulationFingerprint.ForConfiguration(configuration);
        var changedConfigFingerprint = SimulationFingerprint.ForConfiguration(configuration with { Cooldown = TimeSpan.FromMinutes(30) });

        Assert.Equal(64, evidenceFingerprint.Length);
        Assert.Equal(evidenceFingerprint, sameEvidence);
        Assert.NotEqual(evidenceFingerprint, changedEvidence);
        Assert.Equal(64, configFingerprint.Length);
        Assert.NotEqual(configFingerprint, changedConfigFingerprint);
    }

    private static (ManualClock Clock, SyntheticSimulationAdapter Adapter, AutomationCenterSimulator Simulator) CreateSimulator()
    {
        var clock = new ManualClock(TestData.Now);
        var adapter = new SyntheticSimulationAdapter(clock, SyntheticActionScript.VerifiedSuccess(TimeSpan.Zero));
        return (clock, adapter, new AutomationCenterSimulator(clock, adapter));
    }

    private static SimulationPreview CreatePreview(
        AutomationCenterSimulator simulator,
        EvidenceSnapshot snapshot,
        RuleConfigurationSet configurations,
        RuleId ruleId)
    {
        var result = simulator.CreatePreview(snapshot, configurations, ruleId);
        Assert.True(result.Created, result.ReasonKey);
        Assert.NotNull(result.Preview);
        return result.Preview!;
    }
}
