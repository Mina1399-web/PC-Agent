using System.Collections.Immutable;
using System.Text.Json;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    private static PolicyDiagnosticCapturedContent DiagnosticFreshContent()
    {
        var receipt = JsonSerializer.SerializeToUtf8Bytes(new
        {
            productCode = TargetIdentity.ProductCode.ToString("D"),
            serviceBinarySha256 = TargetIdentity.ServiceBinarySha256,
            helperBinarySha256 = TargetIdentity.HelperBinarySha256
        });
        return new(FlatService().ToImmutableArray(), FlatHelper().ToImmutableArray(),
            receipt.ToImmutableArray(), FreshInstallSuccess().SelectMany(static x => x).ToImmutableArray());
    }

    [Fact]
    public void Fresh_diagnostic_content_is_only_redacted_consistency_evidence()
    {
        var content = DiagnosticFreshContent();
        var result = PolicyDiagnosticContentValidator.ValidateFresh(content, content, TargetIdentity);
        Assert.Equal(PolicyDiagnosticContentStatus.ValidFreshContent, result.Status);
        Assert.Equal(2, result.Format);
        Assert.Equal(2, result.RecordCount);
        Assert.Equal(1UL, result.Generation);
        Assert.Equal(64, result.JournalSha256!.Length);
        Assert.Equal(64, result.IdentitySha256!.Length);
        Assert.Equal(64, result.ServiceSha256!.Length);
        Assert.Equal(64, result.HelperSha256!.Length);
        Assert.DoesNotContain(TargetIdentity.ProductCode.ToString("D"), JsonSerializer.Serialize(result));
    }

    [Fact]
    public void Fresh_diagnostic_content_refuses_unstable_oversize_or_mismatched_captures()
    {
        var content = DiagnosticFreshContent();
        Assert.Equal(PolicyDiagnosticContentStatus.CaptureChanged, PolicyDiagnosticContentValidator.ValidateFresh(
            content, content with { Service = FlatService(collectionInterval: 90).ToImmutableArray() }, TargetIdentity).Status);
        var oversized = content with { Journal = new byte[16_385].ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.InvalidSize, PolicyDiagnosticContentValidator.ValidateFresh(oversized, oversized, TargetIdentity).Status);
        Assert.Equal(PolicyDiagnosticContentStatus.IdentityMismatch, PolicyDiagnosticContentValidator.ValidateFresh(content, content, SourceIdentity).Status);
        var invalidReceipt = content with { Identity = new byte[] { 0x7b }.ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.IdentityMismatch, PolicyDiagnosticContentValidator.ValidateFresh(invalidReceipt, invalidReceipt, TargetIdentity).Status);
        var torn = content with { Journal = content.Journal.Take(content.Journal.Length - 1).ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid, PolicyDiagnosticContentValidator.ValidateFresh(torn, torn, TargetIdentity).Status);
        var differentProjection = content with { Service = FlatService(collectionInterval: 90).ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.ProjectionMismatch, PolicyDiagnosticContentValidator.ValidateFresh(differentProjection, differentProjection, TargetIdentity).Status);
        var pendingOnly = content with { Journal = FreshInstallSuccess()[0].ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid, PolicyDiagnosticContentValidator.ValidateFresh(pendingOnly, pendingOnly, TargetIdentity).Status);
    }
}
