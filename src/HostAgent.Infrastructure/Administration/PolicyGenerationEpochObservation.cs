using System.Collections.Immutable;
using System.Text.Json;

namespace HostAgent.Infrastructure.Administration;

internal enum PolicyObservationStatus { LegacyReadOnly, NoRecordedPolicy, RecordedCommit, Pending, Rejected }

/// <summary>Immutable *recorded commitment*; this cannot confer current policy authority.
/// No live projection, installed binaries, or authenticated token are inspected here.</summary>
internal sealed record RecordedPolicyCommit(InstallerBinaryIdentity Identity, ulong Generation, ulong RecordSequence,
    string RecordSha256, ImmutableArray<byte> Payload, string PayloadSha256, string ServiceSha256, string HelperSha256);
internal sealed record PolicyEpochObservation(int? FormatVersion, PolicyObservationStatus Status,
    ulong? HighWater, ulong? Sequence, string? TailSha256, RecordedPolicyCommit? RecordedCommit,
    V3SyntheticRecord? PendingV3Intent);

internal static class PolicyGenerationEpochObservationDecoder
{
    // Strict V1/V2 codec remains the sole parser for pure legacy epochs. V3 is
    // observational only and intentionally cannot be passed to any current reader/writer.
    internal static PolicyEpochObservation Decode(IReadOnlyList<byte[]> frames)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(frames);
            var snapshot = new List<byte[]>();
            var total = 0;
            foreach (var frame in frames)
            {
                if (frame is null || frame.Length < 37 || frame.Length > PolicyGenerationJournalV2Codec.MaximumJournalBytes - total)
                    throw Invalid();
                snapshot.Add(frame.ToArray());
                total += frame.Length;
            }
            var anchorIndex = -1;
            for (var i = 0; i < snapshot.Count; i++)
            {
                var body = PolicyGenerationJournalV2Codec.ReadBody(snapshot[i]);
                using var doc = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions { MaxDepth = 2 });
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("formatVersion", out var version) ||
                    !version.TryGetInt32(out var number)) throw Invalid();
                if (number == 3) { anchorIndex = i; break; }
                if (number is not (1 or 2)) throw Invalid();
            }
            if (anchorIndex < 0)
            {
                var legacy = PolicyGenerationJournalV2Codec.DecodeVersionedChain(snapshot);
                if (legacy.LegacyV1ReadOnly) return new(1, PolicyObservationStatus.LegacyReadOnly, null, null, null, null, null);
                var v2 = legacy.Version2Chain ?? throw Invalid();
                if (v2.PendingRecord is not null || v2.RecoveryRequired)
                    return new(2, PolicyObservationStatus.Pending, v2.PolicyGenerationHighWater, v2.JournalSequence, v2.FinalRecordSha256, null, null);
                var recorded = FromV2(v2);
                return new(2, recorded is null ? PolicyObservationStatus.NoRecordedPolicy : PolicyObservationStatus.RecordedCommit,
                    v2.PolicyGenerationHighWater, v2.JournalSequence, v2.FinalRecordSha256, recorded, null);
            }
            // Exactly one immutable V2 prefix preceding its exact derived V3 anchor.
            if (anchorIndex == 0) throw Invalid();
            var prefix = snapshot.Take(anchorIndex).ToArray();
            var chain = PolicyGenerationJournalV2Codec.DecodeChain(prefix);
            var suffix = PolicyGenerationJournalV3SyntheticSuffix.Validate(prefix, snapshot[anchorIndex], snapshot.Skip(anchorIndex + 1).ToArray());
            if (suffix.Status == V3SyntheticStatus.Rejected) throw Invalid();
            if (suffix.Status == V3SyntheticStatus.Pending)
                return new(3, PolicyObservationStatus.Pending, suffix.HighWater, suffix.LastSequence, suffix.LastFrameSha256, null, suffix.PendingIntent);
            if (chain.ActivePolicy?.InstalledIdentity is not { } identity) throw Invalid();
            var commit = suffix.LastCommittedRecord is { } v3 ? new RecordedPolicyCommit(identity, v3.TargetGeneration,
                v3.Sequence, suffix.LastFrameSha256 ?? throw Invalid(), Convert.FromBase64String(v3.PayloadBase64).ToImmutableArray(),
                v3.PayloadSha256, v3.ServiceSha256, v3.HelperSha256) : FromV2(chain);
            if (commit is null || commit.Generation != suffix.EffectiveGeneration) throw Invalid();
            return new(3, PolicyObservationStatus.RecordedCommit, suffix.HighWater, suffix.LastSequence, suffix.LastFrameSha256, commit, null);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or FormatException or
            OverflowException or JsonException or InvalidOperationException)
        {
            return new(null, PolicyObservationStatus.Rejected, null, null, null, null, null);
        }
    }

    private static RecordedPolicyCommit? FromV2(PolicyGenerationJournalV2Chain chain)
    {
        if (chain.ActivePolicy is not { InstalledIdentity: { } identity } recorded ||
            chain.EffectivePolicyGeneration != recorded.PolicyGeneration) return null;
        return new(identity, recorded.PolicyGeneration, recorded.JournalSequence, recorded.RecordSha256,
            recorded.CanonicalPolicyPayload, recorded.CanonicalPolicyPayloadSha256,
            recorded.ServiceProjectionSha256, recorded.HelperProjectionSha256);
    }

    private static InvalidDataException Invalid() => new("policy_epoch_observation_invalid");
}
