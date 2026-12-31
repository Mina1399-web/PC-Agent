using System.Security.Principal;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Security;
using Microsoft.Data.Sqlite;

namespace HostAgent.Infrastructure.Storage;

// Closed, protected audit protocol. No user-supplied path, credential value or digest.
internal sealed record SecretProvisionIntent(Guid CorrelationId, SecurityIdentifier ActorSid, SecretName Name, DateTimeOffset AtUtc);
// Terminal describes this attempt, not necessarily resolution of credential state.
// Verified is the only V1 resolution. A pending or Indeterminate attempt blocks subsequent
// replacement of that name across restarts. V1 deliberately has no automatic or manual
// clearance API: a separately reviewed authenticated recovery contract is required before
// any production consumer is enabled. Other names remain independent.
internal enum SecretProvisionTerminal { Verified, Indeterminate }
internal interface ISecretProvisionAudit
{
    ValueTask<bool> TryBeginAsync(SecretProvisionIntent intent, SecurityIdentifier serviceSid, CancellationToken token);
    ValueTask<bool> TryFinishAsync(SecretProvisionIntent intent, SecretProvisionTerminal terminal, DateTimeOffset atUtc,
        SecurityIdentifier serviceSid, CancellationToken token);
}

public sealed partial class SqliteHostAgentStore : ISecretProvisionAudit
{
    // Additive extension in the existing protected DB: old schema version 4 is unchanged.
    // No production consumers are enabled by this source-only contract. Upgrade/rollback
    // compatibility and the authenticated dispatcher require independent acceptance.
    private static readonly (string Name, string Sql)[] SecretAuditSchema =
    [
        ("secret_provision_audit_meta_v1", """
            CREATE TABLE secret_provision_audit_meta_v1 (
                singleton INTEGER PRIMARY KEY CHECK(singleton=1),
                version INTEGER NOT NULL CHECK(version=1)
            )
            """),
        ("secret_provision_audit_v1", """
            CREATE TABLE secret_provision_audit_v1 (
                correlation_id TEXT NOT NULL CHECK(length(correlation_id)=36),
                actor_sid TEXT NOT NULL CHECK(length(actor_sid) BETWEEN 1 AND 184),
                secret_name TEXT NOT NULL CHECK(secret_name IN ('PushoverToken','PushoverUser','HeartbeatUrl')),
                at_utc_ticks INTEGER NOT NULL CHECK(at_utc_ticks BETWEEN 1 AND 3155378975999999999),
                phase TEXT NOT NULL CHECK(phase IN ('intent','terminal')),
                outcome TEXT NOT NULL CHECK(outcome IN ('pending','verified','indeterminate')),
                CHECK((phase='intent' AND outcome='pending') OR (phase='terminal' AND outcome IN ('verified','indeterminate'))),
                PRIMARY KEY(correlation_id,phase)
            )
            """),
        ("secret_provision_audit_no_update_v1", """
            CREATE TRIGGER secret_provision_audit_no_update_v1 BEFORE UPDATE ON secret_provision_audit_v1
            BEGIN SELECT RAISE(ABORT,'secret_audit_append_only'); END
            """),
        ("secret_provision_audit_no_delete_v1", """
            CREATE TRIGGER secret_provision_audit_no_delete_v1 BEFORE DELETE ON secret_provision_audit_v1
            BEGIN SELECT RAISE(ABORT,'secret_audit_append_only'); END
            """),
        ("secret_provision_audit_terminal_match_v1", """
            CREATE TRIGGER secret_provision_audit_terminal_match_v1 BEFORE INSERT ON secret_provision_audit_v1
            WHEN NEW.phase='terminal' AND NOT EXISTS (
                SELECT 1 FROM secret_provision_audit_v1 AS i
                WHERE i.correlation_id=NEW.correlation_id AND i.phase='intent'
                  AND i.actor_sid=NEW.actor_sid AND i.secret_name=NEW.secret_name AND i.at_utc_ticks<=NEW.at_utc_ticks)
            BEGIN SELECT RAISE(ABORT,'secret_audit_intent_mismatch'); END
            """),
        ("secret_provision_audit_unresolved_v1", """
            CREATE TRIGGER secret_provision_audit_unresolved_v1 BEFORE INSERT ON secret_provision_audit_v1
            WHEN NEW.phase='intent' AND EXISTS (
                SELECT 1 FROM secret_provision_audit_v1 AS i WHERE i.secret_name=NEW.secret_name AND i.phase='intent'
                  AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_v1 AS t
                    WHERE t.correlation_id=i.correlation_id AND t.phase='terminal' AND t.outcome='verified'))
            BEGIN SELECT RAISE(ABORT,'secret_audit_unresolved'); END
            """)
    ];

