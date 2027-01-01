using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HostAgent.Infrastructure.Administration;
using Microsoft.Data.Sqlite;

namespace HostAgent.Infrastructure.Storage;

// Inert, internal source contract. A future trusted post-MSI observer must
// establish actual committed installation state, image identities and operation
// id; never infer these from wire properties or an MSI custom action request.
internal sealed record CommittedSecretWriterInstallation(InstallerBinaryIdentity Identity,
    Version ProductVersion,Guid InstallOperationId,DateTimeOffset CommittedAtUtc);

public sealed partial class SqliteHostAgentStore
{
    // First production activation must create this complete schema. The earlier
    // inert development-only singleton contract was never registered or installed;
    // a singleton-only database is not a supported activated production store.
    // Refuse rather than adopt/repair it; real upgrades append only to this
    // complete chain and preserve the original receipt and audit.
    private static readonly (string Name,string Sql)[] ActivationSchema =
    [
        ("hostagent_secret_activation_v2", """
            CREATE TABLE hostagent_secret_activation_v2 (
              singleton INTEGER PRIMARY KEY CHECK(singleton=1),
              product_code TEXT NOT NULL CHECK(length(product_code)=36),
              product_version TEXT NOT NULL CHECK(length(product_version) BETWEEN 5 AND 32),
              service_sha256 TEXT NOT NULL CHECK(length(service_sha256)=64),
              helper_sha256 TEXT NOT NULL CHECK(length(helper_sha256)=64),
              install_operation_id TEXT NOT NULL CHECK(length(install_operation_id)=36),
              committed_at_ticks INTEGER NOT NULL CHECK(committed_at_ticks BETWEEN 1 AND 3155378975999999999)
            )
            """),
        ("hostagent_secret_activation_no_update_v2", """
            CREATE TRIGGER hostagent_secret_activation_no_update_v2 BEFORE UPDATE ON hostagent_secret_activation_v2
            BEGIN SELECT RAISE(ABORT,'secret_activation_immutable'); END
            """),
        ("hostagent_secret_activation_no_delete_v2", """
            CREATE TRIGGER hostagent_secret_activation_no_delete_v2 BEFORE DELETE ON hostagent_secret_activation_v2
            BEGIN SELECT RAISE(ABORT,'secret_activation_immutable'); END
            """),
        ("hostagent_secret_activation_successor_v2", """
            CREATE TABLE hostagent_secret_activation_successor_v2 (
              sequence INTEGER PRIMARY KEY CHECK(sequence BETWEEN 2 AND 1024),
              predecessor_digest TEXT NOT NULL CHECK(length(predecessor_digest)=64),
              receipt_digest TEXT NOT NULL UNIQUE CHECK(length(receipt_digest)=64),
              product_code TEXT NOT NULL UNIQUE CHECK(length(product_code)=36),
              product_version TEXT NOT NULL CHECK(length(product_version) BETWEEN 5 AND 32),
              service_sha256 TEXT NOT NULL CHECK(length(service_sha256)=64),
              helper_sha256 TEXT NOT NULL CHECK(length(helper_sha256)=64),
              install_operation_id TEXT NOT NULL UNIQUE CHECK(length(install_operation_id)=36),
              committed_at_ticks INTEGER NOT NULL CHECK(committed_at_ticks BETWEEN 1 AND 3155378975999999999)
            )
            """),
        ("hostagent_secret_activation_successor_no_update_v2", """
            CREATE TRIGGER hostagent_secret_activation_successor_no_update_v2 BEFORE UPDATE ON hostagent_secret_activation_successor_v2
            BEGIN SELECT RAISE(ABORT,'secret_activation_immutable'); END
            """),
        ("hostagent_secret_activation_successor_no_delete_v2", """
            CREATE TRIGGER hostagent_secret_activation_successor_no_delete_v2 BEFORE DELETE ON hostagent_secret_activation_successor_v2
            BEGIN SELECT RAISE(ABORT,'secret_activation_immutable'); END
            """)
    ];

