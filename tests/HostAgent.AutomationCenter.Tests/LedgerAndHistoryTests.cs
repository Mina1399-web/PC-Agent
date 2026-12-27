using Xunit;

namespace HostAgent.AutomationCenter.Tests;

public sealed class LedgerAndHistoryTests
{
    [Fact]
    public void Ledger_BoundsEventsFailsClosedWithoutEvictionAndCountsOnlyMatchingWindow()
    {
        var ledger = new ExecutionLedger(maxEvents: AutomationConstants.MinLedgerEvents);
        var accepted = 0;

        for (var index = 0; index < 20; index++)
        {
            if (ledger.RecordAttempt(RuleId.LowFreeSpaceMaintenancePreview, TestData.Workstation.Id, TestData.Now.AddSeconds(index)))
            {
                accepted++;
            }
        }

        Assert.Equal(AutomationConstants.MinLedgerEvents, accepted);
        Assert.Equal(AutomationConstants.MinLedgerEvents, ledger.EventCount);
        Assert.True(ledger.IsCapacityExhausted);
        Assert.Equal(AutomationConstants.MinLedgerEvents, ledger.CountAttempts(RuleId.LowFreeSpaceMaintenancePreview, TestData.Workstation.Id, TestData.Now.AddMinutes(2), TimeSpan.FromHours(1)));
        Assert.Equal(0, ledger.CountAttempts(RuleId.LowFreeSpaceMaintenancePreview, TestData.Workstation.Id, TestData.Now.AddMinutes(61), TimeSpan.FromHours(1)));
        Assert.Equal(0, ledger.CountAttempts(RuleId.SustainedCpuLoadGuidance, TestData.Workstation.Id, TestData.Now.AddMinutes(2), TimeSpan.FromHours(1)));
        Assert.Equal(TestData.Now.AddSeconds(AutomationConstants.MinLedgerEvents - 1), ledger.GetLastAttemptAt(RuleId.LowFreeSpaceMaintenancePreview, TestData.Workstation.Id));
        Assert.Throws<ArgumentException>(() => ledger.RecordAttempt(RuleId.LowFreeSpaceMaintenancePreview, TestData.Workstation.Id, TestData.Now.ToOffset(TimeSpan.FromHours(1))));

        ledger.Clear();
        Assert.False(ledger.IsCapacityExhausted);
        Assert.True(ledger.RecordAttempt(RuleId.LowFreeSpaceMaintenancePreview, TestData.Workstation.Id, TestData.Now));
        Assert.Equal(1, ledger.EventCount);
    }

    [Fact]
    public void Ledger_TryReserveExecution_IsAtomicAndEnforcesTargetOverlapCooldownAndRateLimits()
    {
        var ledger = new ExecutionLedger();
        var rule = RuleId.LowFreeSpaceMaintenancePreview;
        var targetId = TestData.Workstation.Id;
        var configuration = TestData.Enabled(rule).Get(rule) with
        {
            Cooldown = TimeSpan.FromMinutes(5),
            MaxAttemptsPerWindow = 5,
            MaxExecutionsPerWindow = 1,
            RateWindow = TimeSpan.FromHours(1)
        };

        var first = ledger.TryReserveExecution(rule, targetId, "op-1", TestData.Now, configuration);

        Assert.True(first.Allowed);
        Assert.Equal(LedgerEligibilityStatus.Allowed, first.Status);
        Assert.True(ledger.IsTargetBusy(targetId));
        Assert.Equal(2, ledger.EventCount);
        Assert.Equal(1, ledger.CountAttempts(rule, targetId, TestData.Now, TimeSpan.FromHours(1)));
        Assert.Equal(1, ledger.CountExecutions(rule, targetId, TestData.Now, TimeSpan.FromHours(1)));

        var overlap = ledger.TryReserveExecution(rule, targetId, "op-2", TestData.Now, configuration);
        Assert.False(overlap.Allowed);
        Assert.Equal(LedgerEligibilityStatus.TargetOverlap, overlap.Status);
        Assert.Equal(2, ledger.EventCount);

        Assert.True(ledger.EndTargetOperation(targetId, "op-1"));
        var cooldown = ledger.TryReserveExecution(rule, targetId, "op-3", TestData.Now.AddMinutes(1), configuration);
        Assert.False(cooldown.Allowed);
        Assert.Equal(LedgerEligibilityStatus.CooldownActive, cooldown.Status);
        Assert.Equal(2, ledger.EventCount);

        var rateLimited = ledger.TryReserveExecution(rule, targetId, "op-4", TestData.Now.AddMinutes(10), configuration);
        Assert.False(rateLimited.Allowed);
        Assert.Equal(LedgerEligibilityStatus.RateLimitReached, rateLimited.Status);
        Assert.Equal(2, ledger.EventCount);

        var attemptLimitedConfiguration = configuration with { MaxAttemptsPerWindow = 1, MaxExecutionsPerWindow = 10 };
        var attemptLimited = ledger.EvaluateEligibility(rule, targetId, TestData.Now.AddMinutes(10), attemptLimitedConfiguration);
        Assert.False(attemptLimited.Allowed);
        Assert.Equal(LedgerEligibilityStatus.AttemptLimitReached, attemptLimited.Status);
        Assert.Equal(2, ledger.EventCount);
    }

