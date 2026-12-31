using System.Security.Principal;
using HostAgent.Core.Contracts;
using Microsoft.Data.Sqlite;

namespace HostAgent.Infrastructure.Storage;

// Intentionally separate: V1 interface continues to reject migrated schema.
// Future actor/receipt consumer must be separately reviewed and installed; no
// automatic migration, registration, credential verification or clearance here.
internal interface ISecretProvisionAuditV2
{
    ValueTask<bool> TryBeginAsync(SecretProvisionIntent intent,SecurityIdentifier serviceSid,CancellationToken token);
    ValueTask<bool> TryFinishAsync(SecretProvisionIntent intent,SecretProvisionTerminal terminal,DateTimeOffset atUtc,
        SecurityIdentifier serviceSid,CancellationToken token);
}
internal sealed record UnresolvedSecretProvision(SecretProvisionIntent Original,SecretProvisionTerminal? Terminal);
internal interface ISecretRecoveryAuditV2
{
    ValueTask<UnresolvedSecretProvision?> ReadUnresolvedAsync(Guid correlationId,SecretName name,
        SecurityIdentifier serviceSid,CancellationToken token);
    ValueTask<bool> TryBeginAsync(SecretRecoveryIntent intent,SecurityIdentifier serviceSid,CancellationToken token);
    ValueTask<bool> TryFinishAsync(SecretRecoveryIntent intent,SecretRecoveryReceipt receipt,SecurityIdentifier serviceSid,CancellationToken token);
}

public sealed partial class SqliteHostAgentStore : ISecretProvisionAuditV2,ISecretRecoveryAuditV2
{
    async ValueTask<bool> ISecretProvisionAuditV2.TryBeginAsync(SecretProvisionIntent intent,SecurityIdentifier serviceSid,CancellationToken token)
    {
        ValidateSecretAuditIntent(intent);
        await using var connection=await OpenSecretAuditConnectionAsync(serviceSid,token);
        await using var transaction=connection.BeginTransaction(deferred:false);
        await ValidateSecretRecoverySchemaV2Async(connection,transaction,token);
        await using var command=connection.CreateCommand();command.Transaction=transaction;command.CommandTimeout=3;
        command.CommandText=$$"""
            INSERT INTO secret_provision_audit_v1(correlation_id,actor_sid,secret_name,at_utc_ticks,phase,outcome)
            SELECT $id,$actor,$name,$at,'intent','pending' WHERE NOT EXISTS (
              SELECT 1 FROM secret_provision_audit_v1 AS i WHERE i.secret_name=$name AND i.phase='intent'
              {{RecoveryV2UnresolvedClause}})
              AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_v1 WHERE correlation_id=$id);
            """;
        BindSecretAudit(command,intent,intent.AtUtc);
        return await CommitSingleAuditRowAsync(command,transaction,token);
    }

    async ValueTask<bool> ISecretProvisionAuditV2.TryFinishAsync(SecretProvisionIntent intent,SecretProvisionTerminal terminal,
        DateTimeOffset atUtc,SecurityIdentifier serviceSid,CancellationToken token)
    {
        ValidateSecretAuditIntent(intent);
        if(!Enum.IsDefined(terminal)||atUtc.Offset!=TimeSpan.Zero||atUtc<intent.AtUtc)
            throw new InvalidDataException("secret_audit_terminal_invalid");
        await using var connection=await OpenSecretAuditConnectionAsync(serviceSid,token);
        await using var transaction=connection.BeginTransaction(deferred:false);
        await ValidateSecretRecoverySchemaV2Async(connection,transaction,token);
        await using var command=connection.CreateCommand();command.Transaction=transaction;command.CommandTimeout=3;
        command.CommandText="""
            INSERT INTO secret_provision_audit_v1(correlation_id,actor_sid,secret_name,at_utc_ticks,phase,outcome)
            SELECT $id,$actor,$name,$at,'terminal',$outcome WHERE EXISTS (
              SELECT 1 FROM secret_provision_audit_v1 AS i WHERE i.correlation_id=$id AND i.phase='intent'
                AND i.actor_sid=$actor AND i.secret_name=$name AND i.at_utc_ticks=$intentAt)
              AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_v1 AS t WHERE t.correlation_id=$id AND t.phase='terminal')
              AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_recovery_v2 AS r
                WHERE r.original_correlation_id=$id AND r.phase='intent');
            """;
        BindSecretAudit(command,intent,atUtc);
        command.Parameters.AddWithValue("$intentAt",intent.AtUtc.UtcTicks);
        command.Parameters.AddWithValue("$outcome",terminal==SecretProvisionTerminal.Verified?"verified":"indeterminate");
        return await CommitSingleAuditRowAsync(command,transaction,token);
    }

