using System.Text;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Fact]
    public void Submitted_pair_evidence_matches_exact_recorded_V2_and_V3_bytes_without_authority()
    {
        var frames = FreshInstallSuccess();
        var v2 = PolicyGenerationEpochObservationDecoder.Decode(frames);
        AssertPairMatches(v2, TargetIdentity, FlatService(), FlatHelper());
        var (prefix, anchor, prepare) = V3SuffixFixture();
        var p = PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare);
        var a = PolicyGenerationJournalV3SyntheticSuffix.Encode(V3Commit(prepare, p));
        var v3 = PolicyGenerationEpochObservationDecoder.Decode([..prefix, anchor, p, a]);
        AssertPairMatches(v3, TargetIdentity, FlatService(killSwitch: true), FlatHelper(killSwitch: true));
        AssertPairRejects(v3, TargetIdentity, FlatService(), FlatHelper());
    }

    [Theory]
    [InlineData("service_raw")]
    [InlineData("helper_raw")]
    [InlineData("service_hash")]
    [InlineData("helper_hash")]
    [InlineData("payload_hash")]
    [InlineData("payload_bytes")]
    [InlineData("identity")]
    [InlineData("invalid_pair")]
    [InlineData("oversize")]
    public void Submitted_pair_evidence_rejects_all_mismatched_commitments_and_malformed_inputs(string scenario)
    {
        var v2 = PolicyGenerationEpochObservationDecoder.Decode(FreshInstallSuccess());
        var recorded = v2.RecordedCommit!;
        var service = FlatService(); var helper = FlatHelper(); var identity = TargetIdentity;
        switch (scenario)
        {
            case "service_raw": service = Encoding.UTF8.GetBytes(" " + Encoding.UTF8.GetString(service)); break;
            case "helper_raw": helper = Encoding.UTF8.GetBytes(" " + Encoding.UTF8.GetString(helper)); break;
            case "service_hash": v2 = v2 with { RecordedCommit = recorded with { ServiceSha256 = Hash("other-service") } }; break;
            case "helper_hash": v2 = v2 with { RecordedCommit = recorded with { HelperSha256 = Hash("other-helper") } }; break;
            case "payload_hash": v2 = v2 with { RecordedCommit = recorded with { PayloadSha256 = Hash("other-payload") } }; break;
            case "payload_bytes": v2 = v2 with { RecordedCommit = recorded with { Payload = [1,2,3] } }; break;
            case "identity": identity = UpgradeTargetIdentity; break;
            case "invalid_pair": helper = FlatHelper(killSwitch: true); break;
            case "oversize": service = new byte[16_385]; break;
        }
        AssertPairRejects(v2, identity, service, helper);
    }

    [Fact]
    public void Submitted_pair_evidence_is_unavailable_for_pending_legacy_rejected_or_empty_observation()
    {
        var (frames, anchor, prepare) = V3SuffixFixture();
        var p = PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare);
        var v1 = PolicyGenerationJournalCodec.Encode(new PolicyGenerationJournalRecord(1, 1, ZeroHash,
            PolicyGenerationRecordType.Active, Guid.NewGuid(), InitialPayload));
        var pendingV2 = FreshInstallSuccess(); AddOrdinaryPair(pendingV2, appendActive: false);
        foreach (var observation in new[]
        {
            PolicyGenerationEpochObservationDecoder.Decode([v1]), PolicyGenerationEpochObservationDecoder.Decode([]),
            PolicyGenerationEpochObservationDecoder.Decode([anchor]), PolicyGenerationEpochObservationDecoder.Decode(pendingV2),
            PolicyGenerationEpochObservationDecoder.Decode([..frames, anchor, p])
        })
        {
            var evidence = RecordedPolicyPairEvidenceVerifier.Verify(observation, TargetIdentity, FlatService(), FlatHelper());
            Assert.Equal(RecordedPolicyPairEvidenceState.Unavailable, evidence.State);
        }
    }

    private static void AssertPairMatches(PolicyEpochObservation observation, InstallerBinaryIdentity identity, byte[] service, byte[] helper)
    {
        var result = RecordedPolicyPairEvidenceVerifier.Verify(observation, identity, service, helper);
        Assert.Equal(RecordedPolicyPairEvidenceState.SubmittedPairMatchesRecordedCommitment, result.State);
    }

    private static void AssertPairRejects(PolicyEpochObservation observation, InstallerBinaryIdentity identity, byte[] service, byte[] helper)
    {
        var result = RecordedPolicyPairEvidenceVerifier.Verify(observation, identity, service, helper);
        Assert.Equal(RecordedPolicyPairEvidenceState.Rejected, result.State);
    }
}