    async ValueTask<bool> ISecretProvisionAudit.TryBeginAsync(SecretProvisionIntent intent, SecurityIdentifier serviceSid, CancellationToken token)
    {
        ValidateSecretAuditIntent(intent);
        await using var connection = await OpenSecretAuditConnectionAsync(serviceSid, token);
        // Immediate transaction serializes pending check + durable intent, even across store instances.
        await using var transaction = connection.BeginTransaction(deferred:false);
        await EnsureSecretAuditSchemaAsync(connection,transaction,token);
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction; insert.CommandTimeout = 3;
        insert.CommandText = """
            INSERT INTO secret_provision_audit_v1 (correlation_id,actor_sid,secret_name,at_utc_ticks,phase,outcome)
            SELECT $id,$actor,$name,$at,'intent','pending' WHERE NOT EXISTS (
                SELECT 1 FROM secret_provision_audit_v1 AS i WHERE i.secret_name=$name AND i.phase='intent'
                  AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_v1 AS t
                    WHERE t.correlation_id=i.correlation_id AND t.phase='terminal' AND t.outcome='verified'));
            """;
        BindSecretAudit(insert,intent,intent.AtUtc);
        var inserted = await insert.ExecuteNonQueryAsync(token);
        if(inserted != 1) return false;
        token.ThrowIfCancellationRequested();
        transaction.Commit(); // FULL synchronous on this connection; do not authorize mutation before commit.
        return true;
    }

    async ValueTask<bool> ISecretProvisionAudit.TryFinishAsync(SecretProvisionIntent intent, SecretProvisionTerminal terminal,
        DateTimeOffset atUtc, SecurityIdentifier serviceSid, CancellationToken token)
    {
        ValidateSecretAuditIntent(intent);
        if (!Enum.IsDefined(terminal) || atUtc.Offset != TimeSpan.Zero || atUtc < intent.AtUtc)
            throw new InvalidDataException("secret_audit_terminal_invalid");
        await using var connection = await OpenSecretAuditConnectionAsync(serviceSid, token);
        await using var transaction = connection.BeginTransaction(deferred:false);
        await EnsureSecretAuditSchemaAsync(connection,transaction,token);
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction; insert.CommandTimeout = 3;
        insert.CommandText = """
            INSERT INTO secret_provision_audit_v1 (correlation_id,actor_sid,secret_name,at_utc_ticks,phase,outcome)
            SELECT $id,$actor,$name,$at,'terminal',$outcome WHERE EXISTS (
                SELECT 1 FROM secret_provision_audit_v1 AS i WHERE i.correlation_id=$id AND i.phase='intent'
                    AND i.actor_sid=$actor AND i.secret_name=$name AND i.at_utc_ticks=$intentAt)
                AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_v1 AS t WHERE t.correlation_id=$id AND t.phase='terminal');
            """;
        BindSecretAudit(insert,intent,atUtc);
        insert.Parameters.AddWithValue("$intentAt",intent.AtUtc.UtcTicks);
        insert.Parameters.AddWithValue("$outcome",terminal==SecretProvisionTerminal.Verified?"verified":"indeterminate");
        var inserted=await insert.ExecuteNonQueryAsync(token);
        if(inserted != 1) return false;
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return true;
    }

    private static void ValidateSecretAuditIntent(SecretProvisionIntent intent)
    {
        if(intent is null || intent.CorrelationId==Guid.Empty || intent.ActorSid is null || !Enum.IsDefined(intent.Name) ||
            intent.AtUtc==default || intent.AtUtc.Offset!=TimeSpan.Zero) throw new InvalidDataException("secret_audit_intent_invalid");
    }

