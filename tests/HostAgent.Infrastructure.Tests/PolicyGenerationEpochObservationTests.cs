using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Fact]
    public void Epoch_observer_preserves_legacy_V1_readonly_and_exact_V2_recorded_commit()
    {
        var v1 = PolicyGenerationJournalCodec.Encode(new PolicyGenerationJournalRecord(
            1, 1, ZeroHash, PolicyGenerationRecordType.Active, Guid.NewGuid(), InitialPayload));
        var legacy = PolicyGenerationEpochObservationDecoder.Decode([v1]);
        Assert.Equal(1, legacy.FormatVersion);
        Assert.Equal(PolicyObservationStatus.LegacyReadOnly, legacy.Status);
        Assert.Null(legacy.RecordedCommit);
        var frames = FreshInstallSuccess();
        var empty = PolicyGenerationEpochObservationDecoder.Decode([]);
        Assert.Equal(2, empty.FormatVersion);
        Assert.Equal(PolicyObservationStatus.NoRecordedPolicy, empty.Status);
        var original = frames.Select(f => f.ToArray()).ToArray();
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var result = PolicyGenerationEpochObservationDecoder.Decode(frames);
        Assert.Equal(2, result.FormatVersion);
        Assert.Equal(PolicyObservationStatus.RecordedCommit, result.Status);
        Assert.Equal(chain.PolicyGenerationHighWater, result.HighWater);
        Assert.Equal(chain.JournalSequence, result.Sequence);
        Assert.Equal(chain.FinalRecordSha256, result.TailSha256);
        AssertRecordedV2(chain.ActivePolicy!, result.RecordedCommit!);
        for (var i = 0; i < frames.Count; i++) Assert.Equal(original[i], frames[i]);
        AddOrdinaryPair(frames, appendActive: false);
        var pending = PolicyGenerationEpochObservationDecoder.Decode(frames);
        Assert.Equal(PolicyObservationStatus.Pending, pending.Status);
        Assert.Null(pending.RecordedCommit);
        Assert.Null(pending.PendingV3Intent);
        AssertEpochRejected([v1, ..frames]);
    }

    [Fact]
    public void Epoch_observer_proves_exact_V3_recorded_commit_but_pending_exposes_no_authority()
    {
        var (frames, anchor, prepare) = V3SuffixFixture();
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var anchorOnly = PolicyGenerationEpochObservationDecoder.Decode([..frames, anchor]);
        Assert.Equal(3, anchorOnly.FormatVersion);
        Assert.Equal(PolicyObservationStatus.RecordedCommit, anchorOnly.Status);
        AssertRecordedV2(chain.ActivePolicy!, anchorOnly.RecordedCommit!);
        Assert.Equal(chain.JournalSequence + 1, anchorOnly.Sequence);
        Assert.Equal(PolicyGenerationJournalV3SyntheticSuffix.Hash(anchor), anchorOnly.TailSha256);
        var p = PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare);
        var pending = PolicyGenerationEpochObservationDecoder.Decode([..frames, anchor, p]);
        Assert.Equal(PolicyObservationStatus.Pending, pending.Status);
        Assert.Null(pending.RecordedCommit);
        Assert.Equal(prepare, pending.PendingV3Intent);
        Assert.Equal(prepare.TargetGeneration, pending.HighWater);
        Assert.Equal(PolicyGenerationJournalV3SyntheticSuffix.Hash(p), pending.TailSha256);
        var commit = V3Commit(prepare, p);
        var a = PolicyGenerationJournalV3SyntheticSuffix.Encode(commit);
        var result = PolicyGenerationEpochObservationDecoder.Decode([..frames, anchor, p, a]);
        Assert.Equal(PolicyObservationStatus.RecordedCommit, result.Status);
        Assert.Equal(3, result.FormatVersion);
        var recorded = result.RecordedCommit!;
        Assert.Equal(chain.ActivePolicy!.InstalledIdentity, recorded.Identity);
        Assert.Equal(commit.TargetGeneration, recorded.Generation);
        Assert.Equal(commit.Sequence, recorded.RecordSequence);
        Assert.Equal(PolicyGenerationJournalV3SyntheticSuffix.Hash(a), recorded.RecordSha256);
        Assert.Equal(Convert.FromBase64String(commit.PayloadBase64), recorded.Payload.ToArray());
        Assert.Equal(commit.PayloadSha256, recorded.PayloadSha256);
        Assert.Equal(commit.ServiceSha256, recorded.ServiceSha256);
        Assert.Equal(commit.HelperSha256, recorded.HelperSha256);
        Assert.Null(result.PendingV3Intent);
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV2Codec.DecodeVersionedChain([..frames, anchor, p, a]));
    }

    [Fact]
    public void Epoch_observer_rejects_mixed_duplicate_reordered_and_torn_epochs()
    {
        var (frames, anchor, prepare) = V3SuffixFixture();
        var p = PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare);
        var a = PolicyGenerationJournalV3SyntheticSuffix.Encode(V3Commit(prepare, p));
        AssertEpochRejected([anchor]);
        AssertEpochRejected([..frames, p, a]);
        AssertEpochRejected([..frames, anchor, anchor]);
        AssertEpochRejected([..frames, anchor, a, p]);
        AssertEpochRejected([..frames, anchor, p, a, frames[0]]);
        AssertEpochRejected([..frames, anchor[..^1]]);
        AssertEpochRejected([..frames, anchor, p, a[..^1]]);
        AssertEpochRejected([..frames.AsEnumerable().Reverse(), anchor]);
        AssertEpochRejected([..FreshInstallSuccess(), anchor]);
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("network")]
    [InlineData("notifications")]
    [InlineData("interval")]
    [InlineData("approvers")]
    [InlineData("noop")]
    public void Epoch_observer_rejects_even_consistent_pairs_that_change_non_switch_policy(string change)
    {
        var (frames, anchor, prepare) = V3SuffixFixture();
        var enabled = change != "noop";
        var confirmation = change == "mode";
        var service = FlatService(confirmation, killSwitch: enabled, enableNetworkProbes: change == "network",
            enablePushover: change == "notifications", collectionInterval: change == "interval" ? 90 : 60);
        var helper = FlatHelper(confirmation, killSwitch: enabled,
            approverSidsJson: change == "approvers" ? "[\"S-1-5-18\"]" : "[]");
        var pair = ProjectionPair(TargetIdentity, service, helper);
        var payload = pair.CanonicalPolicyPayload.ToArray();
        prepare = prepare with { Operation = enabled ? V3SyntheticOperation.KillSwitchEnable : V3SyntheticOperation.KillSwitchDisable,
            PayloadBase64 = Convert.ToBase64String(payload), PayloadSha256 = PolicyGenerationJournalV3SyntheticSuffix.Hash(payload),
            ServiceSha256 = pair.Service!.RawFileSha256, HelperSha256 = pair.Helper!.RawFileSha256 };
        var p = PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare);
        var a = PolicyGenerationJournalV3SyntheticSuffix.Encode(V3Commit(prepare, p));
        AssertEpochRejected([..frames, anchor, p, a]);
    }

    private static void AssertRecordedV2(PolicyGenerationJournalV2ActivePolicy active, RecordedPolicyCommit recorded)
    {
        Assert.Equal(active.InstalledIdentity, recorded.Identity);
        Assert.Equal(active.PolicyGeneration, recorded.Generation);
        Assert.Equal(active.JournalSequence, recorded.RecordSequence);
        Assert.Equal(active.RecordSha256, recorded.RecordSha256);
        Assert.Equal(active.CanonicalPolicyPayload.ToArray(), recorded.Payload.ToArray());
        Assert.Equal(active.CanonicalPolicyPayloadSha256, recorded.PayloadSha256);
        Assert.Equal(active.ServiceProjectionSha256, recorded.ServiceSha256);
        Assert.Equal(active.HelperProjectionSha256, recorded.HelperSha256);
    }

    private static void AssertEpochRejected(IReadOnlyList<byte[]> frames)
    {
        var result = PolicyGenerationEpochObservationDecoder.Decode(frames);
        Assert.Equal(PolicyObservationStatus.Rejected, result.Status);
        Assert.Null(result.RecordedCommit);
        Assert.Null(result.PendingV3Intent);
    }
}
