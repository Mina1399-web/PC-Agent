using System.Security.Principal;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Storage;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class SecretCommandContractTests
{
    private static readonly AuthenticatedAdminActor Actor=new(new SecurityIdentifier("S-1-5-21-1-2-3-1001"));
    private static readonly AuthenticatedAdminActor Other=new(new SecurityIdentifier("S-1-5-21-1-2-3-1002"));
    private static readonly SecurityIdentifier Service=new("S-1-5-18");
    private static readonly DateTimeOffset Now=new(2026,1,1,0,0,0,TimeSpan.Zero);
    private static readonly SecretCommandScope Set=new(SecretCommandOperation.Set,SecretName.PushoverToken,null);
    private const string Synthetic="synthetic-value-not-a-credential";

    [Fact]
    public void Challenge_is_exact_actor_scope_phrase_and_single_use()
    {
        var book=new SecretCommandChallengeBook(()=>Now);
        var id=book.Issue(Actor,Set)!.Value;
        Assert.Null(book.Confirm(Other,Set,id,"SET PushoverToken"));
        Assert.NotNull(book.Confirm(Actor,Set,id,"SET PushoverToken"));
        Assert.Null(book.Confirm(Actor,Set,id,"SET PushoverToken"));
        var recovery=new SecretCommandScope(SecretCommandOperation.Recover,Set.Name,Guid.NewGuid());
        id=book.Issue(Actor,recovery)!.Value;
        Assert.Null(book.Confirm(Actor,recovery with {OriginalCorrelationId=Guid.NewGuid()},id,
            SecretCommandChallengeBook.ExpectedPhrase(recovery)!));
        Assert.Null(book.Confirm(Actor,recovery,id,SecretCommandChallengeBook.ExpectedPhrase(recovery)!));
        id=book.Issue(Actor,Set)!.Value;
        Assert.Null(book.Confirm(Actor,Set,id,"set PushoverToken"));
        Assert.Null(book.Confirm(Actor,Set,id,"SET PushoverToken"));
    }

    [Fact]
    public void Challenge_expiry_clock_regression_and_bound_fail_closed()
    {
        var now=Now;var throws=false;
        var book=new SecretCommandChallengeBook(()=>throws?throw new InvalidOperationException():now);
        var id=book.Issue(Actor,Set)!.Value;
        now=Now.AddMinutes(2);
        Assert.Null(book.Confirm(Actor,Set,id,"SET PushoverToken"));
        id=book.Issue(Actor,Set)!.Value;
        now=Now;
        Assert.Null(book.Confirm(Actor,Set,id,"SET PushoverToken"));
        now=Now.AddMinutes(3);
        for(var i=0;i<16;i++)Assert.NotNull(book.Issue(Actor,Set));
        Assert.Null(book.Issue(Actor,Set));
        throws=true;Assert.Null(book.Issue(Actor,Set));
        throws=false;now=DateTimeOffset.MaxValue;
        Assert.Null(book.Issue(Actor,Set));
    }

    [Fact]
    public async Task Set_requires_confirmation_and_only_reports_verified_after_durable_receipt()
    {
        var fake=new Audit();var book=new SecretCommandChallengeBook(()=>Now);
        using var d=new SecretCommandDispatcher(book,fake,fake,Service,new Gate(),(name,value,ct)=>
        {Assert.Equal(Synthetic,value);fake.Calls.Add("write");return ValueTask.CompletedTask;},
            (_,_,_)=>throw new InvalidOperationException(),()=>Now);
        Assert.Equal(SecretCommandStatus.Invalid,(await d.ExecuteAsync(Actor,Set,Guid.NewGuid(),"SET PushoverToken",Synthetic,default)).Status);
        Assert.Empty(fake.Calls);
        var result=await d.ExecuteAsync(Actor,Set,book.Issue(Actor,Set)!.Value,"SET PushoverToken",Synthetic,default);
        Assert.Equal(SecretCommandStatus.Verified,result.Status);
        Assert.Equal(fake.Provision!.CorrelationId,result.CorrelationId);
        Assert.Equal(Actor.Sid,fake.Provision.ActorSid);
        Assert.Equal(new[]{"begin","write","finish"},fake.Calls);
        Assert.DoesNotContain(Synthetic,result.ToString());
    }

    [Fact]
    public async Task Concurrent_same_name_is_busy_before_audit()
    {
        var fake=new Audit();var book=new SecretCommandChallengeBook(()=>Now);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var d=new SecretCommandDispatcher(book,fake,fake,Service,new Gate(),async (_,_,ct)=>
        {entered.SetResult();await finish.Task.WaitAsync(ct);},(_,_,_)=>false,()=>Now);
        var first=d.ExecuteAsync(Actor,Set,book.Issue(Actor,Set)!.Value,"SET PushoverToken",Synthetic,default).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var second=await d.ExecuteAsync(Actor,Set,book.Issue(Actor,Set)!.Value,"SET PushoverToken",Synthetic,default);
            Assert.Equal(SecretCommandStatus.Busy,second.Status);
            Assert.Equal(new[]{"begin"},fake.Calls);
        }
        finally{finish.TrySetResult();}
        Assert.Equal(SecretCommandStatus.Verified,(await first).Status);
    }

    [Theory]
    [InlineData(true,true,(int)SecretCommandStatus.RecoveryVerified)]
    [InlineData(false,true,(int)SecretCommandStatus.RecoveryNotVerified)]
    [InlineData(true,false,(int)SecretCommandStatus.Indeterminate)]
    public async Task Recovery_uses_original_from_audit_and_one_readback_without_writer(bool verified,bool durable,int status)
    {
        var fake=new Audit{Finish=durable};var book=new SecretCommandChallengeBook(()=>Now);
        var original=new SecretProvisionIntent(Guid.NewGuid(),Other.Sid,Set.Name,Now.AddSeconds(-1));
        fake.Unresolved=new(original,SecretProvisionTerminal.Indeterminate);
        var scope=new SecretCommandScope(SecretCommandOperation.Recover,Set.Name,original.CorrelationId);
        using var d=new SecretCommandDispatcher(book,fake,fake,Service,new Gate(),(_,_,_)=>throw new InvalidOperationException(),
            (name,value,ct)=>{Assert.Equal(Synthetic,value);Assert.Equal(Set.Name,name);fake.Calls.Add("readback");return verified;},()=>Now);
        var result=await d.ExecuteAsync(Actor,scope,book.Issue(Actor,scope)!.Value,SecretCommandChallengeBook.ExpectedPhrase(scope)!,Synthetic,default);
        Assert.Equal((SecretCommandStatus)status,result.Status);Assert.Equal(original.CorrelationId,result.CorrelationId);
        Assert.Equal(original,fake.Recovery!.Original);Assert.Equal(Actor.Sid,fake.Recovery.RecoveryActorSid);
        Assert.Equal(new[]{"lookup","claim","readback","receipt"},fake.Calls);
        Assert.Equal(verified?SecretRecoveryVerification.VerifiedExistingValue:SecretRecoveryVerification.NotVerified,fake.Receipt!.Verification);
        Assert.DoesNotContain(Synthetic,result.ToString());
    }

    [Fact]
    public async Task Recovery_failure_after_claim_attempts_one_blocking_receipt_and_never_retries()
    {
        var fake=new Audit();var book=new SecretCommandChallengeBook(()=>Now);
        var original=new SecretProvisionIntent(Guid.NewGuid(),Other.Sid,Set.Name,Now.AddSeconds(-1));
        fake.Unresolved=new(original,null);
        var scope=new SecretCommandScope(SecretCommandOperation.Recover,Set.Name,original.CorrelationId);
        using var d=new SecretCommandDispatcher(book,fake,fake,Service,new Gate(),(_,_,_)=>throw new InvalidOperationException(),
            (_,_,_)=>{fake.Calls.Add("readback");throw new OperationCanceledException();},()=>Now);
        var challenge=book.Issue(Actor,scope)!.Value;
        var phrase=SecretCommandChallengeBook.ExpectedPhrase(scope)!;
        Assert.Equal(SecretCommandStatus.Indeterminate,(await d.ExecuteAsync(Actor,scope,challenge,phrase,Synthetic,default)).Status);
        Assert.Equal(SecretCommandStatus.Invalid,(await d.ExecuteAsync(Actor,scope,challenge,phrase,Synthetic,default)).Status);
        Assert.Equal(new[]{"lookup","claim","readback","receipt"},fake.Calls);
        Assert.Equal(SecretRecoveryVerification.NotVerified,fake.Receipt!.Verification);
    }

    private sealed class Audit:ISecretProvisionAuditV2,ISecretRecoveryAuditV2
    {
        internal readonly List<string> Calls=[];
        internal SecretProvisionIntent? Provision;
        internal SecretRecoveryIntent? Recovery;
        internal SecretRecoveryReceipt? Receipt;
        internal UnresolvedSecretProvision? Unresolved;
        internal bool Finish=true;
        internal Action? BeforeProvisionBegin;
        public ValueTask<bool> TryBeginAsync(SecretProvisionIntent intent,SecurityIdentifier sid,CancellationToken token)
        {Assert.Equal(Service,sid);Calls.Add("begin");Provision=intent;BeforeProvisionBegin?.Invoke();return ValueTask.FromResult(true);}
        public ValueTask<bool> TryFinishAsync(SecretProvisionIntent intent,SecretProvisionTerminal terminal,DateTimeOffset at,SecurityIdentifier sid,CancellationToken token)
        {Assert.Equal(Provision,intent);Assert.Equal(Service,sid);Calls.Add("finish");return ValueTask.FromResult(Finish);}
        public ValueTask<UnresolvedSecretProvision?> ReadUnresolvedAsync(Guid id,SecretName name,SecurityIdentifier sid,CancellationToken token)
        {Assert.Equal(Service,sid);Calls.Add("lookup");return ValueTask.FromResult(Unresolved?.Original.CorrelationId==id&&Unresolved.Original.Name==name?Unresolved:null);}
        public ValueTask<bool> TryBeginAsync(SecretRecoveryIntent intent,SecurityIdentifier sid,CancellationToken token)
        {Assert.Equal(Service,sid);Calls.Add("claim");Recovery=intent;return ValueTask.FromResult(true);}
        public ValueTask<bool> TryFinishAsync(SecretRecoveryIntent intent,SecretRecoveryReceipt receipt,SecurityIdentifier sid,CancellationToken token)
        {Assert.Equal(Recovery,intent);Assert.Equal(Service,sid);Calls.Add("receipt");Receipt=receipt;return ValueTask.FromResult(Finish);}
    }
}
