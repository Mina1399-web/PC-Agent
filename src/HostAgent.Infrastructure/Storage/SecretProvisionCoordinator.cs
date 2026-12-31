using System.Security.Principal;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Administration;

namespace HostAgent.Infrastructure.Storage;

internal enum SecretProvisionAttemptStatus { Invalid, AuditUnavailable, Blocked, Indeterminate, Verified }
internal sealed record SecretProvisionAttemptResult(SecretProvisionAttemptStatus Status, Guid? CorrelationId = null);

// Source-only orchestration seam. Not registered in the production dispatcher.
// The future trusted boundary must bind the actual authenticated actor and explicit
// exact confirmation. The write callback is the protected verified readback writer;
// this type accepts no credential value, path, digest or log.
internal sealed class SecretProvisionCoordinator(ISecretProvisionAudit audit, SecurityIdentifier serviceSid,
    Func<SecretName,CancellationToken,ValueTask> writeVerified)
{
    internal async ValueTask<SecretProvisionAttemptResult> AttemptAsync(AuthenticatedAdminActor actor,
        SecretName name, SecretName? exactConfirmedName, CancellationToken token)
    {
        if (actor?.Sid is null || !Enum.IsDefined(name) || exactConfirmedName != name ||
            token.IsCancellationRequested)
            return new(SecretProvisionAttemptStatus.Invalid);
        var intent=new SecretProvisionIntent(Guid.NewGuid(),actor.Sid,name,DateTimeOffset.UtcNow);
        try
        {
            if (!await audit.TryBeginAsync(intent,serviceSid,token))
                return new(SecretProvisionAttemptStatus.Blocked);
        }
        catch (Exception)
        {
            // Begin could have committed before the failure. No write, no automatic retry,
            // no assertion that the audit store is clear.
            return new(SecretProvisionAttemptStatus.AuditUnavailable,intent.CorrelationId);
        }

        // A durable intent now exists. Even cancellation before entering the writer
        // leaves that attempt unresolved until a matching durable terminal/recovery.
        try
        {
            token.ThrowIfCancellationRequested();
            await writeVerified(name,token);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception)
        {
            // Independent, bounded best-effort terminal. If this fails, the original
            // pending intent remains blocking. Never repeat or undo the writer.
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { _=await audit.TryFinishAsync(intent,SecretProvisionTerminal.Indeterminate,
                DateTimeOffset.UtcNow,serviceSid,timeout.Token); }
            catch (Exception) { /* Original intent remains unresolved or terminal indeterminate. */ }
            return new(SecretProvisionAttemptStatus.Indeterminate,intent.CorrelationId);
        }

        try
        {
            // Only a verified writer readback followed by durable matching terminal
            // may produce Verified. A commit error may be ambiguous: do not append
            // a second terminal or retry the credential write.
            if (await audit.TryFinishAsync(intent,SecretProvisionTerminal.Verified,DateTimeOffset.UtcNow,serviceSid,token))
                return new(SecretProvisionAttemptStatus.Verified,intent.CorrelationId);
        }
        catch (Exception) { /* Cannot attest a durable terminal. */ }
        return new(SecretProvisionAttemptStatus.Indeterminate,intent.CorrelationId);
    }
}
