using System.Security.Principal;
using System.Text;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Storage;

namespace HostAgent.Infrastructure.Administration;

internal enum SecretCommandOperation { Set, Recover }
internal sealed record SecretCommandScope(SecretCommandOperation Operation,SecretName Name,Guid? OriginalCorrelationId);
internal sealed record SecretCommandConfirmation(AuthenticatedAdminActor Actor,SecretCommandScope Scope);
internal enum SecretCommandStatus { Invalid, Busy, AuditUnavailable, Blocked, Indeterminate, Verified, RecoveryVerified, RecoveryNotVerified, ActivationRequired }
internal sealed record SecretCommandReply(SecretCommandStatus Status,Guid? CorrelationId=null);

// Test-only server-issued confirmation contract; no credential is accepted or stored here.
// The caller must pass the actual internal AdminPipe context, never a wire-supplied actor.
internal sealed class SecretCommandChallengeBook(Func<DateTimeOffset> utcNow)
{
    private sealed record Challenge(SecurityIdentifier Actor,SecretCommandScope Scope,DateTimeOffset ExpiresAtUtc);
    private readonly Dictionary<Guid,Challenge> _pending=[];
    private readonly object _gate=new();
    private DateTimeOffset? _highWater;
    private const int MaximumPending=16;
    private static readonly TimeSpan Lifetime=TimeSpan.FromMinutes(2);

    internal Guid? Issue(AuthenticatedAdminActor actor,SecretCommandScope scope)
    {
        if(actor?.Sid is null||!ValidScope(scope))return null;
        lock(_gate)
        {
            if(!ReadClock(out var now))return null;
            foreach(var expired in _pending.Where(x=>x.Value.ExpiresAtUtc<=now).Select(x=>x.Key).ToArray())
                _pending.Remove(expired);
            if(_pending.Count>=MaximumPending)return null;
            var id=Guid.NewGuid();
            _pending.Add(id,new(actor.Sid,scope,now+Lifetime));
            return id;
        }
    }

    internal SecretCommandConfirmation? Confirm(AuthenticatedAdminActor actor,SecretCommandScope scope,
        Guid challengeId,string phrase)
    {
        if(actor?.Sid is null||!ValidScope(scope)||challengeId==Guid.Empty)return null;
        lock(_gate)
        {
            if(!ReadClock(out var now)||!_pending.TryGetValue(challengeId,out var challenge))return null;
            if(!challenge.Actor.Equals(actor.Sid))return null;
            _pending.Remove(challengeId); // authenticated owner has only one attempt at this exact challenge
            if(challenge.ExpiresAtUtc<=now||challenge.Scope!=scope||
                !string.Equals(phrase,ExpectedPhrase(scope),StringComparison.Ordinal))return null;
            return new(actor,scope);
        }
    }

    internal static string? ExpectedPhrase(SecretCommandScope scope)=>!ValidScope(scope)?null:
        scope.Operation==SecretCommandOperation.Set?$"SET {scope.Name}":$"RECOVER {scope.Name} {scope.OriginalCorrelationId!.Value:D}";

    private static bool ValidScope(SecretCommandScope scope)=>scope is not null&&Enum.IsDefined(scope.Operation)&&Enum.IsDefined(scope.Name)&&
        (scope.Operation==SecretCommandOperation.Set?scope.OriginalCorrelationId is null:
            scope.OriginalCorrelationId is { } id&&id!=Guid.Empty);
    private bool ReadClock(out DateTimeOffset now)
    {
        try { now=utcNow(); } catch(Exception) { now=default;_pending.Clear();return false; }
        if(now<=DateTimeOffset.UnixEpoch||now>DateTimeOffset.MaxValue-Lifetime||now.Offset!=TimeSpan.Zero||(_highWater is { } high&&now<high))
        {_pending.Clear();return false;}
        _highWater=now;return true;
    }
}

