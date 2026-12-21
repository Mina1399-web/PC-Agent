using System.Security;
using System.Security.Principal;
using System.Security.Cryptography;
using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Administration;

internal enum PolicyGenerationApplyStatus
{
    Applied,
    NoChange,
    Rejected,
    JournalInitializationRequired,
    RecoveryRequired,
    Busy
}

internal sealed record PolicyGenerationApplyResult(
    PolicyGenerationApplyStatus Status,
    string Reason,
    ulong? EffectiveGeneration = null);

/// <summary>Applies one journal-backed pair transition. A durable Prepare is the recovery marker for any later failure.</summary>
internal sealed class PolicyGenerationApplyCoordinator(
    PolicyGenerationJournalV2FileStore journal,
    Func<InstallerProjectionKind, byte[]> readProjection,
    Action<InstallerProjectionKind, byte[]> writeProjection,
    Func<PolicyGenerationTransactionLockResult> acquireTransactionLock)
{
    private static readonly object ProcessGate = new();
    private static readonly string ZeroHash = new('0', 64);

    internal PolicyGenerationApplyResult Apply(
        OperatingMode target,
        bool enablePushover,
        bool enableHeartbeat,
        string approverSid)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(readProjection);
        ArgumentNullException.ThrowIfNull(writeProjection);
        ArgumentNullException.ThrowIfNull(acquireTransactionLock);
        ArgumentException.ThrowIfNullOrWhiteSpace(approverSid);
        _ = new SecurityIdentifier(approverSid);

        PolicyGenerationTransactionLockResult lockResult;
        try
        {
            lockResult = acquireTransactionLock();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            SecurityException or ArgumentException or InvalidOperationException)
        {
            return Reject("transaction_lock_unavailable");
        }
        if (lockResult.Status == PolicyGenerationTransactionLockStatus.Busy)
            return new(PolicyGenerationApplyStatus.Busy, "transaction_lock_busy");
        if (lockResult.Status != PolicyGenerationTransactionLockStatus.Acquired || lockResult.Lease is null)
            return Reject("transaction_lock_unavailable");

        using var transactionLease = lockResult.Lease;

        lock (ProcessGate)
        {
            var prepared = false;
            try
            {
                var stored = journal.Read();
                if (stored.LegacyV1ReadOnly || stored.Version2Chain is not { } chain)
                    return Reject("journal_chain_unavailable");
                if (chain.Records.Count == 0)
                    return new(PolicyGenerationApplyStatus.JournalInitializationRequired, "journal_initialization_required");
                if (chain.PendingRecord is not null || chain.RecoveryRequired)
                    return Recovery("journal_pending");
                if (chain.ActivePolicy?.InstalledIdentity is not { } installedIdentity)
                    return Reject("active_identity_unavailable");

                var serviceBytes = readProjection(InstallerProjectionKind.Service);
                var helperBytes = readProjection(InstallerProjectionKind.Helper);
                var service = ServiceConfiguration.Parse(serviceBytes);
                var helper = HelperConfiguration.Parse(helperBytes);
                var currentPair = InstallerProjectionPairParser.Capture(serviceBytes, helperBytes, installedIdentity);
                if (currentPair.Service?.RawFileSha256 != chain.ActivePolicy.ServiceProjectionSha256 ||
                    currentPair.Helper?.RawFileSha256 != chain.ActivePolicy.HelperProjectionSha256 ||
                    !currentPair.CanonicalPolicyPayload.AsSpan().SequenceEqual(chain.ActivePolicy.CanonicalPolicyPayload.AsSpan()))
                    return Reject("projection_pair_mismatch");

                var plan = PolicyGenerationTransitionPlanner.PlanConfiguration(
                    chain, service, helper, target, enablePushover, enableHeartbeat, approverSid);
                if (plan.Status == PolicyGenerationTransitionPlanStatus.Rejected)
                    return Reject(plan.Reason ?? "transition_rejected");
                if (plan.Status == PolicyGenerationTransitionPlanStatus.NoChange)
                    return new(PolicyGenerationApplyStatus.NoChange, "already_at_target", chain.EffectivePolicyGeneration);

                if (chain.JournalSequence > ulong.MaxValue - 2 || plan.Service is null || plan.Helper is null ||
                    plan.TargetGeneration is not { } generation)
                    return Reject("transition_generation_unavailable");

                if (!PolicyGenerationProjectionCodec.TryEncode(plan, helperBytes, out var output) || output is null)
                    return Reject("projection_encode_rejected");

                var proposedPair = InstallerProjectionPairParser.Capture(
                    output.ServiceBytes.ToArray(), output.HelperBytes.ToArray(), installedIdentity);
                if (proposedPair.Service is null || proposedPair.Helper is null)
                    return Reject("projection_pair_invalid");

                var correlationId = Guid.NewGuid();
                var previousHash = chain.FinalRecordSha256 ?? ZeroHash;
                var priorGeneration = chain.EffectivePolicyGeneration;
                var prepare = new PolicyGenerationJournalV2Record(
                    PolicyGenerationJournalV2RecordKind.Prepare, PolicyGenerationJournalV2RecordPurpose.PolicyChange,
                    chain.JournalSequence + 1, previousHash, correlationId, priorGeneration, generation,
                    priorGeneration, generation, null, null, null, null, null, null, null,
                    proposedPair.CanonicalPolicyPayload.ToArray(), null, null, null,
                    proposedPair.Service.RawFileSha256, proposedPair.Helper.RawFileSha256, null, null, null);
                var prepareResult = journal.Append(prepare);
                if (prepareResult.Status != PolicyGenerationJournalV2AppendStatus.Committed ||
                    prepareResult.Readback?.Version2Chain is not { RecoveryRequired: true, PendingRecord: not null })
                    return Recovery("prepare_append_indeterminate");
                prepared = true;

                foreach (var kind in output.WriteOrder)
                {
                    var expected = kind == InstallerProjectionKind.Service ? output.ServiceBytes : output.HelperBytes;
                    writeProjection(kind, expected.ToArray());
                    if (!readProjection(kind).AsSpan().SequenceEqual(expected.AsSpan()))
                        return Recovery("projection_write_readback_mismatch");
                }

                var finalService = readProjection(InstallerProjectionKind.Service);
                var finalHelper = readProjection(InstallerProjectionKind.Helper);
                var finalPair = InstallerProjectionPairParser.Capture(finalService, finalHelper, installedIdentity);
                if (!finalPair.CanonicalPolicyPayload.AsSpan().SequenceEqual(proposedPair.CanonicalPolicyPayload.AsSpan()) ||
                    finalPair.Service?.RawFileSha256 != proposedPair.Service.RawFileSha256 ||
                    finalPair.Helper?.RawFileSha256 != proposedPair.Helper.RawFileSha256)
                    return Recovery("final_projection_pair_mismatch");

                var prepareFrameHash = Convert.ToHexString(SHA256.HashData(PolicyGenerationJournalV2Codec.Encode(prepare)));
                var active = new PolicyGenerationJournalV2Record(
                    PolicyGenerationJournalV2RecordKind.Active, PolicyGenerationJournalV2RecordPurpose.PolicyChangeCommit,
                    chain.JournalSequence + 2, prepareFrameHash, correlationId, generation, generation,
                    priorGeneration, generation, PolicyGenerationJournalV2RecordKind.Prepare, chain.JournalSequence + 1,
                    prepareFrameHash, null, null, null, null, proposedPair.CanonicalPolicyPayload.ToArray(), null, null, null,
                    proposedPair.Service.RawFileSha256, proposedPair.Helper.RawFileSha256, null, null, null);
                var activeResult = journal.Append(active);
                if (activeResult.Status != PolicyGenerationJournalV2AppendStatus.Committed ||
                    activeResult.Readback?.Version2Chain is not { RecoveryRequired: false, PendingRecord: null, ActivePolicy: { } activePolicy } ||
                    activePolicy.PolicyGeneration != generation ||
                    !activePolicy.CanonicalPolicyPayload.AsSpan().SequenceEqual(proposedPair.CanonicalPolicyPayload.AsSpan()))
                    return Recovery("active_append_readback_indeterminate");

                return new(PolicyGenerationApplyStatus.Applied, "transition_committed", generation);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                SecurityException or ArgumentException or InvalidOperationException or NullReferenceException)
            {
                return prepared ? Recovery("transition_interrupted") : Reject("transition_unavailable");
            }
        }
    }

    private static PolicyGenerationApplyResult Reject(string reason) =>
        new(PolicyGenerationApplyStatus.Rejected, reason);

    private static PolicyGenerationApplyResult Recovery(string reason) =>
        new(PolicyGenerationApplyStatus.RecoveryRequired, reason);
}
