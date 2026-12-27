using Xunit;

namespace HostAgent.AutomationCenter.Tests;

public sealed class SyntheticScenarioTests
{
    [Fact]
    public void Catalog_CoversEveryScenarioWithDistinctReadableDefinitions()
    {
        var kinds = Enum.GetValues<SyntheticScenarioKind>();
        var definitions = SyntheticScenarioCatalog.All;

        Assert.Equal(19, kinds.Length);
        Assert.Equal(kinds.Length, definitions.Length);
        Assert.Equal(kinds.OrderBy(kind => kind), definitions.Select(definition => definition.Kind).OrderBy(kind => kind));
        Assert.All(definitions, definition =>
        {
            Assert.False(string.IsNullOrWhiteSpace(definition.NameKey));
            Assert.False(string.IsNullOrWhiteSpace(definition.DescriptionKey));
            Assert.Equal(AutomationTextKeys.ScenarioName(definition.Kind), definition.NameKey);
            Assert.Equal(AutomationTextKeys.ScenarioDescription(definition.Kind), definition.DescriptionKey);
            Assert.Equal(definition.Kind == SyntheticScenarioKind.Cancellation, definition.AllowInteractiveCancel);
        });
        Assert.Equal(definitions.Length, definitions.Select(definition => definition.NameKey).Distinct(StringComparer.Ordinal).Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => SyntheticScenarioCatalog.Get((SyntheticScenarioKind)999));
    }

    [Fact]
    public void EveryScenario_CreatesAValidSyntheticBundleAndExpectedActionScript()
    {
        foreach (var kind in Enum.GetValues<SyntheticScenarioKind>())
        {
            var bundle = SyntheticScenarioCatalog.Create(kind, TestData.Now.ToOffset(TimeSpan.FromHours(1)));

            Assert.Equal(kind, bundle.Definition.Kind);
            Assert.Equal(TestData.Now, bundle.Snapshot.CapturedAtUtc);
            Assert.True(bundle.Snapshot.IsSynthetic);
            Assert.Contains(bundle.Snapshot.Items, item => item.TargetId == bundle.Snapshot.Target.Id);
            Assert.True(bundle.ActionScript.IsValid(out _));
            Assert.Equal(TimeSpan.FromMinutes(20), TestData.Now - bundle.SeedAtUtc);

            if (kind == SyntheticScenarioKind.BlockedInvalidTarget)
            {
                Assert.False(bundle.Snapshot.IsValid(out _, out _));
                Assert.DoesNotContain(AutomationConstants.SyntheticTargetPrefix, bundle.Snapshot.Target.Id, StringComparison.Ordinal);
            }
            else
            {
                Assert.True(bundle.Snapshot.IsValid(out _, out var errorKey), errorKey);
            }

            AssertExpectedScript(kind, bundle.ActionScript);
        }
    }