// Source/test-only dispatcher. Not registered with ServiceAdministration or any live pipe.
// The per-name service-instance gate covers durable intent/claim, one writer/readback,
// and the matching terminal commit. The V2 DB unresolved guard also serializes other
// compliant instances. A pre-audit/legacy writer must be excluded by production activation.
internal sealed class SecretCommandDispatcher : IDisposable
{
    private readonly SecretCommandChallengeBook _challenges;
    private readonly ISecretProvisionAuditV2 _provision;
    private readonly ISecretRecoveryAuditV2 _recovery;
    private readonly SecurityIdentifier _serviceSid;
    private readonly ISecretCommandActivationGate _activation;
    private readonly Func<SecretName,string,CancellationToken,ValueTask> _writeVerified;
    private readonly Func<SecretName,string,CancellationToken,bool> _verifyExisting;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Dictionary<SecretName,SemaphoreSlim> _gates=Enum.GetValues<SecretName>().ToDictionary(x=>x,_=>new SemaphoreSlim(1,1));

    internal SecretCommandDispatcher(SecretCommandChallengeBook challenges,ISecretProvisionAuditV2 provision,
        ISecretRecoveryAuditV2 recovery,SecurityIdentifier serviceSid,ISecretCommandActivationGate activation,
        Func<SecretName,string,CancellationToken,ValueTask> writeVerified,
        Func<SecretName,string,CancellationToken,bool> verifyExisting,Func<DateTimeOffset> utcNow)
    {
        _challenges=challenges;_provision=provision;_recovery=recovery;_serviceSid=serviceSid;_activation=activation??throw new ArgumentNullException(nameof(activation));
        _writeVerified=writeVerified;_verifyExisting=verifyExisting;_utcNow=utcNow;
    }

    internal async ValueTask<Guid?> IssueChallengeAsync(AuthenticatedAdminActor actor,SecretCommandScope scope,CancellationToken token)
    {
        if(actor?.Sid is null||!await ActiveAsync(token))return null;
        return _challenges.Issue(actor,scope);
    }

    private async ValueTask<bool> ActiveAsync(CancellationToken token)
    {
        try{return !token.IsCancellationRequested&&await _activation.IsActiveAsync(token)&&!token.IsCancellationRequested;}
        catch(Exception){return false;}
    }

    private async ValueTask RequireActiveAsync(CancellationToken token)
    {
        if(!await ActiveAsync(token))throw new InvalidOperationException("secret_activation_required");
    }

    internal async ValueTask<SecretCommandReply> ExecuteAsync(AuthenticatedAdminActor actor,SecretCommandScope scope,
        Guid challengeId,string phrase,string maskedValue,CancellationToken token)
    {
        // This method never serializes the input, includes it in a result, or logs it.
        var confirmation=_challenges.Confirm(actor,scope,challengeId,phrase);
        if(confirmation is null||token.IsCancellationRequested||string.IsNullOrWhiteSpace(maskedValue)||
            Encoding.UTF8.GetByteCount(maskedValue)>4096)return new(SecretCommandStatus.Invalid);
        var gate=_gates[confirmation.Scope.Name];
        try
        {
            if(!await gate.WaitAsync(0,token))return new(SecretCommandStatus.Busy);
        }
        catch(OperationCanceledException){return new(SecretCommandStatus.Invalid);}
        try
        {
            if(!await ActiveAsync(token))return new(SecretCommandStatus.ActivationRequired);
            return confirmation.Scope.Operation==SecretCommandOperation.Set
                ?await SetAsync(confirmation,maskedValue,token)
                :await RecoverAsync(confirmation,maskedValue,token);
        }
        finally{gate.Release();}
    }

    private async ValueTask<SecretCommandReply> SetAsync(SecretCommandConfirmation confirmed,string value,CancellationToken token)
    {
        var coordinator=new SecretProvisionCoordinator(new ProvisionV2Adapter(_provision),_serviceSid,
            async (name,cancel)=>{await RequireActiveAsync(cancel);await _writeVerified(name,value,cancel);await RequireActiveAsync(cancel);});
        var result=await coordinator.AttemptAsync(confirmed.Actor,confirmed.Scope.Name,confirmed.Scope.Name,token);
        var status=result.Status switch
        {
            SecretProvisionAttemptStatus.Verified=>SecretCommandStatus.Verified,
            SecretProvisionAttemptStatus.Indeterminate=>SecretCommandStatus.Indeterminate,
            SecretProvisionAttemptStatus.Blocked=>SecretCommandStatus.Blocked,
            SecretProvisionAttemptStatus.AuditUnavailable=>SecretCommandStatus.AuditUnavailable,
            _=>SecretCommandStatus.Invalid
        };
        return new(status,result.CorrelationId);
    }

