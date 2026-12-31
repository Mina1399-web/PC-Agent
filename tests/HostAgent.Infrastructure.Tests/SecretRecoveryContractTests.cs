using System.Security.Principal;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Storage;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class SecretRecoveryContractTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-31T12:00:00Z");
    private static readonly SecurityIdentifier OriginalActor = new("S-1-5-21-1-2-3-1001");
    private static readonly SecurityIdentifier RecoveryActor = new("S-1-5-21-1-2-3-1002");
    private static SecretProvisionIntent Original() => new(Guid.NewGuid(), OriginalActor, SecretName.PushoverToken, Now);
    private static SecretRecoveryRequest Request(SecretProvisionIntent original) =>
        new(Guid.NewGuid(), original.CorrelationId, original.Name, Now.AddSeconds(1));
    private static SecretRecoveryIntent Intent(SecretProvisionIntent original) =>
        SecretRecoveryContract.Plan(original, SecretProvisionTerminal.Indeterminate,
            new AuthenticatedAdminActor(RecoveryActor), Request(original), true)!;
    private static SecretRecoveryReceipt Receipt(SecretRecoveryIntent intent) =>
        new(intent.OperationId, intent.Original, intent.RecoveryActorSid, intent.AtUtc,
            intent.AtUtc.AddSeconds(1), SecretRecoveryVerification.VerifiedExistingValue);

    [Fact]
    public void Recovery_plan_preserves_original_and_distinct_authenticated_actor()
    {
        var original=Original(); var request=Request(original);
        var intent=SecretRecoveryContract.Plan(original,SecretProvisionTerminal.Indeterminate,new AuthenticatedAdminActor(RecoveryActor),request,true);
        Assert.NotNull(intent);
        Assert.Equal(original,intent.Original);
        Assert.Equal(RecoveryActor,intent.RecoveryActorSid);
        Assert.Equal(request.OperationId,intent.OperationId);
        Assert.NotEqual(original.ActorSid,intent.RecoveryActorSid);
        Assert.NotNull(SecretRecoveryContract.Plan(original,null,new AuthenticatedAdminActor(RecoveryActor),request,true));
    }

    [Fact]
    public void Recovery_plan_allows_same_actor_only_with_new_authenticated_confirmation()
    {
        var original=Original();var request=Request(original);var actor=new AuthenticatedAdminActor(OriginalActor);
        Assert.Null(SecretRecoveryContract.Plan(original,null,actor,request,false));
        var intent=SecretRecoveryContract.Plan(original,null,actor,request,true);
        Assert.NotNull(intent);
        Assert.Equal(OriginalActor,intent.RecoveryActorSid);
        Assert.NotEqual(original.CorrelationId,intent.OperationId);
        Assert.True(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[Receipt(intent)]));
    }

    [Fact]
    public void Recovery_plan_rejects_missing_confirmation_actor_and_wrong_target()
    {
        var original=Original();var request=Request(original);var actor=new AuthenticatedAdminActor(RecoveryActor);
        Assert.Null(SecretRecoveryContract.Plan(original,null,actor,request,false));
        Assert.Null(SecretRecoveryContract.Plan(original,null,null!,request,true));
        Assert.Null(SecretRecoveryContract.Plan(original,null,actor,request with { OriginalCorrelationId=Guid.NewGuid() },true));
        Assert.Null(SecretRecoveryContract.Plan(original,null,actor,request with { Name=SecretName.HeartbeatUrl },true));
        Assert.Null(SecretRecoveryContract.Plan(original,null,actor,request with { OperationId=original.CorrelationId },true));
        Assert.Null(SecretRecoveryContract.Plan(original,null,actor,request with { AtUtc=Now.AddSeconds(-1) },true));
        Assert.Null(SecretRecoveryContract.Plan(original,SecretProvisionTerminal.Verified,actor,request,true));
    }

    [Fact]
    public void Recovery_projection_only_resolves_exact_committed_verified_pair()
    {
        var original=Original();var intent=Intent(original);var receipt=Receipt(intent);
        Assert.True(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,SecretProvisionTerminal.Indeterminate,[intent],[receipt]));
        Assert.True(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[receipt]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,SecretProvisionTerminal.Verified,[intent],[receipt]));
        Assert.Equal(OriginalActor,original.ActorSid);
        Assert.Equal(Now,original.AtUtc);
    }

    [Fact]
    public void Recovery_projection_fails_closed_for_partial_duplicate_unverified_or_unknown_history()
    {
        var original=Original();var intent=Intent(original);var receipt=Receipt(intent);
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[],[]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[],[receipt]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent,intent],[receipt]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[receipt,receipt]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[receipt with { Verification=SecretRecoveryVerification.NotVerified }]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(2,original,null,[intent],[receipt]));
    }

    [Fact]
    public void Recovery_projection_cannot_clear_different_name_operation_actor_or_original_attempt()
    {
        var original=Original();var intent=Intent(original);var receipt=Receipt(intent);
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original with {Name=SecretName.HeartbeatUrl},null,[intent],[receipt]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[receipt with {OperationId=Guid.NewGuid()}]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[receipt with {RecoveryActorSid=OriginalActor}]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[receipt with {Original=original with {CorrelationId=Guid.NewGuid()}}]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[receipt with {Original=original with {ActorSid=RecoveryActor}}]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[receipt with {Original=original with {AtUtc=Now.AddSeconds(-1)}}]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[receipt with {AtUtc=Now}]));
        Assert.False(SecretRecoveryContract.IsResolvedByCommittedEvidence(1,original,null,[intent],[receipt with {IntentAtUtc=Now}]));
    }
}
