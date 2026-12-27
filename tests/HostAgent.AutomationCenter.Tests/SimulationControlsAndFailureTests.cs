using Xunit;

namespace HostAgent.AutomationCenter.Tests;

public sealed class SimulationControlsAndFailureTests
{
    [Fact]
    public async Task Execute_HumanEscalationAndCooldown_BlockBeforeAdapterCall()
    {
        var (clock, adapter, simulator) = CreateSimulator(SyntheticActionScript.VerifiedSuccess(TimeSpan.Zero));
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);

        simulator.Ledger.MarkHumanEscalationRequired(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id, AutomationTextKeys.ReadbackMismatch);
        var escalatedReceipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);
        simulator.Ledger.Clear();
        simulator.Ledger.RecordAttempt(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id, clock.UtcNow - TimeSpan.FromMinutes(1));
        var cooldownReceipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.HumanEscalationRequired, escalatedReceipt.Outcome);
        Assert.True(escalatedReceipt.RequiresHumanEscalation);
        Assert.Equal(AutomationTextKeys.BlockReason(BlockReason.HumanEscalationRequired), escalatedReceipt.FailureKey);
        Assert.Equal(SimulationReceiptOutcome.Cooldown, cooldownReceipt.Outcome);
        Assert.False(cooldownReceipt.RequiresHumanEscalation);
        Assert.Equal(AutomationTextKeys.CooldownReason(CooldownReason.CooldownActive), cooldownReceipt.FailureKey);
        Assert.Equal(AutomationTextKeys.NextStepWaitForCooldown, cooldownReceipt.NextStepKey);
        Assert.Equal(0, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
    }

    [Fact]
    public void Evaluation_DistinguishesCooldownAttemptLimitAndExecutionRateLimit()
    {
        var (_, _, simulator) = CreateSimulator(SyntheticActionScript.VerifiedSuccess(TimeSpan.Zero));
        var snapshot = TestData.LowSpaceSnapshot();
        var ruleId = RuleId.LowFreeSpaceMaintenancePreview;
        var defaults = TestData.Enabled(ruleId);
        var shortCooldown = defaults.With(defaults.Get(ruleId) with
        {
            Cooldown = TimeSpan.FromMinutes(1),
            MaxAttemptsPerWindow = 2,
            MaxExecutionsPerWindow = 5,
            RateWindow = TimeSpan.FromMinutes(60)
        });
        var executionLimited = defaults.With(defaults.Get(ruleId) with
        {
            Cooldown = TimeSpan.FromMinutes(1),
            MaxAttemptsPerWindow = 5,
            MaxExecutionsPerWindow = 1,
            RateWindow = TimeSpan.FromMinutes(60)
        });

        var cooldownLedger = new ExecutionLedger();
        cooldownLedger.RecordAttempt(ruleId, snapshot.Target.Id, TestData.Now - TimeSpan.FromMinutes(5));
        var attemptsLedger = new ExecutionLedger();
        attemptsLedger.RecordAttempt(ruleId, snapshot.Target.Id, TestData.Now - TimeSpan.FromMinutes(20));
        attemptsLedger.RecordAttempt(ruleId, snapshot.Target.Id, TestData.Now - TimeSpan.FromMinutes(10));
        var attemptsEvaluator = new RuleEvaluator(new ManualClock(TestData.Now));
        var cooldownCandidate = attemptsEvaluator.Evaluate(snapshot, defaults, cooldownLedger, false).Find(ruleId);
        var attemptsCandidate = attemptsEvaluator.Evaluate(snapshot, shortCooldown, attemptsLedger, false).Find(ruleId);
        var attemptsPreview = new AutomationCenterSimulator(new ManualClock(TestData.Now), new SyntheticSimulationAdapter(new ManualClock(TestData.Now), SyntheticActionScript.VerifiedSuccess(TimeSpan.Zero)));
        attemptsPreview.Ledger.RecordAttempt(ruleId, snapshot.Target.Id, TestData.Now - TimeSpan.FromMinutes(20));
        attemptsPreview.Ledger.RecordAttempt(ruleId, snapshot.Target.Id, TestData.Now - TimeSpan.FromMinutes(10));
        var rejectedPreview = attemptsPreview.CreatePreview(snapshot, shortCooldown, ruleId);

        var rateLedger = new ExecutionLedger();
        rateLedger.RecordAttempt(ruleId, snapshot.Target.Id, TestData.Now - TimeSpan.FromMinutes(20));
        rateLedger.RecordExecution(ruleId, snapshot.Target.Id, TestData.Now - TimeSpan.FromMinutes(20));
        var rateCandidate = attemptsEvaluator.Evaluate(snapshot, executionLimited, rateLedger, false).Find(ruleId);

        Assert.NotNull(cooldownCandidate);
        Assert.Equal(CandidateStatus.Cooldown, cooldownCandidate!.Status);
        Assert.Equal(CooldownReason.CooldownActive, cooldownCandidate.CooldownReason);
        Assert.False(cooldownCandidate.CanExecuteSimulation);
        Assert.NotNull(attemptsCandidate);
        Assert.Equal(CandidateStatus.Cooldown, attemptsCandidate!.Status);
        Assert.Equal(CooldownReason.AttemptLimitReached, attemptsCandidate.CooldownReason);
        Assert.Equal(AutomationTextKeys.CooldownReason(CooldownReason.AttemptLimitReached), attemptsCandidate.StatusReasonKey);
        Assert.NotNull(rateCandidate);
        Assert.Equal(CandidateStatus.Cooldown, rateCandidate!.Status);
        Assert.Equal(CooldownReason.RateLimitReached, rateCandidate.CooldownReason);
        Assert.False(rejectedPreview.Created);
        Assert.Null(rejectedPreview.Preview);
        Assert.Equal(CandidateStatus.Cooldown, rejectedPreview.CandidateStatus);
        Assert.Equal(CooldownReason.AttemptLimitReached, rejectedPreview.CooldownReason);
    }

    [Fact]
    public async Task Execute_TargetOverlap_IsBlockedWhileSameTargetIsActive()
    {
        var clock = new ManualClock(TestData.Now);
        var adapter = new BlockingSimulationAdapter();
        var simulator = new AutomationCenterSimulator(clock, adapter);
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var snapshot = TestData.LowSpaceSnapshot();
        var firstPreview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);
        var secondPreview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);
        var firstTask = simulator.ExecuteAsync(firstPreview, snapshot, configurations, userConfirmed: true, CancellationToken.None);
        SimulationReceipt overlapReceipt;
        try
        {
            await adapter.ExecuteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            overlapReceipt = await simulator.ExecuteAsync(secondPreview, snapshot, configurations, userConfirmed: true, CancellationToken.None);
            Assert.True(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
        }
        finally
        {
            adapter.ReleaseExecute.TrySetResult(true);
        }

        var firstReceipt = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SimulationReceiptOutcome.TargetOverlap, overlapReceipt.Outcome);
        Assert.Equal(AutomationTextKeys.BlockReason(BlockReason.TargetOverlap), overlapReceipt.FailureKey);
        Assert.False(overlapReceipt.RequiresHumanEscalation);
        Assert.Equal(1, adapter.ExecuteCallCount);
        Assert.Equal(SimulationReceiptOutcome.Succeeded, firstReceipt.Outcome);
        Assert.False(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
    }

    [Fact]
    public async Task Execute_FailedUncertainAndReadbackMismatch_RequireHumanEscalation()
    {
        var scripts = new[]
        {
            SyntheticActionScript.Failed(TimeSpan.Zero),
            SyntheticActionScript.Uncertain(TimeSpan.Zero),
            SyntheticActionScript.ReadbackMismatch(TimeSpan.Zero)
        };
        var expectedOutcomes = new[]
        {
            SimulationReceiptOutcome.Failed,
            SimulationReceiptOutcome.Uncertain,
            SimulationReceiptOutcome.ReadbackMismatch
        };
        var expectedReadbackCalls = new[] { 0, 0, 1 };

        for (var index = 0; index < scripts.Length; index++)
        {
            var (_, adapter, simulator) = CreateSimulator(scripts[index]);
            var snapshot = TestData.LowSpaceSnapshot();
            var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
            var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);

            var receipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);
            var repeated = simulator.Evaluate(snapshot, configurations).Find(RuleId.LowFreeSpaceMaintenancePreview);

            Assert.Equal(expectedOutcomes[index], receipt.Outcome);
            Assert.True(receipt.RequiresHumanEscalation);
            Assert.Equal(AutomationTextKeys.NextStepHumanEscalation, receipt.NextStepKey);
            Assert.False(receipt.ReversibleRecoveryVerified);
            Assert.Equal(1, adapter.ExecuteCallCount);
            Assert.Equal(expectedReadbackCalls[index], adapter.ReadbackCallCount);
            Assert.True(simulator.Ledger.HasHumanEscalation(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id));
            Assert.NotNull(repeated);
            Assert.Equal(CandidateStatus.Blocked, repeated!.Status);
            Assert.Equal(BlockReason.HumanEscalationRequired, repeated.BlockReason);
        }
    }

    [Fact]
    public async Task Execute_ReadbackContradictions_AreNeverTreatedAsSuccess()
    {
        var scripts = new[]
        {
            VerifiedScript(reversibleConfirmed: false, diskFreedConfirmed: false),
            VerifiedScript(reversibleConfirmed: true, diskFreedConfirmed: true),
            ReadbackScript(ReadbackOutcome.Unavailable),
            ReadbackScript(ReadbackOutcome.Uncertain)
        };
        var expectedOutcomes = new[]
        {
            SimulationReceiptOutcome.ReadbackMismatch,
            SimulationReceiptOutcome.ReadbackMismatch,
            SimulationReceiptOutcome.ReadbackUnavailable,
            SimulationReceiptOutcome.ReadbackUncertain
        };
        var expectedReadbackOutcomes = new[]
        {
            ReadbackOutcome.Mismatch,
            ReadbackOutcome.Mismatch,
            ReadbackOutcome.Unavailable,
            ReadbackOutcome.Uncertain
        };

        for (var index = 0; index < scripts.Length; index++)
        {
            var (_, adapter, simulator) = CreateSimulator(scripts[index]);
            var snapshot = TestData.LowSpaceSnapshot();
            var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
            var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);

            var receipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);

            Assert.Equal(expectedOutcomes[index], receipt.Outcome);
            Assert.True(receipt.RequiresHumanEscalation);
            Assert.False(receipt.ReversibleRecoveryVerified);
            Assert.False(receipt.FreesDiskSpace);
            Assert.NotNull(receipt.ReadbackResult);
            Assert.Equal(expectedReadbackOutcomes[index], receipt.ReadbackResult!.Outcome);
            Assert.Equal(1, adapter.ExecuteCallCount);
            Assert.Equal(1, adapter.ReadbackCallCount);
            Assert.True(simulator.Ledger.HasHumanEscalation(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id));
        }
    }

    [Fact]
    public async Task Execute_PreDispatchCancellation_DoesNotCallAdapterOrRecordAttemptOrEscalate()
    {
        var (_, adapter, simulator) = CreateSimulator(SyntheticActionScript.VerifiedSuccess(TimeSpan.Zero));
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var receipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, cancellation.Token);

        Assert.Equal(SimulationReceiptOutcome.Cancelled, receipt.Outcome);
        Assert.False(receipt.RequiresHumanEscalation);
        Assert.Equal(AutomationTextKeys.ActionResultCancelled, receipt.FailureKey);
        Assert.Equal(AutomationTextKeys.NextStepRetryAfterCancellation, receipt.NextStepKey);
        Assert.Null(receipt.ActionResult);
        Assert.Null(receipt.ReadbackResult);
        Assert.Equal(0, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
        Assert.Equal(0, simulator.Ledger.EventCount);
        Assert.False(simulator.Ledger.HasHumanEscalation(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id));
        Assert.False(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
    }

    [Fact]
    public async Task Execute_AdapterCancellationAfterDispatch_BecomesUncertainEscalationWithoutRetry()
    {
        var (_, adapter, simulator) = CreateSimulator(SyntheticActionScript.Cancelled(TimeSpan.Zero));
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);

        var receipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.Uncertain, receipt.Outcome);
        Assert.True(receipt.RequiresHumanEscalation);
        Assert.Equal(AutomationTextKeys.ActionResultUncertain, receipt.FailureKey);
        Assert.Equal(AutomationTextKeys.NextStepHumanEscalation, receipt.NextStepKey);
        Assert.NotEqual(AutomationTextKeys.NextStepRetryAfterCancellation, receipt.NextStepKey);
        Assert.NotNull(receipt.ActionResult);
        Assert.Equal(SimulationActionOutcome.Uncertain, receipt.ActionResult!.Outcome);
        Assert.Null(receipt.ReadbackResult);
        Assert.Equal(1, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
        Assert.True(simulator.Ledger.HasHumanEscalation(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id));
        Assert.False(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
    }

    [Fact]
    public async Task Execute_TokenCancellationDuringAdapterExecution_BecomesUncertainEscalationWithoutReadback()
    {
        var clock = new ManualClock(TestData.Now);
        var adapter = new BlockingSimulationAdapter();
        var simulator = new AutomationCenterSimulator(clock, adapter);
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);
        using var cancellation = new CancellationTokenSource();
        var task = simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, cancellation.Token);
        await adapter.ExecuteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        var receipt = await task.WaitAsync(TimeSpan.FromSeconds(5));
        var repeated = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.Uncertain, receipt.Outcome);
        Assert.True(receipt.RequiresHumanEscalation);
        Assert.Equal(AutomationTextKeys.ActionResultUncertain, receipt.FailureKey);
        Assert.Equal(AutomationTextKeys.NextStepHumanEscalation, receipt.NextStepKey);
        Assert.Equal(SimulationReceiptOutcome.HumanEscalationRequired, repeated.Outcome);
        Assert.True(repeated.RequiresHumanEscalation);
        Assert.Equal(1, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
        Assert.True(simulator.Ledger.HasHumanEscalation(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id));
        Assert.False(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
    }

    [Fact]
    public async Task Execute_TokenCancelledByAdapterBeforeReturning_IsNotSuccessOrRetryableCancellation()
    {
        var clock = new ManualClock(TestData.Now);
        using var cancellation = new CancellationTokenSource();
        var adapter = new CancelOnExecuteAdapter(cancellation);
        var simulator = new AutomationCenterSimulator(clock, adapter);
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);

        var receipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, cancellation.Token);

        Assert.Equal(SimulationReceiptOutcome.Uncertain, receipt.Outcome);
        Assert.True(receipt.RequiresHumanEscalation);
        Assert.Equal(AutomationTextKeys.NextStepHumanEscalation, receipt.NextStepKey);
        Assert.NotEqual(AutomationTextKeys.NextStepRetryAfterCancellation, receipt.NextStepKey);
        Assert.Equal(1, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
        Assert.True(simulator.Ledger.HasHumanEscalation(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id));
        Assert.False(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
    }

    [Fact]
    public async Task Execute_ConcurrentPreviews_ReserveTargetAtomicallyAndDoNotBypassCooldown()
    {
        var clock = new ManualClock(TestData.Now);
        var adapter = new BlockingSimulationAdapter();
        var simulator = new AutomationCenterSimulator(clock, adapter);
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var previews = Enumerable.Range(0, 6)
            .Select(_ => CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview))
            .ToArray();
        var firstTask = simulator.ExecuteAsync(previews[0], snapshot, configurations, userConfirmed: true, CancellationToken.None);
        var others = Array.Empty<SimulationReceipt>();
        try
        {
            await adapter.ExecuteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var otherTasks = previews.Skip(1)
                .Select(preview => Task.Run(() => simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None)))
                .ToArray();
            others = await Task.WhenAll(otherTasks).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
        }
        finally
        {
            adapter.ReleaseExecute.TrySetResult(true);
        }

        var firstReceipt = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        var afterCompletion = await simulator.ExecuteAsync(previews[1], snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.Succeeded, firstReceipt.Outcome);
        Assert.All(others, receipt =>
        {
            Assert.Equal(SimulationReceiptOutcome.TargetOverlap, receipt.Outcome);
            Assert.False(receipt.RequiresHumanEscalation);
        });
        Assert.Equal(SimulationReceiptOutcome.Cooldown, afterCompletion.Outcome);
        Assert.Equal(AutomationTextKeys.CooldownReason(CooldownReason.CooldownActive), afterCompletion.FailureKey);
        Assert.Equal(1, adapter.ExecuteCallCount);
        Assert.Equal(1, adapter.ReadbackCallCount);
        Assert.Equal(1, simulator.Ledger.CountAttempts(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id, clock.UtcNow, TimeSpan.FromHours(1)));
        Assert.Equal(1, simulator.Ledger.CountExecutions(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id, clock.UtcNow, TimeSpan.FromHours(1)));
        Assert.False(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
    }

    [Fact]
    public async Task Execute_UnexpectedAdapterException_BecomesUncertainEscalationAndReleasesTarget()
    {
        var clock = new ManualClock(TestData.Now);
        var simulator = new AutomationCenterSimulator(clock, new ThrowingSimulationAdapter());
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var preview = CreatePreview(simulator, snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);

        var receipt = await simulator.ExecuteAsync(preview, snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.Uncertain, receipt.Outcome);
        Assert.True(receipt.RequiresHumanEscalation);
        Assert.Equal(AutomationTextKeys.ActionResultUnexpectedError, receipt.FailureKey);
        Assert.False(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
        Assert.True(simulator.Ledger.HasHumanEscalation(RuleId.LowFreeSpaceMaintenancePreview, snapshot.Target.Id));
    }

    private static (ManualClock Clock, SyntheticSimulationAdapter Adapter, AutomationCenterSimulator Simulator) CreateSimulator(SyntheticActionScript script)
    {
        var clock = new ManualClock(TestData.Now);
        var adapter = new SyntheticSimulationAdapter(clock, script);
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

    private static SyntheticActionScript VerifiedScript(bool reversibleConfirmed, bool diskFreedConfirmed) => new(
        SimulationActionOutcome.Succeeded,
        ReadbackOutcome.Verified,
        reversibleConfirmed,
        diskFreedConfirmed,
        TimeSpan.Zero,
        AutomationTextKeys.ActionResultCompleted,
        AutomationTextKeys.ReadbackVerified);

    private static SyntheticActionScript ReadbackScript(ReadbackOutcome outcome) => new(
        SimulationActionOutcome.Succeeded,
        outcome,
        ReversibleStateConfirmed: false,
        DiskSpaceFreedConfirmed: false,
        TimeSpan.Zero,
        AutomationTextKeys.ActionResultCompleted,
        outcome == ReadbackOutcome.Unavailable ? AutomationTextKeys.ReadbackUnavailable : AutomationTextKeys.ReadbackUncertain);

    private sealed class ThrowingSimulationAdapter : ISimulatedActionAdapter
    {
        public Task<SimulatedActionResult> ExecuteAsync(SimulatedActionRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("synthetic failure");

        public Task<SimulatedReadbackResult> ReadBackAsync(SimulatedActionRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("synthetic failure");
    }

    private sealed class CancelOnExecuteAdapter : ISimulatedActionAdapter
    {
        private readonly CancellationTokenSource _cancellation;
        private int _executeCallCount;
        private int _readbackCallCount;

        public CancelOnExecuteAdapter(CancellationTokenSource cancellation)
        {
            _cancellation = cancellation;
        }

        public int ExecuteCallCount => Volatile.Read(ref _executeCallCount);

        public int ReadbackCallCount => Volatile.Read(ref _readbackCallCount);

        public Task<SimulatedActionResult> ExecuteAsync(SimulatedActionRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executeCallCount);
            _cancellation.Cancel();
            return Task.FromResult(new SimulatedActionResult(
                SimulationActionOutcome.Succeeded,
                SimulationResultCode.Completed,
                AutomationTextKeys.ActionResultCompleted,
                DateTimeOffset.UtcNow,
                IsSimulationOnly: true,
                SupportsReversibleRecovery: true));
        }

        public Task<SimulatedReadbackResult> ReadBackAsync(SimulatedActionRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _readbackCallCount);
            return Task.FromResult(new SimulatedReadbackResult(
                ReadbackOutcome.Verified,
                ReadbackResultCode.Verified,
                AutomationTextKeys.ReadbackVerified,
                DateTimeOffset.UtcNow,
                IsSimulationOnly: true,
                ReversibleStateConfirmed: true,
                DiskSpaceFreedConfirmed: false));
        }
    }
}