    private async ValueTask<SecretCommandReply> RecoverAsync(SecretCommandConfirmation confirmed,string value,CancellationToken token)
    {
        var id=confirmed.Scope.OriginalCorrelationId!.Value;
        SecretRecoveryIntent? intent;
        try
        {
            var original=await _recovery.ReadUnresolvedAsync(id,confirmed.Scope.Name,_serviceSid,token);
            if(original is null)return new(SecretCommandStatus.Blocked,id);
            intent=SecretRecoveryContract.Plan(original.Original,original.Terminal,confirmed.Actor,
                new(Guid.NewGuid(),id,confirmed.Scope.Name,_utcNow()),true);
            if(intent is null)return new(SecretCommandStatus.Blocked,id);
            if(!await _recovery.TryBeginAsync(intent,_serviceSid,token))return new(SecretCommandStatus.Blocked,id);
        }
        catch(Exception){return new(SecretCommandStatus.AuditUnavailable,id);}

        // A durable recovery intent now owns the name. Verification is read-only and
        // performed at most once while the same per-name gate is held through receipt.
        SecretRecoveryVerification verification;
        try
        {
            token.ThrowIfCancellationRequested();
            await RequireActiveAsync(token);
            verification=_verifyExisting(confirmed.Scope.Name,value,token)
                ?SecretRecoveryVerification.VerifiedExistingValue:SecretRecoveryVerification.NotVerified;
            await RequireActiveAsync(token);
            token.ThrowIfCancellationRequested();
        }
        catch(Exception)
        {
            // The verification could have been interrupted; do not attest success.
            // One bounded best-effort matching terminal remains blocking. If the
            // commit is ambiguous, the original durable claim also blocks.
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                var uncertain=new SecretRecoveryReceipt(intent.OperationId,intent.Original,intent.RecoveryActorSid,
                    intent.AtUtc,_utcNow(),SecretRecoveryVerification.NotVerified);
                _=await _recovery.TryFinishAsync(intent,uncertain,_serviceSid,timeout.Token);
            }
            catch(Exception){ /* Pending claim remains blocking; no retry. */ }
            return new(SecretCommandStatus.Indeterminate,id);
        }
        try
        {
            var receipt=new SecretRecoveryReceipt(intent.OperationId,intent.Original,intent.RecoveryActorSid,intent.AtUtc,
                _utcNow(),verification);
            if(!await _recovery.TryFinishAsync(intent,receipt,_serviceSid,token))
                return new(SecretCommandStatus.Indeterminate,id);
            return new(verification==SecretRecoveryVerification.VerifiedExistingValue
                ?SecretCommandStatus.RecoveryVerified:SecretCommandStatus.RecoveryNotVerified,id);
        }
        catch(Exception){return new(SecretCommandStatus.Indeterminate,id);}
    }

    public void Dispose()
    {foreach(var gate in _gates.Values)gate.Dispose();}

    private sealed class ProvisionV2Adapter(ISecretProvisionAuditV2 inner):ISecretProvisionAudit
    {
        public ValueTask<bool> TryBeginAsync(SecretProvisionIntent intent,SecurityIdentifier serviceSid,CancellationToken token)=>
            inner.TryBeginAsync(intent,serviceSid,token);
        public ValueTask<bool> TryFinishAsync(SecretProvisionIntent intent,SecretProvisionTerminal terminal,DateTimeOffset atUtc,
            SecurityIdentifier serviceSid,CancellationToken token)=>inner.TryFinishAsync(intent,terminal,atUtc,serviceSid,token);
    }
}
