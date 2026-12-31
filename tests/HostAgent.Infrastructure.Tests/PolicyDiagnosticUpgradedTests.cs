using System.Collections.Immutable;
using System.Text.Json;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    private static PolicyDiagnosticCapturedContent DiagnosticUpgradedContent(string scenario = "committed")
    {
        var frames = FreshInstallSuccess();
        var prior = PolicyGenerationJournalV2Codec.DecodeChain(frames);
        var upgrade = PolicyGenerationJournalV2Bootstrap.CreateUpgradeRecords(prior, UpgradeTargetIdentity,
            FlatService(), FlatHelper(), DateTimeOffset.UnixEpoch);
        Append(frames, upgrade[0]);
        if (scenario != "pending") Append(frames, upgrade[1]);
        var receiptIdentity = UpgradeTargetIdentity;
        if (scenario == "rollback")
        {
            Append(frames, PolicyGenerationJournalV2Bootstrap.CreateUpgradeRollbackRecord(
                PolicyGenerationJournalV2Codec.DecodeChain(frames), upgrade[0].CorrelationId));
            receiptIdentity = TargetIdentity;
        }
        if (scenario == "second-upgrade")
        {
            var next = PolicyGenerationJournalV2Bootstrap.CreateUpgradeRecords(
                PolicyGenerationJournalV2Codec.DecodeChain(frames), SourceIdentity,
                FlatService(), FlatHelper(), DateTimeOffset.UnixEpoch);
            Append(frames, next[0]);
            Append(frames, next[1]);
            receiptIdentity = SourceIdentity;
        }
        var receipt = JsonSerializer.SerializeToUtf8Bytes(new
        {
            productCode = receiptIdentity.ProductCode.ToString("D"),
            serviceBinarySha256 = receiptIdentity.ServiceBinarySha256,
            helperBinarySha256 = receiptIdentity.HelperBinarySha256
        });
        return new(FlatService().ToImmutableArray(), FlatHelper().ToImmutableArray(), receipt.ToImmutableArray(),
            frames.SelectMany(static x => x).ToImmutableArray());
    }

    private static PolicyDiagnosticHandleCapture StableUpgradedCapture()
    {
        var content = DiagnosticUpgradedContent();
        var original = StableDiagnosticCapture();
        var set = original.Before with
        {
            Identity = original.Before.Identity with { Length = (ulong)content.Identity.Length },
            Journal = original.Before.Journal with { Length = (ulong)content.Journal.Length }
        };
        return new(set, set, content);
    }

    [Fact]
    public void Upgraded_diagnostic_accepts_only_bound_first_upgrade_with_preserved_policy()
    {
        var content = DiagnosticUpgradedContent();
        var result = PolicyDiagnosticContentValidator.ValidateUpgraded(content, content, UpgradeTargetIdentity, TargetIdentity);
        Assert.Equal(PolicyDiagnosticContentStatus.ValidUpgradedContent, result.Status);
        Assert.Equal(2, result.Format);
        Assert.Equal(4, result.RecordCount);
        Assert.Equal(1UL, result.Generation);
        var prior = DiagnosticFreshContent();
        var fresh = PolicyDiagnosticContentValidator.ValidateFresh(prior, prior, TargetIdentity);
        Assert.Equal(fresh.ProjectionEvidence, result.ProjectionEvidence);
        Assert.Equal(fresh.ServiceSha256, result.ServiceSha256);
        Assert.Equal(fresh.HelperSha256, result.HelperSha256);
        Assert.DoesNotContain(TargetIdentity.ProductCode.ToString("D"), JsonSerializer.Serialize(result));
        Assert.DoesNotContain(UpgradeTargetIdentity.ProductCode.ToString("D"), JsonSerializer.Serialize(result));
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateFresh(content, content, UpgradeTargetIdentity).Status);
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateActive(content, content, UpgradeTargetIdentity, 2).Status);
    }

    [Fact]
    public void Upgraded_diagnostic_rejects_wrong_prior_target_and_same_product()
    {
        var content = DiagnosticUpgradedContent();
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateUpgraded(content, content, UpgradeTargetIdentity, SourceIdentity).Status);
        Assert.Equal(PolicyDiagnosticContentStatus.IdentityMismatch,
            PolicyDiagnosticContentValidator.ValidateUpgraded(content, content, SourceIdentity, TargetIdentity).Status);
        Assert.Equal(PolicyDiagnosticContentStatus.IdentityMismatch,
            PolicyDiagnosticContentValidator.ValidateUpgraded(content, content, UpgradeTargetIdentity, UpgradeTargetIdentity).Status);
        var wrongHash = TargetIdentity with { ServiceBinarySha256 = Hash("wrong-service") };
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateUpgraded(content, content, UpgradeTargetIdentity, wrongHash).Status);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("rollback")]
    [InlineData("second-upgrade")]
    public void Upgraded_diagnostic_rejects_non_exact_upgrade_history(string scenario)
    {
        var content = DiagnosticUpgradedContent(scenario);
        var target = scenario == "rollback" ? TargetIdentity : scenario == "second-upgrade" ? SourceIdentity : UpgradeTargetIdentity;
        var prior = scenario == "rollback" ? UpgradeTargetIdentity : TargetIdentity;
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateUpgraded(content, content, target, prior).Status);
    }

    [Fact]
    public void Upgraded_diagnostic_rejects_torn_changed_and_projection_mismatch()
    {
        var content = DiagnosticUpgradedContent();
        var altered = content with { Service = FlatService(collectionInterval: 90).ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.CaptureChanged,
            PolicyDiagnosticContentValidator.ValidateUpgraded(content, altered, UpgradeTargetIdentity, TargetIdentity).Status);
        Assert.Equal(PolicyDiagnosticContentStatus.ProjectionMismatch,
            PolicyDiagnosticContentValidator.ValidateUpgraded(altered, altered, UpgradeTargetIdentity, TargetIdentity).Status);
        var torn = content with { Journal = content.Journal.Take(content.Journal.Length - 1).ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateUpgraded(torn, torn, UpgradeTargetIdentity, TargetIdentity).Status);
        var frames = FreshInstallSuccess();
        var upgrade = PolicyGenerationJournalV2Bootstrap.CreateUpgradeRecords(
            PolicyGenerationJournalV2Codec.DecodeChain(frames), UpgradeTargetIdentity,
            FlatService(), FlatHelper(), DateTimeOffset.UnixEpoch);
        Append(frames, upgrade[0]);
        Append(frames, upgrade[1]);
        (frames[2], frames[3]) = (frames[3], frames[2]);
        var reordered = content with { Journal = frames.SelectMany(static x => x).ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateUpgraded(reordered, reordered, UpgradeTargetIdentity, TargetIdentity).Status);
        var oversized = content with { Journal = new byte[16_385].ToImmutableArray() };
        Assert.Equal(PolicyDiagnosticContentStatus.InvalidSize,
            PolicyDiagnosticContentValidator.ValidateUpgraded(oversized, oversized, UpgradeTargetIdentity, TargetIdentity).Status);
        var wrongMode = DiagnosticActiveContent();
        Assert.Equal(PolicyDiagnosticContentStatus.JournalInvalid,
            PolicyDiagnosticContentValidator.ValidateUpgraded(wrongMode, wrongMode, TargetIdentity, SourceIdentity).Status);
    }

    [Fact]
    public void Upgraded_diagnostic_keeps_installed_identity_double_capture_and_redacted_acl_evidence()
    {
        var order = new List<string>();
        var stable = StableUpgradedCapture();
        var result = PolicyDiagnosticInspection.VerifyAndCapture(UpgradeTargetIdentity, true,
            identity => { order.Add("identity"); return identity == UpgradeTargetIdentity; },
            () => { order.Add("capture"); return stable; }, expectedPriorIdentity: TargetIdentity);
        Assert.Equal(new[] { "identity", "capture", "capture", "identity" }, order);
        Assert.Equal(PolicyDiagnosticInspectionStatus.StableUpgradedContentOnly, result.Status);
        Assert.True(result.RequiresIndependentQuiescenceEvidence);
        Assert.True(result.AclEvidence!.AclValidated);
        Assert.Equal(1UL, result.Generation);
        Assert.DoesNotContain(TargetIdentity.ProductCode.ToString("D"), JsonSerializer.Serialize(result));
        Assert.DoesNotContain(UpgradeTargetIdentity.ProductCode.ToString("D"), JsonSerializer.Serialize(result));

        var drift = stable.Before with { Service = stable.Before.Service with { SecurityDescriptorSha256 = Hash("different-acl") } };
        var replaced = stable with { Before = drift, After = drift };
        Assert.Equal(PolicyDiagnosticStableContentStatus.CaptureUnverified,
            PolicyDiagnosticStableCaptureValidator.ValidateUpgraded(stable, replaced, UpgradeTargetIdentity, TargetIdentity).Status);
        var counts = 0;
        Assert.Equal(PolicyDiagnosticInspectionStatus.InvalidRequest,
            PolicyDiagnosticInspection.VerifyAndCapture(UpgradeTargetIdentity, false, _ => { counts++; return true; },
                () => { counts++; return stable; }, expectedPriorIdentity: TargetIdentity).Status);
        Assert.Equal(0, counts);
    }

    [Fact]
    public void Upgraded_diagnostic_public_entry_requires_both_exact_identities_and_quiescence()
    {
        Assert.Equal(PolicyDiagnosticInspectionStatus.InvalidRequest,
            PolicyDiagnosticInspection.InspectUpgraded(UpgradeTargetIdentity.ProductCode.ToString("D"),
                UpgradeTargetIdentity.ServiceBinarySha256, UpgradeTargetIdentity.HelperBinarySha256,
                "invalid", TargetIdentity.ServiceBinarySha256, TargetIdentity.HelperBinarySha256, true).Status);
        Assert.Equal(PolicyDiagnosticInspectionStatus.InvalidRequest,
            PolicyDiagnosticInspection.InspectUpgraded(UpgradeTargetIdentity.ProductCode.ToString("D"),
                UpgradeTargetIdentity.ServiceBinarySha256, UpgradeTargetIdentity.HelperBinarySha256,
                TargetIdentity.ProductCode.ToString("D"), TargetIdentity.ServiceBinarySha256, TargetIdentity.HelperBinarySha256, false).Status);
        Assert.Contains("inspect-policy-upgraded <new-product-guid>", HostAgent.Cli.CliApplication.Usage);
        string[] args = ["inspect-policy-upgraded", UpgradeTargetIdentity.ProductCode.ToString("D"),
            UpgradeTargetIdentity.ServiceBinarySha256, UpgradeTargetIdentity.HelperBinarySha256,
            TargetIdentity.ProductCode.ToString("D"), TargetIdentity.ServiceBinarySha256,
            TargetIdentity.HelperBinarySha256, "--quiescent"];
        Assert.True(HostAgent.Cli.CliApplication.IsUpgradedInspectionCommand(args, false));
        Assert.False(HostAgent.Cli.CliApplication.IsUpgradedInspectionCommand(args, true));
        Assert.False(HostAgent.Cli.CliApplication.IsUpgradedInspectionCommand(args[..^1], false));
        Assert.False(HostAgent.Cli.CliApplication.IsUpgradedInspectionCommand([..args, "extra"], false));
        args[7] = "quiescent";
        Assert.False(HostAgent.Cli.CliApplication.IsUpgradedInspectionCommand(args, false));
    }
}
