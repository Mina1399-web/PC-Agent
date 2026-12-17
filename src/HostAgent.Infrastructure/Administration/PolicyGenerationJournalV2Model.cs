using System.Collections.Immutable;

namespace HostAgent.Infrastructure.Administration;

public enum PolicyGenerationJournalV2RecordKind
{
    Prepare,
    Active,
    PendingInstaller,
    InstallerRollback
}

public enum PolicyGenerationJournalV2RecordPurpose
{
    PolicyChange,
    PolicyChangeCommit,
    Upgrade,
    LegacyMigration,
    FreshInstall,
    InstallerCommit,
    UpgradeRollback,
    LegacyMigrationRollback,
    FreshInstallRollback
}

/// <summary>A bounded immutable v2 journal event. This type has no persistence behavior.</summary>
public sealed class PolicyGenerationJournalV2Record
{
    public const int CurrentFormatVersion = 2;

    public PolicyGenerationJournalV2Record(
        PolicyGenerationJournalV2RecordKind recordKind,
        PolicyGenerationJournalV2RecordPurpose recordPurpose,
        ulong journalSequence,
        string previousRecordSha256,
        Guid correlationId,
        ulong? effectivePolicyGeneration,
        ulong policyGenerationHighWater,
        ulong? priorPolicyGeneration,
        ulong? targetPolicyGeneration,
        PolicyGenerationJournalV2RecordKind? referencedRecordKind,
        ulong? referencedJournalSequence,
        string? referencedRecordSha256,
        ulong? relatedPendingJournalSequence,
        string? relatedPendingRecordSha256,
        ulong? relatedActiveJournalSequence,
        string? relatedActiveRecordSha256,
        ReadOnlyMemory<byte> canonicalPolicyPayload,
        string serviceProjectionSha256,
        string helperProjectionSha256,
        string? priorServiceProjectionSha256,
        string? priorHelperProjectionSha256,
        string? preflightSha256)
    {
        if (canonicalPolicyPayload.IsEmpty || canonicalPolicyPayload.Length > PolicyGenerationJournalCodec.MaximumPayloadBytes)
            throw new InvalidDataException("policy_generation_record_invalid");

        RecordKind = recordKind;
        RecordPurpose = recordPurpose;
        JournalSequence = journalSequence;
        PreviousRecordSha256 = previousRecordSha256;
        CorrelationId = correlationId;
        EffectivePolicyGeneration = effectivePolicyGeneration;
        PolicyGenerationHighWater = policyGenerationHighWater;
        PriorPolicyGeneration = priorPolicyGeneration;
        TargetPolicyGeneration = targetPolicyGeneration;
        ReferencedRecordKind = referencedRecordKind;
        ReferencedJournalSequence = referencedJournalSequence;
        ReferencedRecordSha256 = referencedRecordSha256;
        RelatedPendingJournalSequence = relatedPendingJournalSequence;
        RelatedPendingRecordSha256 = relatedPendingRecordSha256;
        RelatedActiveJournalSequence = relatedActiveJournalSequence;
        RelatedActiveRecordSha256 = relatedActiveRecordSha256;
        CanonicalPolicyPayload = canonicalPolicyPayload.ToArray().ToImmutableArray();
        CanonicalPolicyPayloadSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(CanonicalPolicyPayload.AsSpan()));
        ServiceProjectionSha256 = serviceProjectionSha256;
        HelperProjectionSha256 = helperProjectionSha256;
        PriorServiceProjectionSha256 = priorServiceProjectionSha256;
        PriorHelperProjectionSha256 = priorHelperProjectionSha256;
        PreflightSha256 = preflightSha256;
    }

    public int FormatVersion => CurrentFormatVersion;
    public PolicyGenerationJournalV2RecordKind RecordKind { get; }
    public PolicyGenerationJournalV2RecordPurpose RecordPurpose { get; }
    public ulong JournalSequence { get; }
    public string PreviousRecordSha256 { get; }
    public Guid CorrelationId { get; }
    public ulong? EffectivePolicyGeneration { get; }
    public ulong PolicyGenerationHighWater { get; }
    public ulong? PriorPolicyGeneration { get; }
    public ulong? TargetPolicyGeneration { get; }
    public PolicyGenerationJournalV2RecordKind? ReferencedRecordKind { get; }
    public ulong? ReferencedJournalSequence { get; }
    public string? ReferencedRecordSha256 { get; }
    public ulong? RelatedPendingJournalSequence { get; }
    public string? RelatedPendingRecordSha256 { get; }
    public ulong? RelatedActiveJournalSequence { get; }
    public string? RelatedActiveRecordSha256 { get; }
    public ImmutableArray<byte> CanonicalPolicyPayload { get; }
    public string CanonicalPolicyPayloadSha256 { get; }
    public string ServiceProjectionSha256 { get; }
    public string HelperProjectionSha256 { get; }
    public string? PriorServiceProjectionSha256 { get; }
    public string? PriorHelperProjectionSha256 { get; }
    public string? PreflightSha256 { get; }
}

public sealed class PolicyGenerationJournalV2ActivePolicy
{
    internal PolicyGenerationJournalV2ActivePolicy(PolicyGenerationJournalV2Record source)
    {
        PolicyGeneration = source.EffectivePolicyGeneration ?? throw new InvalidDataException("policy_generation_record_invalid");
        CanonicalPolicyPayload = source.CanonicalPolicyPayload;
        CanonicalPolicyPayloadSha256 = source.CanonicalPolicyPayloadSha256;
        ServiceProjectionSha256 = source.ServiceProjectionSha256;
        HelperProjectionSha256 = source.HelperProjectionSha256;
    }

    public ulong PolicyGeneration { get; }
    public ImmutableArray<byte> CanonicalPolicyPayload { get; }
    public string CanonicalPolicyPayloadSha256 { get; }
    public string ServiceProjectionSha256 { get; }
    public string HelperProjectionSha256 { get; }
}

/// <summary>Validated in-memory state. Pending or recovery-required chains expose no active policy.</summary>
public sealed record PolicyGenerationJournalV2Chain(
    IReadOnlyList<PolicyGenerationJournalV2Record> Records,
    string? FinalRecordSha256,
    ulong JournalSequence,
    ulong? EffectivePolicyGeneration,
    ulong PolicyGenerationHighWater,
    bool RecoveryRequired,
    PolicyGenerationJournalV2Record? PendingRecord,
    PolicyGenerationJournalV2ActivePolicy? ActivePolicy);

/// <summary>Read-only format dispatch; v1 is never promoted into an active policy or v2 record.</summary>
public sealed record PolicyGenerationJournalReadResult(
    int FormatVersion,
    bool LegacyV1ReadOnly,
    PolicyGenerationJournalChain? LegacyV1Chain,
    PolicyGenerationJournalV2Chain? Version2Chain);
