using System.Collections.Immutable;
using HostAgent.Infrastructure.Security;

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
    PolicyChange = 0,
    PolicyChangeCommit = 1,
    Upgrade = 2,
    LegacyMigration = 3,
    FreshInstall = 4,
    InstallerCommit = 5,
    UpgradeRollback = 6,
    LegacyMigrationRollback = 7,
    FreshInstallRollback = 8
}

public enum InstallerPriorJournalState : byte
{
    Absent = 0,
    VerifiedV1ReadOnly = 1,
    VerifiedV2 = 2
}

public enum InstallerProjectionPairState : byte
{
    BothAbsent = 0,
    BothPresentValidated = 1
}

public enum InstallerProjectionKind : byte
{
    Service = 0,
    Helper = 1
}

/// <summary>Identity of one exact MSI product and its paired Service/Helper binaries.</summary>
public sealed record InstallerBinaryIdentity(Guid ProductCode, string ServiceBinarySha256, string HelperBinarySha256);

public sealed record InstallerServicePolicyProjection(
    OperatingMode Mode,
    bool ReadOnly,
    bool KillSwitch,
    int CollectionIntervalSeconds,
    int HeartbeatIntervalSeconds,
    int RequestTimeoutSeconds,
    bool EnablePushover,
    bool EnableHeartbeat,
    bool EnableNetworkProbes);

public sealed record InstallerHelperServiceRegistration(
    string Id,
    string ServiceName,
    ImmutableArray<string> EnabledOperations);

public sealed record InstallerHelperProcessRegistration(
    string Id,
    string ExecutablePath,
    string Sha256,
    bool Enabled);

public sealed record InstallerHelperPolicyProjection(
    bool ReadOnly,
    bool Shadow,
    bool KillSwitch,
    int ExecutionTimeoutSeconds,
    ImmutableArray<InstallerHelperServiceRegistration> Services,
    ImmutableArray<InstallerHelperProcessRegistration> Processes,
    ImmutableArray<string> ApproverSids);

/// <summary>Typed facts parsed from the exact flat service.json or helper.json bytes.</summary>
public sealed record InstallerParsedProjection
{
    internal InstallerParsedProjection(
        byte schemaVersion,
        InstallerProjectionKind kind,
        InstallerBinaryIdentity sourceIdentity,
        InstallerServicePolicyProjection? service,
        InstallerHelperPolicyProjection? helper,
        string rawFileSha256)
    {
        SchemaVersion = schemaVersion;
        Kind = kind;
        SourceIdentity = sourceIdentity;
        Service = service;
        Helper = helper;
        RawFileSha256 = rawFileSha256;
    }

    public byte SchemaVersion { get; }
    public InstallerProjectionKind Kind { get; }
    public InstallerBinaryIdentity SourceIdentity { get; }
    public InstallerServicePolicyProjection? Service { get; }
    public InstallerHelperPolicyProjection? Helper { get; }
    public string RawFileSha256 { get; }
}

/// <summary>Closed projection result: both files were absent, or both exact files parsed and agreed.</summary>
public sealed record InstallerProjectionPairSnapshot
{
    private InstallerProjectionPairSnapshot(
        InstallerProjectionPairState state,
        InstallerParsedProjection? service,
        InstallerParsedProjection? helper,
        ImmutableArray<byte> canonicalPolicyPayload)
    {
        State = state;
        Service = service;
        Helper = helper;
        CanonicalPolicyPayload = canonicalPolicyPayload;
    }

    public InstallerProjectionPairState State { get; }
    public InstallerParsedProjection? Service { get; }
    public InstallerParsedProjection? Helper { get; }
    public ImmutableArray<byte> CanonicalPolicyPayload { get; }
    public string? CanonicalPolicyPayloadSha256 => CanonicalPolicyPayload.IsDefaultOrEmpty
        ? null
        : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(CanonicalPolicyPayload.AsSpan()));

    public static InstallerProjectionPairSnapshot BothAbsent() =>
        new(InstallerProjectionPairState.BothAbsent, null, null, ImmutableArray<byte>.Empty);

    internal static InstallerProjectionPairSnapshot BothPresentValidated(
        InstallerParsedProjection service,
        InstallerParsedProjection helper,
        ReadOnlyMemory<byte> canonicalPolicyPayload) =>
        new(InstallerProjectionPairState.BothPresentValidated, service, helper, canonicalPolicyPayload.ToArray().ToImmutableArray());

    internal static InstallerProjectionPairSnapshot Decode(
        InstallerProjectionPairState state,
        InstallerParsedProjection? service,
        InstallerParsedProjection? helper) => state switch
        {
            InstallerProjectionPairState.BothAbsent when service is null && helper is null => BothAbsent(),
            InstallerProjectionPairState.BothPresentValidated when service is not null && helper is not null =>
                InstallerProjectionPairParser.ValidateAndCreate(service, helper),
            _ => throw new InvalidDataException("policy_generation_projection_pair_invalid")
        };
}

