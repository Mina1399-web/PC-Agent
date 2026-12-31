using Microsoft.Data.Sqlite;

namespace HostAgent.Infrastructure.Storage;

public sealed partial class SqliteHostAgentStore
{
    // Staged source-only migration. Not called by initialization or any production
    // consumer. V1 meta remains unmodified; V2 adds a separate fixed version marker.
    // The existing V1 exact schema reader deliberately rejects the new object set.
    private const string RecoveryV2UnresolvedName = "secret_provision_audit_unresolved_v1";
    // One predicate shared by the V2 insert query and DB guard, so neither can
    // grant a weaker notion of clearance than the other.
    private const string RecoveryV2UnresolvedClause = """
        AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_v1 AS t
          WHERE t.correlation_id=i.correlation_id AND t.phase='terminal' AND t.outcome='verified')
        AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_recovery_v2 AS r
          JOIN secret_provision_audit_recovery_v2 AS ri ON ri.operation_id=r.operation_id AND ri.phase='intent'
          WHERE r.original_correlation_id=i.correlation_id AND r.original_actor_sid=i.actor_sid
            AND r.secret_name=i.secret_name AND r.original_at_utc_ticks=i.at_utc_ticks
            AND r.phase='terminal' AND r.outcome='verified_existing_value'
            AND ri.original_correlation_id=r.original_correlation_id AND ri.original_actor_sid=r.original_actor_sid
            AND ri.secret_name=r.secret_name AND ri.original_at_utc_ticks=r.original_at_utc_ticks
            AND ri.recovery_actor_sid=r.recovery_actor_sid AND ri.intent_at_utc_ticks=r.intent_at_utc_ticks)
        """;
    private static readonly string RecoveryV2UnresolvedSql = $$"""
        CREATE TRIGGER secret_provision_audit_unresolved_v1 BEFORE INSERT ON secret_provision_audit_v1
        WHEN NEW.phase='intent' AND EXISTS (
            SELECT 1 FROM secret_provision_audit_v1 AS i WHERE i.secret_name=NEW.secret_name AND i.phase='intent'
            {{RecoveryV2UnresolvedClause}})
        BEGIN SELECT RAISE(ABORT,'secret_audit_unresolved'); END
        """;

    private static readonly (string Name,string Sql)[] RecoveryV2AddedSchema =
    [
        ("secret_provision_audit_meta_v2", """
            CREATE TABLE secret_provision_audit_meta_v2 (
                singleton INTEGER PRIMARY KEY CHECK(singleton=1),
                version INTEGER NOT NULL CHECK(version=2)
            )
            """),
        ("secret_provision_audit_recovery_v2", """
            CREATE TABLE secret_provision_audit_recovery_v2 (
                operation_id TEXT NOT NULL CHECK(length(operation_id)=36),
                original_correlation_id TEXT NOT NULL CHECK(length(original_correlation_id)=36 AND original_correlation_id<>operation_id),
                original_actor_sid TEXT NOT NULL CHECK(length(original_actor_sid) BETWEEN 1 AND 184),
                secret_name TEXT NOT NULL CHECK(secret_name IN ('PushoverToken','PushoverUser','HeartbeatUrl')),
                original_at_utc_ticks INTEGER NOT NULL CHECK(original_at_utc_ticks BETWEEN 1 AND 3155378975999999999),
                recovery_actor_sid TEXT NOT NULL CHECK(length(recovery_actor_sid) BETWEEN 1 AND 184),
                intent_at_utc_ticks INTEGER NOT NULL CHECK(intent_at_utc_ticks BETWEEN original_at_utc_ticks AND 3155378975999999999),
                at_utc_ticks INTEGER NOT NULL CHECK(at_utc_ticks BETWEEN intent_at_utc_ticks AND 3155378975999999999),
                phase TEXT NOT NULL CHECK(phase IN ('intent','terminal')),
                outcome TEXT NOT NULL CHECK(outcome IN ('pending','verified_existing_value','not_verified')),
                CHECK((phase='intent' AND outcome='pending' AND at_utc_ticks=intent_at_utc_ticks)
                   OR (phase='terminal' AND outcome IN ('verified_existing_value','not_verified'))),
                PRIMARY KEY(operation_id,phase)
            )
            """),
        ("secret_provision_audit_recovery_one_intent_v2", """
            CREATE UNIQUE INDEX secret_provision_audit_recovery_one_intent_v2
            ON secret_provision_audit_recovery_v2(original_correlation_id) WHERE phase='intent'
            """),
        ("secret_provision_audit_recovery_no_update_v2", """
            CREATE TRIGGER secret_provision_audit_recovery_no_update_v2 BEFORE UPDATE ON secret_provision_audit_recovery_v2
            BEGIN SELECT RAISE(ABORT,'secret_recovery_append_only'); END
            """),
        ("secret_provision_audit_recovery_no_delete_v2", """
            CREATE TRIGGER secret_provision_audit_recovery_no_delete_v2 BEFORE DELETE ON secret_provision_audit_recovery_v2
            BEGIN SELECT RAISE(ABORT,'secret_recovery_append_only'); END
            """),
        ("secret_provision_audit_recovery_original_match_v2", """
            CREATE TRIGGER secret_provision_audit_recovery_original_match_v2 BEFORE INSERT ON secret_provision_audit_recovery_v2
            WHEN NEW.phase='intent' AND NOT EXISTS (
                SELECT 1 FROM secret_provision_audit_v1 AS i
                WHERE i.phase='intent' AND i.correlation_id=NEW.original_correlation_id
                  AND i.actor_sid=NEW.original_actor_sid AND i.secret_name=NEW.secret_name
                  AND i.at_utc_ticks=NEW.original_at_utc_ticks
                  AND NOT EXISTS (SELECT 1 FROM secret_provision_audit_v1 AS t
                    WHERE t.correlation_id=i.correlation_id AND t.phase='terminal' AND t.outcome='verified'))
            BEGIN SELECT RAISE(ABORT,'secret_recovery_original_mismatch'); END
            """),
        ("secret_provision_audit_no_terminal_after_recovery_v2", """
            CREATE TRIGGER secret_provision_audit_no_terminal_after_recovery_v2 BEFORE INSERT ON secret_provision_audit_v1
            WHEN NEW.phase='terminal' AND EXISTS (
                SELECT 1 FROM secret_provision_audit_recovery_v2 AS r
                WHERE r.phase='intent' AND r.original_correlation_id=NEW.correlation_id)
            BEGIN SELECT RAISE(ABORT,'secret_audit_recovery_started'); END
            """),
        ("secret_provision_audit_recovery_terminal_match_v2", """
            CREATE TRIGGER secret_provision_audit_recovery_terminal_match_v2 BEFORE INSERT ON secret_provision_audit_recovery_v2
            WHEN NEW.phase='terminal' AND NOT EXISTS (
                SELECT 1 FROM secret_provision_audit_recovery_v2 AS r
                WHERE r.phase='intent' AND r.operation_id=NEW.operation_id
                  AND r.original_correlation_id=NEW.original_correlation_id
                  AND r.original_actor_sid=NEW.original_actor_sid AND r.secret_name=NEW.secret_name
                  AND r.original_at_utc_ticks=NEW.original_at_utc_ticks
                  AND r.recovery_actor_sid=NEW.recovery_actor_sid
                  AND r.intent_at_utc_ticks=NEW.intent_at_utc_ticks AND r.at_utc_ticks<=NEW.at_utc_ticks)
            BEGIN SELECT RAISE(ABORT,'secret_recovery_intent_mismatch'); END
            """)
    ];

