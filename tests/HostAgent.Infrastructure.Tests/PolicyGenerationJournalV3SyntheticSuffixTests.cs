using System.Buffers.Binary;
using System.Text;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Fact]
    public void V3_suffix_binds_actor_and_payload_across_multiple_pairs_and_retains_pending_intent()
    {
        var (frames, anchor, prepare) = V3SuffixFixture();
        var pendingFrame = PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare);
        var pending = PolicyGenerationJournalV3SyntheticSuffix.Validate(frames, anchor, [pendingFrame]);
        Assert.Equal(V3SyntheticStatus.Pending, pending.Status);
        Assert.Null(pending.EffectiveGeneration);
        Assert.Equal(prepare, pending.PendingIntent);
        Assert.Equal(prepare.TargetGeneration, pending.HighWater);
        var commit = V3Commit(prepare, pendingFrame);
        var commitFrame = PolicyGenerationJournalV3SyntheticSuffix.Encode(commit);
        var complete = PolicyGenerationJournalV3SyntheticSuffix.Validate(frames, anchor, [pendingFrame, commitFrame]);
        Assert.Equal(V3SyntheticStatus.Committed, complete.Status);
        Assert.Equal(prepare.TargetGeneration, complete.EffectiveGeneration);
        Assert.Null(complete.PendingIntent);

        var second = V3Target(commit.Sequence + 1, PolicyGenerationJournalV3SyntheticSuffix.Hash(commitFrame),
            commit.TargetGeneration, commit.TargetGeneration, Guid.NewGuid(), "S-1-5-19", false);
        var secondFrame = PolicyGenerationJournalV3SyntheticSuffix.Encode(second);
        var secondCommit = PolicyGenerationJournalV3SyntheticSuffix.Encode(V3Commit(second, secondFrame));
        var result = PolicyGenerationJournalV3SyntheticSuffix.Validate(frames, anchor, [pendingFrame, commitFrame, secondFrame, secondCommit]);
        Assert.Equal(V3SyntheticStatus.Committed, result.Status);
        Assert.Equal(second.TargetGeneration, result.EffectiveGeneration);
        Assert.Equal(second.TargetGeneration, result.HighWater);
    }

    [Theory]
    [InlineData("actor")]
    [InlineData("op")]
    [InlineData("correlation")]
    [InlineData("generation")]
    [InlineData("prior")]
    [InlineData("service")]
    [InlineData("helper")]
    [InlineData("payload")]
    [InlineData("previous")]
    [InlineData("sequence")]
    public void V3_suffix_rejects_validly_encoded_but_unbound_commits(string change)
    {
        var (frames, anchor, prepare) = V3SuffixFixture();
        var p = PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare);
        var commit = V3Commit(prepare, p);
        var otherPayload = CanonicalPolicy(TargetIdentity, FlatService(killSwitch: true, collectionInterval: 90), FlatHelper(killSwitch: true));
        var oppositePayload = CanonicalPolicy(TargetIdentity, FlatService(), FlatHelper());
        commit = change switch
        {
            "actor" => commit with { InitiatorSid = "S-1-5-19" },
            "op" => commit with { Operation = V3SyntheticOperation.KillSwitchDisable, PayloadBase64 = Convert.ToBase64String(oppositePayload),
                PayloadSha256 = PolicyGenerationJournalV3SyntheticSuffix.Hash(oppositePayload) },
            "correlation" => commit with { Correlation = Guid.NewGuid() },
            "generation" => commit with { PriorHighWater = commit.PriorHighWater + 1, TargetGeneration = commit.TargetGeneration + 1 },
            "prior" => commit with { PriorHighWater = commit.PriorHighWater + 1, PriorEffective = commit.PriorEffective + 1, TargetGeneration = commit.TargetGeneration + 1 },
            "service" => commit with { ServiceSha256 = Hash("other-service") },
            "helper" => commit with { HelperSha256 = Hash("other-helper") },
            "payload" => commit with { PayloadBase64 = Convert.ToBase64String(otherPayload), PayloadSha256 = PolicyGenerationJournalV3SyntheticSuffix.Hash(otherPayload) },
            "previous" => commit with { PreviousSha256 = Hash("different-tail") },
            "sequence" => commit with { Sequence = commit.Sequence + 1 },
            _ => throw new InvalidOperationException()
        };
        AssertV3Rejected(frames, anchor, [p, PolicyGenerationJournalV3SyntheticSuffix.Encode(commit)]);
    }

    [Fact]
    public void V3_suffix_rejects_torn_duplicate_reordered_mixed_stale_replayed_and_malformed_records()
    {
        var (frames, anchor, prepare) = V3SuffixFixture();
        var p = PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare);
        var a = PolicyGenerationJournalV3SyntheticSuffix.Encode(V3Commit(prepare, p));
        AssertV3Rejected(frames, anchor, [a]);
        AssertV3Rejected(frames, anchor, [p, p]);
        AssertV3Rejected(frames, anchor, [a, p]);
        AssertV3Rejected(frames, anchor, [p, a, a]);
        AssertV3Rejected(frames, anchor, [p, a[..^1]]);
        AssertV3Rejected(frames, anchor, [frames[0]]);
        AssertV3Rejected(frames, anchor, [anchor]);
        AssertV3Rejected(frames, anchor[..^1], [p]);
        AssertV3Rejected(frames, anchor, [PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare with { PriorHighWater = 5, TargetGeneration = 6 })]);
        AssertV3Rejected(frames, anchor, [PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare with { Correlation = PolicyGenerationJournalV2Codec.DecodeChain(frames).Records[0].CorrelationId })]);
        var replay = V3Target(prepare.Sequence + 2, PolicyGenerationJournalV3SyntheticSuffix.Hash(a), prepare.TargetGeneration,
            prepare.TargetGeneration, prepare.Correlation, "S-1-5-18", false);
        AssertV3Rejected(frames, anchor, [p, a, PolicyGenerationJournalV3SyntheticSuffix.Encode(replay)]);
        foreach (var invalid in new[] { prepare with { InitiatorSid = "" }, prepare with { InitiatorSid = "not-sid" },
            prepare with { Operation = (V3SyntheticOperation)99 }, prepare with { Kind = (V3SyntheticKind)99 },
            prepare with { FormatVersion = 2 }, prepare with { PayloadSha256 = Hash("wrong") },
            prepare with { PriorHighWater = ulong.MaxValue, TargetGeneration = 0 } })
            Assert.NotNull(Record.Exception(() => PolicyGenerationJournalV3SyntheticSuffix.Encode(invalid)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void V3_suffix_rejects_operation_payload_disagreement_even_with_valid_frame_checksum(bool enabled)
    {
        var (frames, anchor, initial) = V3SuffixFixture();
        var record = V3Target(initial.Sequence, initial.PreviousSha256, initial.PriorEffective, initial.PriorHighWater,
            initial.Correlation, initial.InitiatorSid, enabled);
        var valid = PolicyGenerationJournalV3SyntheticSuffix.Encode(record);
        var body = Encoding.UTF8.GetString(valid, 4, (int)BinaryPrimitives.ReadUInt32LittleEndian(valid));
        var malformed = body.Replace(enabled ? "\"operation\":1" : "\"operation\":2", enabled ? "\"operation\":2" : "\"operation\":1");
        Assert.NotEqual(body, malformed);
        AssertV3Rejected(frames, anchor, [ReframeV3Anchor(Encoding.UTF8.GetBytes(malformed))]);
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalV3SyntheticSuffix.Encode(record with
        { Operation = enabled ? V3SyntheticOperation.KillSwitchDisable : V3SyntheticOperation.KillSwitchEnable }));
    }

    private static void AssertV3Rejected(List<byte[]> frames, byte[] anchor, IReadOnlyList<byte[]> suffix)
    {
        var rejected = PolicyGenerationJournalV3SyntheticSuffix.Validate(frames, anchor, suffix);
        Assert.Equal(V3SyntheticStatus.Rejected, rejected.Status);
        Assert.Null(rejected.PendingIntent);
        Assert.Null(rejected.EffectiveGeneration);
        Assert.Null(rejected.HighWater);
    }

    private static (List<byte[]> Frames, byte[] Anchor, V3SyntheticRecord Prepare) V3SuffixFixture()
    {
        var frames = FreshInstallSuccess();
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var anchor = PolicyGenerationJournalV3AnchorCodec.EncodeAnchor(frames);
        return (frames, anchor, V3Target(chain.JournalSequence + 2, PolicyGenerationJournalV3SyntheticSuffix.Hash(anchor),
            chain.EffectivePolicyGeneration!.Value, chain.PolicyGenerationHighWater, Guid.NewGuid(), "S-1-5-18", true));
    }

    private static V3SyntheticRecord V3Target(ulong sequence, string previous, ulong effective, ulong highwater,
        Guid correlation, string actor, bool enabled)
    {
        var pair = ProjectionPair(TargetIdentity, FlatService(killSwitch: enabled), FlatHelper(killSwitch: enabled));
        var bytes = pair.CanonicalPolicyPayload.ToArray();
        return new(3, V3SyntheticKind.Prepare, sequence, previous, correlation, actor,
            enabled ? V3SyntheticOperation.KillSwitchEnable : V3SyntheticOperation.KillSwitchDisable,
            effective, highwater, highwater + 1, Convert.ToBase64String(bytes), PolicyGenerationJournalV3SyntheticSuffix.Hash(bytes),
            pair.Service!.RawFileSha256, pair.Helper!.RawFileSha256);
    }

    private static V3SyntheticRecord V3Commit(V3SyntheticRecord prepare, byte[] frame) => prepare with
    { Kind = V3SyntheticKind.Active, Sequence = prepare.Sequence + 1, PreviousSha256 = PolicyGenerationJournalV3SyntheticSuffix.Hash(frame) };
}
