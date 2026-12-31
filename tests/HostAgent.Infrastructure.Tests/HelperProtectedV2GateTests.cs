using System.Collections.Immutable;
using HostAgent.Core.Models.Remediation;
using HostAgent.Core.Policy;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Fact]
    public void Protected_v2_gate_accepts_exact_active_pair_after_two_captures_and_identity_checks()
    {
        using var root=new ProtectedPolicyDirectory();
        var capture=new HelperProtectedPolicyCapture(StableDiagnosticCapture(),null);
        int reads=0,verifies=0;
        var gate=new PolicyGenerationHelperDispatchGate(root.Path,root.ServiceSid,
            ()=>{reads++;return capture;},expected=>{verifies++;return expected==TargetIdentity;});
        var result=gate.Acquire();
        Assert.Equal(HelperPolicyGenerationGateStatus.Authorized,result.Status);
        using var lease=Assert.IsType<HelperPolicyGenerationDispatchLease>(result.Lease);
        Assert.Equal(1UL,lease.Snapshot.EffectiveGeneration);
        Assert.Equal(2,reads);Assert.Equal(2,verifies);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("secondmissing")]
    [InlineData("marker")]
    [InlineData("markerdrift")]
    [InlineData("identity")]
    [InlineData("identitydrift")]
    [InlineData("v3")]
    [InlineData("legacy")]
    [InlineData("torn")]
    [InlineData("pending")]
    [InlineData("projection")]
    [InlineData("acl")]
    [InlineData("throw")]
    public async Task Protected_v2_gate_denies_without_executor_when_capture_or_authority_unproven(string failure)
    {
        using var root=new ProtectedPolicyDirectory();
        var content=DiagnosticFreshContent();
        if(failure=="v3")
        {
            var (frames,anchor,prepare)=V3SuffixFixture();
            var p=PolicyGenerationJournalV3SyntheticSuffix.Encode(prepare);
            var a=PolicyGenerationJournalV3SyntheticSuffix.Encode(V3Commit(prepare,p));
            content=content with {Journal=frames.Append(anchor).Append(p).Append(a).SelectMany(x=>x).ToImmutableArray(),
                Service=FlatService(killSwitch:true).ToImmutableArray(),Helper=FlatHelper(killSwitch:true).ToImmutableArray()};
        }
        if(failure=="legacy")
            content=content with {Journal=PolicyGenerationJournalCodec.Encode(new PolicyGenerationJournalRecord(1,1,ZeroHash,
                PolicyGenerationRecordType.Active,Guid.NewGuid(),InitialPayload)).ToImmutableArray()};
        if(failure=="torn")content=content with {Journal=content.Journal.RemoveAt(content.Journal.Length-1)};
        if(failure=="pending")
        {
            var frames=FreshInstallSuccess();AddOrdinaryPair(frames,appendActive:false);
            content=content with {Journal=frames.SelectMany(x=>x).ToImmutableArray()};
        }
        if(failure=="projection")content=content with {Helper=FlatHelper(executionTimeout:14).ToImmutableArray()};
        var evidence=EpochCapture(content);
        var first=new HelperProtectedPolicyCapture(evidence,failure=="marker"?MarkerStamp(evidence):null);
        var second=failure=="markerdrift"?new HelperProtectedPolicyCapture(evidence,MarkerStamp(evidence)):first;
        if(failure=="acl")
        {
            var drift=evidence.Before with {Service=evidence.Before.Service with {SecurityDescriptorSha256=Hash("different-acl")}};
            second=new(evidence with {Before=drift,After=drift},null);
        }
        int reads=0,verifies=0;
        HelperProtectedPolicyCapture? Capture()
        {
            reads++;
            if(failure=="throw")throw new System.ComponentModel.Win32Exception(5);
            if(failure=="missing" || (failure=="secondmissing" && reads==2))return null;
            return reads==1?first:second;
        }
        bool Verify(InstallerBinaryIdentity expected)
        {
            verifies++;
            return expected==TargetIdentity && failure!="identity" && !(failure=="identitydrift" && verifies==2);
        }
        var gate=new PolicyGenerationHelperDispatchGate(root.Path,root.ServiceSid,Capture,Verify);
        await using var harness=new Task3Fixture();
        var dispatcher=new HelperDispatcher(harness.Journal,harness.Executor,new PolicyEngine(),gate);
        var response=await dispatcher.ExecuteAsync(Task3Fixture.Request(),Task3Fixture.CallerSid,default);
        Assert.Equal(HelperResult.Denied,response.Result);
        Assert.Equal(0,harness.Executor.Calls);
        Assert.StartsWith("policy_generation_",response.Code);
    }
}
