using System.Collections.Immutable;
using System.Text.Json;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    private static PolicyDiagnosticCapturedContent DiagnosticActiveContent(
        int transitions = 1, bool pending = false)
    {
        var frames = FreshInstallSuccess();
        var service = FlatService();
        var helper = FlatHelper();
        for (var index = 0; index < transitions; index++)
        {
            var confirmation = index % 2 == 0;
            service = FlatService(confirmation: confirmation);
            helper = FlatHelper(confirmation: confirmation);
            var pair = ProjectionPair(TargetIdentity, service, helper);
            var state = PolicyGenerationJournalV2Codec.DecodeChain(frames);
            var prior = state.EffectivePolicyGeneration!.Value;
            var target = state.PolicyGenerationHighWater + 1;
            var prepare = NewRecord(PolicyGenerationJournalV2RecordKind.Prepare,
                PolicyGenerationJournalV2RecordPurpose.PolicyChange,
                NextSequence(frames), LastHash(frames), Guid.NewGuid(), effective: prior,
                highWater: target, prior: prior, target: target,
                payload: pair.CanonicalPolicyPayload.ToArray(),
                service: pair.Service!.RawFileSha256, helper: pair.Helper!.RawFileSha256);
            Append(frames, prepare);
            if (!pending || index != transitions - 1)
                Append(frames, CreateOrdinaryActive(frames, prepare));
        }
        return DiagnosticFreshContent() with
        {
            Service = service.ToImmutableArray(),
            Helper = helper.ToImmutableArray(),
            Journal = frames.SelectMany(static frame => frame).ToImmutableArray()
        };
    }

    private static PolicyDiagnosticHandleCapture ActiveDiagnosticCapture(
        PolicyDiagnosticCapturedContent? content = null)
    {
        var baseline = StableDiagnosticCapture();
        content ??= DiagnosticActiveContent();
        var set = baseline.Before with
        {
            Service = baseline.Before.Service with { Length = (ulong)content.Service.Length },
            Helper = baseline.Before.Helper with { Length = (ulong)content.Helper.Length },
            Identity = baseline.Before.Identity with { Length = (ulong)content.Identity.Length },
            Journal = baseline.Before.Journal with { Length = (ulong)content.Journal.Length }
        };
        return new(set, set, content);
    }

    [Theory]
    [InlineData(1, 2UL)]
    [InlineData(2, 3UL)]
    public void Active_diagnostic_validates_exact_committed_generation_and_pair(int transitions, ulong generation)
    {
        var content = DiagnosticActiveContent(transitions);
        var result = PolicyDiagnosticContentValidator.ValidateActive(content, content, TargetIdentity, generation);
        Assert.Equal(PolicyDiagnosticContentStatus.ValidActiveContent, result.Status);
        Assert.Equal(2, result.Format);
        Assert.Equal(2 + transitions * 2, result.RecordCount);
        Assert.Equal(generation, result.Generation);
        Assert.Equal(64, result.JournalSha256!.Length);
        Assert.DoesNotContain(TargetIdentity.ProductCode.ToString("D"), JsonSerializer.Serialize(result));
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateFresh(content, content, TargetIdentity).Status);
    }

    [Fact]
    public void Active_diagnostic_rejects_pending_wrong_generation_identity_and_torn_chain()
    {
        var content = DiagnosticActiveContent();
        var pending = DiagnosticActiveContent(pending: true);
        var fresh = DiagnosticFreshContent();
        var torn = content with { Journal = content.Journal.Take(content.Journal.Length - 1).ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateActive(content, content, TargetIdentity, 3).Status);
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateActive(fresh, fresh, TargetIdentity, 1).Status);
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateActive(pending, pending, TargetIdentity, 2).Status);
        Assert.Equal(PolicyDiagnosticContentStatus.IdentityMismatch,
            PolicyDiagnosticContentValidator.ValidateActive(content, content, SourceIdentity, 2).Status);
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateActive(torn, torn, TargetIdentity, 2).Status);
    }

    [Fact]
    public void Active_diagnostic_rejects_changed_or_unbound_projections_and_oversize_content()
    {
        var content = DiagnosticActiveContent();
        var changed = content with { Service = FlatService(confirmation: true, collectionInterval: 90).ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.CaptureChanged,
            PolicyDiagnosticContentValidator.ValidateActive(content, changed, TargetIdentity, 2).Status);
        Assert.Equal(PolicyDiagnosticContentStatus.ProjectionMismatch,
            PolicyDiagnosticContentValidator.ValidateActive(changed, changed, TargetIdentity, 2).Status);
        var invalid = content with { Journal = new byte[16_385].ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.InvalidSize,
            PolicyDiagnosticContentValidator.ValidateActive(invalid, invalid, TargetIdentity, 2).Status);
    }

    [Fact]
    public void Active_diagnostic_rejects_installer_upgrade_and_rollback_history()
    {
        var fresh = FreshInstallSuccess();
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(fresh);
        var upgrade = PolicyGenerationJournalV2Bootstrap.CreateUpgradeRecords(chain,
            UpgradeTargetIdentity, FlatService(), FlatHelper(), DateTimeOffset.UnixEpoch);
        Append(fresh, upgrade[0]);
        Append(fresh, upgrade[1]);
        var rolledBack = PolicyGenerationJournalV2Bootstrap.CreateUpgradeRollbackRecord(
            PolicyGenerationJournalV2Codec.DecodeChain(fresh), upgrade[0].CorrelationId);
        Append(fresh, rolledBack);
        var state = PolicyGenerationJournalV2Codec.DecodeChain(fresh);
        var pair = ProjectionPair(TargetIdentity, FlatService(confirmation: true), FlatHelper(confirmation: true));
        var prior = state.EffectivePolicyGeneration!.Value;
        var target = state.PolicyGenerationHighWater + 1;
        var prepare = NewRecord(PolicyGenerationJournalV2RecordKind.Prepare,
            PolicyGenerationJournalV2RecordPurpose.PolicyChange,
            NextSequence(fresh), LastHash(fresh), Guid.NewGuid(), effective: prior,
            highWater: target, prior: prior, target: target,
            payload: pair.CanonicalPolicyPayload.ToArray(),
            service: pair.Service!.RawFileSha256, helper: pair.Helper!.RawFileSha256);
        Append(fresh, prepare);
        Append(fresh, CreateOrdinaryActive(fresh, prepare));
        var content = DiagnosticActiveContent() with { Journal = fresh.SelectMany(static frame => frame).ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateActive(content, content, TargetIdentity, target).Status);
    }

    [Fact]
    public void Active_diagnostic_orchestration_revalidates_identity_and_exact_two_captures()
    {
        var order = new List<string>();
        var stable = ActiveDiagnosticCapture();
        var result = PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true,
            identity => { order.Add("identity"); return identity == TargetIdentity; },
            () => { order.Add("capture"); return stable; }, 2);
        Assert.Equal(new[] { "identity", "capture", "capture", "identity" }, order);
        Assert.Equal(PolicyDiagnosticInspectionStatus.StableActiveContentOnly, result.Status);
        Assert.True(result.RequiresIndependentQuiescenceEvidence);
        Assert.Equal(2UL, result.Generation);
        Assert.DoesNotContain(TargetIdentity.ProductCode.ToString("D"), JsonSerializer.Serialize(result));
        Assert.Equal(PolicyDiagnosticInspectionStatus.InvalidRequest,
            PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, false,
                _ => throw new InvalidOperationException(), () => throw new InvalidOperationException(), 2).Status);
        Assert.Equal(PolicyDiagnosticInspectionStatus.InvalidRequest,
            PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true,
                _ => throw new InvalidOperationException(), () => throw new InvalidOperationException(), 1).Status);
        var readbacks = 0;
        var changedIdentity = PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true,
            _ => ++readbacks == 1, () => stable, 2);
        Assert.Equal(PolicyDiagnosticInspectionStatus.IdentityUnverified, changedIdentity.Status);
        Assert.Null(changedIdentity.JournalSha256);
    }

    [Theory]
    [InlineData("changed-handle")]
    [InlineData("acl")]
    [InlineData("reparse")]
    [InlineData("alias")]
    public void Active_diagnostic_refuses_unverified_handles(string scenario)
    {
        var capture = ActiveDiagnosticCapture();
        var set = scenario switch
        {
            "changed-handle" => capture.Before with { Service = capture.Before.Service with { FileId = 99 } },
            "acl" => capture.Before with { Journal = capture.Before.Journal with { SecurityDescriptorSha256 = null } },
            "reparse" => capture.Before with { Helper = capture.Before.Helper with { Attributes = FileAttributes.ReparsePoint } },
            "alias" => capture.Before with { Identity = capture.Before.Identity with { FileId = capture.Before.Journal.FileId } },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var other = capture with { Before = set, After = set };
        Assert.Equal(PolicyDiagnosticStableContentStatus.CaptureUnverified,
            PolicyDiagnosticStableCaptureValidator.ValidateActive(capture, other, TargetIdentity, 2).Status);
        var result = PolicyDiagnosticInspection.VerifyAndCapture(TargetIdentity, true, _ => true, () => other, 2);
        if (scenario != "changed-handle")
        {
            Assert.Equal(PolicyDiagnosticInspectionStatus.CaptureUnverified, result.Status);
            Assert.Null(result.JournalSha256);
        }
    }
}
