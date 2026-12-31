using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class SecretRecoveryMigrationTests
{
    private static CommittedSecretWriterInstallation Activation()=>new(
        new InstallerBinaryIdentity(Guid.NewGuid(),new string('A',64),new string('B',64)),
        new Version(1,2,22),Guid.NewGuid(),new DateTimeOffset(2026,1,1,0,0,0,TimeSpan.Zero));

    [Fact]
    public async Task Activation_migration_and_receipt_rollback_together_and_preserve_original()
    {
        await using var f=new Fixture();await f.Initialize();var proof=Activation();
        await using var c=await f.Open();
        await using(var tx=c.BeginTransaction(deferred:false))
        {
            Assert.False(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,tx,proof,default));
            await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,proof,default);
            Assert.True(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,tx,proof,default));
            tx.Rollback();
        }
        Assert.Equal(0,await Count(c,"SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'hostagent_secret_activation_*';"));
        Assert.Equal(0,await Count(c,"SELECT COUNT(*) FROM sqlite_master WHERE name='secret_provision_audit_meta_v2';"));
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM secret_provision_audit_v1;"));
    }

    [Fact]
    public async Task Activation_committed_matches_exact_identity_and_refuses_rebinding()
    {
        await using var f=new Fixture();await f.Initialize();var proof=Activation();
        await using(var c=await f.Open())
        await using(var tx=c.BeginTransaction(deferred:false))
        {await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,proof,default);tx.Commit();}
        await using var reopened=await f.Open();
        await using(var tx=reopened.BeginTransaction(deferred:false))
        {
            Assert.True(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(reopened,tx,proof,default));
            foreach(var wrong in new[]{proof with {InstallOperationId=Guid.NewGuid()},proof with {ProductVersion=new Version(1,2,21)},
                proof with {Identity=proof.Identity with {ProductCode=Guid.NewGuid()}},
                proof with {Identity=proof.Identity with {ServiceBinarySha256=new string('C',64)}},
                proof with {Identity=proof.Identity with {HelperBinarySha256=new string('D',64)}},
                proof with {CommittedAtUtc=proof.CommittedAtUtc.AddTicks(1)}})
                Assert.False(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(reopened,tx,wrong,default));
            await Assert.ThrowsAsync<InvalidDataException>(async()=>await SqliteHostAgentStore.StageSecretAuditActivationAsync(reopened,tx,Activation(),default));
            tx.Rollback();
        }
        await Assert.ThrowsAsync<SqliteException>(()=>Execute(reopened,"DELETE FROM hostagent_secret_activation_v2;"));
        await Assert.ThrowsAsync<SqliteException>(()=>Execute(reopened,"UPDATE hostagent_secret_activation_v2 SET product_version='1.2.21';"));
    }

    [Fact]
    public async Task V2_without_receipt_and_tampered_receipt_schema_are_not_active()
    {
        await using(var f=new Fixture())
        {
            await f.Initialize();await f.Migrate();var proof=Activation();
            await using var c=await f.Open();await using var tx=c.BeginTransaction(deferred:false);
            Assert.False(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,tx,proof,default));
            await Assert.ThrowsAsync<InvalidDataException>(async()=>await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,proof,default));
        }
        await using(var f=new Fixture())
        {
            await f.Initialize();var proof=Activation();await using var c=await f.Open();
            await using(var tx=c.BeginTransaction(deferred:false))
            {await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,proof,default);tx.Commit();}
            await Execute(c,"DROP TRIGGER hostagent_secret_activation_no_delete_v2;");
            await using var check=c.BeginTransaction(deferred:false);
            Assert.False(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,check,proof,default));
        }
    }

    [Fact]
    public async Task Invalid_install_evidence_and_cancellation_make_no_activation()
    {
        await using var f=new Fixture();await f.Initialize();var proof=Activation();
        await using var c=await f.Open();await using(var tx=c.BeginTransaction(deferred:false))
        {
            await Assert.ThrowsAsync<InvalidDataException>(async()=>await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,
                proof with {Identity=proof.Identity with {ServiceBinarySha256="invalid"}},default));
            await Assert.ThrowsAsync<OperationCanceledException>(async()=>await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,
                proof,new CancellationToken(true)));
            tx.Rollback();
        }
        Assert.Equal(0,await Count(c,"SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'hostagent_secret_activation_*';"));
    }

    [Fact]
    public async Task Fresh_pre_audit_store_stages_exact_empty_v2_and_one_receipt()
    {
        await using var f=new Fixture();await f.Store.InitializeAsync(default);var proof=Activation();
        await using var c=await f.Open();
        Assert.Equal(0,await Count(c,"SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'secret_provision_audit_*';"));
        await using(var tx=c.BeginTransaction(deferred:false))
        {await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,proof,default);tx.Commit();}
        Assert.Equal(0,await Count(c,"SELECT COUNT(*) FROM secret_provision_audit_v1;"));
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_v2;"));
        await using var read=c.BeginTransaction(deferred:false);
        Assert.True(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,read,proof,default));
    }

    [Fact]
    public async Task Trusted_observation_gate_reads_exact_protected_receipt_without_migration()
    {
        await using var f=new Fixture();await f.Initialize();var proof=Activation();
        CommittedSecretWriterInstallation? observed=proof;
        var gate=new ObservedSecretCommandActivationGate(f.Store,f.Sid,_=>ValueTask.FromResult<CommittedSecretWriterInstallation?>(observed));
        Assert.False(await gate.IsActiveAsync(default));
        await using(var c=await f.Open())
        {
            Assert.Equal(0,await Count(c,"SELECT COUNT(*) FROM sqlite_master WHERE name='secret_provision_audit_meta_v2';"));
            await using var tx=c.BeginTransaction(deferred:false);
            await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,proof,default);tx.Commit();
        }
        Assert.True(await gate.IsActiveAsync(default));
        observed=proof with {InstallOperationId=Guid.NewGuid()};
        Assert.False(await gate.IsActiveAsync(default));
        observed=null;Assert.False(await gate.IsActiveAsync(default));
        Assert.False(await gate.IsActiveAsync(new CancellationToken(true)));
    }
}
