using Microsoft.Data.Sqlite;
using System.Security.Principal;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Security;
using HostAgent.Infrastructure.Storage;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class SecretRecoveryMigrationTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string root=Path.Combine(Path.GetTempPath(),"HostAgentRecoveryMigration-"+Guid.NewGuid().ToString("N"));
        public SecurityIdentifier Sid {get;}
        public string PathToDb {get;}
        public SqliteHostAgentStore Store {get;}
        public SecretProvisionIntent Original {get;}
        public Fixture()
        {
            using var identity=WindowsIdentity.GetCurrent();Sid=identity.User!;
            HostAgentDataDirectory.EnsureSecure(root,Sid);
            PathToDb=Path.Combine(root,"synthetic.db");Store=new(PathToDb);
            Original=new(Guid.NewGuid(),Sid,SecretName.PushoverToken,DateTimeOffset.Parse("2026-12-31T12:00:00Z"));
        }
        public async Task Initialize()
        {
            await Store.InitializeAsync(default);
            Assert.True(await ((ISecretProvisionAudit)Store).TryBeginAsync(Original,Sid,default));
        }
        public async ValueTask<SqliteConnection> Open()
        {
            var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=PathToDb,Pooling=false}.ToString());
            await c.OpenAsync();await Execute(c,"PRAGMA synchronous=FULL; PRAGMA busy_timeout=2000;");
            return c;
        }
        public async Task Migrate()
        {
            await using var c=await Open();await using var tx=c.BeginTransaction(deferred:false);
            await SqliteHostAgentStore.PrepareSecretRecoverySchemaV2Async(c,tx,default);tx.Commit();
        }
        public async ValueTask DisposeAsync()
        {
            await Store.DisposeAsync();if(Directory.Exists(root))Directory.Delete(root,true);
        }
    }

    private static async Task Execute(SqliteConnection c,string sql,SqliteTransaction? tx=null)
    {
        await using var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;cmd.CommandTimeout=3;
        await cmd.ExecuteNonQueryAsync();
    }
    private static async Task<long> Count(SqliteConnection c,string sql)
    {
        await using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=3;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
    private static async Task InsertRecovery(SqliteConnection c,SecretProvisionIntent original,Guid op,
        SecurityIdentifier actor,string phase,string outcome,SqliteTransaction? tx=null)
    {
        await using var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandTimeout=3;
        cmd.CommandText="""
            INSERT INTO secret_provision_audit_recovery_v2(operation_id,original_correlation_id,original_actor_sid,secret_name,
            original_at_utc_ticks,recovery_actor_sid,intent_at_utc_ticks,at_utc_ticks,phase,outcome)
            VALUES($op,$original,$originalActor,$name,$originalTime,$recoveryActor,$intentTime,$at,$phase,$outcome);
            """;
        cmd.Parameters.AddWithValue("$op",op.ToString("D"));
        cmd.Parameters.AddWithValue("$original",original.CorrelationId.ToString("D"));
        cmd.Parameters.AddWithValue("$originalActor",original.ActorSid.Value);
        cmd.Parameters.AddWithValue("$name",original.Name.ToString());
        cmd.Parameters.AddWithValue("$originalTime",original.AtUtc.UtcTicks);
        cmd.Parameters.AddWithValue("$recoveryActor",actor.Value);
        cmd.Parameters.AddWithValue("$intentTime",original.AtUtc.AddSeconds(1).UtcTicks);
        cmd.Parameters.AddWithValue("$at",original.AtUtc.AddSeconds(phase=="intent"?1:2).UtcTicks);
        cmd.Parameters.AddWithValue("$phase",phase);cmd.Parameters.AddWithValue("$outcome",outcome);
        await cmd.ExecuteNonQueryAsync();
    }
    private static async Task InsertProvision(SqliteConnection c,SecretProvisionIntent original,string phase="intent",string outcome="pending")
    {
        await using var cmd=c.CreateCommand();cmd.CommandTimeout=3;
        cmd.CommandText="""
            INSERT INTO secret_provision_audit_v1(correlation_id,actor_sid,secret_name,at_utc_ticks,phase,outcome)
            VALUES($id,$actor,$name,$time,$phase,$outcome);
            """;
        cmd.Parameters.AddWithValue("$id",original.CorrelationId.ToString("D"));cmd.Parameters.AddWithValue("$actor",original.ActorSid.Value);
        cmd.Parameters.AddWithValue("$name",original.Name.ToString());cmd.Parameters.AddWithValue("$time",original.AtUtc.UtcTicks);
        cmd.Parameters.AddWithValue("$phase",phase);cmd.Parameters.AddWithValue("$outcome",outcome);
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Recovery_migration_preserves_original_rows_and_old_v1_reader_refuses_v2_after_reopen()
    {
        await using var f=new Fixture();await f.Initialize();
        Assert.True(await ((ISecretProvisionAudit)f.Store).TryFinishAsync(f.Original,SecretProvisionTerminal.Indeterminate,
            f.Original.AtUtc.AddSeconds(1),f.Sid,default));
        await f.Migrate();
        await using(var c=await f.Open())
        {
            await using(var tx=c.BeginTransaction(deferred:false))
            {await SqliteHostAgentStore.ValidateSecretRecoverySchemaV2Async(c,tx,default);tx.Commit();}
            await using var q=c.CreateCommand();q.CommandText="SELECT correlation_id,actor_sid,secret_name,at_utc_ticks,phase,outcome FROM secret_provision_audit_v1 ORDER BY at_utc_ticks;";
            await using var reader=await q.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(f.Original.CorrelationId.ToString("D"),reader.GetString(0));Assert.Equal(f.Sid.Value,reader.GetString(1));
            Assert.Equal(f.Original.Name.ToString(),reader.GetString(2));Assert.Equal(f.Original.AtUtc.UtcTicks,reader.GetInt64(3));
            Assert.Equal("intent",reader.GetString(4));Assert.Equal("pending",reader.GetString(5));
            Assert.True(await reader.ReadAsync());Assert.Equal("terminal",reader.GetString(4));Assert.Equal("indeterminate",reader.GetString(5));
            Assert.False(await reader.ReadAsync());
        }
        await using var oldReader=new SqliteHostAgentStore(f.PathToDb);await oldReader.InitializeAsync(default);
        await Assert.ThrowsAsync<InvalidDataException>(async()=>await ((ISecretProvisionAudit)oldReader).TryBeginAsync(
            f.Original with {CorrelationId=Guid.NewGuid(),Name=SecretName.HeartbeatUrl},f.Sid,default));
    }

    [Fact]
    public async Task Recovery_migration_uncommitted_transaction_rolls_back_to_exact_v1()
    {
        await using var f=new Fixture();await f.Initialize();
        await using(var c=await f.Open())
        {
            await using var tx=c.BeginTransaction(deferred:false);
            await SqliteHostAgentStore.PrepareSecretRecoverySchemaV2Async(c,tx,default);
            tx.Rollback();
        }
        await using(var c=await f.Open())
        {
            Assert.Equal(0,await Count(c,"SELECT COUNT(*) FROM sqlite_master WHERE name='secret_provision_audit_meta_v2';"));
            await using var tx=c.BeginTransaction(deferred:false);
            await Assert.ThrowsAsync<InvalidDataException>(async()=>await SqliteHostAgentStore.ValidateSecretRecoverySchemaV2Async(c,tx,default));
        }
        Assert.True(await ((ISecretProvisionAudit)f.Store).TryBeginAsync(
            f.Original with {CorrelationId=Guid.NewGuid(),Name=SecretName.HeartbeatUrl},f.Sid,default));
    }

    [Fact]
    public async Task Recovery_migration_refuses_unknown_object_set_and_invalid_v2_meta()
    {
        await using var f=new Fixture();await f.Initialize();
        await using var c=await f.Open();
        await Execute(c,"CREATE TABLE secret_provision_audit_unknown(a INTEGER);");
        await using(var tx=c.BeginTransaction(deferred:false))
        {
            await Assert.ThrowsAsync<InvalidDataException>(async()=>await SqliteHostAgentStore.PrepareSecretRecoverySchemaV2Async(c,tx,default));
            tx.Rollback();
        }
        Assert.Equal(0,await Count(c,"SELECT COUNT(*) FROM sqlite_master WHERE name='secret_provision_audit_meta_v2';"));
        await Execute(c,"DROP TABLE secret_provision_audit_unknown;");
        await f.Migrate();
        await Execute(c,"DELETE FROM secret_provision_audit_meta_v2;");
        await using var tx2=c.BeginTransaction(deferred:false);
        await Assert.ThrowsAsync<InvalidDataException>(async()=>await SqliteHostAgentStore.ValidateSecretRecoverySchemaV2Async(c,tx2,default));
    }

    [Theory]
    [InlineData("verified_existing_value",true)]
    [InlineData("not_verified",false)]
    public async Task Recovery_migration_only_exact_committed_verified_terminal_releases_original_block(string outcome,bool release)
    {
        await using var f=new Fixture();await f.Initialize();await f.Migrate();
        var op=Guid.NewGuid();var actor=new SecurityIdentifier("S-1-5-21-1-2-3-1002");
        await using(var c=await f.Open())
        {
            await Assert.ThrowsAsync<SqliteException>(()=>InsertRecovery(c,f.Original,op,actor,"terminal",outcome));
            await InsertRecovery(c,f.Original,op,actor,"intent","pending");
            await Assert.ThrowsAsync<SqliteException>(()=>InsertProvision(c,f.Original with {CorrelationId=Guid.NewGuid()}));
            await Assert.ThrowsAsync<SqliteException>(()=>InsertProvision(c,f.Original,"terminal","verified"));
            await Assert.ThrowsAsync<SqliteException>(()=>InsertRecovery(c,f.Original,Guid.NewGuid(),actor,"intent","pending"));
            await Assert.ThrowsAsync<SqliteException>(()=>InsertRecovery(c,f.Original,op,f.Sid,"terminal",outcome));
            await Assert.ThrowsAsync<SqliteException>(()=>InsertRecovery(c,f.Original with {Name=SecretName.HeartbeatUrl},op,actor,"terminal",outcome));
            await InsertRecovery(c,f.Original,op,actor,"terminal",outcome);
            await Assert.ThrowsAsync<SqliteException>(()=>InsertRecovery(c,f.Original,op,actor,"terminal","verified_existing_value"));
            await Assert.ThrowsAsync<SqliteException>(()=>Execute(c,"UPDATE secret_provision_audit_recovery_v2 SET outcome='verified_existing_value';"));
            await Assert.ThrowsAsync<SqliteException>(()=>Execute(c,"DELETE FROM secret_provision_audit_recovery_v2;"));
            await Assert.ThrowsAsync<SqliteException>(()=>Execute(c,"DELETE FROM secret_provision_audit_v1;"));
        }
        await using(var reopened=await f.Open())
        {
            var next=f.Original with {CorrelationId=Guid.NewGuid(),AtUtc=f.Original.AtUtc.AddSeconds(3)};
            if(release)await InsertProvision(reopened,next);
            else await Assert.ThrowsAsync<SqliteException>(()=>InsertProvision(reopened,next));
            await InsertProvision(reopened,next with {CorrelationId=Guid.NewGuid(),Name=SecretName.HeartbeatUrl});
        }
    }

    [Fact]
    public async Task Recovery_migration_concurrent_recovery_intents_allow_only_one_original_binding()
    {
        await using var f=new Fixture();await f.Initialize();await f.Migrate();
        var actor=new SecurityIdentifier("S-1-5-21-1-2-3-1002");
        async Task<bool> Attempt()
        {
            await using var c=await f.Open();
            try
            {
                await using var tx=c.BeginTransaction(deferred:false);
                await InsertRecovery(c,f.Original,Guid.NewGuid(),actor,"intent","pending",tx);
                tx.Commit();return true;
            }
            catch(SqliteException ex) when(ex.SqliteErrorCode==19) {return false;}
        }
        var results=await Task.WhenAll(Task.Run(Attempt),Task.Run(Attempt));
        Assert.Single(results,x=>x);
        await using var check=await f.Open();
        Assert.Equal(1,await Count(check,"SELECT COUNT(*) FROM secret_provision_audit_recovery_v2;"));
    }
}
