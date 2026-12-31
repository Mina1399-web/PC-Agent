using System.Text.Json;

namespace HostAgent.Infrastructure.Administration;

internal enum RecordedPolicyPairEvidenceState { Unavailable, Rejected, SubmittedPairMatchesRecordedCommitment }

/// <summary>Evidence for caller-supplied bytes only. No live identity, protected handle,
/// file-store, authenticated actor, policy authorization or actual system state proof.</summary>
internal sealed record RecordedPolicyPairEvidence(RecordedPolicyPairEvidenceState State, string Reason);

internal static class RecordedPolicyPairEvidenceVerifier
{
    internal static RecordedPolicyPairEvidence Verify(PolicyEpochObservation observation,
        InstallerBinaryIdentity? submittedIdentity, ReadOnlyMemory<byte> submittedService, ReadOnlyMemory<byte> submittedHelper)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.Status != PolicyObservationStatus.RecordedCommit || observation.RecordedCommit is not { } recorded ||
            observation.PendingV3Intent is not null || observation.FormatVersion is not (2 or 3))
            return Unavailable("recorded_commit_unavailable");
        if (submittedIdentity is null || submittedIdentity != recorded.Identity)
            return Reject("submitted_identity_mismatch");
        try
        {
            var pair = InstallerProjectionPairParser.Capture(submittedService, submittedHelper, submittedIdentity);
            if (pair.State != InstallerProjectionPairState.BothPresentValidated ||
                pair.Service?.RawFileSha256 != recorded.ServiceSha256 || pair.Helper?.RawFileSha256 != recorded.HelperSha256 ||
                pair.CanonicalPolicyPayloadSha256 != recorded.PayloadSha256 ||
                !pair.CanonicalPolicyPayload.AsSpan().SequenceEqual(recorded.Payload.AsSpan()))
                return Reject("submitted_pair_mismatch");
            return new(RecordedPolicyPairEvidenceState.SubmittedPairMatchesRecordedCommitment, "submitted_pair_matches_recorded_commitment");
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or FormatException or JsonException or InvalidOperationException)
        {
            return Reject("submitted_pair_invalid");
        }
    }

    private static RecordedPolicyPairEvidence Unavailable(string reason) => new(RecordedPolicyPairEvidenceState.Unavailable, reason);
    private static RecordedPolicyPairEvidence Reject(string reason) => new(RecordedPolicyPairEvidenceState.Rejected, reason);
}
