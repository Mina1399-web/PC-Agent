using Microsoft.Data.Sqlite;
using System.Security.Principal;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Security;
using HostAgent.Infrastructure.Storage;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class SecretProvisionAuditTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-31T12:00:00Z");
    private static string NewRoot() => Path.Combine(Path.GetTempPath(),"HostAgentSecretAudit-"+Guid.NewGuid().ToString("N"));
    private static async Task<SqliteConnection> Open(string path)
    {
        var connection=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString());
        await connection.OpenAsync();return connection;
    }

    [Fact]
    public async Task Secret_audit_intent_terminal_are_durable_typed_and_main_schema_stays_v4()
    {
        using var identity=WindowsIdentity.GetCurrent();var sid=identity.User!;var root=NewRoot();
        try
        {
            HostAgentDataDirectory.EnsureSecure(root,sid);var path=Path.Combine(root,"synthetic.db");
            var intent=new SecretProvisionIntent(Guid.NewGuid(),sid,SecretName.PushoverUser,Now);
            await using(var store=new SqliteHostAgentStore(path))
            {
                await store.InitializeAsync(default);
                Assert.True(await ((ISecretProvisionAudit)store).TryBeginAsync(intent,sid,default));
                Assert.False(await ((ISecretProvisionAudit)store).TryBeginAsync(intent with {CorrelationId=Guid.NewGuid()},sid,default));
                Assert.Equal(4,await store.GetSchemaVersionAsync(default));
            }
            // Re-open independently; persisted intent prevents a duplicate, not just in-memory state.
            await using(var reopened=new SqliteHostAgentStore(path))
            {
                await reopened.InitializeAsync(default);var audit=(ISecretProvisionAudit)reopened;
                Assert.False(await audit.TryBeginAsync(intent with {CorrelationId=Guid.NewGuid()},sid,default));
                Assert.False(await audit.TryFinishAsync(intent with {Name=SecretName.HeartbeatUrl},SecretProvisionTerminal.Verified,Now.AddSeconds(1),sid,default));
                Assert.True(await audit.TryFinishAsync(intent,SecretProvisionTerminal.Verified,Now.AddSeconds(1),sid,default));
                Assert.False(await audit.TryFinishAsync(intent,SecretProvisionTerminal.Verified,Now.AddSeconds(2),sid,default));
                Assert.True(await audit.TryBeginAsync(intent with {CorrelationId=Guid.NewGuid(),AtUtc=Now.AddSeconds(3)},sid,default));
                Assert.Equal(4,await reopened.GetSchemaVersionAsync(default));
            }
            await using var connection=await Open(path);await using var query=connection.CreateCommand();
            query.CommandText="SELECT correlation_id,actor_sid,secret_name,at_utc_ticks,phase,outcome FROM secret_provision_audit_v1 ORDER BY at_utc_ticks;";
            await using(var reader=await query.ExecuteReaderAsync())
            {
                Assert.Equal(6,reader.FieldCount);Assert.True(await reader.ReadAsync());
                Assert.Equal(intent.CorrelationId.ToString("D"),reader.GetString(0));Assert.Equal(sid.Value,reader.GetString(1));
                Assert.Equal("PushoverUser",reader.GetString(2));Assert.Equal(Now.UtcTicks,reader.GetInt64(3));
                Assert.Equal("intent",reader.GetString(4));Assert.Equal("pending",reader.GetString(5));
                Assert.True(await reader.ReadAsync());Assert.Equal("terminal",reader.GetString(4));Assert.Equal("verified",reader.GetString(5));
                Assert.True(await reader.ReadAsync());Assert.Equal("pending",reader.GetString(5));Assert.False(await reader.ReadAsync());
            }
            query.CommandText="DELETE FROM secret_provision_audit_v1;";
            await Assert.ThrowsAsync<SqliteException>(async()=>await query.ExecuteNonQueryAsync());
            query.CommandText="UPDATE secret_provision_audit_v1 SET outcome='indeterminate';";
            await Assert.ThrowsAsync<SqliteException>(async()=>await query.ExecuteNonQueryAsync());
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }

    [Fact]
    public async Task Secret_audit_indeterminate_remains_unresolved_and_other_name_is_independent()
    {
        using var identity=WindowsIdentity.GetCurrent();var sid=identity.User!;var root=NewRoot();
        try
        {
            HostAgentDataDirectory.EnsureSecure(root,sid);var path=Path.Combine(root,"synthetic.db");
            await using var store=new SqliteHostAgentStore(path);await store.InitializeAsync(default);var audit=(ISecretProvisionAudit)store;
            var intent=new SecretProvisionIntent(Guid.NewGuid(),sid,SecretName.HeartbeatUrl,Now);
            Assert.False(await audit.TryFinishAsync(intent,SecretProvisionTerminal.Verified,Now,sid,default));
            Assert.True(await audit.TryBeginAsync(intent,sid,default));
            Assert.True(await audit.TryFinishAsync(intent,SecretProvisionTerminal.Indeterminate,Now,sid,default));
            Assert.False(await audit.TryBeginAsync(intent with {CorrelationId=Guid.NewGuid()},sid,default));
            Assert.True(await audit.TryBeginAsync(intent with {CorrelationId=Guid.NewGuid(),Name=SecretName.PushoverToken},sid,default));
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }

    [Fact]
    public async Task Secret_audit_indeterminate_is_final_attempt_but_unresolved_across_reopen_no_clearance()
    {
        using var identity=WindowsIdentity.GetCurrent();var sid=identity.User!;var root=NewRoot();
        try
        {
            HostAgentDataDirectory.EnsureSecure(root,sid);var path=Path.Combine(root,"synthetic.db");
            var intent=new SecretProvisionIntent(Guid.NewGuid(),sid,SecretName.PushoverToken,Now);
            await using(var first=new SqliteHostAgentStore(path))
            {
                await first.InitializeAsync(default);var audit=(ISecretProvisionAudit)first;
                Assert.True(await audit.TryBeginAsync(intent,sid,default));
                Assert.True(await audit.TryFinishAsync(intent,SecretProvisionTerminal.Indeterminate,Now,sid,default));
            }
            await using var reopened=new SqliteHostAgentStore(path);await reopened.InitializeAsync(default);
            var second=(ISecretProvisionAudit)reopened;
            // V1 cannot replace a terminal indeterminate attempt with verified or clear its block.
            Assert.False(await second.TryFinishAsync(intent,SecretProvisionTerminal.Verified,Now.AddSeconds(1),sid,default));
            Assert.False(await second.TryBeginAsync(intent with {CorrelationId=Guid.NewGuid(),AtUtc=Now.AddSeconds(2)},sid,default));
            Assert.True(await second.TryBeginAsync(intent with {CorrelationId=Guid.NewGuid(),Name=SecretName.HeartbeatUrl,AtUtc=Now.AddSeconds(2)},sid,default));
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }
    [Fact]
    public async Task Secret_audit_schema_drift_and_identity_mismatch_fail_closed()
    {
        using var identity=WindowsIdentity.GetCurrent();var sid=identity.User!;var root=NewRoot();
        try
        {
            HostAgentDataDirectory.EnsureSecure(root,sid);var path=Path.Combine(root,"synthetic.db");
            await using var store=new SqliteHostAgentStore(path);await store.InitializeAsync(default);var audit=(ISecretProvisionAudit)store;
            var intent=new SecretProvisionIntent(Guid.NewGuid(),sid,SecretName.PushoverToken,Now);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async()=>await audit.TryBeginAsync(intent,new SecurityIdentifier("S-1-5-21-1-2-3-9999"),default));
            Assert.True(await audit.TryBeginAsync(intent,sid,default));
            await using(var connection=await Open(path))
            {
                await using var query=connection.CreateCommand();query.CommandText="DROP TRIGGER secret_provision_audit_no_delete_v1;";
                await query.ExecuteNonQueryAsync();
            }
            await Assert.ThrowsAsync<InvalidDataException>(async()=>await audit.TryFinishAsync(intent,SecretProvisionTerminal.Verified,Now,sid,default));
            Assert.Equal(4,await store.GetSchemaVersionAsync(default));
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }

    [Fact]
    public async Task Secret_audit_two_store_instances_never_admit_two_pending_intents_for_same_name()
    {
        using var identity=WindowsIdentity.GetCurrent();var sid=identity.User!;var root=NewRoot();
        try
        {
            HostAgentDataDirectory.EnsureSecure(root,sid);var path=Path.Combine(root,"synthetic.db");
            await using var a=new SqliteHostAgentStore(path);await using var b=new SqliteHostAgentStore(path);
            await a.InitializeAsync(default);await b.InitializeAsync(default);
            var go=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var intent=new SecretProvisionIntent(Guid.NewGuid(),sid,SecretName.PushoverToken,Now);
            async Task<bool> Attempt(ISecretProvisionAudit audit,SecretProvisionIntent value)
            { await go.Task;return await audit.TryBeginAsync(value,sid,default); }
            var first=Task.Run(()=>Attempt(a,intent));var second=Task.Run(()=>Attempt(b,intent with {CorrelationId=Guid.NewGuid()}));
            go.SetResult();var outcomes=await Task.WhenAll(first,second);
            Assert.Single(outcomes,outcome=>outcome);
            await using var connection=await Open(path);await using var query=connection.CreateCommand();
            query.CommandText="SELECT COUNT(*) FROM secret_provision_audit_v1 WHERE phase='intent';";
            Assert.Equal(1L,(long)(await query.ExecuteScalarAsync())!);
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }
    [Fact]
    public async Task Secret_audit_not_initialized_or_cancelled_does_not_create_database()
    {
        using var identity=WindowsIdentity.GetCurrent();var sid=identity.User!;var root=NewRoot();var path=Path.Combine(root,"synthetic.db");
        await using var store=new SqliteHostAgentStore(path);var audit=(ISecretProvisionAudit)store;
        var intent=new SecretProvisionIntent(Guid.NewGuid(),sid,SecretName.PushoverToken,Now);
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await audit.TryBeginAsync(intent,sid,default));
        using var cts=new CancellationTokenSource();cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await audit.TryBeginAsync(intent,sid,cts.Token));
        Assert.False(Directory.Exists(root));
    }
}
