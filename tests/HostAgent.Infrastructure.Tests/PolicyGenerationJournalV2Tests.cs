using System.Security.Cryptography;
using System.Text;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Fact]
    public void Transition_planner_returns_noop_and_ordered_targets_without_mutating_sources()
    {
        var frames = FreshInstallSuccess();
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var service = ServiceConfiguration.Parse(FlatService());
        var helper = HelperConfiguration.Parse(FlatHelper());
        var noop = PolicyGenerationTransitionPlanner.Plan(chain, service, helper, OperatingMode.Shadow);
        Assert.Equal(PolicyGenerationTransitionPlanStatus.NoChange, noop.Status);
        Assert.Empty(noop.WriteOrder);
        var confirmation = PolicyGenerationTransitionPlanner.Plan(chain, service, helper, OperatingMode.Confirmation);
        Assert.Equal(PolicyGenerationTransitionPlanStatus.Planned, confirmation.Status);
        Assert.Equal(new[] { InstallerProjectionKind.Service, InstallerProjectionKind.Helper }, confirmation.WriteOrder);
        Assert.Equal(OperatingMode.Confirmation, confirmation.Service!.Mode);
        Assert.False(confirmation.Service.ReadOnly);
        Assert.False(confirmation.Helper!.Shadow);
        Assert.False(confirmation.Helper.KillSwitch);
        Assert.Equal(service, ServiceConfiguration.Parse(FlatService()));
    }

    [Fact]
    public void Transition_planner_rejects_undefined_target_mode_before_planning()
    {
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(FreshInstallSuccess());
        var service = ServiceConfiguration.Parse(FlatService());
        var helper = HelperConfiguration.Parse(FlatHelper());

        var plan = PolicyGenerationTransitionPlanner.Plan(chain, service, helper, (OperatingMode)int.MaxValue);

        Assert.Equal(PolicyGenerationTransitionPlanStatus.Rejected, plan.Status);
        Assert.Equal("target_mode_invalid", plan.Reason);
        Assert.Null(plan.TargetGeneration);
        Assert.Null(plan.Service);
        Assert.Null(plan.Helper);
        Assert.Empty(plan.WriteOrder);
    }

    [Fact]
    public void Transition_planner_returns_restrictive_shadow_order_and_preserves_configuration()
    {
        var frames = FreshInstallSuccess();
        var (prepare, active) = AddOrdinaryPair(frames);
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var service = ServiceConfiguration.Parse(FlatService(confirmation: true, readOnly: false,
            collectionInterval: 90, heartbeatInterval: 120, requestTimeout: 12, enablePushover: true, enableHeartbeat: true));
        var helper = HelperConfiguration.Parse(FlatHelper(confirmation: true));
        var plan = PolicyGenerationTransitionPlanner.Plan(chain, service, helper, OperatingMode.Shadow);
        Assert.Equal(PolicyGenerationTransitionPlanStatus.Planned, plan.Status);
        Assert.Equal(new[] { InstallerProjectionKind.Helper, InstallerProjectionKind.Service }, plan.WriteOrder);
        Assert.True(plan.Service!.ReadOnly);
        Assert.True(plan.Helper!.Shadow);
        Assert.Equal(90, plan.Service.CollectionIntervalSeconds);
        Assert.True(plan.Service.EnablePushover);
        Assert.Equal(helper.Services, plan.Helper.Services);
        Assert.Equal(helper.Processes, plan.Helper.Processes);
        Assert.Equal(active.TargetPolicyGeneration + 1, plan.TargetGeneration);
        var pendingFrames = FreshInstallSuccess();
        AddOrdinaryPair(pendingFrames, appendActive: false);
        var pending = PolicyGenerationJournalV2Codec.DecodeChain(pendingFrames);
        Assert.Equal("pending_record", PolicyGenerationTransitionPlanner.Plan(pending, service, helper, OperatingMode.Shadow).Reason);
        Assert.NotNull(prepare);
    }

    [Fact]
    public void Transition_planner_rejects_recovery_missing_active_and_generation_mismatch()
    {
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(FreshInstallSuccess());
        var service = ServiceConfiguration.Parse(FlatService());
        var helper = HelperConfiguration.Parse(FlatHelper());
        Assert.Equal("recovery_required", PolicyGenerationTransitionPlanner.Plan(chain with { RecoveryRequired = true }, service, helper, OperatingMode.Confirmation).Reason);
        Assert.Equal("active_policy_missing", PolicyGenerationTransitionPlanner.Plan(chain with { ActivePolicy = null }, service, helper, OperatingMode.Confirmation).Reason);
        Assert.Equal("generation_mismatch", PolicyGenerationTransitionPlanner.Plan(chain with { EffectivePolicyGeneration = 99 }, service, helper, OperatingMode.Confirmation).Reason);
        Assert.Equal("projection_mismatch", PolicyGenerationTransitionPlanner.Plan(chain, ServiceConfiguration.Parse(FlatService(killSwitch: true)), helper, OperatingMode.Confirmation).Reason);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("non-bool")]
    [InlineData("domain-mismatch")]
    public void Transition_planner_rejects_invalid_canonical_kill_switch(string invalid)
    {
        var invalidJson = invalid switch
        {
            "missing" => "{\"service\":{},\"helper\":{\"killSwitch\":false}}",
            "duplicate" => "{\"service\":{\"killSwitch\":false,\"killSwitch\":false},\"helper\":{\"killSwitch\":false}}",
            "non-bool" => "{\"service\":{\"killSwitch\":null},\"helper\":{\"killSwitch\":false}}",
            "domain-mismatch" => "{\"service\":{\"killSwitch\":false},\"helper\":{\"killSwitch\":true}}",
            _ => throw new ArgumentOutOfRangeException(nameof(invalid))
        };
        Assert.False(PolicyGenerationTransitionPlanner.TryReadKillSwitch(Encoding.UTF8.GetBytes(invalidJson), out _));
    }

    [Fact]
    public void Transition_planner_rejects_generation_overflow()
    {
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(FreshInstallSuccess());
        var service = ServiceConfiguration.Parse(FlatService());
        var helper = HelperConfiguration.Parse(FlatHelper());
        Assert.Equal("generation_overflow", PolicyGenerationTransitionPlanner.Plan(chain with { PolicyGenerationHighWater = ulong.MaxValue }, service, helper, OperatingMode.Confirmation).Reason);
    }

    [Fact]
    public void Transition_planner_generates_journaled_update_for_same_mode_settings()
    {
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(FreshInstallSuccess());
        var service = ServiceConfiguration.Parse(FlatService());
        var helper = HelperConfiguration.Parse(FlatHelper());
        var plan = PolicyGenerationTransitionPlanner.PlanConfiguration(chain, service, helper,
            OperatingMode.Shadow, enablePushover: true, enableHeartbeat: false, approverSid: "S-1-5-18");

        Assert.Equal(PolicyGenerationTransitionPlanStatus.Planned, plan.Status);
        Assert.Equal(chain.PolicyGenerationHighWater + 1, plan.TargetGeneration);
        Assert.Equal(new[] { InstallerProjectionKind.Service }, plan.WriteOrder);
        Assert.Equal(OperatingMode.Shadow, plan.Service!.Mode);
        Assert.True(plan.Service.EnablePushover);
        Assert.Equal(helper.ApproverSids, plan.Helper!.ApproverSids);
    }

    [Fact]
    public void Projection_codec_round_trips_planned_pair_and_preserves_every_projection_field()
    {
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(FreshInstallSuccess());
        var service = ServiceConfiguration.Parse(FlatService(enablePushover: true, enableHeartbeat: true,
            enableNetworkProbes: true, collectionInterval: 90, heartbeatInterval: 120, requestTimeout: 12));
        var helper = HelperConfiguration.Parse(FlatHelper(executionTimeout: 22,
            servicesJson: "[{\"id\":\"spooler\",\"serviceName\":\"Spooler\",\"enabledOperations\":[\"StartService\",\"StopService\"]}]",
            processesJson: "[{\"id\":\"viewer\",\"executablePath\":\"C:\\\\Agent\\\\viewer.exe\",\"sha256\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\",\"enabled\":true}]",
            approverSidsJson: "[\"S-1-5-18\"]"));
        var plan = PolicyGenerationTransitionPlanner.Plan(chain, service, helper, OperatingMode.Confirmation);

        Assert.True(PolicyGenerationProjectionCodec.TryEncode(plan, out var encoded));
        Assert.NotNull(encoded);
        Assert.Equal(new[] { InstallerProjectionKind.Service, InstallerProjectionKind.Helper }, encoded.WriteOrder);
        var parsedService = ServiceConfiguration.Parse(encoded.ServiceBytes.ToArray());
        Assert.Equal(OperatingMode.Confirmation, parsedService.Mode);
        Assert.False(parsedService.ReadOnly);
        Assert.Equal(90, parsedService.CollectionIntervalSeconds);
        Assert.Equal(120, parsedService.HeartbeatIntervalSeconds);
        Assert.Equal(12, parsedService.RequestTimeoutSeconds);
        Assert.True(parsedService.EnablePushover);
        Assert.True(parsedService.EnableHeartbeat);
        Assert.True(parsedService.EnableNetworkProbes);

        var parsedHelper = HelperConfiguration.Parse(encoded.HelperBytes.ToArray());
        Assert.False(parsedHelper.Shadow);
        Assert.False(parsedHelper.ReadOnly);
        Assert.Equal(22, parsedHelper.ExecutionTimeoutSeconds);
        Assert.Equal(helper.Services[0].Id, parsedHelper.Services[0].Id);
        Assert.Equal(helper.Services[0].ServiceName, parsedHelper.Services[0].ServiceName);
        Assert.Equal(helper.Services[0].EnabledOperations, parsedHelper.Services[0].EnabledOperations);
        Assert.Equal(helper.Processes, parsedHelper.Processes);
        Assert.Equal(helper.ApproverSids, parsedHelper.ApproverSids);
    }

    [Fact]
    public void Projection_codec_returns_no_bytes_for_rejected_no_change_or_unsafe_plan()
    {
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(FreshInstallSuccess());
        var service = ServiceConfiguration.Parse(FlatService());
        var helper = HelperConfiguration.Parse(FlatHelper());
        var noChange = PolicyGenerationTransitionPlanner.Plan(chain, service, helper, OperatingMode.Shadow);
        var rejected = noChange with { Status = PolicyGenerationTransitionPlanStatus.Rejected };
        var planned = PolicyGenerationTransitionPlanner.Plan(chain, service, helper, OperatingMode.Confirmation);
        var unsafeOrder = planned
            with { WriteOrder = new[] { InstallerProjectionKind.Helper, InstallerProjectionKind.Service } };
        var missingPair = planned with { Helper = null };
        var missingGeneration = planned with { TargetGeneration = null };

        Assert.False(PolicyGenerationProjectionCodec.TryEncode(noChange, out var noChangeBytes));
        Assert.Null(noChangeBytes);
        Assert.False(PolicyGenerationProjectionCodec.TryEncode(rejected, out var rejectedBytes));
        Assert.Null(rejectedBytes);
        Assert.False(PolicyGenerationProjectionCodec.TryEncode(unsafeOrder, out var unsafeBytes));
        Assert.Null(unsafeBytes);
        Assert.False(PolicyGenerationProjectionCodec.TryEncode(missingPair, out var missingPairBytes));
        Assert.Null(missingPairBytes);
        Assert.False(PolicyGenerationProjectionCodec.TryEncode(missingGeneration, out var missingGenerationBytes));
        Assert.Null(missingGenerationBytes);
    }

    [Fact]
    public void Apply_coordinator_commits_prepare_projection_pair_and_active_in_order()
    {
        using var fixture = new JournalFileFixture();
        var (store, projections) = SeedApplyCoordinator(fixture.Path);
        var writes = new List<InstallerProjectionKind>();
        var coordinator = new PolicyGenerationApplyCoordinator(store,
            kind => projections[kind].ToArray(),
            (kind, bytes) => { writes.Add(kind); projections[kind] = bytes.ToArray(); },
            CreateTestTransactionLock());

        var result = coordinator.Apply(OperatingMode.Confirmation, enablePushover: true, enableHeartbeat: false, "S-1-5-18");

        Assert.Equal(PolicyGenerationApplyStatus.Applied, result.Status);
        Assert.Equal(new[] { InstallerProjectionKind.Service, InstallerProjectionKind.Helper }, writes);
        Assert.Equal(OperatingMode.Confirmation, ServiceConfiguration.Parse(projections[InstallerProjectionKind.Service]).Mode);
        var helper = HelperConfiguration.Parse(projections[InstallerProjectionKind.Helper]);
        Assert.False(helper.Shadow);
        Assert.Equal(new[] { "S-1-5-18" }, helper.ApproverSids);
        var chain = Assert.IsType<PolicyGenerationJournalV2Chain>(store.Read().Version2Chain);
        Assert.False(chain.RecoveryRequired);
        Assert.Equal(result.EffectiveGeneration, chain.EffectivePolicyGeneration);
        Assert.Equal(4, chain.Records.Count);
    }

    [Fact]
    public void Approver_lifecycle_enrolls_exact_caller_preserves_same_mode_and_clears_shadow()
    {
        using var fixture = new JournalFileFixture();
        var (store, projections) = SeedApplyCoordinator(fixture.Path);
        var writes = new List<InstallerProjectionKind>();
        var coordinator = new PolicyGenerationApplyCoordinator(store,
            kind => projections[kind].ToArray(),
            (kind, bytes) => { writes.Add(kind); projections[kind] = bytes.ToArray(); },
            CreateTestTransactionLock());
        HelperConfiguration CurrentHelper() => HelperConfiguration.Parse(projections[InstallerProjectionKind.Helper]);

        Assert.Equal(PolicyGenerationApplyStatus.Applied,
            coordinator.Apply(OperatingMode.Confirmation, false, false, "S-1-5-18").Status);
        Assert.Equal(new[] { "S-1-5-18" }, CurrentHelper().ApproverSids);
        var beforeSameMode = projections[InstallerProjectionKind.Helper].ToArray();
        writes.Clear();
        Assert.Equal(PolicyGenerationApplyStatus.Applied,
            coordinator.Apply(OperatingMode.Confirmation, true, false, "S-1-5-19").Status);
        Assert.Equal(new[] { InstallerProjectionKind.Service }, writes);
        Assert.Equal(beforeSameMode, projections[InstallerProjectionKind.Helper]);
        Assert.Equal(new[] { "S-1-5-18" }, CurrentHelper().ApproverSids);
        writes.Clear();
        Assert.Equal(PolicyGenerationApplyStatus.NoChange,
            coordinator.Apply(OperatingMode.Confirmation, true, false, "S-1-5-20").Status);
        Assert.Empty(writes);

        Assert.Equal(PolicyGenerationApplyStatus.Applied,
            coordinator.Apply(OperatingMode.Shadow, true, false, "S-1-5-19").Status);
        Assert.Equal(new[] { InstallerProjectionKind.Helper, InstallerProjectionKind.Service }, writes);
        Assert.True(CurrentHelper().Shadow);
        Assert.Empty(CurrentHelper().ApproverSids);
        Assert.Equal(PolicyGenerationApplyStatus.Applied,
            coordinator.Apply(OperatingMode.Confirmation, false, false, "S-1-5-20").Status);
        Assert.Equal(new[] { "S-1-5-20" }, CurrentHelper().ApproverSids);
        var journal = Assert.IsType<PolicyGenerationJournalV2Chain>(store.Read().Version2Chain);
        Assert.False(journal.RecoveryRequired);
        Assert.Null(journal.PendingRecord);
    }

    [Fact]
    public void Approver_lifecycle_does_not_reactivate_legacy_shadow_approvers()
    {
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(FreshInstallSuccess());
        var service = ServiceConfiguration.Parse(FlatService());
        var helper = HelperConfiguration.Parse(FlatHelper(approverSidsJson: "[\"S-1-5-19\"]"));
        var plan = PolicyGenerationTransitionPlanner.PlanConfiguration(chain, service, helper,
            OperatingMode.Confirmation, false, false, "S-1-5-18");
        Assert.Equal(PolicyGenerationTransitionPlanStatus.Planned, plan.Status);
        Assert.Equal(new[] { "S-1-5-18" }, plan.Helper!.ApproverSids);
        Assert.Equal(new[] { "S-1-5-19" }, helper.ApproverSids);
    }
    [Fact]
    public void Approver_lifecycle_rejects_invalid_sid_without_projection_or_journal_write()
    {
        using var fixture = new JournalFileFixture();
        var (store, projections) = SeedApplyCoordinator(fixture.Path);
        var originalJournal = File.ReadAllBytes(fixture.Path);
        var writes = 0;
        var coordinator = new PolicyGenerationApplyCoordinator(store,
            kind => projections[kind].ToArray(), (_, _) => writes++,
            CreateTestTransactionLock());
        Assert.Throws<ArgumentException>(() =>
            coordinator.Apply(OperatingMode.Confirmation, false, false, "not-a-sid").Status);
        Assert.Equal(0, writes);
        Assert.Equal(originalJournal, File.ReadAllBytes(fixture.Path));
    }
    [Fact]
    public void Apply_coordinator_noop_and_unsafe_initialization_do_not_write()
    {
        using var fixture = new JournalFileFixture();
        var (store, projections) = SeedApplyCoordinator(fixture.Path);
        var writeCount = 0;
        var coordinator = new PolicyGenerationApplyCoordinator(store,
            kind => projections[kind].ToArray(),
            (kind, bytes) => { writeCount++; projections[kind] = bytes.ToArray(); },
            CreateTestTransactionLock());
        var updated = coordinator.Apply(OperatingMode.Shadow, true, false, "S-1-5-18");
        Assert.True(updated.Status == PolicyGenerationApplyStatus.Applied, $"{updated.Status}: {updated.Reason}");
        Assert.Equal(1, writeCount);
        var journalBefore = File.ReadAllBytes(fixture.Path);
        var noChange = coordinator.Apply(OperatingMode.Shadow, true, false, "S-1-5-18");
        Assert.Equal(PolicyGenerationApplyStatus.NoChange, noChange.Status);
        Assert.Equal(1, writeCount);
        Assert.Equal(journalBefore, File.ReadAllBytes(fixture.Path));

        using var emptyFixture = new JournalFileFixture();
        var emptyWriteCount = 0;
        var emptyStore = new PolicyGenerationJournalV2FileStore(emptyFixture.Path);
        var emptyCoordinator = new PolicyGenerationApplyCoordinator(emptyStore,
            kind => projections[kind].ToArray(),
            (_, _) => emptyWriteCount++,
            CreateTestTransactionLock());
        var initialization = emptyCoordinator.Apply(OperatingMode.Confirmation, false, false, "S-1-5-18");
        Assert.Equal(PolicyGenerationApplyStatus.JournalInitializationRequired, initialization.Status);
        Assert.Equal(0, emptyWriteCount);
        Assert.Empty(File.ReadAllBytes(emptyFixture.Path));
    }

    [Fact]
    public void Same_mode_notification_change_commits_service_only_and_preserves_helper_bytes()
    {
        using var fixture = new JournalFileFixture();
        var (store, projections) = SeedApplyCoordinator(fixture.Path);
        var originalHelper = projections[InstallerProjectionKind.Helper].ToArray();
        var writes = new List<InstallerProjectionKind>();
        var coordinator = new PolicyGenerationApplyCoordinator(store,
            kind => projections[kind].ToArray(),
            (kind, bytes) => { writes.Add(kind); projections[kind] = bytes.ToArray(); },
            CreateTestTransactionLock());

        var applied = coordinator.Apply(OperatingMode.Shadow, enablePushover: true, enableHeartbeat: false, "S-1-5-18");
        Assert.Equal(PolicyGenerationApplyStatus.Applied, applied.Status);
        Assert.Equal(new[] { InstallerProjectionKind.Service }, writes);
        Assert.Equal(originalHelper, projections[InstallerProjectionKind.Helper]);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(originalHelper)),
            store.Read().Version2Chain!.ActivePolicy!.HelperProjectionSha256);

        var beforeNoChange = File.ReadAllBytes(fixture.Path);
        var noChange = coordinator.Apply(OperatingMode.Shadow, enablePushover: true, enableHeartbeat: false, "S-1-5-18");
        Assert.Equal(PolicyGenerationApplyStatus.NoChange, noChange.Status);
        Assert.Equal(beforeNoChange, File.ReadAllBytes(fixture.Path));
        Assert.Equal(new[] { InstallerProjectionKind.Service }, writes);
    }

    [Fact]
    public void Apply_coordinator_returns_busy_before_reading_journal_or_projections()
    {
        using var fixture = new JournalFileFixture();
        var store = new PolicyGenerationJournalV2FileStore(fixture.Path);
        var projectionReads = 0;
        var projectionWrites = 0;
        var coordinator = new PolicyGenerationApplyCoordinator(store,
            _ => { projectionReads++; throw new InvalidOperationException("projection_read_must_not_run"); },
            (_, _) => projectionWrites++,
            () => new(PolicyGenerationTransactionLockStatus.Busy, "synthetic_busy"));

        var result = coordinator.Apply(OperatingMode.Confirmation, false, false, "S-1-5-18");

        Assert.Equal(PolicyGenerationApplyStatus.Busy, result.Status);
        Assert.Equal(0, projectionReads);
        Assert.Equal(0, projectionWrites);
        Assert.Empty(File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public async Task Apply_coordinator_serializes_same_process_competing_transitions()
    {
        using var fixture = new JournalFileFixture();
        var (store, projections) = SeedApplyCoordinator(fixture.Path);
        var writeCount = 0;
        var coordinator = new PolicyGenerationApplyCoordinator(store,
            kind => projections[kind].ToArray(),
            (kind, bytes) => { writeCount++; projections[kind] = bytes.ToArray(); },
            CreateTestTransactionLock());

        var results = await Task.WhenAll(
            Task.Run(() => coordinator.Apply(OperatingMode.Confirmation, true, false, "S-1-5-18")),
            Task.Run(() => coordinator.Apply(OperatingMode.Confirmation, true, false, "S-1-5-18")));

        Assert.Equal(1, results.Count(result => result.Status == PolicyGenerationApplyStatus.Applied));
        Assert.Equal(1, results.Count(result => result.Status == PolicyGenerationApplyStatus.NoChange));
        Assert.Equal(2, writeCount);
        Assert.Equal(4, store.Read().Version2Chain!.Records.Count);
    }

    [Fact]
    public void Apply_coordinator_leaves_pending_journal_after_partial_projection_write()
    {
        using var fixture = new JournalFileFixture();
        var (store, projections) = SeedApplyCoordinator(fixture.Path);
        var coordinator = new PolicyGenerationApplyCoordinator(store,
            kind => projections[kind].ToArray(),
            (kind, bytes) =>
            {
                if (kind == InstallerProjectionKind.Helper) throw new IOException("synthetic_second_projection_failure");
                projections[kind] = bytes.ToArray();
            },
            CreateTestTransactionLock());

        var result = coordinator.Apply(OperatingMode.Confirmation, true, false, "S-1-5-18");

        Assert.Equal(PolicyGenerationApplyStatus.RecoveryRequired, result.Status);
        Assert.Equal(OperatingMode.Confirmation, ServiceConfiguration.Parse(projections[InstallerProjectionKind.Service]).Mode);
        Assert.True(HelperConfiguration.Parse(projections[InstallerProjectionKind.Helper]).Shadow);
        var chain = store.Read().Version2Chain!;
        Assert.True(chain.RecoveryRequired);
        Assert.NotNull(chain.PendingRecord);
        Assert.Null(chain.ActivePolicy);
    }

    [Fact]
    public void Apply_coordinator_rejects_projection_mismatch_and_existing_pending_journal()
    {
        using var mismatchFixture = new JournalFileFixture();
        var (mismatchStore, mismatchProjections) = SeedApplyCoordinator(mismatchFixture.Path);
        mismatchProjections[InstallerProjectionKind.Service] = FlatService(enableNetworkProbes: true);
        var mismatchWrites = 0;
        var mismatchCoordinator = new PolicyGenerationApplyCoordinator(mismatchStore,
            kind => mismatchProjections[kind].ToArray(),
            (_, _) => mismatchWrites++,
            CreateTestTransactionLock());
        Assert.Equal(PolicyGenerationApplyStatus.Rejected,
            mismatchCoordinator.Apply(OperatingMode.Confirmation, false, false, "S-1-5-18").Status);
        Assert.Equal(0, mismatchWrites);

        using var pendingFixture = new JournalFileFixture();
        var pendingFrames = FreshInstallSuccess();
        AddOrdinaryPair(pendingFrames, appendActive: false);
        File.WriteAllBytes(pendingFixture.Path, pendingFrames.SelectMany(static frame => frame).ToArray());
        var pendingStore = new PolicyGenerationJournalV2FileStore(pendingFixture.Path);
        var pendingProjections = new Dictionary<InstallerProjectionKind, byte[]>
        {
            [InstallerProjectionKind.Service] = FlatService(),
            [InstallerProjectionKind.Helper] = FlatHelper()
        };
        var pendingWrites = 0;
        var pendingCoordinator = new PolicyGenerationApplyCoordinator(pendingStore,
            kind => pendingProjections[kind].ToArray(),
            (_, _) => pendingWrites++,
            CreateTestTransactionLock());
        Assert.Equal(PolicyGenerationApplyStatus.RecoveryRequired,
            pendingCoordinator.Apply(OperatingMode.Confirmation, false, false, "S-1-5-18").Status);
        Assert.Equal(0, pendingWrites);
    }

    private static (PolicyGenerationJournalV2FileStore Store, Dictionary<InstallerProjectionKind, byte[]> Projections)
        SeedApplyCoordinator(string journalPath)
    {
        var frames = FreshInstallSuccess();
        File.WriteAllBytes(journalPath, frames.SelectMany(static frame => frame).ToArray());
        return (new PolicyGenerationJournalV2FileStore(journalPath), new Dictionary<InstallerProjectionKind, byte[]>
        {
            [InstallerProjectionKind.Service] = FlatService(),
            [InstallerProjectionKind.Helper] = FlatHelper()
        });
    }

    private static readonly string ZeroHash = new('0', 64);
    private static readonly InstallerBinaryIdentity SourceIdentity = new(Guid.Parse("11111111-2222-3333-4444-555555555555"), Hash("source-service"), Hash("source-helper"));
    private static readonly InstallerBinaryIdentity TargetIdentity = new(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), Hash("target-service"), Hash("target-helper"));
    private static readonly InstallerBinaryIdentity UpgradeTargetIdentity = new(Guid.Parse("bbbbbbbb-cccc-dddd-eeee-ffffffffffff"), Hash("upgrade-service"), Hash("upgrade-helper"));
    private static readonly byte[] InitialPayload = CanonicalPolicy(TargetIdentity, FlatService(), FlatHelper());
    private static readonly byte[] ChangedPayload = CanonicalPolicy(TargetIdentity, FlatService(confirmation: true), FlatHelper(confirmation: true));

    [Fact]
    public void Canonical_v2_prepare_and_active_records_round_trip()
    {
        var frames = FreshInstallSuccess();
        var (prepare, active) = AddOrdinaryPair(frames);

        foreach (var record in new[] { prepare, active })
        {
            var encoded = PolicyGenerationJournalV2Codec.Encode(record);
            var decoded = PolicyGenerationJournalV2Codec.Decode(encoded);

            Assert.Equal(encoded, PolicyGenerationJournalV2Codec.Encode(decoded));
            Assert.Equal(record.RecordKind, decoded.RecordKind);
            Assert.Equal(record.RecordPurpose, decoded.RecordPurpose);
            Assert.Equal(record.JournalSequence, decoded.JournalSequence);
            Assert.Equal(record.EffectivePolicyGeneration, decoded.EffectivePolicyGeneration);
            Assert.Equal(record.PolicyGenerationHighWater, decoded.PolicyGenerationHighWater);
            Assert.Equal(record.CorrelationId, decoded.CorrelationId);
            Assert.Equal(record.CanonicalPolicyPayloadSha256, decoded.CanonicalPolicyPayloadSha256);
            Assert.Equal(record.ServiceProjectionSha256, decoded.ServiceProjectionSha256);
            Assert.Equal(record.HelperProjectionSha256, decoded.HelperProjectionSha256);
        }
    }

    [Fact]
    public void Installer_preflight_uses_stable_domain_separated_digest_vector_and_round_trips()
    {
        var snapshot = InstallerPreflightSnapshot.Fresh(
            Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"),
            PolicyGenerationJournalV2RecordPurpose.FreshInstall, DateTimeOffset.UnixEpoch,
            null, TargetIdentity, 1, InstallerPriorJournalState.Absent, null, null,
            null, 0, null, null, InstallerProjectionPairSnapshot.BothAbsent());

        var canonical = PolicyGenerationJournalV2PreflightCodec.Encode(snapshot);
        Assert.Equal("7034C3041293DBB1FD2E88BD193933D48FA9C79E6B9C9B027892948D120A62A1", Convert.ToHexString(SHA256.HashData(canonical)));
        var decoded = PolicyGenerationJournalV2PreflightCodec.Decode(canonical);
        Assert.Equal(canonical, PolicyGenerationJournalV2PreflightCodec.Encode(decoded));
    }

    [Fact]
    public void Installer_preflight_digest_changes_when_bound_identity_time_generation_or_projection_changes()
    {
        var correlation = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var payloadHash = PolicyGenerationJournalV2RecordPayloadSha256(InitialPayload);
        var projections = ProjectionPair(SourceIdentity);
        Assert.Equal(payloadHash, projections.CanonicalPolicyPayloadSha256);
        var snapshot = InstallerPreflightSnapshot.Fresh(
            correlation, PolicyGenerationJournalV2RecordPurpose.LegacyMigration, DateTimeOffset.UnixEpoch,
            SourceIdentity, UpgradeTargetIdentity, 1, InstallerPriorJournalState.Absent, null, null,
            null, 0, null, null, projections);
        var digest = PolicyGenerationJournalV2PreflightCodec.ComputeSha256(snapshot);

        Assert.NotEqual(digest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(snapshot with { CorrelationId = Guid.NewGuid() }));
        Assert.NotEqual(digest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(snapshot with { CapturedAtUtc = DateTimeOffset.UnixEpoch.AddTicks(1) }));
        Assert.NotEqual(digest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(snapshot with { TargetPolicyGeneration = 2 }));
        Assert.NotEqual(digest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(snapshot with { TargetIdentity = TargetIdentity }));
        Assert.NotEqual(digest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(snapshot with
        {
            Projections = ProjectionPair(SourceIdentity,
                helperBytes: FlatHelper(servicesJson:"[{\"id\":\"spooler\",\"serviceName\":\"Spooler\",\"enabledOperations\":[\"StartService\"]}]"))
        }));
        Assert.NotEqual(digest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(snapshot with
        {
            Projections = ProjectionPair(SourceIdentity, serviceBytes: FlatService(collectionInterval: 61))
        }));

        var changedSource = SourceIdentity with { ProductCode = Guid.NewGuid() };
        Assert.NotEqual(digest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(snapshot with
        {
            SourceIdentity = changedSource,
            Projections = ProjectionPair(changedSource)
        }));

        var upgradeFrames = FreshInstallSuccess();
        var upgrade = CreatePendingInstaller(upgradeFrames, PolicyGenerationJournalV2RecordPurpose.Upgrade);
        var upgradeSnapshot = upgrade.PreflightSnapshot!;
        var upgradeDigest = PolicyGenerationJournalV2PreflightCodec.ComputeSha256(upgradeSnapshot);
        Assert.NotEqual(upgradeDigest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(upgradeSnapshot with
        {
            PriorJournalSequence = upgradeSnapshot.PriorJournalSequence + 1,
            PriorJournalTailSha256 = Hash("different-tail")
        }));
        Assert.NotEqual(upgradeDigest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(upgradeSnapshot with
        {
            PriorJournalTailSha256 = Hash("different-tail")
        }));
        Assert.NotEqual(upgradeDigest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(upgradeSnapshot with
        {
            PriorPolicyGenerationHighWater = upgradeSnapshot.PriorPolicyGenerationHighWater + 1
        }));
        Assert.NotEqual(upgradeDigest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(upgradeSnapshot with
        {
            PriorActiveJournalSequence = upgradeSnapshot.PriorActiveJournalSequence - 1
        }));
        Assert.NotEqual(upgradeDigest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(upgradeSnapshot with
        {
            PriorActiveRecordSha256 = Hash("different-active")
        }));

        var serviceBytes = FlatService(includeNetworkProbes: false);
        var helperBytes = FlatHelper();
        var changedRawService = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(serviceBytes)
            .Replace("\"mode\":\"Shadow\"", "\"mode\": \"Shadow\"", StringComparison.Ordinal));
        var rawSnapshot = snapshot with
        {
            Projections = InstallerPreflightSnapshot.CaptureProjections(SourceIdentity, changedRawService, helperBytes)
        };
        Assert.NotEqual(digest, PolicyGenerationJournalV2PreflightCodec.ComputeSha256(rawSnapshot));
        var operatorStylePair = ProjectionPair(SourceIdentity, serviceBytes: FlatService(includeNetworkProbes: true));
        Assert.Equal(projections.CanonicalPolicyPayloadSha256, operatorStylePair.CanonicalPolicyPayloadSha256);
        Assert.NotEqual(rawSnapshot.Projections.Service!.RawFileSha256, operatorStylePair.Service!.RawFileSha256);
        var probesEnabledPair = ProjectionPair(SourceIdentity, serviceBytes: FlatService(includeNetworkProbes: true, enableNetworkProbes: true));
        Assert.NotEqual(projections.CanonicalPolicyPayloadSha256, probesEnabledPair.CanonicalPolicyPayloadSha256);
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2PreflightCodec.Encode(snapshot with { SchemaVersion = 2 }));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2PreflightCodec.Encode(upgradeSnapshot with
        {
            PriorJournalState = InstallerPriorJournalState.VerifiedV1ReadOnly
        }));
    }

    [Fact]
    public void Installer_preflight_classification_and_nullability_combinations_fail_closed()
    {
        var emptyFresh = CreatePendingInstaller([], PolicyGenerationJournalV2RecordPurpose.FreshInstall).PreflightSnapshot!;
        AssertValidPreflight(emptyFresh);
        Assert.Throws<InvalidDataException>(() => EncodePreflight(emptyFresh with { SourceIdentity = SourceIdentity }));
        Assert.Throws<InvalidDataException>(() => EncodePreflight(emptyFresh with
        {
            Projections = ProjectionPair(TargetIdentity)
        }));
        Assert.Throws<InvalidDataException>(() => EncodePreflight(emptyFresh with
        {
            PriorJournalState = InstallerPriorJournalState.VerifiedV1ReadOnly,
            PriorJournalSequence = 1,
            PriorJournalTailSha256 = Hash("v1-tail")
        }));

        var rollbackFrames = new List<byte[]>();
        var pendingFresh = CreatePendingInstaller(rollbackFrames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Append(rollbackFrames, pendingFresh);
        Append(rollbackFrames, CreateRollback(rollbackFrames, pendingFresh, null));
        var reinstalledFresh = CreatePendingInstaller(rollbackFrames, PolicyGenerationJournalV2RecordPurpose.FreshInstall).PreflightSnapshot!;
        AssertValidPreflight(reinstalledFresh);
        Assert.Throws<InvalidDataException>(() => EncodePreflight(reinstalledFresh with { PriorEffectivePolicyGeneration = 1 }));

        var legacy = CreatePendingInstaller([], PolicyGenerationJournalV2RecordPurpose.LegacyMigration).PreflightSnapshot!;
        AssertValidPreflight(legacy);
        Assert.Throws<InvalidDataException>(() => EncodePreflight(legacy with { SourceIdentity = null }));
        Assert.Throws<InvalidDataException>(() => EncodePreflight(legacy with { Projections = InstallerProjectionPairSnapshot.BothAbsent() }));
        Assert.Throws<InvalidDataException>(() => EncodePreflight(legacy with
        {
            PriorJournalState = InstallerPriorJournalState.VerifiedV2,
            PriorJournalSequence = 1,
            PriorJournalTailSha256 = Hash("v2-tail"),
            PriorPolicyGenerationHighWater = 1
        }));

        var upgradeFrames = FreshInstallSuccess();
        var upgrade = CreatePendingInstaller(upgradeFrames, PolicyGenerationJournalV2RecordPurpose.Upgrade).PreflightSnapshot!;
        AssertValidPreflight(upgrade);
        Assert.Throws<InvalidDataException>(() => EncodePreflight(upgrade with { SourceIdentity = null }));
        Assert.Throws<InvalidDataException>(() => EncodePreflight(upgrade with
        {
            PriorJournalState = InstallerPriorJournalState.Absent,
            PriorJournalSequence = null,
            PriorJournalTailSha256 = null,
            PriorEffectivePolicyGeneration = null,
            PriorPolicyGenerationHighWater = 0,
            PriorActiveJournalSequence = null,
            PriorActiveRecordSha256 = null
        }));
        Assert.Throws<InvalidDataException>(() => EncodePreflight(upgrade with { Projections = InstallerProjectionPairSnapshot.BothAbsent() }));
    }

    [Fact]
    public void Legacy_projection_pair_is_parsed_from_exact_bytes_and_requires_matching_typed_identity_and_policy()
    {
        var serviceBytes = FlatService(includeNetworkProbes: false);
        var helperBytes = FlatHelper();

        var pair = InstallerPreflightSnapshot.CaptureProjections(SourceIdentity, serviceBytes, helperBytes);

        Assert.Equal(SourceIdentity, pair.Service!.SourceIdentity);
        Assert.Equal(1, pair.Service.SchemaVersion);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(serviceBytes)), pair.Service.RawFileSha256);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(helperBytes)), pair.Helper!.RawFileSha256);
        Assert.Equal(PolicyGenerationJournalV2RecordPayloadSha256(InitialPayload), pair.CanonicalPolicyPayloadSha256);

        var normalizedWhitespace = InstallerPreflightSnapshot.CaptureProjections(SourceIdentity,
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(serviceBytes).Replace("\"mode\":\"Shadow\"", "\"mode\": \"Shadow\"", StringComparison.Ordinal)),
            helperBytes);
        Assert.Equal(pair.CanonicalPolicyPayloadSha256, normalizedWhitespace.CanonicalPolicyPayloadSha256);
        Assert.NotEqual(pair.Service.RawFileSha256, normalizedWhitespace.Service!.RawFileSha256);

        var allowlist = InstallerPreflightSnapshot.CaptureProjections(SourceIdentity, serviceBytes,
            FlatHelper(servicesJson:"[{\"id\":\"spooler\",\"serviceName\":\"Spooler\",\"enabledOperations\":[\"StartService\"]}]"));
        Assert.NotEqual(pair.CanonicalPolicyPayloadSha256, allowlist.CanonicalPolicyPayloadSha256);

        Assert.Throws<InvalidDataException>(() => InstallerPreflightSnapshot.CaptureProjections(SourceIdentity,
            FlatService(killSwitch: true), FlatHelper(killSwitch: false)));

        var mismatchedIdentity = SourceIdentity with { ServiceBinarySha256 = Hash("other-service") };
        Assert.Throws<InvalidDataException>(() => EncodePreflight(InstallerPreflightSnapshot.Fresh(
            Guid.NewGuid(), PolicyGenerationJournalV2RecordPurpose.LegacyMigration, DateTimeOffset.UnixEpoch,
            mismatchedIdentity, UpgradeTargetIdentity, 1, InstallerPriorJournalState.Absent, null, null,
            null, 0, null, null, pair)));
        Assert.Throws<InvalidDataException>(() => InstallerPreflightSnapshot.CaptureProjections(
            SourceIdentity with { ProductCode = Guid.Empty }, serviceBytes, helperBytes));
        Assert.Throws<InvalidDataException>(() => InstallerPreflightSnapshot.CaptureProjections(SourceIdentity,
            Array.Empty<byte>(), helperBytes));

        Assert.Throws<InvalidDataException>(() => InstallerPreflightSnapshot.CaptureProjections(SourceIdentity,
            FlatService(confirmation: false, readOnly: false), FlatHelper(confirmation: false, readOnly: false)));
        Assert.Throws<InvalidDataException>(() => InstallerPreflightSnapshot.CaptureProjections(SourceIdentity,
            FlatService(confirmation: true, readOnly: true), FlatHelper(confirmation: true, readOnly: true)));
        Assert.Throws<InvalidDataException>(() => InstallerPreflightSnapshot.CaptureProjections(SourceIdentity,
            FlatService(confirmation: false), FlatHelper(confirmation: true)));
    }

    [Theory]
    [InlineData("source_identity")]
    [InlineData("target_identity")]
    [InlineData("preflight_digest")]
    [InlineData("purpose")]
    public void Pending_installer_rejects_snapshot_identity_purpose_and_digest_mismatch(string mismatch)
    {
        var frames = new List<byte[]>();
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        var changed = mismatch switch
        {
            "source_identity" => Rebuild(pending, sourceIdentity: SourceIdentity),
            "target_identity" => Rebuild(pending, targetIdentity: UpgradeTargetIdentity),
            "preflight_digest" => Rebuild(pending, preflight: Hash("bad-digest")),
            "purpose" => Rebuild(pending, purpose: PolicyGenerationJournalV2RecordPurpose.Upgrade),
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };

        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain([Encode(changed)]));
    }

    [Fact]
    public void Fresh_reinstall_after_verified_fresh_rollback_allocates_above_retained_high_water()
    {
        var frames = new List<byte[]>();
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Append(frames, pending);
        Append(frames, CreateRollback(frames, pending, null));
        var prior = PolicyGenerationJournalV2Codec.DecodeChain(frames);

        var reinstall = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);

        Assert.Equal(2UL, reinstall.TargetPolicyGeneration);
        Assert.Equal(InstallerPriorJournalState.VerifiedV2, reinstall.PreflightSnapshot!.PriorJournalState);
        Assert.Equal(1UL, reinstall.PreflightSnapshot.PriorPolicyGenerationHighWater);
        Append(frames, reinstall);
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        Assert.True(chain.RecoveryRequired);
        Assert.Null(chain.EffectivePolicyGeneration);
        Assert.Equal(prior.PolicyGenerationHighWater + 1, chain.PolicyGenerationHighWater);
        Assert.Null(chain.ActivePolicy);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("rollback")]
    public void Installer_terminal_record_must_preserve_pending_identity_pair(string terminalKind)
    {
        var frames = new List<byte[]>();
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Append(frames, pending);

        PolicyGenerationJournalV2Record terminal = terminalKind switch
        {
            "commit" => Rebuild(CreateInstallerActive(frames, pending), targetIdentity: UpgradeTargetIdentity),
            "rollback" => Rebuild(CreateRollback(frames, pending, null), targetIdentity: UpgradeTargetIdentity),
            _ => throw new ArgumentOutOfRangeException(nameof(terminalKind))
        };
        Append(frames, terminal);

        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain(frames));
    }

    [Fact]
    public void Ordinary_chain_keeps_prior_active_through_prepare_and_commits_next_generation()
    {
        var frames = FreshInstallSuccess();
        var oldActive = PolicyGenerationJournalV2Codec.DecodeChain(frames).Records[^1];
        var (prepare, active) = AddOrdinaryPair(frames);
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);

        Assert.Equal(4, chain.Records.Count);
        Assert.Equal(PolicyGenerationJournalV2RecordKind.Active, oldActive.RecordKind);
        Assert.Equal(PolicyGenerationJournalV2RecordKind.Prepare, prepare.RecordKind);
        Assert.Equal(PolicyGenerationJournalV2RecordKind.Active, active.RecordKind);
        Assert.Equal(2UL, chain.EffectivePolicyGeneration);
        Assert.Equal(2UL, chain.PolicyGenerationHighWater);
        Assert.False(chain.RecoveryRequired);
        Assert.Equal(2UL, chain.ActivePolicy!.PolicyGeneration);
    }

    [Theory]
    [InlineData("request")]
    [InlineData("payload")]
    [InlineData("service_projection")]
    [InlineData("helper_projection")]
    [InlineData("generation")]
    [InlineData("reference_kind")]
    [InlineData("reference_sequence")]
    [InlineData("reference_hash")]
    public void Ordinary_active_rejects_pair_mismatch(string mismatch)
    {
        var frames = FreshInstallSuccess();
        var prepare = CreateOrdinaryPrepare(frames);
        Append(frames, prepare);
        var active = CreateOrdinaryActive(frames, prepare, mismatch);
        Append(frames, active);

        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain(frames));
    }

    [Fact]
    public void Active_without_prepare_and_cross_kind_installer_active_are_rejected()
    {
        var orphanActive = CreateOrphanOrdinaryActive();
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain([Encode(orphanActive)]));

        var frames = new List<byte[]>();
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Append(frames, pending);
        var wrongKindActive = CreateInstallerActive(frames, pending, PolicyGenerationJournalV2RecordKind.Prepare);
        Append(frames, wrongKindActive);

        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain(frames));
    }

    [Fact]
    public void Duplicate_prepare_active_and_wrong_order_are_rejected()
    {
        var frames = FreshInstallSuccess();
        var prepare = CreateOrdinaryPrepare(frames);
        Append(frames, prepare);
        var duplicatePrepare = NewRecord(
            PolicyGenerationJournalV2RecordKind.Prepare, PolicyGenerationJournalV2RecordPurpose.PolicyChange,
            NextSequence(frames), LastHash(frames), Guid.NewGuid(), effective: 1, highWater: 3,
            prior: 1, target: 3, payload: ChangedPayload, service: Hash("service-next"), helper: Hash("helper-next"));
        Append(frames, duplicatePrepare);
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain(frames));

        frames = FreshInstallSuccess();
        var pair = AddOrdinaryPair(frames);
        prepare = pair.Prepare;
        var active = pair.Active;
        var duplicateActive = NewRecord(
            PolicyGenerationJournalV2RecordKind.Active, PolicyGenerationJournalV2RecordPurpose.PolicyChangeCommit,
            NextSequence(frames), LastHash(frames), active.CorrelationId, effective: 2, highWater: 2,
            prior: 1, target: 2, refKind: PolicyGenerationJournalV2RecordKind.Prepare,
            refSequence: prepare.JournalSequence, refHash: FrameHash(Encode(prepare)),
            payload: ChangedPayload, service: prepare.ServiceProjectionSha256, helper: prepare.HelperProjectionSha256);
        Append(frames, duplicateActive);
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain(frames));

        var wrongOrder = CreateOrphanOrdinaryActive();
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain([Encode(wrongOrder)]));
    }

    [Fact]
    public void Terminal_prepare_is_recovery_required_and_selects_no_active_policy()
    {
        var frames = FreshInstallSuccess();
        var (prepare, _) = AddOrdinaryPair(frames, appendActive: false);

        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);

        Assert.Equal(prepare.JournalSequence, chain.JournalSequence);
        Assert.True(chain.RecoveryRequired);
        Assert.Equal(1UL, chain.EffectivePolicyGeneration);
        Assert.Equal(2UL, chain.PolicyGenerationHighWater);
        Assert.Null(chain.ActivePolicy);
    }

    [Fact]
    public void Sequence_gaps_and_previous_hash_regressions_fail_closed()
    {
        var frames = FreshInstallSuccess();
        var prepare = CreateOrdinaryPrepare(frames);
        Append(frames, prepare);
        var validActive = CreateOrdinaryActive(frames, prepare);
        var skipped = Rebuild(validActive, sequence: validActive.JournalSequence + 1);
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain([.. frames, Encode(skipped)]));

        var brokenHash = Rebuild(validActive, previousHash: ZeroHash);
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain([.. frames, Encode(brokenHash)]));

        var repeatedSequence = Rebuild(validActive, sequence: validActive.JournalSequence - 1);
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain([.. frames, Encode(repeatedSequence)]));
    }

    [Fact]
    public void Installer_upgrade_commit_preserves_policy_generation_and_projection_pair()
    {
        var frames = FreshInstallSuccess();
        var original = PolicyGenerationJournalV2Codec.DecodeChain(frames).ActivePolicy!;
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.Upgrade);
        Append(frames, pending);
        var active = CreateInstallerActive(frames, pending);
        Append(frames, active);

        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);

        Assert.Equal(1UL, chain.EffectivePolicyGeneration);
        Assert.Equal(1UL, chain.PolicyGenerationHighWater);
        Assert.Equal(original.ServiceProjectionSha256, chain.ActivePolicy!.ServiceProjectionSha256);
        Assert.Equal(original.HelperProjectionSha256, chain.ActivePolicy.HelperProjectionSha256);
        Assert.False(chain.RecoveryRequired);

        var mismatchedFrames = FreshInstallSuccess();
        var mismatchedPending = CreatePendingInstaller(mismatchedFrames, PolicyGenerationJournalV2RecordPurpose.Upgrade);
        Append(mismatchedFrames, Rebuild(mismatchedPending, service: Hash("changed-service-projection")));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain(mismatchedFrames));
    }

    [Fact]
    public void Upgrade_bootstrap_records_preserve_active_policy_and_rollback_restores_source_identity()
    {
        foreach (var rollbackAfterCommit in new[] { false, true })
        {
            var frames = FreshInstallSuccess();
            var sourceChain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
            var sourceActive = sourceChain.ActivePolicy!;
            var serviceBytes = FlatService();
            var helperBytes = FlatHelper();
            var upgrade = PolicyGenerationJournalV2Bootstrap.CreateUpgradeRecords(sourceChain,
                UpgradeTargetIdentity, serviceBytes, helperBytes, DateTimeOffset.UnixEpoch);

            Append(frames, upgrade[0]);
            if (rollbackAfterCommit)
            {
                Append(frames, upgrade[1]);
                var upgraded = PolicyGenerationJournalV2Codec.DecodeChain(frames);
                Assert.False(upgraded.RecoveryRequired);
                Assert.Equal(UpgradeTargetIdentity, upgraded.ActivePolicy!.InstalledIdentity);
                Assert.Equal(sourceActive.PolicyGeneration, upgraded.EffectivePolicyGeneration);
            }
            var pendingChain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
            var rollback = PolicyGenerationJournalV2Bootstrap.CreateUpgradeRollbackRecord(pendingChain,
                upgrade[0].CorrelationId);
            Append(frames, rollback);

            var restored = PolicyGenerationJournalV2Codec.DecodeChain(frames);
            Assert.False(restored.RecoveryRequired);
            Assert.Null(restored.PendingRecord);
            Assert.Equal(sourceActive.InstalledIdentity, restored.ActivePolicy!.InstalledIdentity);
            Assert.Equal(sourceActive.PolicyGeneration, restored.EffectivePolicyGeneration);
            Assert.Equal(sourceActive.ServiceProjectionSha256, restored.ActivePolicy.ServiceProjectionSha256);
            Assert.Equal(sourceActive.HelperProjectionSha256, restored.ActivePolicy.HelperProjectionSha256);
        }
    }

    [Fact]
    public void Upgrade_rollback_is_bound_to_the_current_installer_operation_id()
    {
        var frames = FreshInstallSuccess();
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var operationId = Guid.NewGuid();
        var upgrade = PolicyGenerationJournalV2Bootstrap.CreateUpgradeRecords(chain, UpgradeTargetIdentity,
            FlatService(), FlatHelper(), DateTimeOffset.UnixEpoch, operationId);
        Append(frames, upgrade[0]);
        var pending = PolicyGenerationJournalV2Codec.DecodeChain(frames);

        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Bootstrap.CreateUpgradeRollbackRecord(
            pending, Guid.NewGuid()));
        var exactRollback = PolicyGenerationJournalV2Bootstrap.CreateUpgradeRollbackRecord(pending, operationId);
        Assert.Equal(operationId, exactRollback.CorrelationId);
        Assert.Equal(PolicyGenerationJournalV2RecordPurpose.UpgradeRollback, exactRollback.RecordPurpose);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Upgrade_rollback_before_or_after_installer_active_restores_prior_generation(bool afterActive)
    {
        var frames = FreshInstallSuccess();
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.Upgrade);
        Append(frames, pending);
        PolicyGenerationJournalV2Record? active = null;
        if (afterActive)
        {
            active = CreateInstallerActive(frames, pending);
            Append(frames, active);
        }
        var rollback = CreateRollback(frames, pending, active);
        Append(frames, rollback);

        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);

        Assert.Equal(1UL, chain.EffectivePolicyGeneration);
        Assert.Equal(1UL, chain.PolicyGenerationHighWater);
        Assert.Equal(1UL, chain.ActivePolicy!.PolicyGeneration);
        Assert.False(chain.RecoveryRequired);
    }

    [Fact]
    public void Legacy_migration_success_and_rollback_keep_no_effective_generation_after_rollback()
    {
        var successFrames = new List<byte[]>();
        var pending = CreatePendingInstaller(successFrames, PolicyGenerationJournalV2RecordPurpose.LegacyMigration);
        Append(successFrames, pending);
        Append(successFrames, CreateInstallerActive(successFrames, pending));
        var success = PolicyGenerationJournalV2Codec.DecodeChain(successFrames);
        Assert.Equal(1UL, success.EffectivePolicyGeneration);
        Assert.Equal(1UL, success.PolicyGenerationHighWater);
        Assert.NotNull(success.ActivePolicy);

        var rollbackFrames = new List<byte[]>();
        pending = CreatePendingInstaller(rollbackFrames, PolicyGenerationJournalV2RecordPurpose.LegacyMigration);
        Append(rollbackFrames, pending);
        var active = CreateInstallerActive(rollbackFrames, pending);
        Append(rollbackFrames, active);
        Append(rollbackFrames, CreateRollback(rollbackFrames, pending, active));
        var rolledBack = PolicyGenerationJournalV2Codec.DecodeChain(rollbackFrames);
        Assert.Null(rolledBack.EffectivePolicyGeneration);
        Assert.Equal(1UL, rolledBack.PolicyGenerationHighWater);
        Assert.Null(rolledBack.ActivePolicy);

        var pendingRollbackFrames = new List<byte[]>();
        pending = CreatePendingInstaller(pendingRollbackFrames, PolicyGenerationJournalV2RecordPurpose.LegacyMigration);
        Append(pendingRollbackFrames, pending);
        Append(pendingRollbackFrames, CreateRollback(pendingRollbackFrames, pending, null));
        var pendingRollback = PolicyGenerationJournalV2Codec.DecodeChain(pendingRollbackFrames);
        Assert.Null(pendingRollback.EffectivePolicyGeneration);
        Assert.Equal(1UL, pendingRollback.PolicyGenerationHighWater);
        Assert.Null(pendingRollback.ActivePolicy);
    }

    [Fact]
    public void Fresh_install_success_and_rollback_preserve_generation_high_water()
    {
        var successFrames = new List<byte[]>();
        var pending = CreatePendingInstaller(successFrames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Append(successFrames, pending);
        Append(successFrames, CreateInstallerActive(successFrames, pending));
        var success = PolicyGenerationJournalV2Codec.DecodeChain(successFrames);
        Assert.Equal(1UL, success.EffectivePolicyGeneration);
        Assert.Equal(1UL, success.PolicyGenerationHighWater);
        Assert.NotNull(success.ActivePolicy);

        var rollbackFrames = new List<byte[]>();
        pending = CreatePendingInstaller(rollbackFrames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Append(rollbackFrames, pending);
        var active = CreateInstallerActive(rollbackFrames, pending);
        Append(rollbackFrames, active);
        var activeRollback = CreateRollback(rollbackFrames, pending, active);
        Append(rollbackFrames, activeRollback);
        var afterActive = PolicyGenerationJournalV2Codec.DecodeChain(rollbackFrames);
        Assert.Null(afterActive.EffectivePolicyGeneration);
        Assert.Equal(1UL, afterActive.PolicyGenerationHighWater);
        Assert.Null(afterActive.ActivePolicy);

        var pendingRollbackFrames = new List<byte[]>();
        pending = CreatePendingInstaller(pendingRollbackFrames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Append(pendingRollbackFrames, pending);
        Append(pendingRollbackFrames, CreateRollback(pendingRollbackFrames, pending, null));
        var beforeActive = PolicyGenerationJournalV2Codec.DecodeChain(pendingRollbackFrames);
        Assert.Null(beforeActive.EffectivePolicyGeneration);
        Assert.Equal(1UL, beforeActive.PolicyGenerationHighWater);
        Assert.Null(beforeActive.ActivePolicy);
    }

    [Fact]
    public void Repeated_rollback_is_a_no_op_and_next_allocation_exceeds_retained_high_water()
    {
        var frames = new List<byte[]>();
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Append(frames, pending);
        var rollback = CreateRollback(frames, pending, null);
        Append(frames, rollback);
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var countBeforeRetry = chain.Records.Count;
        var retry = CreateRollback(frames, pending, null);

        Assert.Equal(chain.JournalSequence + 1, retry.JournalSequence);
        Assert.Equal(chain.FinalRecordSha256, retry.PreviousRecordSha256);
        Assert.True(PolicyGenerationJournalV2Validator.IsIdempotentRollback(chain, retry));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, correlationId: Guid.NewGuid())));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, preflight: Hash("other-preflight"))));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, relatedPendingHash: Hash("other-pending"))));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, prior: 2)));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, effective: 1)));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, highWater: 2)));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, purpose: PolicyGenerationJournalV2RecordPurpose.LegacyMigrationRollback)));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, sourceIdentity: SourceIdentity)));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, targetIdentity: UpgradeTargetIdentity)));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, sequence: chain.JournalSequence)));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, previousHash: ZeroHash)));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, payload: ChangedPayload)));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, service: Hash("other-service"))));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, helper: Hash("other-helper"))));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, priorHelper: Hash("other-prior-helper"))));
        Assert.Equal(countBeforeRetry, chain.Records.Count);
        Assert.Null(chain.EffectivePolicyGeneration);
        Assert.Equal(1UL, chain.PolicyGenerationHighWater);
        Assert.Null(chain.ActivePolicy);

        var duplicateRollback = CreateRollback(frames, pending, null);
        Assert.True(PolicyGenerationJournalV2Validator.IsIdempotentRollback(chain, duplicateRollback));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeChain([.. frames, Encode(duplicateRollback)]));

        var nextPending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Assert.Equal(2UL, nextPending.TargetPolicyGeneration);
        Assert.Equal(2UL, nextPending.PolicyGenerationHighWater);
        Append(frames, nextPending);
        var nextAttempt = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        Assert.Equal(2UL, nextAttempt.PolicyGenerationHighWater);
        Assert.Null(nextAttempt.ActivePolicy);
    }

    [Fact]
    public void Upgrade_rollback_retry_matches_active_reference_but_rejects_conflicting_active_reference()
    {
        var frames = FreshInstallSuccess();
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.Upgrade);
        Append(frames, pending);
        var active = CreateInstallerActive(frames, pending);
        Append(frames, active);
        var rollback = CreateRollback(frames, pending, active);
        Append(frames, rollback);
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var retry = CreateRollback(frames, pending, active);

        Assert.True(PolicyGenerationJournalV2Validator.IsIdempotentRollback(chain, retry));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, relatedActiveHash: Hash("other-active"))));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, relatedActiveSequence: active.JournalSequence + 1)));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, relatedPendingSequence: pending.JournalSequence + 1)));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(retry, priorService: Hash("other-prior-service"))));
        Assert.Equal(1UL, chain.EffectivePolicyGeneration);
        Assert.Equal(1UL, chain.ActivePolicy!.PolicyGeneration);
        Assert.Equal(5, chain.Records.Count);
    }

    [Fact]
    public void Pending_installer_is_recovery_required_and_selects_no_active_policy()
    {
        var frames = new List<byte[]>();
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Append(frames, pending);

        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);

        Assert.True(chain.RecoveryRequired);
        Assert.Null(chain.EffectivePolicyGeneration);
        Assert.Equal(1UL, chain.PolicyGenerationHighWater);
        Assert.Null(chain.ActivePolicy);
    }

    [Fact]
    public void V1_is_read_only_and_mixed_v1_v2_chains_are_rejected()
    {
        var v1Frame = PolicyGenerationJournalCodec.Encode(new PolicyGenerationJournalRecord(
            1, 1, ZeroHash, PolicyGenerationRecordType.Active, Guid.NewGuid(), InitialPayload));
        var readOnly = PolicyGenerationJournalV2Codec.DecodeVersionedChain([v1Frame]);

        Assert.Equal(1, readOnly.FormatVersion);
        Assert.True(readOnly.LegacyV1ReadOnly);
        Assert.NotNull(readOnly.LegacyV1Chain);
        Assert.Null(readOnly.Version2Chain);

        var v2Frame = Encode(CreatePendingInstaller([], PolicyGenerationJournalV2RecordPurpose.FreshInstall));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeVersionedChain([v1Frame, v2Frame]));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeVersionedChain([v2Frame, v1Frame]));
    }

    private static List<byte[]> FreshInstallSuccess()
    {
        var frames = new List<byte[]>();
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Append(frames, pending);
        Append(frames, CreateInstallerActive(frames, pending));
        return frames;
    }

    private static InstallerProjectionPairSnapshot ProjectionPair(
        InstallerBinaryIdentity identity,
        byte[]? serviceBytes = null,
        byte[]? helperBytes = null) => InstallerPreflightSnapshot.CaptureProjections(
        identity, serviceBytes ?? FlatService(), helperBytes ?? FlatHelper());

    private static byte[] CanonicalPolicy(
        InstallerBinaryIdentity identity,
        byte[] serviceBytes,
        byte[] helperBytes) =>
        ProjectionPair(identity, serviceBytes, helperBytes).CanonicalPolicyPayload.ToArray();

    private static byte[] FlatService(
        bool confirmation = false,
        bool? readOnly = null,
        bool killSwitch = false,
        int collectionInterval = 60,
        int heartbeatInterval = 60,
        int requestTimeout = 10,
        bool enablePushover = false,
        bool enableHeartbeat = false,
        bool includeNetworkProbes = true,
        bool enableNetworkProbes = false)
    {
        var mode = confirmation ? "Confirmation" : "Shadow";
        var readOnlyValue = readOnly ?? !confirmation;
        var probes = includeNetworkProbes ? $",\"enableNetworkProbes\":{enableNetworkProbes.ToString().ToLowerInvariant()}" : string.Empty;
        return Encoding.UTF8.GetBytes(
            $"{{\"mode\":\"{mode}\",\"readOnly\":{readOnlyValue.ToString().ToLowerInvariant()}," +
            $"\"killSwitch\":{killSwitch.ToString().ToLowerInvariant()},\"collectionIntervalSeconds\":{collectionInterval}," +
            $"\"heartbeatIntervalSeconds\":{heartbeatInterval},\"requestTimeoutSeconds\":{requestTimeout}," +
            $"\"enablePushover\":{enablePushover.ToString().ToLowerInvariant()},\"enableHeartbeat\":{enableHeartbeat.ToString().ToLowerInvariant()}{probes}}}");
    }

    private static byte[] FlatHelper(
        bool confirmation = false,
        bool? readOnly = null,
        bool killSwitch = false,
        int executionTimeout = 15,
        string? servicesJson = null,
        string? processesJson = null,
        string? approverSidsJson = null)
    {
        var readOnlyValue = readOnly ?? !confirmation;
        var shadow = !confirmation;
        return Encoding.UTF8.GetBytes(
            $"{{\"readOnly\":{readOnlyValue.ToString().ToLowerInvariant()},\"shadow\":{shadow.ToString().ToLowerInvariant()}," +
            $"\"killSwitch\":{killSwitch.ToString().ToLowerInvariant()},\"executionTimeoutSeconds\":{executionTimeout}," +
            $"\"services\":{servicesJson ?? "[]"},\"processes\":{processesJson ?? "[]"}," +
            $"\"approverSids\":{approverSidsJson ?? "[]"}}}");
    }

    private static string PolicyGenerationJournalV2RecordPayloadSha256(byte[] payload) =>
        Convert.ToHexString(SHA256.HashData(payload));

    private static (PolicyGenerationJournalV2Record Prepare, PolicyGenerationJournalV2Record Active) AddOrdinaryPair(
        List<byte[]> frames,
        bool appendActive = true)
    {
        var prepare = CreateOrdinaryPrepare(frames);
        Append(frames, prepare);
        var active = CreateOrdinaryActive(frames, prepare);
        if (appendActive)
            Append(frames, active);
        return (prepare, active);
    }

    private static PolicyGenerationJournalV2Record CreateOrdinaryPrepare(List<byte[]> frames)
    {
        var state = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var prior = state.EffectivePolicyGeneration ?? throw new InvalidOperationException("Expected an active generation.");
        var target = state.PolicyGenerationHighWater + 1;
        return NewRecord(
            PolicyGenerationJournalV2RecordKind.Prepare, PolicyGenerationJournalV2RecordPurpose.PolicyChange,
            NextSequence(frames), LastHash(frames), Guid.NewGuid(), effective: prior, highWater: target,
            prior: prior, target: target, payload: ChangedPayload, service: Hash("service-confirmation"),
            helper: Hash("helper-confirmation"));
    }

    private static PolicyGenerationJournalV2Record CreateOrdinaryActive(
        List<byte[]> frames,
        PolicyGenerationJournalV2Record prepare,
        string? mismatch = null)
    {
        var sequence = NextSequence(frames);
        var previousHash = LastHash(frames);
        var correlation = mismatch == "request" ? Guid.NewGuid() : prepare.CorrelationId;
        var payload = mismatch == "payload" ? Encoding.UTF8.GetBytes("{\"mode\":\"other\"}") : prepare.CanonicalPolicyPayload.ToArray();
        var service = mismatch == "service_projection" ? Hash("wrong-service") : prepare.ServiceProjectionSha256;
        var helper = mismatch == "helper_projection" ? Hash("wrong-helper") : prepare.HelperProjectionSha256;
        var target = mismatch == "generation" ? prepare.TargetPolicyGeneration + 1 : prepare.TargetPolicyGeneration;
        var highWater = mismatch == "generation" ? target!.Value : prepare.PolicyGenerationHighWater;
        var kind = mismatch == "reference_kind" ? PolicyGenerationJournalV2RecordKind.PendingInstaller : PolicyGenerationJournalV2RecordKind.Prepare;
        var referenceSequence = mismatch == "reference_sequence" ? prepare.JournalSequence + 1 : prepare.JournalSequence;
        var referenceHash = mismatch == "reference_hash" ? Hash("wrong-reference") : FrameHash(Encode(prepare));
        return NewRecord(
            PolicyGenerationJournalV2RecordKind.Active, PolicyGenerationJournalV2RecordPurpose.PolicyChangeCommit,
            sequence, previousHash, correlation, effective: target, highWater: highWater,
            prior: prepare.PriorPolicyGeneration, target: target, refKind: kind, refSequence: referenceSequence,
            refHash: referenceHash, payload: payload, service: service, helper: helper);
    }

    private static PolicyGenerationJournalV2Record CreateOrphanOrdinaryActive() => NewRecord(
        PolicyGenerationJournalV2RecordKind.Active, PolicyGenerationJournalV2RecordPurpose.PolicyChangeCommit,
        1, ZeroHash, Guid.NewGuid(), effective: 1, highWater: 1, prior: null, target: 1,
        refKind: PolicyGenerationJournalV2RecordKind.Prepare, refSequence: 1, refHash: Hash("missing-prepare"),
        payload: InitialPayload, service: Hash("service"), helper: Hash("helper"));

    private static PolicyGenerationJournalV2Record CreatePendingInstaller(
        List<byte[]> frames,
        PolicyGenerationJournalV2RecordPurpose purpose)
    {
        var state = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var correlationId = Guid.NewGuid();
        var isUpgrade = purpose == PolicyGenerationJournalV2RecordPurpose.Upgrade;
        var isLegacy = purpose == PolicyGenerationJournalV2RecordPurpose.LegacyMigration;
        ulong? target = isUpgrade ? null : state.PolicyGenerationHighWater + 1;
        var prior = isUpgrade ? state.EffectivePolicyGeneration : null;
        var effective = state.EffectivePolicyGeneration;
        var payload = isUpgrade ? state.ActivePolicy!.CanonicalPolicyPayload.ToArray() :
            isLegacy ? ProjectionPair(SourceIdentity).CanonicalPolicyPayload.ToArray() : InitialPayload;
        var payloadHash = PolicyGenerationJournalV2RecordPayloadSha256(payload);
        var sourceIdentity = purpose == PolicyGenerationJournalV2RecordPurpose.FreshInstall
            ? null
            : isUpgrade ? state.ActivePolicy!.InstalledIdentity ?? SourceIdentity : SourceIdentity;
        var targetIdentity = purpose == PolicyGenerationJournalV2RecordPurpose.FreshInstall ? TargetIdentity : UpgradeTargetIdentity;
        var targetProjections = ProjectionPair(targetIdentity);
        var service = isUpgrade ? state.ActivePolicy!.ServiceProjectionSha256 : targetProjections.Service!.RawFileSha256;
        var helper = isUpgrade ? state.ActivePolicy!.HelperProjectionSha256 : targetProjections.Helper!.RawFileSha256;
        InstallerProjectionPairSnapshot projections = purpose switch
        {
            PolicyGenerationJournalV2RecordPurpose.FreshInstall => InstallerProjectionPairSnapshot.BothAbsent(),
            PolicyGenerationJournalV2RecordPurpose.Upgrade => ProjectionPair(sourceIdentity!),
            _ => ProjectionPair(SourceIdentity)
        };
        var snapshot = InstallerPreflightSnapshot.Fresh(
            correlationId, purpose, DateTimeOffset.UnixEpoch, sourceIdentity, targetIdentity, target,
            state.JournalSequence == 0 ? InstallerPriorJournalState.Absent : InstallerPriorJournalState.VerifiedV2,
            state.JournalSequence == 0 ? null : state.JournalSequence, state.FinalRecordSha256,
            state.EffectivePolicyGeneration, state.PolicyGenerationHighWater,
            state.ActivePolicy?.JournalSequence, state.ActivePolicy?.RecordSha256, projections);
        var preflight = PolicyGenerationJournalV2PreflightCodec.ComputeSha256(snapshot);
        return NewRecord(
            PolicyGenerationJournalV2RecordKind.PendingInstaller, purpose,
            NextSequence(frames), LastHash(frames), correlationId, effective: effective,
            highWater: target ?? state.PolicyGenerationHighWater, prior: prior, target: target,
            payload: payload, service: service, helper: helper,
            priorService: isUpgrade ? state.ActivePolicy!.ServiceProjectionSha256 : isLegacy ? projections.Service!.RawFileSha256 : null,
            priorHelper: isUpgrade ? state.ActivePolicy!.HelperProjectionSha256 : isLegacy ? projections.Helper!.RawFileSha256 : null,
            preflight: preflight, sourceIdentity: sourceIdentity, targetIdentity: targetIdentity, preflightSnapshot: snapshot);
    }

    private static PolicyGenerationJournalV2Record CreateInstallerActive(
        List<byte[]> frames,
        PolicyGenerationJournalV2Record pending,
        PolicyGenerationJournalV2RecordKind referenceKind = PolicyGenerationJournalV2RecordKind.PendingInstaller)
    {
        var effective = pending.RecordPurpose == PolicyGenerationJournalV2RecordPurpose.Upgrade
            ? pending.PriorPolicyGeneration
            : pending.TargetPolicyGeneration;
        return NewRecord(
            PolicyGenerationJournalV2RecordKind.Active, PolicyGenerationJournalV2RecordPurpose.InstallerCommit,
            NextSequence(frames), LastHash(frames), pending.CorrelationId, effective: effective,
            highWater: pending.PolicyGenerationHighWater, prior: pending.PriorPolicyGeneration,
            target: pending.TargetPolicyGeneration, refKind: referenceKind,
            refSequence: pending.JournalSequence, refHash: FrameHash(Encode(pending)),
            payload: pending.CanonicalPolicyPayload.ToArray(), service: pending.ServiceProjectionSha256,
            helper: pending.HelperProjectionSha256, priorService: pending.PriorServiceProjectionSha256,
            priorHelper: pending.PriorHelperProjectionSha256, preflight: pending.PreflightSha256,
            sourceIdentity: pending.SourceIdentity, targetIdentity: pending.TargetIdentity);
    }

    private static PolicyGenerationJournalV2Record CreateRollback(
        List<byte[]> frames,
        PolicyGenerationJournalV2Record pending,
        PolicyGenerationJournalV2Record? active)
    {
        var purpose = pending.RecordPurpose switch
        {
            PolicyGenerationJournalV2RecordPurpose.Upgrade => PolicyGenerationJournalV2RecordPurpose.UpgradeRollback,
            PolicyGenerationJournalV2RecordPurpose.LegacyMigration => PolicyGenerationJournalV2RecordPurpose.LegacyMigrationRollback,
            PolicyGenerationJournalV2RecordPurpose.FreshInstall => PolicyGenerationJournalV2RecordPurpose.FreshInstallRollback,
            _ => throw new ArgumentOutOfRangeException(nameof(pending))
        };
        var effective = pending.RecordPurpose == PolicyGenerationJournalV2RecordPurpose.Upgrade
            ? pending.PriorPolicyGeneration
            : null;
        return NewRecord(
            PolicyGenerationJournalV2RecordKind.InstallerRollback, purpose,
            NextSequence(frames), LastHash(frames), pending.CorrelationId, effective: effective,
            highWater: pending.PolicyGenerationHighWater, prior: pending.PriorPolicyGeneration,
            target: pending.TargetPolicyGeneration,
            relatedPendingSequence: pending.JournalSequence, relatedPendingHash: FrameHash(Encode(pending)),
            relatedActiveSequence: active?.JournalSequence, relatedActiveHash: active is null ? null : FrameHash(Encode(active)),
            payload: pending.CanonicalPolicyPayload.ToArray(), service: pending.ServiceProjectionSha256,
            helper: pending.HelperProjectionSha256, priorService: pending.PriorServiceProjectionSha256,
            priorHelper: pending.PriorHelperProjectionSha256, preflight: pending.PreflightSha256,
            sourceIdentity: pending.SourceIdentity, targetIdentity: pending.TargetIdentity);
    }

    private static PolicyGenerationJournalV2Record NewRecord(
        PolicyGenerationJournalV2RecordKind kind,
        PolicyGenerationJournalV2RecordPurpose purpose,
        ulong sequence,
        string previousHash,
        Guid correlationId,
        ulong? effective,
        ulong highWater,
        ulong? prior,
        ulong? target,
        PolicyGenerationJournalV2RecordKind? refKind = null,
        ulong? refSequence = null,
        string? refHash = null,
        ulong? relatedPendingSequence = null,
        string? relatedPendingHash = null,
        ulong? relatedActiveSequence = null,
        string? relatedActiveHash = null,
        byte[]? payload = null,
        string? service = null,
        string? helper = null,
        string? priorService = null,
        string? priorHelper = null,
        string? preflight = null,
        InstallerBinaryIdentity? sourceIdentity = null,
        InstallerBinaryIdentity? targetIdentity = null,
        InstallerPreflightSnapshot? preflightSnapshot = null) =>
        new(kind, purpose, sequence, previousHash, correlationId, effective, highWater, prior, target,
            refKind, refSequence, refHash, relatedPendingSequence, relatedPendingHash,
            relatedActiveSequence, relatedActiveHash, payload ?? InitialPayload, sourceIdentity, targetIdentity, preflightSnapshot,
            service ?? Hash("service"), helper ?? Hash("helper"), priorService, priorHelper, preflight);

    private static PolicyGenerationJournalV2Record Rebuild(
        PolicyGenerationJournalV2Record record,
        ulong? sequence = null,
        string? previousHash = null,
        Guid? correlationId = null,
        ulong? prior = null,
        ulong? effective = null,
        ulong? highWater = null,
        ulong? target = null,
        ulong? relatedPendingSequence = null,
        string? relatedPendingHash = null,
        ulong? relatedActiveSequence = null,
        string? relatedActiveHash = null,
        string? preflight = null,
        string? priorService = null,
        string? priorHelper = null,
        InstallerBinaryIdentity? sourceIdentity = null,
        InstallerBinaryIdentity? targetIdentity = null,
        InstallerPreflightSnapshot? preflightSnapshot = null,
        PolicyGenerationJournalV2RecordPurpose? purpose = null,
        byte[]? payload = null,
        string? service = null,
        string? helper = null) =>
        NewRecord(record.RecordKind, purpose ?? record.RecordPurpose, sequence ?? record.JournalSequence,
            previousHash ?? record.PreviousRecordSha256, correlationId ?? record.CorrelationId, effective ?? record.EffectivePolicyGeneration,
            highWater ?? record.PolicyGenerationHighWater, prior ?? record.PriorPolicyGeneration, target ?? record.TargetPolicyGeneration,
            record.ReferencedRecordKind, record.ReferencedJournalSequence, record.ReferencedRecordSha256,
            relatedPendingSequence ?? record.RelatedPendingJournalSequence, relatedPendingHash ?? record.RelatedPendingRecordSha256,
            relatedActiveSequence ?? record.RelatedActiveJournalSequence, relatedActiveHash ?? record.RelatedActiveRecordSha256,
            payload ?? record.CanonicalPolicyPayload.ToArray(), service ?? record.ServiceProjectionSha256, helper ?? record.HelperProjectionSha256,
            priorService ?? record.PriorServiceProjectionSha256, priorHelper ?? record.PriorHelperProjectionSha256,
            preflight ?? record.PreflightSha256, sourceIdentity ?? record.SourceIdentity,
            targetIdentity ?? record.TargetIdentity, preflightSnapshot ?? record.PreflightSnapshot);

    private static void Append(List<byte[]> frames, PolicyGenerationJournalV2Record record) => frames.Add(Encode(record));

    private static byte[] Encode(PolicyGenerationJournalV2Record record) => PolicyGenerationJournalV2Codec.Encode(record);

    private static ulong NextSequence(IReadOnlyList<byte[]> frames) => (ulong)frames.Count + 1;

    private static string LastHash(IReadOnlyList<byte[]> frames) => frames.Count == 0 ? ZeroHash : FrameHash(frames[^1]);

    private static string FrameHash(byte[] frame) => Convert.ToHexString(SHA256.HashData(frame));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static void AssertValidPreflight(InstallerPreflightSnapshot snapshot) =>
        Assert.False(string.IsNullOrWhiteSpace(PolicyGenerationJournalV2PreflightCodec.ComputeSha256(snapshot)));

    private static byte[] EncodePreflight(InstallerPreflightSnapshot snapshot) =>
        PolicyGenerationJournalV2PreflightCodec.Encode(snapshot);

    private static Func<PolicyGenerationTransactionLockResult> CreateTestTransactionLock()
    {
        var semaphore = new SemaphoreSlim(1, 1);
        return () =>
        {
            semaphore.Wait();
            return new(PolicyGenerationTransactionLockStatus.Acquired, "test_lock_acquired",
                new TestTransactionLease(semaphore));
        };
    }

    private sealed class TestTransactionLease(SemaphoreSlim semaphore) : IPolicyGenerationTransactionLease
    {
        private int disposed;
        public bool WasAbandoned => false;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                semaphore.Release();
        }
    }
}
