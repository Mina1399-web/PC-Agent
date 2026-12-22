using System.Security.Cryptography;

namespace HostAgent.Infrastructure.Administration;

internal static class PolicyGenerationJournalV2Bootstrap
{
    private static readonly string ZeroHash = new('0', 64);

    internal static IReadOnlyList<PolicyGenerationJournalV2Record> CreateFreshInstallRecords(
        InstallerBinaryIdentity identity, byte[] serviceBytes, byte[] helperBytes, DateTimeOffset nowUtc,
        Guid operationId = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(serviceBytes);
        ArgumentNullException.ThrowIfNull(helperBytes);
        if (!PolicyGenerationJournalV2PreflightCodec.ValidIdentity(identity))
            throw new InvalidDataException("policy_generation_install_identity_invalid");

        var pair = InstallerProjectionPairParser.Capture(serviceBytes, helperBytes, identity);
        var correlationId = operationId == Guid.Empty ? Guid.NewGuid() : operationId;
        var preflight = InstallerPreflightSnapshot.Fresh(correlationId,
            PolicyGenerationJournalV2RecordPurpose.FreshInstall, nowUtc, sourceIdentity: null,
            targetIdentity: identity, targetPolicyGeneration: 1, InstallerPriorJournalState.Absent,
            priorJournalSequence: null, priorJournalTailSha256: null, priorEffectivePolicyGeneration: null,
            priorPolicyGenerationHighWater: 0, priorActiveJournalSequence: null, priorActiveRecordSha256: null,
            InstallerProjectionPairSnapshot.BothAbsent());
        var preflightHash = PolicyGenerationJournalV2PreflightCodec.ComputeSha256(preflight);
        var pending = new PolicyGenerationJournalV2Record(
            PolicyGenerationJournalV2RecordKind.PendingInstaller, PolicyGenerationJournalV2RecordPurpose.FreshInstall,
            journalSequence: 1, previousRecordSha256: ZeroHash, correlationId,
            effectivePolicyGeneration: null, policyGenerationHighWater: 1, priorPolicyGeneration: null,
            targetPolicyGeneration: 1, referencedRecordKind: null, referencedJournalSequence: null,
            referencedRecordSha256: null, relatedPendingJournalSequence: null, relatedPendingRecordSha256: null,
            relatedActiveJournalSequence: null, relatedActiveRecordSha256: null,
            pair.CanonicalPolicyPayload.AsMemory(), sourceIdentity: null, targetIdentity: identity,
            preflightSnapshot: preflight, pair.Service!.RawFileSha256, pair.Helper!.RawFileSha256,
            priorServiceProjectionSha256: null, priorHelperProjectionSha256: null, preflightHash);
        var pendingHash = Convert.ToHexString(SHA256.HashData(PolicyGenerationJournalV2Codec.Encode(pending)));
        var active = new PolicyGenerationJournalV2Record(
            PolicyGenerationJournalV2RecordKind.Active, PolicyGenerationJournalV2RecordPurpose.InstallerCommit,
            journalSequence: 2, previousRecordSha256: pendingHash, correlationId,
            effectivePolicyGeneration: 1, policyGenerationHighWater: 1, priorPolicyGeneration: null,
            targetPolicyGeneration: 1, referencedRecordKind: PolicyGenerationJournalV2RecordKind.PendingInstaller,
            referencedJournalSequence: 1, referencedRecordSha256: pendingHash,
            relatedPendingJournalSequence: null, relatedPendingRecordSha256: null,
            relatedActiveJournalSequence: null, relatedActiveRecordSha256: null,
            pair.CanonicalPolicyPayload.AsMemory(), sourceIdentity: null, targetIdentity: identity,
            preflightSnapshot: null, pair.Service.RawFileSha256, pair.Helper.RawFileSha256,
            priorServiceProjectionSha256: null, priorHelperProjectionSha256: null, preflightHash);
        return [pending, active];
    }

