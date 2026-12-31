using System.Security.Principal;
using System.Text;
using System.Text.Json;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Infrastructure.Storage;

namespace HostAgent.Infrastructure.Administration;

internal interface ISecretCommandActivationGate
{
    ValueTask<bool> IsActiveAsync(CancellationToken token);
}

// The future trusted post-MSI observer must produce the installation tuple
// from real installed identity and committed-operation evidence. No wire value
// or client assertion reaches this gate, and it cannot migrate the store.
internal sealed class ObservedSecretCommandActivationGate(SqliteHostAgentStore store,SecurityIdentifier serviceSid,
    Func<CancellationToken,ValueTask<CommittedSecretWriterInstallation?>> observe):ISecretCommandActivationGate
{
    public async ValueTask<bool> IsActiveAsync(CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var installation=await observe(token);
            return installation is not null&&await store.HasExactSecretAuditActivationAsync(installation,serviceSid,token);
        }
        catch(Exception){return false;}
    }
}

internal sealed record SecretWireCommand(SecretCommandScope Scope,Guid? ChallengeId,string? Phrase,string? Value);

internal static class SecretCommandWire
{
    internal const string Challenge="secret-command-challenge",Execute="secret-command-execute";

    internal static SecretWireCommand Parse(string command,JsonElement body)
    {
        if(command==Challenge)HelperProtocol.Exact(body,"operation","name","originalCorrelationId");
        else if(command==Execute)HelperProtocol.Exact(body,"operation","name","originalCorrelationId","challengeId","typedConfirmation","value");
        else throw Invalid();
        var operation=body.GetProperty("operation").GetString() switch
        { "set"=>SecretCommandOperation.Set,"recover"=>SecretCommandOperation.Recover,_=>throw Invalid() };
        var nameText=body.GetProperty("name").GetString();
        if(!Enum.TryParse<SecretName>(nameText,false,out var name)||!Enum.IsDefined(name)||name.ToString()!=nameText)
            throw Invalid();
        var original=body.GetProperty("originalCorrelationId");
        Guid? originalId=operation==SecretCommandOperation.Set
            ?original.ValueKind==JsonValueKind.Null?null:throw Invalid():ReadId(original);
        var scope=new SecretCommandScope(operation,name,originalId);
        if(command==Challenge)return new(scope,null,null,null);
        var challengeId=ReadId(body.GetProperty("challengeId"));
        var phrase=body.GetProperty("typedConfirmation").GetString();
        var value=body.GetProperty("value").GetString();
        if(phrase is null||phrase.Length>96||string.IsNullOrWhiteSpace(value)||Encoding.UTF8.GetByteCount(value)>4096)
            throw Invalid();
        return new(scope,challengeId,phrase,value);
    }

    private static Guid ReadId(JsonElement field)
    {
        var value=field.GetString();
        return Guid.TryParseExact(value,"D",out var id)&&id!=Guid.Empty&&id.ToString("D")==value?id:throw Invalid();
    }
    private static InvalidDataException Invalid()=>new("control_invalid_request");
}

// Source-only wire adapter; deliberately not installed in ServiceAdministration.
// Its caller must pass the actual server-authenticated actor context; the wire
// contains no actor SID, privilege, confirmation boolean or activation evidence.
// All outcomes are closed codes/correlation or challenge ID/phrase only, never
// secret, exception text, receipt content, account, URL, hash or underlying path.
internal sealed class SecretCommandWireAdapter(SecretCommandDispatcher dispatcher)
{
    internal async ValueTask<byte[]> DispatchAsync(AuthenticatedAdminActor actor,byte[] payload,CancellationToken token)
    {
        try
        {
            if(actor?.Sid is null||token.IsCancellationRequested)return AdminProtocol.Reply(false,"control_request_rejected");
            var message=AdminProtocol.Parse(payload);
            if(message.Command is not (SecretCommandWire.Challenge or SecretCommandWire.Execute))
                return AdminProtocol.Reply(false,"control_request_rejected");
            var request=SecretCommandWire.Parse(message.Command,message.Body);
            if(message.Command==SecretCommandWire.Challenge)
            {
                var challenge=await dispatcher.IssueChallengeAsync(actor,request.Scope,token);
                return challenge is { } id
                    ?AdminProtocol.Reply(true,"secret_confirmation_required",new{challengeId=id.ToString("D"),
                        typedConfirmation=SecretCommandChallengeBook.ExpectedPhrase(request.Scope)})
                    :AdminProtocol.Reply(false,"secret_challenge_unavailable");
            }
            var result=await dispatcher.ExecuteAsync(actor,request.Scope,request.ChallengeId!.Value,
                request.Phrase!,request.Value!,token);
            var (ok,code)=result.Status switch
            {
                SecretCommandStatus.Verified=>(true,"secret_verified"),
                SecretCommandStatus.RecoveryVerified=>(true,"secret_recovery_verified"),
                SecretCommandStatus.RecoveryNotVerified=>(false,"secret_recovery_not_verified"),
                SecretCommandStatus.Busy=>(false,"secret_busy"),
                SecretCommandStatus.AuditUnavailable=>(false,"secret_audit_unavailable"),
                SecretCommandStatus.Blocked=>(false,"secret_blocked"),
                SecretCommandStatus.Indeterminate=>(false,"secret_indeterminate"),
                SecretCommandStatus.ActivationRequired=>(false,"secret_activation_required"),
                _=>(false,"control_request_rejected")
            };
            return AdminProtocol.Reply(ok,code,result.CorrelationId is { } correlation?new{correlationId=correlation.ToString("D")}:null);
        }
        catch(Exception){return AdminProtocol.Reply(false,"control_request_rejected");}
    }
}
