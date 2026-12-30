using System.Collections.Immutable;
using System.Text.Json;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    private static PolicyDiagnosticCapturedContent InvariantChangedContent(byte[] service, byte[] helper)
    {
        var frames = FreshInstallSuccess();
        var pair = ProjectionPair(TargetIdentity, service, helper);
        var prepare = NewRecord(PolicyGenerationJournalV2RecordKind.Prepare,
            PolicyGenerationJournalV2RecordPurpose.PolicyChange,
            NextSequence(frames), LastHash(frames), Guid.NewGuid(), effective: 1,
            highWater: 2, prior: 1, target: 2,
            payload: pair.CanonicalPolicyPayload.ToArray(),
            service: pair.Service!.RawFileSha256, helper: pair.Helper!.RawFileSha256);
        Append(frames, prepare);
        Append(frames, CreateOrdinaryActive(frames, prepare));
        return DiagnosticFreshContent() with
        {
            Service = service.ToImmutableArray(), Helper = helper.ToImmutableArray(),
            Journal = frames.SelectMany(static frame => frame).ToImmutableArray()
        };
    }

    private static PolicyDiagnosticProjectionEvidence FreshInvariantEvidence()
    {
        var fresh = DiagnosticFreshContent();
        return Assert.IsType<PolicyDiagnosticProjectionEvidence>(
            PolicyDiagnosticContentValidator.ValidateFresh(fresh, fresh, TargetIdentity).ProjectionEvidence);
    }

    [Fact]
    public void Invariant_diagnostic_mode_and_notification_changes_are_explicit_and_preserve_scope_digest()
    {
        var baseline = FreshInvariantEvidence();
        var content = InvariantChangedContent(
            FlatService(confirmation: true, enablePushover: true, enableHeartbeat: true),
            FlatHelper(confirmation: true));
        var result = PolicyDiagnosticContentValidator.ValidateActive(content, content, TargetIdentity, 2);
        var active = Assert.IsType<PolicyDiagnosticProjectionEvidence>(result.ProjectionEvidence);
        Assert.Equal("Shadow", baseline.Mode);
        Assert.True(baseline.ServiceReadOnly);
        Assert.True(baseline.HelperReadOnly);
        Assert.True(baseline.HelperShadow);
        Assert.Equal("Confirmation", active.Mode);
        Assert.False(active.ServiceReadOnly);
        Assert.False(active.HelperReadOnly);
        Assert.False(active.HelperShadow);
        Assert.True(active.PushoverEnabled);
        Assert.True(active.HeartbeatEnabled);
        Assert.Equal(baseline.InvariantSha256, active.InvariantSha256);
        Assert.Equal(0, active.ServiceAllowlistCount);
        Assert.Equal(0, active.ProcessAllowlistCount);
        Assert.Equal(0, active.ApproverCount);
        Assert.False(active.ServiceKillSwitch);
        Assert.False(active.HelperKillSwitch);
        Assert.False(active.NetworkProbesEnabled);
    }

    [Theory]
    [InlineData("approver")]
    [InlineData("services")]
    [InlineData("processes")]
    [InlineData("kill-switch")]
    [InlineData("probes")]
    [InlineData("collection")]
    [InlineData("heartbeat-interval")]
    [InlineData("request-timeout")]
    [InlineData("execution-timeout")]
    public void Invariant_diagnostic_digest_detects_each_non_transition_field(string scenario)
    {
        var service = FlatService(confirmation: true, killSwitch: scenario == "kill-switch",
            enableNetworkProbes: scenario == "probes", collectionInterval: scenario == "collection" ? 90 : 60,
            heartbeatInterval: scenario == "heartbeat-interval" ? 90 : 60,
            requestTimeout: scenario == "request-timeout" ? 11 : 10);
        var helper = FlatHelper(confirmation: true, killSwitch: scenario == "kill-switch",
            executionTimeout: scenario == "execution-timeout" ? 16 : 15,
            approverSidsJson: scenario == "approver" ? "[\"S-1-5-18\"]" : null,
            servicesJson: scenario == "services" ? "[{\"id\":\"spooler\",\"serviceName\":\"Spooler\",\"enabledOperations\":[\"StartService\"]}]" : null,
            processesJson: scenario == "processes" ? "[{\"id\":\"viewer\",\"executablePath\":\"C:\\\\Agent\\\\viewer.exe\",\"sha256\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\",\"enabled\":true}]" : null);
        var content = InvariantChangedContent(service, helper);
        var result = PolicyDiagnosticContentValidator.ValidateActive(content, content, TargetIdentity, 2);
        var evidence = Assert.IsType<PolicyDiagnosticProjectionEvidence>(result.ProjectionEvidence);
        Assert.NotEqual(FreshInvariantEvidence().InvariantSha256, evidence.InvariantSha256);
        Assert.Equal(scenario == "services" ? 1 : 0, evidence.ServiceAllowlistCount);
        Assert.Equal(scenario == "processes" ? 1 : 0, evidence.ProcessAllowlistCount);
        Assert.Equal(scenario == "approver" ? 1 : 0, evidence.ApproverCount);
        var json = JsonSerializer.Serialize(evidence);
        Assert.DoesNotContain("S-1-5-18", json);
        Assert.DoesNotContain("Spooler", json);
        Assert.DoesNotContain("viewer.exe", json);
    }

    [Fact]
    public void Invariant_diagnostic_invalid_mode_flags_and_unstable_content_emit_no_evidence()
    {
        var active = DiagnosticActiveContent();
        var invalid = active with
        {
            Service = FlatService(confirmation: true, readOnly: true).ToImmutableArray()
        };
        Assert.Null(PolicyDiagnosticContentValidator.ValidateActive(invalid, invalid, TargetIdentity, 2).ProjectionEvidence);
        Assert.Null(PolicyDiagnosticContentValidator.ValidateActive(active, invalid, TargetIdentity, 2).ProjectionEvidence);
        var pending = DiagnosticActiveContent(pending: true);
        Assert.Null(PolicyDiagnosticContentValidator.ValidateActive(pending, pending, TargetIdentity, 2).ProjectionEvidence);
    }

    [Fact]
    public void Invariant_diagnostic_acl_fingerprints_compare_fixed_objects_between_successful_captures()
    {
        var fresh = StableDiagnosticCapture();
        var active = ActiveDiagnosticCapture();
        var before = PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true, _ => true, () => fresh);
        var after = PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true, _ => true, () => active, 2);
        Assert.True(before.AclEvidence!.AclValidated);
        Assert.Equal(before.AclEvidence, after.AclEvidence);
        Assert.Equal(64, after.AclEvidence!.JournalSha256.Length);
        var set = active.Before with
        {
            Journal = active.Before.Journal with { SecurityDescriptorSha256 = Hash("different-valid-descriptor") }
        };
        var changed = active with { Before = set, After = set };
        var differentCapture = PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true, _ => true, () => changed, 2);
        Assert.Equal(PolicyDiagnosticInspectionStatus.StableActiveContentOnly, differentCapture.Status);
        Assert.NotEqual(before.AclEvidence, differentCapture.AclEvidence);
        var calls = 0;
        var unstable = PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true, _ => true,
            () => ++calls == 1 ? active : changed, 2);
        Assert.Equal(PolicyDiagnosticInspectionStatus.CaptureUnverified, unstable.Status);
        Assert.Null(unstable.AclEvidence);
        Assert.Null(unstable.ProjectionEvidence);
    }
}