    internal static IReadOnlyList<PolicyGenerationJournalV2Record> CreateUpgradeRecords(
        PolicyGenerationJournalV2Chain chain, InstallerBinaryIdentity targetIdentity,
        byte[] serviceBytes, byte[] helperBytes, DateTimeOffset nowUtc, Guid operationId = default)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(targetIdentity);
        ArgumentNullException.ThrowIfNull(serviceBytes);
        ArgumentNullException.ThrowIfNull(helperBytes);
        if (operationId == Guid.Empty) operationId = Guid.NewGuid();
        if (chain.RecoveryRequired || chain.PendingRecord is not null || chain.ActivePolicy is not { InstalledIdentity: { } sourceIdentity } active ||
            chain.EffectivePolicyGeneration != active.PolicyGeneration || chain.FinalRecordSha256 is null ||
            chain.JournalSequence is 0 or > ulong.MaxValue - 2 || !PolicyGenerationJournalV2PreflightCodec.ValidIdentity(targetIdentity))
            throw new InvalidDataException("policy_generation_upgrade_source_invalid");

        var pair = InstallerProjectionPairParser.Capture(serviceBytes, helperBytes, sourceIdentity);
        if (pair.Service?.RawFileSha256 != active.ServiceProjectionSha256 ||
            pair.Helper?.RawFileSha256 != active.HelperProjectionSha256 ||
            !pair.CanonicalPolicyPayload.AsSpan().SequenceEqual(active.CanonicalPolicyPayload.AsSpan()))
            throw new InvalidDataException("policy_generation_upgrade_projection_mismatch");