    // Closed lookup: original actor and time come only from the exact stored
    // immutable intent, not the recovery operator. No implicit migration or claim.
    async ValueTask<UnresolvedSecretProvision?> ISecretRecoveryAuditV2.ReadUnresolvedAsync(Guid correlationId,
        SecretName name,SecurityIdentifier serviceSid,CancellationToken token)
    {
        if(correlationId==Guid.Empty||!Enum.IsDefined(name))return null;
        await using var connection=await OpenSecretAuditConnectionAsync(serviceSid,token);
        await using var transaction=connection.BeginTransaction(deferred:false);
        await ValidateSecretRecoverySchemaV2Async(connection,transaction,token);
        await using var command=connection.CreateCommand();command.Transaction=transaction;command.CommandTimeout=3;
        command.CommandText="""
            SELECT i.actor_sid,i.at_utc_ticks,t.outcome FROM secret_provision_audit_v1 AS i
            LEFT JOIN secret_provision_audit_v1 AS t ON t.correlation_id=i.correlation_id AND t.phase='terminal'
            WHERE i.correlation_id=$id AND i.secret_name=$name AND i.phase='intent'
              AND (t.outcome IS NULL OR t.outcome='indeterminate')
              AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_recovery_v2 AS r
                WHERE r.original_correlation_id=i.correlation_id AND r.phase='intent');
            """;
        command.Parameters.AddWithValue("$id",correlationId.ToString("D"));
        command.Parameters.AddWithValue("$name",name.ToString());
        await using var reader=await command.ExecuteReaderAsync(token);
        if(!await reader.ReadAsync(token))return null;
        var original=new SecretProvisionIntent(correlationId,new SecurityIdentifier(reader.GetString(0)),name,
            new DateTimeOffset(reader.GetInt64(1),TimeSpan.Zero));
        SecretProvisionTerminal? terminal=reader.IsDBNull(2)?null:SecretProvisionTerminal.Indeterminate;
        ValidateSecretAuditIntent(original);
        if(await reader.ReadAsync(token))throw new InvalidDataException("secret_recovery_original_ambiguous");
        return new(original,terminal);
    }

    async ValueTask<bool> ISecretRecoveryAuditV2.TryBeginAsync(SecretRecoveryIntent intent,SecurityIdentifier serviceSid,CancellationToken token)
    {
        ValidateRecoveryIntent(intent);
        await using var connection=await OpenSecretAuditConnectionAsync(serviceSid,token);
        await using var transaction=connection.BeginTransaction(deferred:false);
        await ValidateSecretRecoverySchemaV2Async(connection,transaction,token);
        await using var command=connection.CreateCommand();command.Transaction=transaction;command.CommandTimeout=3;
        command.CommandText="""
            INSERT INTO secret_provision_audit_recovery_v2(operation_id,original_correlation_id,original_actor_sid,secret_name,
              original_at_utc_ticks,recovery_actor_sid,intent_at_utc_ticks,at_utc_ticks,phase,outcome)
            SELECT $op,$original,$originalActor,$name,$originalTime,$recoveryActor,$intentTime,$at,'intent','pending'
              WHERE EXISTS (SELECT 1 FROM secret_provision_audit_v1 AS i
                WHERE i.phase='intent' AND i.correlation_id=$original AND i.actor_sid=$originalActor
                  AND i.secret_name=$name AND i.at_utc_ticks=$originalTime
                  AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_v1 AS t
                    WHERE t.correlation_id=i.correlation_id AND t.phase='terminal' AND t.outcome='verified'))
              AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_recovery_v2 AS r
                WHERE r.operation_id=$op OR r.original_correlation_id=$original);
            """;
        BindRecoveryAudit(command,intent,intent.AtUtc);
        return await CommitSingleAuditRowAsync(command,transaction,token);
    }

