using System.Collections.Immutable;
using System.Security.Cryptography;

namespace HostAgent.Infrastructure.Administration;

// A content-only validation seam. The future production caller must separately prove
// protected file and directory ACLs, stable handle identity and quiescence. It must
// never use this result to authorize a write, policy transition or runtime acceptance.
internal sealed record PolicyDiagnosticCapturedContent(
    ImmutableArray<byte> Service, ImmutableArray<byte> Helper,
    ImmutableArray<byte> Identity, ImmutableArray<byte> Journal);

internal enum PolicyDiagnosticContentStatus
{
    ValidFreshContent, InvalidSize, CaptureChanged, IdentityMismatch,
    JournalInvalid, ProjectionMismatch, ValidActiveContent
}

internal sealed record PolicyDiagnosticContentResult(
    PolicyDiagnosticContentStatus Status,
    int? Format = null, int? RecordCount = null, ulong? Generation = null,
    string? ServiceSha256 = null, string? HelperSha256 = null,
    string? IdentitySha256 = null, string? JournalSha256 = null);

internal static class PolicyDiagnosticContentValidator
{
    private const int MaximumFileBytes = 16_384;
    private static bool Bounded(ImmutableArray<byte> value, int max = MaximumFileBytes) =>
        !value.IsDefaultOrEmpty && value.Length <= max;
    private static bool Bounded(PolicyDiagnosticCapturedContent capture) =>
        Bounded(capture.Service) && Bounded(capture.Helper) &&
        Bounded(capture.Identity, 2048) && Bounded(capture.Journal);

    internal static PolicyDiagnosticContentResult ValidateFresh(
        PolicyDiagnosticCapturedContent first, PolicyDiagnosticCapturedContent second,
        InstallerBinaryIdentity expectedInstalledIdentity) =>
        Validate(first, second, expectedInstalledIdentity, expectedActiveGeneration: null);

    // Deliberately limited to the fresh-install chain followed by ordinary committed
    // policy changes, not upgrades, migration, rollback or a pending/recovery chain.
    internal static PolicyDiagnosticContentResult ValidateActive(
        PolicyDiagnosticCapturedContent first, PolicyDiagnosticCapturedContent second,
        InstallerBinaryIdentity expectedInstalledIdentity, ulong expectedActiveGeneration)
    {
        if (expectedActiveGeneration < 2)
            return new(PolicyDiagnosticContentStatus.JournalInvalid);
        return Validate(first, second, expectedInstalledIdentity, expectedActiveGeneration);
    }

    private static PolicyDiagnosticContentResult Validate(
        PolicyDiagnosticCapturedContent first, PolicyDiagnosticCapturedContent second,
        InstallerBinaryIdentity expectedInstalledIdentity, ulong? expectedActiveGeneration)
    {
        if (!Bounded(first) || !Bounded(second))
            return new(PolicyDiagnosticContentStatus.InvalidSize);
        if (!first.Service.AsSpan().SequenceEqual(second.Service.AsSpan()) ||
            !first.Helper.AsSpan().SequenceEqual(second.Helper.AsSpan()) ||
            !first.Identity.AsSpan().SequenceEqual(second.Identity.AsSpan()) ||
            !first.Journal.AsSpan().SequenceEqual(second.Journal.AsSpan()))
            return new(PolicyDiagnosticContentStatus.CaptureChanged);

        var stored = InstalledPolicyIdentityFile.ParseCaptured(first.Identity.ToArray());
        if (stored is null || stored != expectedInstalledIdentity)
            return new(PolicyDiagnosticContentStatus.IdentityMismatch);

        PolicyGenerationJournalReadResult read;
        try { read = PolicyGenerationJournalV2FileStore.DecodeVersioned(first.Journal.ToArray()); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or
            InvalidOperationException or OverflowException or System.Text.Json.JsonException)
        { return new(PolicyDiagnosticContentStatus.JournalInvalid); }

        if (read.LegacyV1ReadOnly || read.Version2Chain is not
            { RecoveryRequired: false, PendingRecord: null, ActivePolicy: { } active } chain ||
            chain.Records.Count < 2 ||
            chain.Records[0] is not { RecordKind: PolicyGenerationJournalV2RecordKind.PendingInstaller,
                RecordPurpose: PolicyGenerationJournalV2RecordPurpose.FreshInstall } pending ||
            chain.Records[1] is not { RecordKind: PolicyGenerationJournalV2RecordKind.Active,
                RecordPurpose: PolicyGenerationJournalV2RecordPurpose.InstallerCommit } committed ||
            pending.CorrelationId != committed.CorrelationId || active.InstalledIdentity != stored)
            return new(PolicyDiagnosticContentStatus.JournalInvalid);

        if (expectedActiveGeneration is null)
        {
            if (chain.Records.Count != 2 || active.PolicyGeneration != 1 ||
                chain.EffectivePolicyGeneration != 1)
                return new(PolicyDiagnosticContentStatus.JournalInvalid);
        }
        else
        {
            if (chain.Records.Count < 4 || chain.Records.Count % 2 != 0 ||
                active.PolicyGeneration != expectedActiveGeneration ||
                chain.EffectivePolicyGeneration != expectedActiveGeneration ||
                chain.PolicyGenerationHighWater != expectedActiveGeneration ||
                active.JournalSequence != chain.JournalSequence ||
                active.RecordSha256 != chain.FinalRecordSha256)
                return new(PolicyDiagnosticContentStatus.JournalInvalid);
            for (var index = 2; index < chain.Records.Count; index += 2)
            {
                if (chain.Records[index] is not
                    { RecordKind: PolicyGenerationJournalV2RecordKind.Prepare,
                      RecordPurpose: PolicyGenerationJournalV2RecordPurpose.PolicyChange } ||
                    chain.Records[index + 1] is not
                    { RecordKind: PolicyGenerationJournalV2RecordKind.Active,
                      RecordPurpose: PolicyGenerationJournalV2RecordPurpose.PolicyChangeCommit })
                    return new(PolicyDiagnosticContentStatus.JournalInvalid);
            }
        }

        InstallerProjectionPairSnapshot pair;
        try { pair = InstallerProjectionPairParser.Capture(first.Service.ToArray(), first.Helper.ToArray(), stored); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or
            InvalidOperationException or System.Text.Json.JsonException)
        { return new(PolicyDiagnosticContentStatus.ProjectionMismatch); }

        if (pair.Service?.RawFileSha256 != active.ServiceProjectionSha256 ||
            pair.Helper?.RawFileSha256 != active.HelperProjectionSha256 ||
            !pair.CanonicalPolicyPayload.AsSpan().SequenceEqual(active.CanonicalPolicyPayload.AsSpan()))
            return new(PolicyDiagnosticContentStatus.ProjectionMismatch);

        return new(expectedActiveGeneration is null ? PolicyDiagnosticContentStatus.ValidFreshContent
            : PolicyDiagnosticContentStatus.ValidActiveContent, read.FormatVersion,
            chain.Records.Count, chain.EffectivePolicyGeneration,
            pair.Service!.RawFileSha256, pair.Helper!.RawFileSha256,
            Convert.ToHexString(SHA256.HashData(first.Identity.AsSpan())),
            Convert.ToHexString(SHA256.HashData(first.Journal.AsSpan())));
    }
}
