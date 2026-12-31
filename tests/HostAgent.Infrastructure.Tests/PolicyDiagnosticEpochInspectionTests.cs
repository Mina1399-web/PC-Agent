using System.Collections.Immutable;
using System.Text;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    private static PolicyDiagnosticHandleCapture EpochCapture(PolicyDiagnosticCapturedContent content)
    {
        var capture = StableDiagnosticCapture();
        var set = capture.Before with
        {
            Service = capture.Before.Service with { Length = (ulong)content.Service.Length },
            Helper = capture.Before.Helper with { Length = (ulong)content.Helper.Length },
            Identity = capture.Before.Identity with { Length = (ulong)content.Identity.Length },
            Journal = capture.Before.Journal with { Length = (ulong)content.Journal.Length }
        };
        return new(set, set, content);
    }

    private static PolicyDiagnosticEpochResult InspectEpoch(PolicyDiagnosticHandleCapture capture,
        PolicyDiagnosticHandleCapture? second = null) =>
        PolicyDiagnosticInspection.VerifyAndCaptureRecordedEpoch(TargetIdentity, true, _ => true,
            new Queue<PolicyDiagnosticHandleCapture>([capture, second ?? capture]).Dequeue, () => false);

    [Fact]
    public void Protected_epoch_diagnostic_recognizes_exact_v2_and_v3_recorded_commitments_only()
    {
        var initial = DiagnosticFreshContent();
        var v2 = InspectEpoch(EpochCapture(initial));
        Assert.Equal(PolicyDiagnosticEpochStatus.StableRecordedCommitmentOnly, v2.Status);
        Assert.Equal(2, v2.Format); Assert.Equal(2, v2.RecordCount); Assert.Equal(1UL, v2.Generation);
        Assert.True(v2.RequiresIndependentQuiescenceEvidence);
        var (frames, anchor, prepare) = V3SuffixFixture();
        var p = PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare);
        var a = PolicyGenerationJournalV3SyntheticSuffix.Encode(V3Commit(prepare, p));
        var content = initial with { Journal = frames.Append(anchor).Append(p).Append(a).SelectMany(x => x).ToImmutableArray(),
            Service = FlatService(killSwitch: true).ToImmutableArray(), Helper = FlatHelper(killSwitch: true).ToImmutableArray() };
        var v3 = InspectEpoch(EpochCapture(content));
        Assert.Equal(PolicyDiagnosticEpochStatus.StableRecordedCommitmentOnly, v3.Status);
        Assert.Equal(3, v3.Format); Assert.Equal(frames.Count+3, v3.RecordCount);
        Assert.Equal(prepare.TargetGeneration, v3.Generation); Assert.True(v3.RequiresIndependentQuiescenceEvidence);
    }

    [Theory]
    [InlineData("service")]
    [InlineData("helper")]
    [InlineData("identity")]
    [InlineData("journal")]
    [InlineData("acl")]
    [InlineData("fileid")]
    [InlineData("mtime")]
    [InlineData("volume")]
    [InlineData("reparse")]
    [InlineData("intra")]
    public void Protected_epoch_diagnostic_rejects_drift_between_or_within_captures(string changed)
    {
        var first = StableDiagnosticCapture();
        var content = first.Content; var set = first.Before;
        content = changed switch
        {
            "service" => content with { Service = content.Service.SetItem(0, 0) },
            "helper" => content with { Helper = content.Helper.SetItem(0, 0) },
            "identity" => content with { Identity = content.Identity.SetItem(0, 0) },
            "journal" => content with { Journal = content.Journal.SetItem(content.Journal.Length-1, (byte)(content.Journal[^1]^1)) },
            _ => content
        };
        set = changed switch
        {
            "acl" => set with { Service = set.Service with { SecurityDescriptorSha256 = Hash("other-acl") } },
            "fileid" => set with { Journal = set.Journal with { FileId = 99 } },
            "mtime" => set with { Helper = set.Helper with { LastWriteTicks = 101 } },
            "volume" => set with { Identity = set.Identity with { VolumeSerial = 2 } },
            "reparse" => set with { Service = set.Service with { Attributes = FileAttributes.ReparsePoint } },
            "intra" => set with { Service = set.Service with { LastWriteTicks = 102 } }, _ => set
        };
        var second = new PolicyDiagnosticHandleCapture(changed == "intra" ? first.Before : set, set, content);
        var result = InspectEpoch(first, second);
        Assert.Equal(PolicyDiagnosticEpochStatus.CaptureUnverified, result.Status);
        Assert.Null(result.Generation); Assert.Null(result.Format);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("legacy")]
    [InlineData("torn")]
    [InlineData("malformed")]
    [InlineData("projection")]
    [InlineData("identity")]
    [InlineData("oversize")]
    public void Protected_epoch_diagnostic_never_confers_recorded_status_on_invalid_content(string scenario)
    {
        var initial = DiagnosticFreshContent();
        var (frames, anchor, prepare) = V3SuffixFixture();
        var p = PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare);
        var content = scenario switch
        {
            "pending" => initial with { Journal = frames.Append(anchor).Append(p).SelectMany(x => x).ToImmutableArray() },
            "legacy" => initial with { Journal = PolicyGenerationJournalCodec.Encode(new PolicyGenerationJournalRecord(1,1,ZeroHash,
                PolicyGenerationRecordType.Active, Guid.NewGuid(), InitialPayload)).ToImmutableArray() },
            "torn" => initial with { Journal = initial.Journal.RemoveAt(initial.Journal.Length-1) },
            "malformed" => initial with { Journal = initial.Journal.SetItem(0, 0).SetItem(1,0).SetItem(2,0).SetItem(3,0) },
            "projection" => initial with { Service = Encoding.UTF8.GetBytes(" " + Encoding.UTF8.GetString(FlatService())).ToImmutableArray() },
            "identity" => initial with { Identity = initial.Identity.SetItem(0,0) },
            "oversize" => initial with { Journal = new byte[16385].ToImmutableArray() }, _ => throw new ArgumentOutOfRangeException()
        };
        var result = InspectEpoch(EpochCapture(content));
        Assert.Equal(scenario == "oversize" ? PolicyDiagnosticEpochStatus.CaptureUnverified : PolicyDiagnosticEpochStatus.ContentRejected, result.Status);
        Assert.Null(result.Generation); Assert.Null(result.RecordCount);
    }

    [Fact]
    public void Protected_epoch_diagnostic_requires_identity_both_times_and_external_quiescence()
    {
        var capture = StableDiagnosticCapture(); int verifies = 0, captures = 0;
        bool Verify(InstallerBinaryIdentity _) => ++verifies == 1;
        PolicyDiagnosticHandleCapture Capture() { captures++; return capture; }
        var denied = PolicyDiagnosticInspection.VerifyAndCaptureRecordedEpoch(TargetIdentity, false, Verify, Capture, () => false);
        Assert.Equal(PolicyDiagnosticEpochStatus.InvalidRequest, denied.Status); Assert.Equal(0, verifies); Assert.Equal(0, captures);
        var drift = PolicyDiagnosticInspection.VerifyAndCaptureRecordedEpoch(TargetIdentity, true, Verify, Capture, () => false);
        Assert.Equal(PolicyDiagnosticEpochStatus.IdentityUnverified, drift.Status); Assert.Equal(2, verifies); Assert.Equal(2, captures);
        var absent = PolicyDiagnosticInspection.VerifyAndCaptureRecordedEpoch(TargetIdentity, true, _=>true, ()=>null, ()=>false);
        Assert.Equal(PolicyDiagnosticEpochStatus.CaptureUnverified, absent.Status);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)]
    public void Protected_epoch_diagnostic_refuses_expired_or_cancelled_evidence_at_each_checkpoint(int checkpoint)
    {
        int checks=0; var capture = StableDiagnosticCapture();
        var result = PolicyDiagnosticInspection.VerifyAndCaptureRecordedEpoch(TargetIdentity, true, _=>true,
            ()=>capture, ()=>++checks>=checkpoint);
        Assert.Equal(PolicyDiagnosticEpochStatus.Interrupted, result.Status); Assert.Null(result.Generation);
    }
}