    async ValueTask<bool> ISecretRecoveryAuditV2.TryFinishAsync(SecretRecoveryIntent intent,SecretRecoveryReceipt receipt,
        SecurityIdentifier serviceSid,CancellationToken token)
    {
        ValidateRecoveryIntent(intent);
        if(receipt is null||receipt.OperationId!=intent.OperationId||receipt.Original!=intent.Original||
            !Equals(receipt.RecoveryActorSid,intent.RecoveryActorSid)||receipt.IntentAtUtc!=intent.AtUtc||
            receipt.AtUtc.Offset!=TimeSpan.Zero||receipt.AtUtc<intent.AtUtc||!Enum.IsDefined(receipt.Verification))
            return false;
        await using var connection=await OpenSecretAuditConnectionAsync(serviceSid,token);
        await using var transaction=connection.BeginTransaction(deferred:false);
        await ValidateSecretRecoverySchemaV2Async(connection,transaction,token);
        await using var command=connection.CreateCommand();command.Transaction=transaction;command.CommandTimeout=3;
        command.CommandText="""
            INSERT INTO secret_provision_audit_recovery_v2(operation_id,original_correlation_id,original_actor_sid,secret_name,
              original_at_utc_ticks,recovery_actor_sid,intent_at_utc_ticks,at_utc_ticks,phase,outcome)
            SELECT $op,$original,$originalActor,$name,$originalTime,$recoveryActor,$intentTime,$at,'terminal',$outcome
              WHERE EXISTS (SELECT 1 FROM secret_provision_audit_recovery_v2 AS r WHERE r.phase='intent'
                AND r.operation_id=$op AND r.original_correlation_id=$original AND r.original_actor_sid=$originalActor
                AND r.secret_name=$name AND r.original_at_utc_ticks=$originalTime AND r.recovery_actor_sid=$recoveryActor
                AND r.intent_at_utc_ticks=$intentTime AND r.at_utc_ticks=$intentTime)
              AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_recovery_v2 AS r WHERE r.operation_id=$op AND r.phase='terminal');
            """;
        BindRecoveryAudit(command,intent,receipt.AtUtc);
        command.Parameters.AddWithValue("$outcome",receipt.Verification==SecretRecoveryVerification.VerifiedExistingValue?
            "verified_existing_value":"not_verified");
        return await CommitSingleAuditRowAsync(command,transaction,token);
    }

    private static void ValidateRecoveryIntent(SecretRecoveryIntent intent)
    {
        if(intent is null)throw new InvalidDataException("secret_recovery_intent_invalid");
        ValidateSecretAuditIntent(intent.Original);
        if(intent.OperationId==Guid.Empty||intent.OperationId==intent.Original.CorrelationId||intent.RecoveryActorSid is null||
            intent.AtUtc.Offset!=TimeSpan.Zero||intent.AtUtc<intent.Original.AtUtc)
            throw new InvalidDataException("secret_recovery_intent_invalid");
    }

    private static void BindRecoveryAudit(SqliteCommand command,SecretRecoveryIntent intent,DateTimeOffset at)
    {
        command.Parameters.AddWithValue("$op",intent.OperationId.ToString("D"));
        command.Parameters.AddWithValue("$original",intent.Original.CorrelationId.ToString("D"));
        command.Parameters.AddWithValue("$originalActor",intent.Original.ActorSid.Value);
        command.Parameters.AddWithValue("$name",intent.Original.Name.ToString());
        command.Parameters.AddWithValue("$originalTime",intent.Original.AtUtc.UtcTicks);
        command.Parameters.AddWithValue("$recoveryActor",intent.RecoveryActorSid.Value);
        command.Parameters.AddWithValue("$intentTime",intent.AtUtc.UtcTicks);
        command.Parameters.AddWithValue("$at",at.UtcTicks);
    }

    private static async ValueTask<bool> CommitSingleAuditRowAsync(SqliteCommand command,SqliteTransaction transaction,CancellationToken token)
    {
        if(await command.ExecuteNonQueryAsync(token)!=1)return false;
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return true;
    }
}