    private static void BindSecretAudit(SqliteCommand command,SecretProvisionIntent intent,DateTimeOffset at)
    {
        command.Parameters.AddWithValue("$id",intent.CorrelationId.ToString("D"));
        command.Parameters.AddWithValue("$actor",intent.ActorSid.Value);
        command.Parameters.AddWithValue("$name",intent.Name.ToString());
        command.Parameters.AddWithValue("$at",at.UtcTicks);
    }

    private async ValueTask<SqliteConnection> OpenSecretAuditConnectionAsync(SecurityIdentifier serviceSid,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var current=WindowsIdentity.GetCurrent();
        if (current.User is null || !serviceSid.Equals(current.User)) throw new UnauthorizedAccessException("secret_audit_identity_mismatch");
        // Do not create data directory/database or run main-schema migrations on an audit request.
        // Production must prove the protected data root/DB compatibility independently before wiring.
        if (!_initialized || !File.Exists(_databasePath)) throw new InvalidOperationException("secret_audit_store_unavailable");
        _ = HostAgentDataDirectory.GetValidatedWriterPrincipals(Path.GetDirectoryName(_databasePath)!,serviceSid);
        foreach(var file in new[]{_databasePath,_databasePath+"-wal",_databasePath+"-shm",_databasePath+"-journal"})
            HelperProtectedFiles.ValidateExisting(file,serviceSid);
        var connection=await OpenConnectionAsync(token);
        try
        {
            await ExecuteNonQueryAsync(connection,null,"PRAGMA synchronous=FULL; PRAGMA busy_timeout=2000;",token);
            await using var check=connection.CreateCommand();check.CommandText="PRAGMA synchronous;";check.CommandTimeout=3;
            if(Convert.ToInt32(await check.ExecuteScalarAsync(token))<2)throw new InvalidOperationException("secret_audit_durability_unavailable");
            return connection;
        }
        catch { await connection.DisposeAsync();throw; }
    }

    private static async ValueTask EnsureSecretAuditSchemaAsync(SqliteConnection connection,SqliteTransaction transaction,CancellationToken token)
    {
        var seen=new Dictionary<string,string>(StringComparer.Ordinal);
        await using(var query=connection.CreateCommand())
        {
            query.Transaction=transaction;query.CommandTimeout=3;
            query.CommandText="SELECT name,sql FROM sqlite_master WHERE name GLOB 'secret_provision_audit_*';";
            await using var reader=await query.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
            {
                if(seen.Count>=SecretAuditSchema.Length || reader.IsDBNull(1) || !seen.TryAdd(reader.GetString(0),reader.GetString(1)))
                    throw new InvalidDataException("secret_audit_schema_invalid");
            }
        }
        if(seen.Count==0)
        {
            foreach(var item in SecretAuditSchema)await ExecuteNonQueryAsync(connection,transaction,item.Sql,token);
            await ExecuteNonQueryAsync(connection,transaction,"INSERT INTO secret_provision_audit_meta_v1(singleton,version) VALUES(1,1);",token);
        }
        else
        {
            if(seen.Count!=SecretAuditSchema.Length || SecretAuditSchema.Any(item=>!seen.TryGetValue(item.Name,out var sql) ||
                !string.Equals(NormalizeSecretAuditSql(sql),NormalizeSecretAuditSql(item.Sql),StringComparison.Ordinal)))
                throw new InvalidDataException("secret_audit_schema_invalid");
        }
        await using var version=connection.CreateCommand();version.Transaction=transaction;version.CommandTimeout=3;
        version.CommandText="SELECT COUNT(*) FROM secret_provision_audit_meta_v1 WHERE singleton=1 AND version=1;";
        if(Convert.ToInt32(await version.ExecuteScalarAsync(token))!=1)throw new InvalidDataException("secret_audit_schema_invalid");
    }

    private static string NormalizeSecretAuditSql(string sql)=>sql.Replace("\r\n","\n",StringComparison.Ordinal).Trim().TrimEnd(';');
}
