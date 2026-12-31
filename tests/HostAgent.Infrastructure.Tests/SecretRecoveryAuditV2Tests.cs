using System.Security.Principal;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Storage;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class SecretRecoveryMigrationTests
{
    private static SecretRecoveryIntent TypedRecoveryIntent(SecretProvisionIntent original)=>
        SecretRecoveryContract.Plan(original,null,new AuthenticatedAdminActor(new SecurityIdentifier("S-1-5-21-1-2-3-1002")),
            new SecretRecoveryRequest(Guid.NewGuid(),original.CorrelationId,original.Name,original.AtUtc.AddSeconds(1)),true)!;
    private static SecretRecoveryReceipt TypedReceipt(SecretRecoveryIntent intent,SecretRecoveryVerification verification)=>
        new(intent.OperationId,intent.Original,intent.RecoveryActorSid,intent.AtUtc,intent.AtUtc.AddSeconds(1),verification);

    [Fact]
    public async Task Recovery_v2_typed_apis_require_exact_v2_and_never_implicitly_migrate()
    {
        await using var f=new Fixture();await f.Initialize();
        var intent=TypedRecoveryIntent(f.Original);
        await Assert.ThrowsAsync<InvalidDataException>(async()=>await ((ISecretRecoveryAuditV2)f.Store).TryBeginAsync(intent,f.Sid,default));
        await Assert.ThrowsAsync<InvalidDataException>(async()=>await ((ISecretProvisionAuditV2)f.Store).TryBeginAsync(
            f.Original with {CorrelationId=Guid.NewGuid(),Name=SecretName.HeartbeatUrl},f.Sid,default));
        await using var c=await f.Open();
        Assert.Equal(0,await Count(c,"SELECT COUNT(*) FROM sqlite_master WHERE name='secret_provision_audit_meta_v2';"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_v2_typed_matching_terminal_only_releases_exact_original_after_reopen(bool expected)
    {
        await using var f=new Fixture();await f.Initialize();await f.Migrate();
        var recovery=(ISecretRecoveryAuditV2)f.Store;var provision=(ISecretProvisionAuditV2)f.Store;
        var intent=TypedRecoveryIntent(f.Original);var receipt=TypedReceipt(intent,expected?SecretRecoveryVerification.VerifiedExistingValue:SecretRecoveryVerification.NotVerified);
        Assert.False(await recovery.TryFinishAsync(intent,receipt,f.Sid,default));
        Assert.False(await recovery.TryBeginAsync(intent with {Original=f.Original with {Name=SecretName.PushoverUser}},f.Sid,default));
        Assert.False(await recovery.TryBeginAsync(intent with {Original=f.Original with {AtUtc=f.Original.AtUtc.AddTicks(-1)}},f.Sid,default));
        Assert.True(await recovery.TryBeginAsync(intent,f.Sid,default));
        Assert.False(await recovery.TryBeginAsync(intent with {OperationId=Guid.NewGuid()},f.Sid,default));
        Assert.False(await provision.TryFinishAsync(f.Original,SecretProvisionTerminal.Verified,f.Original.AtUtc.AddSeconds(2),f.Sid,default));
        var next=f.Original with {CorrelationId=Guid.NewGuid(),AtUtc=f.Original.AtUtc.AddSeconds(3)};
        Assert.False(await provision.TryBeginAsync(next,f.Sid,default));
        Assert.False(await recovery.TryFinishAsync(intent,receipt with {RecoveryActorSid=f.Sid},f.Sid,default));
        Assert.False(await recovery.TryFinishAsync(intent,receipt with {OperationId=Guid.NewGuid()},f.Sid,default));
        Assert.False(await recovery.TryFinishAsync(intent with {AtUtc=intent.AtUtc.AddTicks(1)},receipt,f.Sid,default));
        Assert.True(await recovery.TryFinishAsync(intent,receipt,f.Sid,default));
        Assert.False(await recovery.TryFinishAsync(intent,receipt,f.Sid,default));

        await using var reopened=new SqliteHostAgentStore(f.PathToDb);await reopened.InitializeAsync(default);
        var reopenedProvision=(ISecretProvisionAuditV2)reopened;
        Assert.Equal(expected,await reopenedProvision.TryBeginAsync(next,f.Sid,default));
        if(expected)
        {
            Assert.True(await reopenedProvision.TryFinishAsync(next,SecretProvisionTerminal.Verified,next.AtUtc.AddSeconds(1),f.Sid,default));
            Assert.False(await reopenedProvision.TryFinishAsync(next,SecretProvisionTerminal.Verified,next.AtUtc.AddSeconds(2),f.Sid,default));
        }
        Assert.True(await reopenedProvision.TryBeginAsync(next with {CorrelationId=Guid.NewGuid(),Name=SecretName.HeartbeatUrl},f.Sid,default));
    }

    [Fact]
    public async Task Recovery_v2_typed_two_store_instances_serialize_recovery_begin_once()
    {
        await using var f=new Fixture();await f.Initialize();await f.Migrate();
        await using var second=new SqliteHostAgentStore(f.PathToDb);await second.InitializeAsync(default);
        var firstIntent=TypedRecoveryIntent(f.Original);var secondIntent=TypedRecoveryIntent(f.Original);
        var results=await Task.WhenAll(Task.Run(async()=>await ((ISecretRecoveryAuditV2)f.Store).TryBeginAsync(firstIntent,f.Sid,default)),
            Task.Run(async()=>await ((ISecretRecoveryAuditV2)second).TryBeginAsync(secondIntent,f.Sid,default)));
        Assert.Single(results,x=>x);
        await using var c=await f.Open();
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM secret_provision_audit_recovery_v2;"));
    }

    [Fact]
    public async Task Recovery_lookup_binds_exact_original_and_excludes_claimed_or_verified_intents()
    {
        await using var f=new Fixture();await f.Initialize();await f.Migrate();
        var recovery=(ISecretRecoveryAuditV2)f.Store;
        var provision=(ISecretProvisionAuditV2)f.Store;
        Assert.Null(await recovery.ReadUnresolvedAsync(Guid.NewGuid(),f.Original.Name,f.Sid,default));
        Assert.Null(await recovery.ReadUnresolvedAsync(f.Original.CorrelationId,SecretName.HeartbeatUrl,f.Sid,default));
        var stored=await recovery.ReadUnresolvedAsync(f.Original.CorrelationId,f.Original.Name,f.Sid,default);
        Assert.NotNull(stored);Assert.Equal(f.Original,stored.Original);Assert.Null(stored.Terminal);
        Assert.True(await provision.TryFinishAsync(f.Original,SecretProvisionTerminal.Indeterminate,f.Original.AtUtc.AddSeconds(1),f.Sid,default));
        stored=await recovery.ReadUnresolvedAsync(f.Original.CorrelationId,f.Original.Name,f.Sid,default);
        Assert.Equal(SecretProvisionTerminal.Indeterminate,stored!.Terminal);
        Assert.True(await recovery.TryBeginAsync(TypedRecoveryIntent(f.Original),f.Sid,default));
        Assert.Null(await recovery.ReadUnresolvedAsync(f.Original.CorrelationId,f.Original.Name,f.Sid,default));
        var verified=f.Original with {CorrelationId=Guid.NewGuid(),Name=SecretName.HeartbeatUrl};
        Assert.True(await provision.TryBeginAsync(verified,f.Sid,default));
        Assert.True(await provision.TryFinishAsync(verified,SecretProvisionTerminal.Verified,verified.AtUtc.AddSeconds(1),f.Sid,default));
        Assert.Null(await recovery.ReadUnresolvedAsync(verified.CorrelationId,verified.Name,f.Sid,default));
    }
}
