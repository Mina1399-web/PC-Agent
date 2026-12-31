using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Kill_switch_pure_plan_preserves_exact_unrelated_values_and_orders(bool confirmation, bool enabled)
    {
        var (chain, serviceBytes, helperBytes) = KillSwitchFixture(confirmation, enabled);
        var service = ServiceConfiguration.Parse(serviceBytes);
        var helper = HelperConfiguration.Parse(helperBytes);
        var plan = PolicyGenerationKillSwitchPlanner.Plan(chain, serviceBytes, helperBytes, !enabled);
        Assert.Equal(PolicyGenerationTransitionPlanStatus.Planned, plan.Status);
        Assert.Equal(chain.PolicyGenerationHighWater + 1, plan.TargetGeneration);
        Assert.Equal(service with { KillSwitch = !enabled }, plan.Service);
        var resultHelper = Assert.IsType<HelperConfiguration>(plan.Helper);
        Assert.Equal(!enabled, resultHelper.KillSwitch);
        Assert.Equal(helper.ReadOnly, resultHelper.ReadOnly);
        Assert.Equal(helper.Shadow, resultHelper.Shadow);
        Assert.Equal(helper.ConfigurationAvailable, resultHelper.ConfigurationAvailable);
        Assert.Equal(helper.ExecutionTimeoutSeconds, resultHelper.ExecutionTimeoutSeconds);
        Assert.Equal(helper.Services.Select(x => (x.Id, x.ServiceName)), resultHelper.Services.Select(x => (x.Id, x.ServiceName)));
        Assert.Equal(helper.Services.SelectMany(x => x.EnabledOperations), resultHelper.Services.SelectMany(x => x.EnabledOperations));
        Assert.Equal(helper.Processes, resultHelper.Processes);
        Assert.Equal(helper.ApproverSids, resultHelper.ApproverSids);
        Assert.Equal(enabled ? new[] { InstallerProjectionKind.Service, InstallerProjectionKind.Helper }
            : new[] { InstallerProjectionKind.Helper, InstallerProjectionKind.Service }, plan.WriteOrder);
        Assert.Equal(enabled, ServiceConfiguration.Parse(serviceBytes).KillSwitch);
        Assert.Equal(enabled, HelperConfiguration.Parse(helperBytes).KillSwitch);
        var unchanged = PolicyGenerationKillSwitchPlanner.Plan(chain, serviceBytes, helperBytes, enabled);
        Assert.Equal(PolicyGenerationTransitionPlanStatus.NoChange, unchanged.Status);
        Assert.Equal(chain.EffectivePolicyGeneration, unchanged.TargetGeneration);
        Assert.Empty(unchanged.WriteOrder);
        Assert.Null(unchanged.Service);
        Assert.Null(unchanged.Helper);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("recovery")]
    [InlineData("active_missing")]
    [InlineData("generation")]
    [InlineData("high_water")]
    [InlineData("generation_overflow")]
    [InlineData("sequence_overflow")]
    [InlineData("changed_service")]
    [InlineData("changed_helper")]
    [InlineData("changed_switch")]
    [InlineData("malformed")]
    public void Kill_switch_pure_plan_rejects_invalid_or_unbound_inputs(string condition)
    {
        var (chain, service, helper) = KillSwitchFixture(true, false);
        switch (condition)
        {
            case "pending":
                var pending = FreshInstallSuccess();
                AddOrdinaryPair(pending, appendActive: false);
                chain = PolicyGenerationJournalV2Codec.DecodeChain(pending); break;
            case "recovery": chain = chain with { RecoveryRequired = true }; break;
            case "active_missing": chain = chain with { ActivePolicy = null }; break;
            case "generation": chain = chain with { EffectivePolicyGeneration = 99 }; break;
            case "high_water": chain = chain with { PolicyGenerationHighWater = 0 }; break;
            case "generation_overflow": chain = chain with { PolicyGenerationHighWater = ulong.MaxValue }; break;
            case "sequence_overflow": chain = chain with { JournalSequence = ulong.MaxValue }; break;
            case "changed_service": service = FlatService(true, collectionInterval: 90); break;
            case "changed_helper": helper = FlatHelper(true, approverSidsJson: "[\"S-1-5-19\"]"); break;
            case "changed_switch": helper = FlatHelper(true, killSwitch: true); break;
            case "malformed": service = [123]; break;
        }
        var plan = PolicyGenerationKillSwitchPlanner.Plan(chain, service, helper, true);
        Assert.Equal(PolicyGenerationTransitionPlanStatus.Rejected, plan.Status);
        Assert.NotEmpty(plan.Reason!);
        Assert.Null(plan.Service);
        Assert.Null(plan.Helper);
        Assert.Null(plan.TargetGeneration);
        Assert.Empty(plan.WriteOrder);
    }

    private static (PolicyGenerationJournalV2Chain Chain, byte[] Service, byte[] Helper) KillSwitchFixture(bool confirmation, bool enabled)
    {
        var service = FlatService(confirmation, killSwitch: enabled, collectionInterval: 90,
            heartbeatInterval: 120, requestTimeout: 12, enablePushover: true, enableHeartbeat: true, enableNetworkProbes: true);
        var helper = FlatHelper(confirmation, killSwitch: enabled, executionTimeout: 20,
            servicesJson: confirmation ? "[{\"id\":\"spooler\",\"serviceName\":\"Spooler\",\"enabledOperations\":[\"StartService\",\"StopService\"]}]" : "[]",
            processesJson: confirmation ? "[{\"id\":\"viewer\",\"executablePath\":\"C:\\\\Agent\\\\viewer.exe\",\"sha256\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\",\"enabled\":true}]" : "[]",
            approverSidsJson: confirmation ? "[\"S-1-5-18\"]" : "[]");
        var pair = ProjectionPair(TargetIdentity, service, helper);
        var frames = FreshInstallSuccess();
        var prior = PolicyGenerationJournalV2Codec.DecodeChain(frames).EffectivePolicyGeneration!.Value;
        var prepare = NewRecord(PolicyGenerationJournalV2RecordKind.Prepare, PolicyGenerationJournalV2RecordPurpose.PolicyChange,
            NextSequence(frames), LastHash(frames), Guid.NewGuid(), effective: prior, highWater: prior + 1,
            prior: prior, target: prior + 1, payload: pair.CanonicalPolicyPayload.ToArray(),
            service: pair.Service!.RawFileSha256, helper: pair.Helper!.RawFileSha256);
        Append(frames, prepare);
        Append(frames, CreateOrdinaryActive(frames, prepare));
        return (PolicyGenerationJournalV2Codec.DecodeChain(frames), service, helper);
    }
}