    [Theory]
    [InlineData(SyntheticScenarioKind.Healthy, CandidateStatus.AlreadyHealthy, BlockReason.None, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.LowFreeSpaceNeed, CandidateStatus.Actionable, BlockReason.None, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.SustainedCpuLoad, CandidateStatus.Informational, BlockReason.None, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.ReversibleCacheReset, CandidateStatus.Actionable, BlockReason.None, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.MissingEvidence, CandidateStatus.InsufficientEvidence, BlockReason.None, InsufficientReason.MissingEvidence, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.StaleEvidence, CandidateStatus.InsufficientEvidence, BlockReason.None, InsufficientReason.StaleEvidence, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.PartialEvidence, CandidateStatus.InsufficientEvidence, BlockReason.None, InsufficientReason.PartialEvidence, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.BlockedSecurity, CandidateStatus.Blocked, BlockReason.SecurityRisk, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.BlockedDestructive, CandidateStatus.Blocked, BlockReason.DestructiveIntent, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.BlockedFirmware, CandidateStatus.Blocked, BlockReason.FirmwareRisk, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.BlockedPrivilege, CandidateStatus.Blocked, BlockReason.PrivilegeRisk, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.BlockedUnknown, CandidateStatus.Blocked, BlockReason.UnknownRisk, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.BlockedInvalidTarget, CandidateStatus.Blocked, BlockReason.InvalidTargetIdentity, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.ConflictingEvidence, CandidateStatus.Blocked, BlockReason.ConflictingEvidence, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.RetryLimited, CandidateStatus.Cooldown, BlockReason.None, InsufficientReason.None, CooldownReason.AttemptLimitReached)]
    [InlineData(SyntheticScenarioKind.Cancellation, CandidateStatus.Actionable, BlockReason.None, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.UncertainOutcome, CandidateStatus.Actionable, BlockReason.None, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.FailedOutcome, CandidateStatus.Actionable, BlockReason.None, InsufficientReason.None, CooldownReason.None)]
    [InlineData(SyntheticScenarioKind.ReadbackMismatch, CandidateStatus.Actionable, BlockReason.None, InsufficientReason.None, CooldownReason.None)]
    public void SuggestedRule_EvaluatesToExpectedScenarioState(
        SyntheticScenarioKind kind,
        CandidateStatus expectedStatus,
        BlockReason expectedBlockReason,
        InsufficientReason expectedInsufficientReason,
        CooldownReason expectedCooldownReason)
    {
        var clock = new ManualClock(TestData.Now);
        var simulator = new AutomationCenterSimulator(clock, new SyntheticSimulationAdapter(clock, SyntheticActionScript.VerifiedSuccess(TimeSpan.Zero)));
        var bundle = SyntheticScenarioCatalog.Create(kind, clock.UtcNow);
        bundle.SeedLedger(simulator.Ledger);

        var report = simulator.Evaluate(bundle.Snapshot, TestData.EnabledAll());
        var candidate = report.Find(bundle.Definition.SuggestedRule);

        Assert.NotNull(candidate);
        Assert.Equal(expectedStatus, candidate!.Status);
        Assert.Equal(expectedBlockReason, candidate.BlockReason);
        Assert.Equal(expectedInsufficientReason, candidate.InsufficientReason);
        Assert.Equal(expectedCooldownReason, candidate.CooldownReason);
        Assert.Equal(expectedStatus == CandidateStatus.Actionable, candidate.CanExecuteSimulation);
        Assert.Equal(CauseCertainty.InferenceOnly, candidate.CauseCertainty);
        Assert.True(candidate.IsSimulationOnly);
        Assert.Equal(expectedBlockReason is BlockReason.InvalidTargetIdentity or BlockReason.ConflictingEvidence, !report.InputValid);
    }

    [Fact]
    public void SeedLedger_AppliesRetryFixtureOnlyWhenRequested()
    {
        var retry = SyntheticScenarioCatalog.Create(SyntheticScenarioKind.RetryLimited, TestData.Now);
        var retryLedger = new ExecutionLedger();
        retry.SeedLedger(retryLedger);

        var healthy = SyntheticScenarioCatalog.Create(SyntheticScenarioKind.Healthy, TestData.Now);
        var healthyLedger = new ExecutionLedger();
        healthy.SeedLedger(healthyLedger);

        Assert.Equal(3, retryLedger.CountAttempts(RuleId.LowFreeSpaceMaintenancePreview, retry.Snapshot.Target.Id, TestData.Now, TimeSpan.FromHours(1)));
        Assert.Equal(1, retryLedger.CountExecutions(RuleId.LowFreeSpaceMaintenancePreview, retry.Snapshot.Target.Id, TestData.Now, TimeSpan.FromHours(1)));
        Assert.Equal(0, healthyLedger.EventCount);
        Assert.Throws<ArgumentNullException>(() => retry.SeedLedger(null!));
    }

    private static void AssertExpectedScript(SyntheticScenarioKind kind, SyntheticActionScript script)
    {
        switch (kind)
        {
            case SyntheticScenarioKind.Cancellation:
                Assert.Equal(SimulationActionOutcome.Cancelled, script.ActionOutcome);
                Assert.Equal(ReadbackOutcome.NotRequested, script.ReadbackOutcome);
                Assert.Equal(TimeSpan.FromSeconds(3), script.Delay);
                break;
            case SyntheticScenarioKind.UncertainOutcome:
                Assert.Equal(SimulationActionOutcome.Uncertain, script.ActionOutcome);
                Assert.Equal(ReadbackOutcome.NotRequested, script.ReadbackOutcome);
                break;
            case SyntheticScenarioKind.FailedOutcome:
                Assert.Equal(SimulationActionOutcome.Failed, script.ActionOutcome);
                Assert.Equal(ReadbackOutcome.NotRequested, script.ReadbackOutcome);
                break;
            case SyntheticScenarioKind.ReadbackMismatch:
                Assert.Equal(SimulationActionOutcome.Succeeded, script.ActionOutcome);
                Assert.Equal(ReadbackOutcome.Mismatch, script.ReadbackOutcome);
                break;
            default:
                Assert.Equal(SimulationActionOutcome.Succeeded, script.ActionOutcome);
                Assert.Equal(ReadbackOutcome.Verified, script.ReadbackOutcome);
                Assert.True(script.ReversibleStateConfirmed);
                Assert.False(script.DiskSpaceFreedConfirmed);
                break;
        }
    }
}