    // The caller must own the already-open protected FULL-synchronous immediate
    // transaction; this method deliberately cannot commit it. The tests use only a
    // synthetic temporary database and can roll back a fully staged migration.
    internal static async ValueTask PrepareSecretRecoverySchemaV2Async(SqliteConnection connection,
        SqliteTransaction transaction,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using(var check=connection.CreateCommand())
        {
            check.Transaction=transaction;check.CommandTimeout=3;
            check.CommandText="PRAGMA synchronous;";
            if(Convert.ToInt32(await check.ExecuteScalarAsync(token))<2)
                throw new InvalidOperationException("secret_audit_durability_unavailable");
            check.CommandText="SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'secret_provision_audit_*';";
            if(Convert.ToInt32(await check.ExecuteScalarAsync(token))!=SecretAuditSchema.Length)
                throw new InvalidDataException("secret_audit_v1_migration_source_invalid");
        }
        // Validate exact existing V1; the preceding count prevents initializing an empty database.
        await EnsureSecretAuditSchemaAsync(connection,transaction,token);
        foreach(var item in RecoveryV2AddedSchema)
            await ExecuteNonQueryAsync(connection,transaction,item.Sql,token);
        await ExecuteNonQueryAsync(connection,transaction,
            "INSERT INTO secret_provision_audit_meta_v2(singleton,version) VALUES(1,2);",token);
        await ExecuteNonQueryAsync(connection,transaction,"DROP TRIGGER secret_provision_audit_unresolved_v1;",token);
        await ExecuteNonQueryAsync(connection,transaction,RecoveryV2UnresolvedSql,token);
        await ValidateSecretRecoverySchemaV2Async(connection,transaction,token);
        token.ThrowIfCancellationRequested();
    }

    internal static async ValueTask ValidateSecretRecoverySchemaV2Async(SqliteConnection connection,
        SqliteTransaction transaction,CancellationToken token)
    {
        var expected=SecretAuditSchema.Where(item=>item.Name!=RecoveryV2UnresolvedName)
            .Append((Name:RecoveryV2UnresolvedName,Sql:RecoveryV2UnresolvedSql)).Concat(RecoveryV2AddedSchema)
            .ToDictionary(item=>item.Name,item=>NormalizeSecretAuditSql(item.Sql),StringComparer.Ordinal);
        var seen=new HashSet<string>(StringComparer.Ordinal);
        await using(var query=connection.CreateCommand())
        {
            query.Transaction=transaction;query.CommandTimeout=3;
            query.CommandText="SELECT name,sql FROM sqlite_master WHERE name GLOB 'secret_provision_audit_*';";
            await using var reader=await query.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
            {
                if(reader.IsDBNull(1) || !seen.Add(reader.GetString(0)) ||
                    !expected.TryGetValue(reader.GetString(0),out var sql) ||
                    !string.Equals(NormalizeSecretAuditSql(reader.GetString(1)),sql,StringComparison.Ordinal))
                    throw new InvalidDataException("secret_recovery_schema_invalid");
            }
        }
        if(seen.Count!=expected.Count)throw new InvalidDataException("secret_recovery_schema_invalid");
        foreach(var (table,version) in new[]{("secret_provision_audit_meta_v1",1),("secret_provision_audit_meta_v2",2)})
        {
            await using var query=connection.CreateCommand();query.Transaction=transaction;query.CommandTimeout=3;
            // Closed constants only; no external table or version supplied.
            query.CommandText=$"SELECT COUNT(*) FROM {table} WHERE singleton=1 AND version={version};";
            if(Convert.ToInt32(await query.ExecuteScalarAsync(token))!=1)
                throw new InvalidDataException("secret_recovery_schema_invalid");
        }
    }
}