    [Fact]
    public async Task Ledger_TryReserveExecution_ConcurrentCallersReserveTargetOnlyOnce()
    {
        var ledger = new ExecutionLedger();
        var rule = RuleId.LowFreeSpaceMaintenancePreview;
        var targetId = TestData.Workstation.Id;
        var configuration = TestData.Enabled(rule).Get(rule);
        const int callerCount = 8;
        using var start = new ManualResetEventSlim(false);
        var decisions = new ExecutionLedgerDecision[callerCount];
        var tasks = Enumerable.Range(0, callerCount)
            .Select(index => Task.Run(() =>
            {
                start.Wait();
                decisions[index] = ledger.TryReserveExecution(rule, targetId, $"op-{index}", TestData.Now, configuration);
            }))
            .ToArray();

        start.Set();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, decisions.Count(decision => decision.Allowed));
        Assert.Equal(callerCount - 1, decisions.Count(decision => decision.Status == LedgerEligibilityStatus.TargetOverlap));
        Assert.Equal(2, ledger.EventCount);
        Assert.Equal(1, ledger.CountAttempts(rule, targetId, TestData.Now, TimeSpan.FromHours(1)));
        Assert.Equal(1, ledger.CountExecutions(rule, targetId, TestData.Now, TimeSpan.FromHours(1)));
        Assert.True(ledger.IsTargetBusy(targetId));
    }

    [Fact]
    public async Task Simulator_Execute_WhenLedgerAtCapacity_FailsClosedWithoutEvictionOrAdapterCall()
    {
        var clock = new ManualClock(TestData.Now);
        var adapter = new SyntheticSimulationAdapter(clock, SyntheticActionScript.VerifiedSuccess(TimeSpan.Zero));
        var simulator = new AutomationCenterSimulator(clock, adapter, maxLedgerEvents: AutomationConstants.MinLedgerEvents);
        var rule = RuleId.LowFreeSpaceMaintenancePreview;
        var snapshot = TestData.LowSpaceSnapshot();
        var configurations = TestData.Enabled(rule);
        var preview = simulator.CreatePreview(snapshot, configurations, rule);
        Assert.True(preview.Created);

        for (var index = 0; index < AutomationConstants.MinLedgerEvents - 1; index++)
        {
            Assert.True(simulator.Ledger.RecordAttempt(rule, "synthetic://ledger-fill", TestData.Now.AddSeconds(index)));
        }

        var receipt = await simulator.ExecuteAsync(preview.Preview!, snapshot, configurations, userConfirmed: true, CancellationToken.None);

        Assert.Equal(SimulationReceiptOutcome.HumanEscalationRequired, receipt.Outcome);
        Assert.True(receipt.RequiresHumanEscalation);
        Assert.Equal(AutomationTextKeys.BlockReason(BlockReason.LedgerCapacityExhausted), receipt.FailureKey);
        Assert.Equal(AutomationConstants.MinLedgerEvents - 1, simulator.Ledger.EventCount);
        Assert.True(simulator.Ledger.IsCapacityExhausted);
        Assert.Equal(0, adapter.ExecuteCallCount);
        Assert.Equal(0, adapter.ReadbackCallCount);
        Assert.False(simulator.Ledger.IsTargetBusy(snapshot.Target.Id));
    }

    [Fact]
    public void Ledger_ExcludesOverlappingTargetOperationsAndReleasesOnMatchingId()
    {
        var ledger = new ExecutionLedger();
        var firstPreviewId = "preview-first";
        var secondPreviewId = "preview-second";

        Assert.False(ledger.TryBeginTargetOperation(string.Empty, firstPreviewId));
        Assert.False(ledger.TryBeginTargetOperation(TestData.Workstation.Id, string.Empty));
        Assert.True(ledger.TryBeginTargetOperation(TestData.Workstation.Id, firstPreviewId));
        Assert.True(ledger.IsTargetBusy(TestData.Workstation.Id));
        Assert.False(ledger.TryBeginTargetOperation(TestData.Workstation.Id, secondPreviewId));
        Assert.False(ledger.EndTargetOperation(TestData.Workstation.Id, secondPreviewId));
        Assert.True(ledger.IsTargetBusy(TestData.Workstation.Id));
        Assert.True(ledger.EndTargetOperation(TestData.Workstation.Id, firstPreviewId));
        Assert.False(ledger.IsTargetBusy(TestData.Workstation.Id));
    }

    [Fact]
    public void Ledger_TracksExecutionsEscalationsAndClear()
    {
        var ledger = new ExecutionLedger();
        var rule = RuleId.ReversibleSyntheticCacheReset;
        var targetId = TestData.CacheTarget.Id;

        ledger.RecordExecution(rule, targetId, TestData.Now);
        ledger.MarkHumanEscalationRequired(rule, targetId, AutomationTextKeys.ReadbackMismatch);

        Assert.Equal(1, ledger.CountExecutions(rule, targetId, TestData.Now, TimeSpan.FromMinutes(5)));
        Assert.True(ledger.HasHumanEscalation(rule, targetId));
        Assert.Equal(AutomationTextKeys.ReadbackMismatch, ledger.GetHumanEscalationReasonKey(rule, targetId));
        Assert.Null(ledger.GetHumanEscalationReasonKey(rule, TestData.Workstation.Id));

        ledger.ClearHumanEscalation(rule, targetId);
        Assert.False(ledger.HasHumanEscalation(rule, targetId));

        ledger.MarkHumanEscalationRequired(rule, targetId, AutomationTextKeys.ReadbackMismatch);
        ledger.TryBeginTargetOperation(targetId, "op");
        ledger.Clear();

        Assert.Equal(0, ledger.EventCount);
        Assert.False(ledger.IsTargetBusy(targetId));
        Assert.False(ledger.HasHumanEscalation(rule, targetId));
    }

    [Fact]
    public void LedgerAndHistory_ValidateBoundsAndEmptyTheirState()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExecutionLedger(AutomationConstants.MinLedgerEvents - 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExecutionLedger(AutomationConstants.MaxLedgerEvents + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationHistory(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimulationHistory(AutomationConstants.MaxHistoryReceipts + 1));

        var history = new SimulationHistory(maxReceipts: 5);
        history.Clear();
        Assert.Equal(5, history.MaxReceipts);
        Assert.Equal(0, history.Count);
        Assert.Empty(history.Snapshot());
    }

    [Fact]
    public async Task SimulatorHistory_IsBoundedAndNewestFirst()
    {
        var clock = new ManualClock(TestData.Now);
        var adapter = new SyntheticSimulationAdapter(clock, SyntheticActionScript.VerifiedSuccess(TimeSpan.Zero));
        var simulator = new AutomationCenterSimulator(clock, adapter, maxHistoryReceipts: 2);
        var configurations = TestData.Enabled(RuleId.LowFreeSpaceMaintenancePreview);
        var snapshot = TestData.LowSpaceSnapshot();
        var receipts = new List<SimulationReceipt>();

        for (var index = 0; index < 3; index++)
        {
            simulator.ClearLedger();
            var preview = simulator.CreatePreview(snapshot, configurations, RuleId.LowFreeSpaceMaintenancePreview);
            Assert.True(preview.Created);
            var receipt = await simulator.ExecuteAsync(preview.Preview!, snapshot, configurations, userConfirmed: true, CancellationToken.None);
            receipts.Add(receipt);
        }

        var stored = simulator.History.Snapshot();
        Assert.Equal(2, simulator.History.Count);
        Assert.Equal(2, stored.Length);
        Assert.Equal(receipts[2].ReceiptId, stored[0].ReceiptId);
        Assert.Equal(receipts[1].ReceiptId, stored[1].ReceiptId);
        Assert.DoesNotContain(stored, receipt => receipt.ReceiptId == receipts[0].ReceiptId);
        Assert.All(stored, receipt =>
        {
            Assert.True(receipt.IsSimulationOnly);
            Assert.Equal(AutomationConstants.SimulationLabel, receipt.SimulationLabel);
        });

        simulator.ClearHistory();
        Assert.Equal(0, simulator.History.Count);
    }
}
