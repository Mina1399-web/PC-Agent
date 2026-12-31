using System.Security.Principal;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Administration;

namespace HostAgent.Infrastructure.Storage;

// Pure source-only contract. No database or credential read/write, dispatcher registration,
// mutation authority, or production clearance. A future protected store must atomically
// append evidence and project the exact committed records under its transaction.
internal sealed record SecretRecoveryRequest(Guid OperationId, Guid OriginalCorrelationId,
    SecretName Name, DateTimeOffset AtUtc);

internal sealed record SecretRecoveryIntent(Guid OperationId, SecretProvisionIntent Original,
    SecurityIdentifier RecoveryActorSid, DateTimeOffset AtUtc);

internal enum SecretRecoveryVerification { NotVerified, VerifiedExistingValue }

internal sealed record SecretRecoveryReceipt(Guid OperationId, SecretProvisionIntent Original,
    SecurityIdentifier RecoveryActorSid, DateTimeOffset IntentAtUtc, DateTimeOffset AtUtc,
    SecretRecoveryVerification Verification);

internal static class SecretRecoveryContract
{
    internal const int Version = 1;

    // Confirmation and actor are supplied by the future authenticated operator boundary,
    // never deserialized from request text. The same or a distinct authorized actor may recover an attempt.
    internal static SecretRecoveryIntent? Plan(SecretProvisionIntent original, SecretProvisionTerminal? originalTerminal,
        AuthenticatedAdminActor authenticatedActor, SecretRecoveryRequest request, bool exactConfirmation)
    {
        if (!ValidOriginal(original) || originalTerminal is not (null or SecretProvisionTerminal.Indeterminate) ||
            authenticatedActor?.Sid is null || request is null || !exactConfirmation ||
            request.OperationId == Guid.Empty || request.OperationId == original.CorrelationId ||
            request.OriginalCorrelationId != original.CorrelationId || request.Name != original.Name ||
            !ValidUtc(request.AtUtc) || request.AtUtc < original.AtUtc)
            return null;
        return new(request.OperationId, original, authenticatedActor.Sid, request.AtUtc);
    }

    // Only the future verified, committed store projection may call this predicate to classify a
    // blocked attempt. It deliberately takes persisted intent and receipt separately; absence,
    // partial/duplicate history, an unknown schema, or any mismatch means no clearance.
    // Verification is a typed fact from the protected read-only boundary, not a credential/hash.
    internal static bool IsResolvedByCommittedEvidence(int schemaVersion, SecretProvisionIntent original,
        SecretProvisionTerminal? originalTerminal, IReadOnlyList<SecretRecoveryIntent> committedIntents,
        IReadOnlyList<SecretRecoveryReceipt> committedReceipts)
    {
        if (schemaVersion != Version || !ValidOriginal(original) ||
            originalTerminal is not (null or SecretProvisionTerminal.Indeterminate) ||
            committedIntents is null || committedReceipts is null ||
            committedIntents.Count != 1 || committedReceipts.Count != 1) return false;
        var intent = committedIntents[0];
        var receipt = committedReceipts[0];
        if (intent is null || receipt is null || intent.Original != original ||
            intent.OperationId == Guid.Empty || intent.OperationId == original.CorrelationId ||
            intent.RecoveryActorSid is null || !ValidUtc(intent.AtUtc) || intent.AtUtc < original.AtUtc ||
            receipt.OperationId != intent.OperationId || receipt.Original != original ||
            !Equals(receipt.RecoveryActorSid, intent.RecoveryActorSid) ||
            receipt.IntentAtUtc != intent.AtUtc || !ValidUtc(receipt.AtUtc) || receipt.AtUtc < intent.AtUtc ||
            receipt.Verification != SecretRecoveryVerification.VerifiedExistingValue)
            return false;
        return true;
    }

    private static bool ValidOriginal(SecretProvisionIntent original) =>
        original is not null && original.CorrelationId != Guid.Empty && original.ActorSid is not null &&
        Enum.IsDefined(original.Name) && ValidUtc(original.AtUtc);

    private static bool ValidUtc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;
}
