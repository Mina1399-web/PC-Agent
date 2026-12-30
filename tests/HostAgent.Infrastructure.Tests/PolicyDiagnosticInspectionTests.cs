using System.Text.Json;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Fact]
    public void Fresh_diagnostic_inspection_checks_identity_before_and_after_exactly_two_captures()
    {
        var order = new List<string>();
        var stable = StableDiagnosticCapture();
        var result = PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true,
            identity => { order.Add("identity"); return identity == TargetIdentity; },
            () => { order.Add("capture"); return stable; });
        Assert.Equal(new[] { "identity", "capture", "capture", "identity" }, order);
        Assert.Equal(PolicyDiagnosticInspectionStatus.StableFreshContentOnly, result.Status);
        Assert.True(result.RequiresIndependentQuiescenceEvidence);
        Assert.Equal(1UL, result.Generation);
        Assert.DoesNotContain(TargetIdentity.ProductCode.ToString("D"), JsonSerializer.Serialize(result));
    }

    [Fact]
    public void Fresh_diagnostic_inspection_refuses_before_read_or_on_identity_change()
    {
        var reads = 0;
        var verifications = 0;
        PolicyDiagnosticHandleCapture? Capture() { reads++; return StableDiagnosticCapture(); }
        bool Verify(InstallerBinaryIdentity _) { verifications++; return verifications == 1; }
        Assert.Equal(PolicyDiagnosticInspectionStatus.InvalidRequest,
            PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, false, Verify, Capture).Status);
        Assert.Equal(0, reads);
        Assert.Equal(0, verifications);
        Assert.Equal(PolicyDiagnosticInspectionStatus.IdentityUnverified,
            PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true, _ => false, Capture).Status);
        Assert.Equal(0, reads);
        var changed = PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true, Verify, Capture);
        Assert.Equal(2, reads);
        Assert.Equal(PolicyDiagnosticInspectionStatus.IdentityUnverified, changed.Status);
        Assert.Null(changed.JournalSha256);
    }

    [Fact]
    public void Fresh_diagnostic_inspection_is_redacted_if_capture_unavailable()
    {
        var count = 0;
        var verified = 0;
        var result = PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true,
            _ => { verified++; return true; }, () => { count++; return null; });
        Assert.Equal(1, count);
        Assert.Equal(1, verified);
        Assert.Equal(PolicyDiagnosticInspectionStatus.CaptureUnverified, result.Status);
        Assert.Null(result.ServiceSha256);
        Assert.True(result.RequiresIndependentQuiescenceEvidence);
    }

    [Fact]
    public void Fresh_diagnostic_inspection_refuses_two_different_valid_journal_captures()
    {
        var result = PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true, _ => true, StableDiagnosticCapture);
        Assert.NotEqual(PolicyDiagnosticInspectionStatus.StableFreshContentOnly, result.Status);
        Assert.Null(result.JournalSha256);
    }

    [Fact]
    public void Fresh_diagnostic_inspection_validates_exact_expected_identity_input()
    {
        Assert.True(PolicyDiagnosticInspection.TryExpectedIdentity(TargetIdentity.ProductCode.ToString("D"),
            TargetIdentity.ServiceBinarySha256.ToLowerInvariant(), TargetIdentity.HelperBinarySha256, out var read));
        Assert.Equal(TargetIdentity, read);
        Assert.False(PolicyDiagnosticInspection.TryExpectedIdentity(Guid.Empty.ToString("D"), "not-a-hash", "not-a-hash", out _));
    }
}