/// <summary>
/// Immutable installer preflight evidence. Present projections can be created only by parsing the same captured
/// Service/Helper byte arrays through the bounded configuration parsers; raw file hashes bind the exact captures.
/// The snapshot digest proves journaled evidence integrity, not current filesystem identity.
/// </summary>
public sealed record InstallerPreflightSnapshot(
    byte SchemaVersion,
    Guid CorrelationId,
    PolicyGenerationJournalV2RecordPurpose Purpose,
    DateTimeOffset CapturedAtUtc,
    InstallerBinaryIdentity? SourceIdentity,
    InstallerBinaryIdentity TargetIdentity,
    ulong? TargetPolicyGeneration,
    InstallerPriorJournalState PriorJournalState,
    ulong? PriorJournalSequence,
    string? PriorJournalTailSha256,
    ulong? PriorEffectivePolicyGeneration,
    ulong PriorPolicyGenerationHighWater,
    ulong? PriorActiveJournalSequence,
    string? PriorActiveRecordSha256,
    InstallerProjectionPairSnapshot Projections)
{
    public const byte CurrentSchemaVersion = 1;

    public static InstallerPreflightSnapshot Fresh(
        Guid correlationId,
        PolicyGenerationJournalV2RecordPurpose purpose,
        DateTimeOffset capturedAtUtc,
        InstallerBinaryIdentity? sourceIdentity,
        InstallerBinaryIdentity targetIdentity,
        ulong? targetPolicyGeneration,
        InstallerPriorJournalState priorJournalState,
        ulong? priorJournalSequence,
        string? priorJournalTailSha256,
        ulong? priorEffectivePolicyGeneration,
        ulong priorPolicyGenerationHighWater,
        ulong? priorActiveJournalSequence,
        string? priorActiveRecordSha256,
        InstallerProjectionPairSnapshot projections) =>
        new(CurrentSchemaVersion, correlationId, purpose, capturedAtUtc.ToUniversalTime(), sourceIdentity,
            targetIdentity, targetPolicyGeneration, priorJournalState, priorJournalSequence,
            priorJournalTailSha256, priorEffectivePolicyGeneration, priorPolicyGenerationHighWater,
            priorActiveJournalSequence, priorActiveRecordSha256, projections);

    internal static InstallerProjectionPairSnapshot CaptureProjections(
        InstallerBinaryIdentity sourceIdentity,
        ReadOnlyMemory<byte> serviceBytes,
        ReadOnlyMemory<byte> helperBytes) =>
        InstallerProjectionPairParser.Capture(serviceBytes, helperBytes, sourceIdentity);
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
        InstallerBinaryIdentity? sourceIdentity,
        InstallerBinaryIdentity? targetIdentity,
        InstallerPreflightSnapshot? preflightSnapshot,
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
        SourceIdentity = sourceIdentity;
        TargetIdentity = targetIdentity;
        PreflightSnapshot = preflightSnapshot;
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
    public InstallerBinaryIdentity? SourceIdentity { get; }
    public InstallerBinaryIdentity? TargetIdentity { get; }
    public InstallerPreflightSnapshot? PreflightSnapshot { get; }
    public string ServiceProjectionSha256 { get; }
    public string HelperProjectionSha256 { get; }
    public string? PriorServiceProjectionSha256 { get; }
    public string? PriorHelperProjectionSha256 { get; }
    public string? PreflightSha256 { get; }
}

public sealed class PolicyGenerationJournalV2ActivePolicy
{
    internal PolicyGenerationJournalV2ActivePolicy(
        PolicyGenerationJournalV2Record source,
        string recordSha256,
        InstallerBinaryIdentity? installedIdentity = null)
    {
        PolicyGeneration = source.EffectivePolicyGeneration ?? throw new InvalidDataException("policy_generation_record_invalid");
        JournalSequence = source.JournalSequence;
        RecordSha256 = recordSha256;
        InstalledIdentity = installedIdentity ?? source.TargetIdentity;
        CanonicalPolicyPayload = source.CanonicalPolicyPayload;
        CanonicalPolicyPayloadSha256 = source.CanonicalPolicyPayloadSha256;
        ServiceProjectionSha256 = source.ServiceProjectionSha256;
        HelperProjectionSha256 = source.HelperProjectionSha256;
    }

    public ulong PolicyGeneration { get; }
    public ulong JournalSequence { get; }
    public string RecordSha256 { get; }
    public InstallerBinaryIdentity? InstalledIdentity { get; }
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
