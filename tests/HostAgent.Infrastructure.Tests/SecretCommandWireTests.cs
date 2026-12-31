using System.Security.Principal;
using System.Text;
using System.Text.Json;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class SecretCommandContractTests
{
    private sealed class Gate:ISecretCommandActivationGate
    {
        internal bool Active=true;
        public ValueTask<bool> IsActiveAsync(CancellationToken token)=>ValueTask.FromResult(Active&&!token.IsCancellationRequested);
    }

    private static byte[] Challenge(string operation="set",Guid? original=null)=>
        AdminProtocol.Request(SecretCommandWire.Challenge,new{operation,name=Set.Name.ToString(),originalCorrelationId=original?.ToString("D")});

    private static byte[] Submit(Guid id,string phrase,string operation="set",Guid? original=null)=>
        AdminProtocol.Request(SecretCommandWire.Execute,new{operation,name=Set.Name.ToString(),originalCorrelationId=original?.ToString("D"),
            challengeId=id.ToString("D"),typedConfirmation=phrase,value=Synthetic});

    private static JsonDocument Response(byte[] bytes)
    {
        Assert.DoesNotContain(Synthetic,Encoding.UTF8.GetString(bytes));
        Assert.DoesNotContain(Actor.Sid.Value,Encoding.UTF8.GetString(bytes));
        return JsonDocument.Parse(bytes);
    }

    [Fact]
    public async Task Admin_route_requires_authenticated_challenge_and_never_activates_on_execute()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        using var remediation=new HostAgent.Service.RemediationCoordinator(fixture.Store,fixture.Helper,new(),TimeProvider.System);
        var fake=new Audit();var book=new SecretCommandChallengeBook(()=>Now);var gate=new Gate();
        var activationCalls=0;var allowActivation=false;
        using var d=new SecretCommandDispatcher(book,fake,fake,Service,gate,(name,value,ct)=>
        {fake.Calls.Add("write");return ValueTask.CompletedTask;},(_,_,_)=>false,()=>Now);
        var dispatcher=new HostAgent.Service.AdminDispatcher(fixture.Store,remediation,new(),new(),new SecretCommandWireAdapter(d),
            _=>{activationCalls++;return allowActivation;});
        using(var unauth=Response(await dispatcher.DispatchAsync(Challenge(),default)))
            Assert.False(unauth.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(0,activationCalls);
        using(var refused=Response(await dispatcher.DispatchAuthenticatedAsync(Actor,Challenge(),default)))
            Assert.Equal("secret_activation_required",refused.RootElement.GetProperty("code").GetString());
        Assert.Equal(1,activationCalls);Assert.Empty(fake.Calls);
        allowActivation=true;
        using var prepared=Response(await dispatcher.DispatchAuthenticatedAsync(Actor,Challenge(),default));
        var id=prepared.RootElement.GetProperty("data").GetProperty("challengeId").GetGuid();
        Assert.Equal(2,activationCalls);
        using(var legacy=Response(await dispatcher.DispatchAuthenticatedAsync(Actor,AdminProtocol.Request("secret-set",
            new{name=Set.Name.ToString(),value=Synthetic}),default)))
            Assert.False(legacy.RootElement.GetProperty("ok").GetBoolean());
        using(var wrong=Response(await dispatcher.DispatchAuthenticatedAsync(Other,Submit(id,"SET PushoverToken"),default)))
            Assert.False(wrong.RootElement.GetProperty("ok").GetBoolean());
        using(var correct=Response(await dispatcher.DispatchAuthenticatedAsync(Actor,Submit(id,"SET PushoverToken"),default)))
            Assert.Equal("secret_verified",correct.RootElement.GetProperty("code").GetString());
        Assert.Equal(2,activationCalls);Assert.Equal(new[]{"begin","write","finish"},fake.Calls);
    }

    [Fact]
    public async Task Wire_exact_authenticated_challenge_requires_activation_and_never_uses_legacy_route()
    {
        var fake=new Audit();var book=new SecretCommandChallengeBook(()=>Now);var gate=new Gate{Active=false};
        using var d=new SecretCommandDispatcher(book,fake,fake,Service,gate,(name,value,ct)=>
        {fake.Calls.Add("write");return ValueTask.CompletedTask;},(_,_,_)=>false,()=>Now);
        var wire=new SecretCommandWireAdapter(d);
        using(var response=Response(await wire.DispatchAsync(Actor,Challenge(),default)))
            Assert.Equal("secret_challenge_unavailable",response.RootElement.GetProperty("code").GetString());
        Assert.Empty(fake.Calls);gate.Active=true;
        using(var response=Response(await wire.DispatchAsync(Actor,AdminProtocol.Request("secret-set",new{name=Set.Name.ToString(),value=Synthetic}),default)))
            Assert.Equal("control_request_rejected",response.RootElement.GetProperty("code").GetString());
        using var prepared=Response(await wire.DispatchAsync(Actor,Challenge(),default));
        var data=prepared.RootElement.GetProperty("data");
        var id=data.GetProperty("challengeId").GetGuid();var phrase=data.GetProperty("typedConfirmation").GetString()!;
        Assert.Equal("SET PushoverToken",phrase);
        using(var denied=Response(await wire.DispatchAsync(Other,Submit(id,phrase),default)))
            Assert.False(denied.RootElement.GetProperty("ok").GetBoolean());
        Assert.Empty(fake.Calls);
        using(var accepted=Response(await wire.DispatchAsync(Actor,Submit(id,phrase),default)))
            Assert.Equal("secret_verified",accepted.RootElement.GetProperty("code").GetString());
        Assert.Equal(new[]{"begin","write","finish"},fake.Calls);
        using(var replay=Response(await wire.DispatchAsync(Actor,Submit(id,phrase),default)))
            Assert.False(replay.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(new[]{"begin","write","finish"},fake.Calls);
    }

    [Fact]
    public async Task Activation_loss_after_confirmation_or_durable_intent_refuses_writer_and_consumes_nonce()
    {
        var fake=new Audit();var book=new SecretCommandChallengeBook(()=>Now);var gate=new Gate();
        using var d=new SecretCommandDispatcher(book,fake,fake,Service,gate,(name,value,ct)=>
        {fake.Calls.Add("write");return ValueTask.CompletedTask;},(_,_,_)=>false,()=>Now);
        var wire=new SecretCommandWireAdapter(d);
        using var first=Response(await wire.DispatchAsync(Actor,Challenge(),default));
        var id=first.RootElement.GetProperty("data").GetProperty("challengeId").GetGuid();
        gate.Active=false;
        using(var refused=Response(await wire.DispatchAsync(Actor,Submit(id,"SET PushoverToken"),default)))
            Assert.Equal("secret_activation_required",refused.RootElement.GetProperty("code").GetString());
        Assert.Empty(fake.Calls);gate.Active=true;
        using(var replay=Response(await wire.DispatchAsync(Actor,Submit(id,"SET PushoverToken"),default)))
            Assert.False(replay.RootElement.GetProperty("ok").GetBoolean());
        using var second=Response(await wire.DispatchAsync(Actor,Challenge(),default));
        id=second.RootElement.GetProperty("data").GetProperty("challengeId").GetGuid();
        fake.BeforeProvisionBegin=()=>gate.Active=false;
        using(var interrupted=Response(await wire.DispatchAsync(Actor,Submit(id,"SET PushoverToken"),default)))
            Assert.Equal("secret_indeterminate",interrupted.RootElement.GetProperty("code").GetString());
        Assert.Equal(new[]{"begin","finish"},fake.Calls);
    }

    [Theory]
    [InlineData("{\"operation\":\"set\",\"name\":\"PushoverToken\",\"originalCorrelationId\":null,\"actor\":\"spoof\"}")]
    [InlineData("{\"operation\":\"set\",\"name\":\"PushoverToken\",\"originalCorrelationId\":null,\"name\":\"PushoverUser\"}")]
    [InlineData("{\"operation\":\"set\",\"name\":\"PushoverToken\",\"originalCorrelationId\":\"00000000-0000-0000-0000-000000000001\"}")]
    [InlineData("{\"operation\":\"recover\",\"name\":\"PushoverToken\",\"originalCorrelationId\":null}")]
    [InlineData("{\"operation\":\"SET\",\"name\":\"PushoverToken\",\"originalCorrelationId\":null}")]
    public void Wire_rejects_spoofing_duplicate_fields_or_wrong_exact_scope(string body)
    {
        var bytes=Encoding.UTF8.GetBytes("{\"version\":1,\"command\":\"secret-command-challenge\",\"body\":"+body+"}");
        Assert.Throws<InvalidDataException>(()=>AdminProtocol.Parse(bytes));
    }

    [Fact]
    public void Wire_rejects_execute_without_exact_shape_and_never_accepts_client_activation_or_actor()
    {
        var id=Guid.NewGuid();
        Assert.Throws<InvalidDataException>(()=>AdminProtocol.Request(SecretCommandWire.Execute,
            new{operation="set",name="PushoverToken",originalCorrelationId=(string?)null,challengeId=id.ToString("D"),
                typedConfirmation="SET PushoverToken",value=Synthetic,activation=true}));
        Assert.Throws<InvalidDataException>(()=>AdminProtocol.Request(SecretCommandWire.Execute,
            new{operation="set",name="PushoverToken",originalCorrelationId=(string?)null,challengeId=id.ToString("D"),
                typedConfirmation="SET PushoverToken",value=Synthetic,actorSid=Actor.Sid.Value}));
    }
}
