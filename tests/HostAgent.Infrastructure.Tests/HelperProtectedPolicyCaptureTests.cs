using System.Collections.Immutable;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    private static PolicyDiagnosticObjectStamp MarkerStamp(PolicyDiagnosticHandleCapture capture) =>
        new(capture.Before.HelperDirectory.VolumeSerial, 999, FileAttributes.Normal, 0, 100,
            Hash("expected-marker-acl"));

    [Fact]
    public void Helper_capture_matches_stable_absent_or_present_marker_without_reading_marker_content()
    {
        var capture=StableDiagnosticCapture();
        var absent=new HelperProtectedPolicyCapture(capture,null);
        var present=new HelperProtectedPolicyCapture(capture,MarkerStamp(capture));
        Assert.True(PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(absent,absent));
        Assert.True(PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(present,present));
        Assert.False(PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(absent,present));
        Assert.False(PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(present,absent));
    }

    [Theory]
    [InlineData("acl")]
    [InlineData("fileid")]
    [InlineData("mtime")]
    [InlineData("volume")]
    [InlineData("reparse")]
    [InlineData("directory")]
    [InlineData("alias")]
    [InlineData("missingAcl")]
    public void Helper_capture_refuses_changed_or_invalid_marker(string change)
    {
        var capture=StableDiagnosticCapture();
        var marker=MarkerStamp(capture);
        var changed=change switch
        {
            "acl"=>marker with { SecurityDescriptorSha256=Hash("other-marker-acl") },
            "fileid"=>marker with { FileId=998 },
            "mtime"=>marker with { LastWriteTicks=101 },
            "volume"=>marker with { VolumeSerial=marker.VolumeSerial+1 },
            "reparse"=>marker with { Attributes=FileAttributes.ReparsePoint },
            "directory"=>marker with { Attributes=FileAttributes.Directory },
            "alias"=>marker with { FileId=capture.Before.Helper.FileId },
            "missingAcl"=>marker with { SecurityDescriptorSha256=null },
            _=>throw new ArgumentOutOfRangeException(nameof(change))
        };
        var first=new HelperProtectedPolicyCapture(capture,marker);
        var second=new HelperProtectedPolicyCapture(capture,changed);
        Assert.False(PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(first,second));
        if(change is "volume" or "reparse" or "directory" or "alias" or "missingAcl")
            Assert.False(PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(second,second));
    }

    [Fact]
    public void Helper_capture_preserves_v2_journal_bound_without_relaxing_diagnostic_limit()
    {
        var first=StableDiagnosticCapture();
        // This is a byte-capture limit test only. Arbitrary bytes do not validate as a V2 journal.
        var content=first.Content with {Journal=new byte[16_385].ToImmutableArray()};
        var set=first.Before with {Journal=first.Before.Journal with {Length=16_385}};
        var capture=new PolicyDiagnosticHandleCapture(set,set,content);
        Assert.False(PolicyDiagnosticStableCaptureValidator.CapturesMatch(capture,capture));
        var helper=new HelperProtectedPolicyCapture(capture,null);
        Assert.True(PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(helper,helper));
        var invalidLength=PolicyGenerationJournalV2Codec.MaximumJournalBytes+1;
        var oversized=capture with {Content=content with {Journal=new byte[invalidLength].ToImmutableArray()},
            Before=set with {Journal=set.Journal with {Length=(ulong)invalidLength}},
            After=set with {Journal=set.Journal with {Length=(ulong)invalidLength}}};
        var invalid=new HelperProtectedPolicyCapture(oversized,null);
        Assert.False(PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(invalid,invalid));
    }

    [Fact]
    public void Helper_capture_refuses_pair_or_journal_drift_even_when_marker_unchanged()
    {
        var capture=StableDiagnosticCapture();
        var marker=MarkerStamp(capture);
        var first=new HelperProtectedPolicyCapture(capture,marker);
        var content=capture.Content with {Journal=capture.Content.Journal.SetItem(0,(byte)(capture.Content.Journal[0]^1))};
        var second=new HelperProtectedPolicyCapture(capture with { Content=content },marker);
        Assert.False(PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(first,second));
        var drift=capture with {After=capture.After with { Service=capture.After.Service with {FileId=555} }};
        Assert.False(PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(first,new(drift,marker)));
    }
}
