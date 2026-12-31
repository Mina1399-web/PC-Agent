using System.Security.Principal;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Storage;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class SecretProvisionCoordinatorTests
{
    private static readonly SecurityIdentifier ActorSid=new("S-1-5-21-1-2-3-1001");
    private static readonly SecurityIdentifier ServiceSid=new("S-1-5-21-1-2-3-1002");
    private static readonly AuthenticatedAdminActor Actor=new(ActorSid);
    private sealed class FakeAudit : ISecretProvisionAudit
    {
        public List<string> Calls { get; }=[];
        public SecretProvisionIntent? Intent { get; private set; }
        public Func<bool> Begin { get; set; }=()=>true;
        public Func<bool> Finish { get; set; }=()=>true;
        public SecretProvisionTerminal? Terminal { get; private set; }
        public ValueTask<bool> TryBeginAsync(SecretProvisionIntent intent,SecurityIdentifier serviceSid,CancellationToken token)
        {
            Assert.Equal(ServiceSid,serviceSid);
            Calls.Add("begin");Intent=intent;
            return ValueTask.FromResult(Begin());
        }
        public ValueTask<bool> TryFinishAsync(SecretProvisionIntent intent,SecretProvisionTerminal terminal,
            DateTimeOffset atUtc,SecurityIdentifier serviceSid,CancellationToken token)
        {
            Assert.Equal(ServiceSid,serviceSid);
            Assert.Equal(Intent,intent);
            Assert.True(atUtc>=intent.AtUtc);
            Calls.Add("finish");Terminal=terminal;
            return ValueTask.FromResult(Finish());
        }
    }

    [Fact]
    public async Task Provision_coordinator_writes_only_after_intent_and_replies_verified_after_terminal()
    {
        var audit=new FakeAudit();
        var coordinator=new SecretProvisionCoordinator(audit,ServiceSid,(name,_)=>{
            Assert.Equal(SecretName.PushoverToken,name);
            Assert.Equal(new[]{"begin"},audit.Calls);
            audit.Calls.Add("writer");return ValueTask.CompletedTask;
        });
        var result=await coordinator.AttemptAsync(Actor,SecretName.PushoverToken,SecretName.PushoverToken,default);
        Assert.Equal(SecretProvisionAttemptStatus.Verified,result.Status);
        Assert.Equal(new[]{"begin","writer","finish"},audit.Calls);
        Assert.NotNull(audit.Intent);
        Assert.Equal(ActorSid,audit.Intent.ActorSid);
        Assert.NotEqual(Guid.Empty,audit.Intent.CorrelationId);
        Assert.Equal(audit.Intent.CorrelationId,result.CorrelationId);
        Assert.Equal(SecretProvisionTerminal.Verified,audit.Terminal);
    }

    [Theory]
    [InlineData("actor")]
    [InlineData("confirmation")]
    [InlineData("name")]
    [InlineData("cancel")]
    public async Task Provision_coordinator_refuses_invalid_or_unconfirmed_before_audit_and_writer(string failure)
    {
        var audit=new FakeAudit();int writes=0;
        var coordinator=new SecretProvisionCoordinator(audit,ServiceSid,(_,_)=>{writes++;return ValueTask.CompletedTask;});
        using var cts=new CancellationTokenSource();
        if(failure=="cancel")cts.Cancel();
        var result=await coordinator.AttemptAsync(failure=="actor"?null!:Actor,
            failure=="name"?(SecretName)(-1):SecretName.PushoverToken,
            failure=="confirmation"?SecretName.HeartbeatUrl:SecretName.PushoverToken,cts.Token);
        Assert.Equal(SecretProvisionAttemptStatus.Invalid,result.Status);
        Assert.Empty(audit.Calls);Assert.Equal(0,writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provision_coordinator_refused_or_uncertain_begin_never_calls_writer(bool throws)
    {
        var audit=new FakeAudit{Begin=()=>throws?throw new IOException("synthetic commit error"):false};int writes=0;
        var coordinator=new SecretProvisionCoordinator(audit,ServiceSid,(_,_)=>{writes++;return ValueTask.CompletedTask;});
        var result=await coordinator.AttemptAsync(Actor,SecretName.PushoverToken,SecretName.PushoverToken,default);
        Assert.Equal(throws?SecretProvisionAttemptStatus.AuditUnavailable:SecretProvisionAttemptStatus.Blocked,result.Status);
        Assert.Equal(new[]{"begin"},audit.Calls);Assert.Equal(0,writes);
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("cancel")]
    [InlineData("cancelBeforeWriter")]
    [InlineData("terminalThrow")]
    public async Task Provision_coordinator_ambiguous_intent_or_write_never_retries_or_replies_success(string failure)
    {
        using var cts=new CancellationTokenSource();
        var audit=new FakeAudit();
        if(failure=="cancelBeforeWriter")audit.Begin=()=>{cts.Cancel();return true;};
        if(failure=="terminalThrow")audit.Finish=()=>throw new IOException("synthetic terminal error");
        int writes=0;
        var coordinator=new SecretProvisionCoordinator(audit,ServiceSid,(_,_)=>{
            writes++;audit.Calls.Add("writer");
            if(failure=="throw"||failure=="terminalThrow")throw new IOException("synthetic write");
            cts.Cancel();return ValueTask.CompletedTask;
        });
        var result=await coordinator.AttemptAsync(Actor,SecretName.PushoverToken,SecretName.PushoverToken,cts.Token);
        Assert.Equal(SecretProvisionAttemptStatus.Indeterminate,result.Status);
        Assert.Equal(failure=="cancelBeforeWriter"?0:1,writes);
        Assert.Equal(SecretProvisionTerminal.Indeterminate,audit.Terminal);
        Assert.Equal(1,audit.Calls.Count(x=>x=="finish"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provision_coordinator_verified_writer_without_verified_terminal_is_indeterminate(bool throws)
    {
        var audit=new FakeAudit{Finish=()=>throws?throw new IOException("synthetic commit error"):false};int writes=0;
        var coordinator=new SecretProvisionCoordinator(audit,ServiceSid,(_,_)=>{writes++;return ValueTask.CompletedTask;});
        var result=await coordinator.AttemptAsync(Actor,SecretName.PushoverToken,SecretName.PushoverToken,default);
        Assert.Equal(SecretProvisionAttemptStatus.Indeterminate,result.Status);
        Assert.Equal(SecretProvisionTerminal.Verified,audit.Terminal);
        Assert.Equal(1,writes);Assert.Equal(1,audit.Calls.Count(x=>x=="finish"));
    }
}
