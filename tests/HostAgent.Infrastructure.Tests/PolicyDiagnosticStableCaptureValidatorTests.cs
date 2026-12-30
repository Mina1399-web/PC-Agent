using System.Collections.Immutable;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    private static PolicyDiagnosticHandleCapture StableDiagnosticCapture()
    {
        var content = DiagnosticFreshContent();
        PolicyDiagnosticObjectStamp DirectoryStamp(ulong id) =>
            new(1, id, FileAttributes.Directory, 0, 100, Hash("acl"));
        PolicyDiagnosticObjectStamp FileStamp(ulong id, int length) =>
            new(1, id, FileAttributes.Normal, (ulong)length, 100, Hash("acl"));
        var set = new PolicyDiagnosticHandleSet([DirectoryStamp(1), DirectoryStamp(2)],
            DirectoryStamp(3), DirectoryStamp(4), FileStamp(5, content.Service.Length),
            FileStamp(6, content.Helper.Length), FileStamp(7, content.Identity.Length),
            FileStamp(8, content.Journal.Length));
        return new(set, set, content);
    }

    [Fact]
    public void Fresh_diagnostic_stable_capture_requires_identical_handle_and_content_evidence()
    {
        var capture = StableDiagnosticCapture();
        Assert.Equal(PolicyDiagnosticStableContentStatus.StableContent,
            PolicyDiagnosticStableCaptureValidator.ValidateFresh(capture, capture, TargetIdentity).Status);
        var changed = capture with { After = capture.After with { Service = capture.After.Service with { LastWriteTicks = 101 } } };
        Assert.Equal(PolicyDiagnosticStableContentStatus.CaptureUnverified,
            PolicyDiagnosticStableCaptureValidator.ValidateFresh(changed, capture, TargetIdentity).Status);
        var changedSet = capture.Before with { Identity = capture.Before.Identity with { FileId = 99 } };
        var replaced = capture with { Before = changedSet, After = changedSet };
        Assert.Equal(PolicyDiagnosticStableContentStatus.CaptureUnverified,
            PolicyDiagnosticStableCaptureValidator.ValidateFresh(capture, replaced, TargetIdentity).Status);
    }

    [Theory]
    [InlineData("ancestor-reparse")]
    [InlineData("file-reparse")]
    [InlineData("alias")]
    [InlineData("acl")]
    [InlineData("wrong-length")]
    public void Fresh_diagnostic_stable_capture_rejects_unverified_metadata(string invalid)
    {
        var capture = StableDiagnosticCapture();
        var set = capture.Before;
        set = invalid switch
        {
            "ancestor-reparse" => set with { Ancestors = set.Ancestors.SetItem(0,
                set.Ancestors[0] with { Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint }) },
            "file-reparse" => set with { Service = set.Service with { Attributes = FileAttributes.ReparsePoint } },
            "alias" => set with { Helper = set.Helper with { FileId = set.Service.FileId } },
            "acl" => set with { Journal = set.Journal with { SecurityDescriptorSha256 = null } },
            "wrong-length" => set with { Identity = set.Identity with { Length = set.Identity.Length + 1 } },
            _ => throw new ArgumentOutOfRangeException(nameof(invalid))
        };
        var invalidCapture = capture with { Before = set, After = set };
        Assert.Equal(PolicyDiagnosticStableContentStatus.CaptureUnverified,
            PolicyDiagnosticStableCaptureValidator.ValidateFresh(invalidCapture, invalidCapture, TargetIdentity).Status);
    }
}
