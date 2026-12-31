using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using HostAgent.Infrastructure.Security;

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
    JournalInvalid, ProjectionMismatch, ValidActiveContent, ValidUpgradedContent
}

internal sealed record PolicyDiagnosticContentResult(
    PolicyDiagnosticContentStatus Status,
    int? Format = null, int? RecordCount = null, ulong? Generation = null,
    string? ServiceSha256 = null, string? HelperSha256 = null,
    string? IdentitySha256 = null, string? JournalSha256 = null,
    PolicyDiagnosticProjectionEvidence? ProjectionEvidence = null);

/// <summary>Redacted comparison evidence from an already validated projection pair.
/// Mode-derived flags are reported separately; the fingerprint permits only mode
/// and notification transitions and never exposes policy contents.</summary>
public sealed record PolicyDiagnosticProjectionEvidence(
    int SchemaVersion, string Mode, bool ServiceReadOnly, bool HelperReadOnly, bool HelperShadow,
    bool ServiceKillSwitch, bool HelperKillSwitch, bool NetworkProbesEnabled,
    bool PushoverEnabled, bool HeartbeatEnabled, int ServiceAllowlistCount,
    int ProcessAllowlistCount, int ApproverCount, string InvariantSha256);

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

    // Only the first successful major upgrade from an exact generation-1 fresh
    // install is accepted. No ordinary policy change or rollback is accepted here.
    internal static PolicyDiagnosticContentResult ValidateUpgraded(
        PolicyDiagnosticCapturedContent first, PolicyDiagnosticCapturedContent second,
        InstallerBinaryIdentity expectedInstalledIdentity, InstallerBinaryIdentity expectedPriorIdentity)
    {
        if (!PolicyGenerationJournalV2PreflightCodec.ValidIdentity(expectedPriorIdentity) ||
            !PolicyGenerationJournalV2PreflightCodec.ValidIdentity(expectedInstalledIdentity) ||
            expectedPriorIdentity.ProductCode == expectedInstalledIdentity.ProductCode)
            return new(PolicyDiagnosticContentStatus.IdentityMismatch);
        return Validate(first, second, expectedInstalledIdentity, expectedActiveGeneration: null, expectedPriorIdentity: expectedPriorIdentity);
    }

    private static PolicyDiagnosticContentResult Validate(
        PolicyDiagnosticCapturedContent first, PolicyDiagnosticCapturedContent second,
        InstallerBinaryIdentity expectedInstalledIdentity, ulong? expectedActiveGeneration,
        InstallerBinaryIdentity? expectedPriorIdentity = null)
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

        if (expectedPriorIdentity is not null)
        {
            // DecodeVersioned already verifies hashes, sequence, preflight/reference
            // bindings and legal transitions. This additionally pins the exact history.
            if (chain.Records.Count != 4 || active.PolicyGeneration != 1 ||
                chain.EffectivePolicyGeneration != 1 || chain.PolicyGenerationHighWater != 1 ||
                active.JournalSequence != chain.JournalSequence || active.RecordSha256 != chain.FinalRecordSha256 ||
                pending.TargetIdentity != expectedPriorIdentity || committed.TargetIdentity != expectedPriorIdentity ||
                chain.Records[2] is not { RecordKind: PolicyGenerationJournalV2RecordKind.PendingInstaller,
                    RecordPurpose: PolicyGenerationJournalV2RecordPurpose.Upgrade } upgrade ||
                chain.Records[3] is not { RecordKind: PolicyGenerationJournalV2RecordKind.Active,
                    RecordPurpose: PolicyGenerationJournalV2RecordPurpose.InstallerCommit } upgraded ||
                upgrade.SourceIdentity != expectedPriorIdentity || upgraded.SourceIdentity != expectedPriorIdentity ||
                upgrade.TargetIdentity != stored || upgraded.TargetIdentity != stored ||
                upgrade.CorrelationId != upgraded.CorrelationId ||
                !SamePolicy(committed, upgrade) || !SamePolicy(committed, upgraded))
                return new(PolicyDiagnosticContentStatus.JournalInvalid);
        }
        else if (expectedActiveGeneration is null)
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

        return new(expectedPriorIdentity is not null ? PolicyDiagnosticContentStatus.ValidUpgradedContent
            : expectedActiveGeneration is null ? PolicyDiagnosticContentStatus.ValidFreshContent
            : PolicyDiagnosticContentStatus.ValidActiveContent, read.FormatVersion,
            chain.Records.Count, chain.EffectivePolicyGeneration,
            pair.Service!.RawFileSha256, pair.Helper!.RawFileSha256,
            Convert.ToHexString(SHA256.HashData(first.Identity.AsSpan())),
            Convert.ToHexString(SHA256.HashData(first.Journal.AsSpan())),
            ProjectionEvidence(pair));
    }

    private static bool SamePolicy(PolicyGenerationJournalV2Record prior, PolicyGenerationJournalV2Record candidate) =>
        prior.EffectivePolicyGeneration == 1 && prior.PolicyGenerationHighWater == 1 &&
        candidate.EffectivePolicyGeneration == 1 && candidate.PolicyGenerationHighWater == 1 &&
        candidate.ServiceProjectionSha256 == prior.ServiceProjectionSha256 &&
        candidate.HelperProjectionSha256 == prior.HelperProjectionSha256 &&
        candidate.CanonicalPolicyPayload.AsSpan().SequenceEqual(prior.CanonicalPolicyPayload.AsSpan());

    private static PolicyDiagnosticProjectionEvidence ProjectionEvidence(InstallerProjectionPairSnapshot pair)
    {
        // Capture() already validated the exact mode/read-only/shadow tuple and both
        // typed policy records, including canonical sorted allowlists and approvers.
        // Normalize only the authorized transition fields; all other typed fields
        // remain covered by the versioned invariant digest.
        var service = pair.Service!.Service!;
        var helper = pair.Helper!.Helper!;
        var invariant = JsonSerializer.SerializeToUtf8Bytes(new
        {
            SchemaVersion = 1,
            Service = service with
            {
                Mode = OperatingMode.Shadow, ReadOnly = true,
                EnablePushover = false, EnableHeartbeat = false
            },
            Helper = helper with { ReadOnly = true, Shadow = true }
        });
        return new(1, service.Mode.ToString(), service.ReadOnly, helper.ReadOnly, helper.Shadow,
            service.KillSwitch, helper.KillSwitch, service.EnableNetworkProbes,
            service.EnablePushover, service.EnableHeartbeat, helper.Services.Length,
            helper.Processes.Length, helper.ApproverSids.Length,
            Convert.ToHexString(SHA256.HashData(invariant)));
    }
}