    // Production candidate boundary: no caller supplies a receipt, identity, file
    // path, success flag or preflight result. Keep the existing thread-affine policy
    // lease throughout fresh observations and the protected FULL SQLite commit.
    // Called only by the installed service, never an installer custom action.
    internal bool TryActivateWitnessedInstallation(System.Security.Principal.SecurityIdentifier serviceSid,CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if(!SecretWriterCommitWitness.IsInstalledServiceActor(serviceSid))return false;
            var directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"HostAgent");
            if(!string.Equals(_databasePath,Path.Combine(directory,"host-agent.db"),StringComparison.OrdinalIgnoreCase))return false;
            var result=PolicyGenerationTransactionMutex.TryAcquire(directory,serviceSid,TimeSpan.FromSeconds(5));
            using var lease=result.Lease;
            if(result.Status!=PolicyGenerationTransactionLockStatus.Acquired||lease is null||lease.WasAbandoned)return false;
            token.ThrowIfCancellationRequested();
            // The async SQLite APIs run on this synchronous service worker; do not
            // yield ownership of the mutex or acquire it from a DB transaction.
            using var connection=OpenSecretAuditConnectionAsync(serviceSid,token).AsTask().GetAwaiter().GetResult();
            return CommitWitnessedActivation(connection,()=>SecretWriterCommitWitness.ObserveEvidenceUnderPolicyLock(serviceSid),token);
        }
        catch(Exception){return false;}
    }

    // Same transaction boundary used by isolated SQLite fixtures. The production
    // caller above is the only one that binds this to the real protected database.
    internal static bool CommitWitnessedActivation(SqliteConnection connection,
        Func<ServiceWriterActivationEvidence?> observe,CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var before=observe();
            if(before is null)return false;
            using var transaction=connection.BeginTransaction(deferred:false);
            StageWitnessedActivationAsync(connection,transaction,before,token).AsTask().GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            // Revalidate the exact current operation, registered images, protected
            // witness and predecessor while the policy lease and transaction are
            // still held. Changed or unavailable evidence rolls everything back.
            if(observe()!=before)return false;
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return true;
        }
        catch(Exception){return false;}
    }

    private static async ValueTask StageWitnessedActivationAsync(SqliteConnection connection,SqliteTransaction transaction,
        ServiceWriterActivationEvidence evidence,CancellationToken token)
    {
        ValidateActivationEvidence(evidence.Installation);
        int existing;
        await using(var query=connection.CreateCommand())
        {
            query.Transaction=transaction;query.CommandTimeout=3;
            query.CommandText="SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'hostagent_secret_activation_*';";
            existing=Convert.ToInt32(await query.ExecuteScalarAsync(token));
        }
        if(existing==0)
        {
            // Only a validated fresh install or exact approved pre-audit baseline may establish a root.
            if(!PreAuditWriterBaseline.IsApprovedFirstActivation(evidence))
                throw new InvalidDataException("secret_activation_initial_baseline_unverified");
            await StageSecretAuditActivationAsync(connection,transaction,evidence.Installation,token);
        }
        else
        {
            // Validate the entire chain before idempotence or append. A source
            // predecessor is proved by the installed V2 policy journal, not by
            // assuming that any distinct, higher version may inherit the audit.
            var entries=await ReadActivationChainAsync(connection,transaction,token);
            var latest=entries[^1].Installation;
            if(latest==evidence.Installation)return;
            if(evidence.InstallPurpose!=PolicyGenerationJournalV2RecordPurpose.Upgrade||evidence.Prior is not { } prior||prior.Identity!=latest.Identity||prior.OperationId!=latest.InstallOperationId)
                throw new InvalidDataException("secret_activation_predecessor_unverified");
            await StageSecretAuditActivationSuccessorAsync(connection,transaction,latest,evidence.Installation,token);
        }
    }

    // Stage once, in the caller's existing protected FULL immediate transaction.
    // No implicit commit, credential change, live installation lookup or production
    // consumer. V2 without a matching receipt is NOT active. Existing activation
    // cannot be replaced by a different installation to bypass audit history.
    internal static async ValueTask StageSecretAuditActivationAsync(SqliteConnection connection,
        SqliteTransaction transaction,CommittedSecretWriterInstallation installation,CancellationToken token)
    {
        ValidateActivationEvidence(installation);
        token.ThrowIfCancellationRequested();
        await using(var query=connection.CreateCommand())
        {
            query.Transaction=transaction;query.CommandTimeout=3;
            query.CommandText="SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'hostagent_secret_activation_*';";
            if(Convert.ToInt32(await query.ExecuteScalarAsync(token))!=0)
                throw new InvalidDataException("secret_activation_already_or_partial");
        }
        // Exact pre-audit/empty or exact V1 only. A partial or already-V2 audit
        // is not repaired or silently adopted as an activation.
        await EnsureSecretAuditSchemaAsync(connection,transaction,token);
        await PrepareSecretRecoverySchemaV2Async(connection,transaction,token);
        foreach(var item in ActivationSchema)
            await ExecuteNonQueryAsync(connection,transaction,item.Sql,token);
        await using(var cmd=connection.CreateCommand())
        {
            cmd.Transaction=transaction;cmd.CommandTimeout=3;
            cmd.CommandText="""
                INSERT INTO hostagent_secret_activation_v2
                (singleton,product_code,product_version,service_sha256,helper_sha256,install_operation_id,committed_at_ticks)
                VALUES(1,$product,$version,$service,$helper,$operation,$at);
                """;
            BindActivation(cmd,installation);
            if(await cmd.ExecuteNonQueryAsync(token)!=1)throw new InvalidDataException("secret_activation_receipt_unavailable");
        }
        if(!await MatchesSecretAuditActivationAsync(connection,transaction,installation,token))
            throw new InvalidDataException("secret_activation_receipt_mismatch");
        token.ThrowIfCancellationRequested();
    }

    private const int MaximumActivationReceipts = 1024;
    private sealed record ActivationEntry(CommittedSecretWriterInstallation Installation, int Sequence, string Digest);

    // Append only after the trusted post-MSI observer established the exact
    // previously active and newly committed identities. A newer writer never
    // overwrites or rebinds the initial receipt or the credential audit history.
    // The caller owns the protected FULL immediate transaction and commit.
    internal static async ValueTask StageSecretAuditActivationSuccessorAsync(SqliteConnection connection,
        SqliteTransaction transaction, CommittedSecretWriterInstallation previous, CommittedSecretWriterInstallation successor,
        CancellationToken token)
    {
        ValidateActivationEvidence(previous);
        ValidateActivationEvidence(successor);
        token.ThrowIfCancellationRequested();
        var chain = await ReadActivationChainAsync(connection, transaction, token);
        var latest = chain[^1];
        if (latest.Installation != previous || chain.Count >= MaximumActivationReceipts ||
            !IsActivationSuccessor(previous, successor) || chain.Any(entry =>
                entry.Installation.Identity.ProductCode == successor.Identity.ProductCode ||
                entry.Installation.InstallOperationId == successor.InstallOperationId))
            throw new InvalidDataException("secret_activation_successor_invalid");
        var sequence = latest.Sequence + 1;
        var digest = ActivationDigest(successor, sequence, latest.Digest);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction; cmd.CommandTimeout = 3;
        cmd.CommandText = """
            INSERT INTO hostagent_secret_activation_successor_v2
            (sequence,predecessor_digest,receipt_digest,product_code,product_version,service_sha256,helper_sha256,install_operation_id,committed_at_ticks)
            VALUES($sequence,$predecessor,$digest,$product,$version,$service,$helper,$operation,$at);
            """;
        cmd.Parameters.AddWithValue("$sequence", sequence);
        cmd.Parameters.AddWithValue("$predecessor", latest.Digest);
        cmd.Parameters.AddWithValue("$digest", digest);
        BindActivation(cmd, successor);
        if (await cmd.ExecuteNonQueryAsync(token) != 1 ||
            !await MatchesSecretAuditActivationAsync(connection, transaction, successor, token))
            throw new InvalidDataException("secret_activation_successor_mismatch");
        token.ThrowIfCancellationRequested();
    }

    // Only the latest exact receipt is active. Validate the first receipt and
    // every successor, including canonical identities, bounded length, strict
    // versions/time ordering, unique operation and product IDs and predecessor
    // digest. Hash linkage diagnoses corruption, not malicious offline admin edits.
    internal static async ValueTask<bool> MatchesSecretAuditActivationAsync(SqliteConnection connection,
        SqliteTransaction transaction, CommittedSecretWriterInstallation installation, CancellationToken token)
    {
        try
        {
            ValidateActivationEvidence(installation);
            var chain = await ReadActivationChainAsync(connection, transaction, token);
            return chain[^1].Installation == installation;
        }
        catch (Exception) { return false; }
    }

    // No create, migration, write transaction or activation on the preflight path.
    // The caller has pinned the protected DB and its WAL/SHM, or has proved both
    // sidecars absent under a held write/delete-excluding DB handle.
    internal static SecretUpgradeActivationState ReadUpgradeActivation(string databasePath,SecretRegisteredWriterObservation observed,bool immutable)
    {
        try
        {
            using var connection=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=immutable?new Uri(databasePath).AbsoluteUri+"?mode=ro&immutable=1":databasePath,
                Mode=SqliteOpenMode.ReadOnly,Cache=SqliteCacheMode.Private,Pooling=false,DefaultTimeout=3}.ToString());
            connection.Open();
            using(var queryOnly=connection.CreateCommand()){queryOnly.CommandText="PRAGMA query_only=ON;";queryOnly.CommandTimeout=3;queryOnly.ExecuteNonQuery();}
            using var transaction=connection.BeginTransaction(deferred:true);
            return InspectUpgradeActivationAsync(connection,transaction,observed,CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
        catch(Exception){return SecretUpgradeActivationState.Unverified;}
    }

    internal static async ValueTask<SecretUpgradeActivationState> InspectUpgradeActivationAsync(SqliteConnection connection,
        SqliteTransaction transaction,SecretRegisteredWriterObservation observed,CancellationToken token)
    {
        try
        {
            await using var query=connection.CreateCommand();query.Transaction=transaction;query.CommandTimeout=3;
            query.CommandText="SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'hostagent_secret_activation_*';";
            var count=Convert.ToInt32(await query.ExecuteScalarAsync(token));
            if(count==0)return await IsPreAuditSchemaAsync(connection,transaction,token) ? SecretUpgradeActivationState.NoActivation : SecretUpgradeActivationState.Unverified;
            var chain=await ReadActivationChainAsync(connection,transaction,token);
            var latest=chain[^1].Installation;
            return latest.Identity==new InstallerBinaryIdentity(observed.ProductCode,observed.ServiceSha256,observed.HelperSha256)&&
                latest.ProductVersion==observed.ProductVersion&&latest.InstallOperationId==observed.InstallOperationId&&
                latest.CommittedAtUtc>=observed.InstallerPreflightAtUtc&&latest.CommittedAtUtc<=DateTimeOffset.UtcNow
                ?SecretUpgradeActivationState.Activated:SecretUpgradeActivationState.Unverified;
        }
        catch(Exception){return SecretUpgradeActivationState.Unverified;}
    }
    private static async ValueTask<bool> IsPreAuditSchemaAsync(SqliteConnection connection,SqliteTransaction transaction,CancellationToken token)
    {
        var expected=SecretAuditSchema.ToDictionary(item=>item.Name,item=>NormalizeSecretAuditSql(item.Sql),StringComparer.Ordinal);
        var seen=new HashSet<string>(StringComparer.Ordinal);
        await using(var query=connection.CreateCommand())
        {
            query.Transaction=transaction;query.CommandTimeout=3;
            query.CommandText="SELECT name,sql FROM sqlite_master WHERE name GLOB 'secret_provision_audit_*';";
            await using var reader=await query.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
                if(reader.IsDBNull(1)||!seen.Add(reader.GetString(0))||!expected.TryGetValue(reader.GetString(0),out var sql)||
                    !string.Equals(NormalizeSecretAuditSql(reader.GetString(1)),sql,StringComparison.Ordinal))return false;
        }
        if(seen.Count==0)return true;
        if(seen.Count!=expected.Count)return false;
        await using var version=connection.CreateCommand();version.Transaction=transaction;version.CommandTimeout=3;
        version.CommandText="SELECT COUNT(*) FROM secret_provision_audit_meta_v1 WHERE singleton=1 AND version=1;";
        return Convert.ToInt32(await version.ExecuteScalarAsync(token))==1;
    }
    private static async ValueTask<List<ActivationEntry>> ReadActivationChainAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken token)
    {
        await ValidateSecretRecoverySchemaV2Async(connection,transaction,token);
        var expected = ActivationSchema.ToDictionary(x=>x.Name,x=>NormalizeSecretAuditSql(x.Sql),StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await using (var query = connection.CreateCommand())
        {
            query.Transaction=transaction; query.CommandTimeout=3;
            query.CommandText="SELECT name,sql FROM sqlite_master WHERE name GLOB 'hostagent_secret_activation_*';";
            await using var reader=await query.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
                if(reader.IsDBNull(1)||!seen.Add(reader.GetString(0))||
                    !expected.TryGetValue(reader.GetString(0),out var sql)||
                    !string.Equals(NormalizeSecretAuditSql(reader.GetString(1)),sql,StringComparison.Ordinal))
                    throw new InvalidDataException("secret_activation_schema_invalid");
        }
        if (seen.Count != expected.Count) throw new InvalidDataException("secret_activation_schema_incomplete");
        var entries = new List<ActivationEntry>();
        var operations = new HashSet<Guid>();
        var products = new HashSet<Guid>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction=transaction;cmd.CommandTimeout=3;
            cmd.CommandText="""
                SELECT singleton,product_code,product_version,service_sha256,helper_sha256,install_operation_id,committed_at_ticks
                FROM hostagent_secret_activation_v2 LIMIT 2;
                """;
            await using var reader=await cmd.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token) || reader.GetInt64(0) != 1)
                throw new InvalidDataException("secret_activation_initial_missing");
            var first=ReadActivationInstallation(reader,1);
            entries.Add(new(first,1,ActivationDigest(first,1,null)));
            operations.Add(first.InstallOperationId); products.Add(first.Identity.ProductCode);
            if (await reader.ReadAsync(token)) throw new InvalidDataException("secret_activation_initial_ambiguous");
        }
        await using (var cmd=connection.CreateCommand())
        {
            cmd.Transaction=transaction;cmd.CommandTimeout=3;
            cmd.CommandText="""
                SELECT sequence,predecessor_digest,receipt_digest,product_code,product_version,service_sha256,helper_sha256,install_operation_id,committed_at_ticks
                FROM hostagent_secret_activation_successor_v2 ORDER BY sequence LIMIT 1024;
                """;
            await using var reader=await cmd.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
            {
                token.ThrowIfCancellationRequested();
                var previous=entries[^1]; var current=ReadActivationInstallation(reader,3);
                if(entries.Count>=MaximumActivationReceipts||reader.GetInt64(0)!=previous.Sequence+1||
                    !string.Equals(reader.GetString(1),previous.Digest,StringComparison.Ordinal)||
                    !IsActivationSuccessor(previous.Installation,current)||!operations.Add(current.InstallOperationId)||
                    !products.Add(current.Identity.ProductCode)) throw new InvalidDataException("secret_activation_chain_invalid");
                var digest=ActivationDigest(current,previous.Sequence+1,previous.Digest);
                if(!string.Equals(reader.GetString(2),digest,StringComparison.Ordinal))
                    throw new InvalidDataException("secret_activation_digest_mismatch");
                entries.Add(new(current,previous.Sequence+1,digest));
            }
        }
        return entries;
    }

    private static CommittedSecretWriterInstallation ReadActivationInstallation(SqliteDataReader reader,int start)
    {
        var product=reader.GetString(start);var versionText=reader.GetString(start+1);
        var service=reader.GetString(start+2);var helper=reader.GetString(start+3);var operation=reader.GetString(start+4);
        if(!Guid.TryParseExact(product,"D",out var productId)||productId.ToString("D")!=product||
            !Guid.TryParseExact(operation,"D",out var operationId)||operationId.ToString("D")!=operation||
            !Version.TryParse(versionText,out var version)||version.Revision!=-1||version.Build<0||version.ToString(3)!=versionText)
            throw new InvalidDataException("secret_activation_identity_invalid");
        var installation=new CommittedSecretWriterInstallation(new InstallerBinaryIdentity(productId,service,helper),
            version,operationId,new DateTimeOffset(reader.GetInt64(start+5),TimeSpan.Zero));
        ValidateActivationEvidence(installation);
        return installation;
    }

    private static bool IsActivationSuccessor(CommittedSecretWriterInstallation previous,CommittedSecretWriterInstallation successor) =>
        successor.ProductVersion > previous.ProductVersion && successor.CommittedAtUtc > previous.CommittedAtUtc &&
        successor.InstallOperationId != previous.InstallOperationId && successor.Identity.ProductCode != previous.Identity.ProductCode;

    private static string ActivationDigest(CommittedSecretWriterInstallation installation,int sequence,string? predecessor) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"HostAgent.SecretActivation.2|{sequence}|{predecessor ?? "ROOT"}|{installation.Identity.ProductCode:D}|{installation.ProductVersion.ToString(3)}|{installation.Identity.ServiceBinarySha256}|{installation.Identity.HelperBinarySha256}|{installation.InstallOperationId:D}|{installation.CommittedAtUtc.UtcTicks}"))));

    // Source-only trusted observer gate. The supplied tuple must come from an
    // independently established post-install observation, not the command body.
    // Open the existing protected store under the service identity and compare
    // the exact receipt and V2 schema without migration or mutation.
    internal async ValueTask<bool> HasExactSecretAuditActivationAsync(CommittedSecretWriterInstallation installation,
        System.Security.Principal.SecurityIdentifier serviceSid,CancellationToken token)
    {
        try
        {
            await using var connection=await OpenSecretAuditConnectionAsync(serviceSid,token);
            await using var transaction=connection.BeginTransaction(deferred:false);
            return await MatchesSecretAuditActivationAsync(connection,transaction,installation,token);
        }
        catch(Exception){return false;}
    }

    private static void ValidateActivationEvidence(CommittedSecretWriterInstallation installation)
    {
        if(installation?.Identity is not {} id||id.ProductCode==Guid.Empty||
            !CanonicalHash(id.ServiceBinarySha256)||!CanonicalHash(id.HelperBinarySha256)||
            installation.ProductVersion is not {} version||version.Build<0||version.Revision!=-1||
            version.Major>255||version.Minor>255||version.Build>65535||
            installation.InstallOperationId==Guid.Empty||installation.CommittedAtUtc.Offset!=TimeSpan.Zero||
            installation.CommittedAtUtc<=DateTimeOffset.UnixEpoch)
            throw new InvalidDataException("secret_activation_evidence_invalid");
    }

    private static bool CanonicalHash(string value)=>value is {Length:64}&&
        value.All(c=>c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static void BindActivation(SqliteCommand cmd,CommittedSecretWriterInstallation installation)
    {
        cmd.Parameters.AddWithValue("$product",installation.Identity.ProductCode.ToString("D"));
        cmd.Parameters.AddWithValue("$version",installation.ProductVersion.ToString(3));
        cmd.Parameters.AddWithValue("$service",installation.Identity.ServiceBinarySha256);
        cmd.Parameters.AddWithValue("$helper",installation.Identity.HelperBinarySha256);
        cmd.Parameters.AddWithValue("$operation",installation.InstallOperationId.ToString("D"));
        cmd.Parameters.AddWithValue("$at",installation.CommittedAtUtc.UtcTicks);
    }
}