        var correlationId = operationId == Guid.Empty ? Guid.NewGuid() : operationId;
        var preflight = InstallerPreflightSnapshot.Fresh(correlationId,
            PolicyGenerationJournalV2RecordPurpose.Upgrade, nowUtc, sourceIdentity, targetIdentity, null,
            InstallerPriorJournalState.VerifiedV2, chain.JournalSequence, chain.FinalRecordSha256,
            chain.EffectivePolicyGeneration, chain.PolicyGenerationHighWater, active.JournalSequence,
            active.RecordSha256, pair);
        var preflightHash = PolicyGenerationJournalV2PreflightCodec.ComputeSha256(preflight);
        var pending = new PolicyGenerationJournalV2Record(
            PolicyGenerationJournalV2RecordKind.PendingInstaller, PolicyGenerationJournalV2RecordPurpose.Upgrade,
            chain.JournalSequence + 1, chain.FinalRecordSha256, correlationId,
            chain.EffectivePolicyGeneration, chain.PolicyGenerationHighWater, chain.EffectivePolicyGeneration,
            targetPolicyGeneration: null, referencedRecordKind: null, referencedJournalSequence: null,
            referencedRecordSha256: null, relatedPendingJournalSequence: null, relatedPendingRecordSha256: null,
            relatedActiveJournalSequence: null, relatedActiveRecordSha256: null,
            active.CanonicalPolicyPayload.AsMemory(), sourceIdentity, targetIdentity, preflight,
            active.ServiceProjectionSha256, active.HelperProjectionSha256,
            active.ServiceProjectionSha256, active.HelperProjectionSha256, preflightHash);
        var pendingHash = Convert.ToHexString(SHA256.HashData(PolicyGenerationJournalV2Codec.Encode(pending)));
        var activeRecord = new PolicyGenerationJournalV2Record(
            PolicyGenerationJournalV2RecordKind.Active, PolicyGenerationJournalV2RecordPurpose.InstallerCommit,
            chain.JournalSequence + 2, pendingHash, correlationId, chain.EffectivePolicyGeneration,
            chain.PolicyGenerationHighWater, chain.EffectivePolicyGeneration, targetPolicyGeneration: null,
            referencedRecordKind: PolicyGenerationJournalV2RecordKind.PendingInstaller,
            referencedJournalSequence: pending.JournalSequence, referencedRecordSha256: pendingHash,
            relatedPendingJournalSequence: null, relatedPendingRecordSha256: null,
            relatedActiveJournalSequence: null, relatedActiveRecordSha256: null,
            pending.CanonicalPolicyPayload.AsMemory(), sourceIdentity, targetIdentity, preflightSnapshot: null,
            pending.ServiceProjectionSha256, pending.HelperProjectionSha256,
            pending.PriorServiceProjectionSha256, pending.PriorHelperProjectionSha256, preflightHash);
        return [pending, activeRecord];
    }

    internal static PolicyGenerationJournalV2Record CreateUpgradeRollbackRecord(
        PolicyGenerationJournalV2Chain chain, Guid operationId)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (chain.FinalRecordSha256 is null || chain.JournalSequence == 0)
            throw new InvalidDataException("policy_generation_upgrade_rollback_source_invalid");
        if (operationId == Guid.Empty) throw new InvalidDataException("policy_generation_upgrade_rollback_operation_invalid");
        var pending = chain.PendingRecord is { RecordKind: PolicyGenerationJournalV2RecordKind.PendingInstaller,
            RecordPurpose: PolicyGenerationJournalV2RecordPurpose.Upgrade } pendingRecord && pendingRecord.CorrelationId == operationId
            ? pendingRecord
            : chain.Records.LastOrDefault(record => record.RecordKind == PolicyGenerationJournalV2RecordKind.PendingInstaller &&
                record.RecordPurpose == PolicyGenerationJournalV2RecordPurpose.Upgrade && record.CorrelationId == operationId);
        if (pending is null || chain.PendingRecord is not null &&
                (pending.RecordPurpose != PolicyGenerationJournalV2RecordPurpose.Upgrade || pending.TargetIdentity is null) ||
            chain.PendingRecord is null && (chain.RecoveryRequired || chain.ActivePolicy?.InstalledIdentity != pending.TargetIdentity))
            throw new InvalidDataException("policy_generation_upgrade_rollback_not_current");

        PolicyGenerationJournalV2Record? activeCommit = null;
        if (chain.PendingRecord is null)
            activeCommit = chain.Records.LastOrDefault(record => record.RecordKind == PolicyGenerationJournalV2RecordKind.Active &&
                record.RecordPurpose == PolicyGenerationJournalV2RecordPurpose.InstallerCommit &&
                record.ReferencedJournalSequence == pending.JournalSequence);
        var pendingHash = Convert.ToHexString(SHA256.HashData(PolicyGenerationJournalV2Codec.Encode(pending)));
        var activeHash = activeCommit is null ? null : Convert.ToHexString(SHA256.HashData(PolicyGenerationJournalV2Codec.Encode(activeCommit)));
        return new PolicyGenerationJournalV2Record(
            PolicyGenerationJournalV2RecordKind.InstallerRollback, PolicyGenerationJournalV2RecordPurpose.UpgradeRollback,
            chain.JournalSequence + 1, chain.FinalRecordSha256, pending.CorrelationId,
            pending.PriorPolicyGeneration, pending.PolicyGenerationHighWater, pending.PriorPolicyGeneration,
            pending.TargetPolicyGeneration, referencedRecordKind: null, referencedJournalSequence: null,
            referencedRecordSha256: null, relatedPendingJournalSequence: pending.JournalSequence,
            relatedPendingRecordSha256: pendingHash, relatedActiveJournalSequence: activeCommit?.JournalSequence,
            relatedActiveRecordSha256: activeHash, pending.CanonicalPolicyPayload.AsMemory(),
            pending.SourceIdentity, pending.TargetIdentity, preflightSnapshot: null,
            pending.ServiceProjectionSha256, pending.HelperProjectionSha256,
            pending.PriorServiceProjectionSha256, pending.PriorHelperProjectionSha256, pending.PreflightSha256);
    }
}
