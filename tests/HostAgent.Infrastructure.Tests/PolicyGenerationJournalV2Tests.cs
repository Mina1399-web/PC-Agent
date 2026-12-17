using System.Security.Cryptography;
using System.Text;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class PolicyGenerationJournalV2Tests
{
    private static readonly string ZeroHash = new('0', 64);
    private static readonly byte[] InitialPayload = Encoding.UTF8.GetBytes("{\"mode\":\"Shadow\"}");
    private static readonly byte[] ChangedPayload = Encoding.UTF8.GetBytes("{\"mode\":\"Confirmation\"}");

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

        Assert.True(PolicyGenerationJournalV2Validator.IsIdempotentRollback(chain, rollback));
        Assert.False(PolicyGenerationJournalV2Validator.IsIdempotentRollback(
            chain, Rebuild(rollback, correlationId: Guid.NewGuid())));
        Assert.Equal(countBeforeRetry, chain.Records.Count);

        var duplicateRollback = CreateRollback(frames, pending, null);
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
        var payload = isUpgrade ? state.ActivePolicy!.CanonicalPolicyPayload.ToArray() : InitialPayload;
        var service = isUpgrade ? state.ActivePolicy!.ServiceProjectionSha256 : Hash("service-new");
        var helper = isUpgrade ? state.ActivePolicy!.HelperProjectionSha256 : Hash("helper-new");
        return NewRecord(
            PolicyGenerationJournalV2RecordKind.PendingInstaller, purpose,
            NextSequence(frames), LastHash(frames), correlationId, effective: effective,
            highWater: target ?? state.PolicyGenerationHighWater, prior: prior, target: target,
            payload: payload, service: service, helper: helper,
            priorService: isUpgrade ? state.ActivePolicy!.ServiceProjectionSha256 : isLegacy ? Hash("legacy-service") : null,
            priorHelper: isUpgrade ? state.ActivePolicy!.HelperProjectionSha256 : isLegacy ? Hash("legacy-helper") : null,
            preflight: Hash("preflight-" + correlationId.ToString("N")));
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
            priorHelper: pending.PriorHelperProjectionSha256, preflight: pending.PreflightSha256);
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
            priorHelper: pending.PriorHelperProjectionSha256, preflight: pending.PreflightSha256);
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
        string? preflight = null) =>
        new(kind, purpose, sequence, previousHash, correlationId, effective, highWater, prior, target,
            refKind, refSequence, refHash, relatedPendingSequence, relatedPendingHash,
            relatedActiveSequence, relatedActiveHash, payload ?? InitialPayload,
            service ?? Hash("service"), helper ?? Hash("helper"), priorService, priorHelper, preflight);

    private static PolicyGenerationJournalV2Record Rebuild(
        PolicyGenerationJournalV2Record record,
        ulong? sequence = null,
        string? previousHash = null,
        Guid? correlationId = null) =>
        NewRecord(record.RecordKind, record.RecordPurpose, sequence ?? record.JournalSequence,
            previousHash ?? record.PreviousRecordSha256, correlationId ?? record.CorrelationId, record.EffectivePolicyGeneration,
            record.PolicyGenerationHighWater, record.PriorPolicyGeneration, record.TargetPolicyGeneration,
            record.ReferencedRecordKind, record.ReferencedJournalSequence, record.ReferencedRecordSha256,
            record.RelatedPendingJournalSequence, record.RelatedPendingRecordSha256,
            record.RelatedActiveJournalSequence, record.RelatedActiveRecordSha256,
            record.CanonicalPolicyPayload.ToArray(), record.ServiceProjectionSha256, record.HelperProjectionSha256,
            record.PriorServiceProjectionSha256, record.PriorHelperProjectionSha256, record.PreflightSha256);

    private static void Append(List<byte[]> frames, PolicyGenerationJournalV2Record record) => frames.Add(Encode(record));

    private static byte[] Encode(PolicyGenerationJournalV2Record record) => PolicyGenerationJournalV2Codec.Encode(record);

    private static ulong NextSequence(IReadOnlyList<byte[]> frames) => (ulong)frames.Count + 1;

    private static string LastHash(IReadOnlyList<byte[]> frames) => frames.Count == 0 ? ZeroHash : FrameHash(frames[^1]);

    private static string FrameHash(byte[] frame) => Convert.ToHexString(SHA256.HashData(frame));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
