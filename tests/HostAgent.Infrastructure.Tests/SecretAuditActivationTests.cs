using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class SecretRecoveryMigrationTests
{
    [Fact]
    public async Task Witnessed_activation_first_commit_and_idempotence_are_atomic()
    {
        await using var f=new Fixture();await f.Initialize();var proof=Activation();
        await using var connection=await f.Open();
        var evidence=new ServiceWriterActivationEvidence(proof,null,PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        var calls=0;
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>++calls==1?evidence:null,default));
        Assert.Equal(0,await Count(connection,"SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'hostagent_secret_activation_*';"));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>evidence,default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>evidence,default));
        Assert.Equal(1,await Count(connection,"SELECT COUNT(*) FROM hostagent_secret_activation_v2;"));
        Assert.Equal(0,await Count(connection,"SELECT COUNT(*) FROM hostagent_secret_activation_successor_v2;"));
        Assert.Equal(1,await Count(connection,"SELECT COUNT(*) FROM secret_provision_audit_v1;"));
    }

    [Fact]
    public async Task Witnessed_successor_requires_exact_prior_operation_and_fresh_second_observation()
    {
        await using var f=new Fixture();await f.Initialize();var first=Activation();var second=Upgrade(first,23);
        await using var connection=await f.Open();
        var initial=new ServiceWriterActivationEvidence(first,null,PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>initial,default));
        var correct=new ServiceWriterActivationEvidence(second,new(first.Identity,first.InstallOperationId),PolicyGenerationJournalV2RecordPurpose.Upgrade);
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>correct with{Prior=null},default));
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>correct with{Prior=new(first.Identity,Guid.NewGuid())},default));
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>correct with{Prior=new(second.Identity,first.InstallOperationId)},default));
        var calls=0;
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>++calls==1?correct:initial,default));
        Assert.Equal(0,await Count(connection,"SELECT COUNT(*) FROM hostagent_secret_activation_successor_v2;"));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>correct,default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>correct,default));
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>initial,default));
        Assert.Equal(1,await Count(connection,"SELECT COUNT(*) FROM hostagent_secret_activation_successor_v2;"));
        Assert.Equal(1,await Count(connection,"SELECT COUNT(*) FROM secret_provision_audit_v1;"));
    }

    [Fact]
    public async Task Private_successor_must_be_witness_activated_before_next_upgrade()
    {
        await using var f=new Fixture();await f.Initialize();var first=Activation();var second=Upgrade(first,23);
        await using var c=await f.Open();
        var initial=new ServiceWriterActivationEvidence(first,null,PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>initial,default));
        var observed=new SecretRegisteredWriterObservation(second.Identity.ProductCode,second.ProductVersion,
            second.Identity.ServiceBinarySha256,second.Identity.HelperBinarySha256,second.InstallOperationId,
            PolicyGenerationJournalV2RecordPurpose.Upgrade,first.CommittedAtUtc,first.InstallOperationId);
        var target=new Version(1,2,24);
        await using(var read=c.BeginTransaction(deferred:true))
        {
            var state=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default);
            Assert.Equal(SecretUpgradeActivationState.Unverified,state);
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,target,state));
        }
        var successor=new ServiceWriterActivationEvidence(second,new(first.Identity,first.InstallOperationId),PolicyGenerationJournalV2RecordPurpose.Upgrade);
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>successor with{Prior=new(first.Identity,Guid.NewGuid())},default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>successor,default));
        await using(var read=c.BeginTransaction(deferred:true))
        {
            var state=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default);
            Assert.Equal(SecretUpgradeActivationState.Activated,state);
            Assert.Equal("activated-upgrade",SecretRegisteredWriterObserver.ClassifyUpgrade(observed,target,state)?.Route);
            foreach(var bad in new[]{observed with{InstallOperationId=Guid.NewGuid()},observed with{ServiceSha256=new string('E',64)},observed with{HelperSha256=new string('F',64)},observed with{InstallerPreflightAtUtc=second.CommittedAtUtc.AddMinutes(1)}})
            {
                var invalid=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,bad,default);
                Assert.Equal(SecretUpgradeActivationState.Unverified,invalid);
                Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(bad,target,invalid));
            }
        }
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_v2;"));
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_successor_v2;"));
    }

    [Fact]
    public async Task Second_private_successor_requires_exact_witness_before_next_upgrade()
    {
        await using var f=new Fixture();await f.Initialize();var root=Activation();var first=Upgrade(root,23);var second=Upgrade(first,24);
        await using var c=await f.Open();
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>new(root,null,PolicyGenerationJournalV2RecordPurpose.FreshInstall),default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>new(first,new(root.Identity,root.InstallOperationId),PolicyGenerationJournalV2RecordPurpose.Upgrade),default));
        var observed=new SecretRegisteredWriterObservation(second.Identity.ProductCode,second.ProductVersion,
            second.Identity.ServiceBinarySha256,second.Identity.HelperBinarySha256,second.InstallOperationId,
            PolicyGenerationJournalV2RecordPurpose.Upgrade,first.CommittedAtUtc,first.InstallOperationId);
        var target=new Version(1,2,25);
        await using(var read=c.BeginTransaction(deferred:true))
        {
            var state=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default);
            Assert.Equal(SecretUpgradeActivationState.Unverified,state);
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,target,state));
        }
        var successor=new ServiceWriterActivationEvidence(second,new(first.Identity,first.InstallOperationId),PolicyGenerationJournalV2RecordPurpose.Upgrade);
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>successor with{Prior=new(root.Identity,root.InstallOperationId)},default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>successor,default));
        await using(var read=c.BeginTransaction(deferred:true))
        {
            var state=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default);
            Assert.Equal(SecretUpgradeActivationState.Activated,state);
            Assert.Equal("activated-upgrade",SecretRegisteredWriterObserver.ClassifyUpgrade(observed,target,state)?.Route);
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,new Version(1,2,24),state));
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,new Version(1,2,23),state));
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,new Version(1,2,26),state));
            var bad=observed with{InstallOperationId=Guid.NewGuid()};
            var invalid=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,bad,default);
            Assert.Equal(SecretUpgradeActivationState.Unverified,invalid);
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(bad,target,invalid));
        }
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_v2;"));
        Assert.Equal(2,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_successor_v2;"));
    }

    [Fact]
    public async Task Third_private_successor_requires_exact_witness_before_next_upgrade()
    {
        await using var f=new Fixture();await f.Initialize();var root=Activation();var first=Upgrade(root,23);var second=Upgrade(first,24);var third=Upgrade(second,25);
        await using var c=await f.Open();
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>new(root,null,PolicyGenerationJournalV2RecordPurpose.FreshInstall),default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>new(first,new(root.Identity,root.InstallOperationId),PolicyGenerationJournalV2RecordPurpose.Upgrade),default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>new(second,new(first.Identity,first.InstallOperationId),PolicyGenerationJournalV2RecordPurpose.Upgrade),default));
        var observed=new SecretRegisteredWriterObservation(third.Identity.ProductCode,third.ProductVersion,
            third.Identity.ServiceBinarySha256,third.Identity.HelperBinarySha256,third.InstallOperationId,
            PolicyGenerationJournalV2RecordPurpose.Upgrade,second.CommittedAtUtc,second.InstallOperationId);
        var target=new Version(1,2,26);
        await using(var read=c.BeginTransaction(deferred:true))
        {
            var state=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default);
            Assert.Equal(SecretUpgradeActivationState.Unverified,state);
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,target,state));
        }
        var successor=new ServiceWriterActivationEvidence(third,new(second.Identity,second.InstallOperationId),PolicyGenerationJournalV2RecordPurpose.Upgrade);
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>successor with{Prior=new(root.Identity,root.InstallOperationId)},default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>successor,default));
        await using(var read=c.BeginTransaction(deferred:true))
        {
            var state=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default);
            Assert.Equal(SecretUpgradeActivationState.Activated,state);
            Assert.Equal("activated-upgrade",SecretRegisteredWriterObserver.ClassifyUpgrade(observed,target,state)?.Route);
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,new Version(1,2,25),state));
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,new Version(1,2,24),state));
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,new Version(1,2,27),state));
            foreach(var bad in new []
            {
                observed with{InstallOperationId=Guid.NewGuid()},
                observed with{ProductCode=Guid.NewGuid()},
                observed with{ServiceSha256=new string('F',64)},
                observed with{HelperSha256=new string('F',64)},
                observed with{InstallerPreflightAtUtc=third.CommittedAtUtc.AddSeconds(1)}
            })
            {
                var invalid=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,bad,default);
                Assert.Equal(SecretUpgradeActivationState.Unverified,invalid);
                Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(bad,target,invalid));
            }
        }
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_v2;"));
        Assert.Equal(3,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_successor_v2;"));
    }

    [Fact]
    public async Task Fourth_private_successor_requires_exact_witness_before_public_upgrade()
    {
        await using var f=new Fixture();await f.Initialize();var root=Activation();var first=Upgrade(root,23);var second=Upgrade(first,24);var third=Upgrade(second,25);var fourth=Upgrade(third,26);
        await using var c=await f.Open();
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>new(root,null,PolicyGenerationJournalV2RecordPurpose.FreshInstall),default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>new(first,new(root.Identity,root.InstallOperationId),PolicyGenerationJournalV2RecordPurpose.Upgrade),default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>new(second,new(first.Identity,first.InstallOperationId),PolicyGenerationJournalV2RecordPurpose.Upgrade),default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>new(third,new(second.Identity,second.InstallOperationId),PolicyGenerationJournalV2RecordPurpose.Upgrade),default));
        var observed=new SecretRegisteredWriterObservation(fourth.Identity.ProductCode,fourth.ProductVersion,
            fourth.Identity.ServiceBinarySha256,fourth.Identity.HelperBinarySha256,fourth.InstallOperationId,
            PolicyGenerationJournalV2RecordPurpose.Upgrade,third.CommittedAtUtc,third.InstallOperationId);
        var target=new Version(1,2,27);
        await using(var read=c.BeginTransaction(deferred:true))
        {
            var state=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default);
            Assert.Equal(SecretUpgradeActivationState.Unverified,state);
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,target,state));
        }
        var successor=new ServiceWriterActivationEvidence(fourth,new(third.Identity,third.InstallOperationId),PolicyGenerationJournalV2RecordPurpose.Upgrade);
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>successor with{Prior=new(root.Identity,root.InstallOperationId)},default));
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(c,()=>successor,default));
        await using(var read=c.BeginTransaction(deferred:true))
        {
            var state=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default);
            Assert.Equal(SecretUpgradeActivationState.Activated,state);
            Assert.Equal("activated-upgrade",SecretRegisteredWriterObserver.ClassifyUpgrade(observed,target,state)?.Route);
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,new Version(1,2,26),state));
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,new Version(1,2,25),state));
            Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(observed,new Version(1,2,28),state));
            foreach(var bad in new []
            {
                observed with{InstallOperationId=Guid.NewGuid()},
                observed with{ProductCode=Guid.NewGuid()},
                observed with{ServiceSha256=new string('F',64)},
                observed with{HelperSha256=new string('F',64)},
                observed with{InstallerPreflightAtUtc=fourth.CommittedAtUtc.AddSeconds(1)}
            })
            {
                var invalid=await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,bad,default);
                Assert.Equal(SecretUpgradeActivationState.Unverified,invalid);
                Assert.Null(SecretRegisteredWriterObserver.ClassifyUpgrade(bad,target,invalid));
            }
        }
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_v2;"));
        Assert.Equal(4,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_successor_v2;"));
    }

    [Fact]
    public async Task Witnessed_activation_no_evidence_cancellation_and_partial_schema_refuse()
    {
        await using var f=new Fixture();await f.Initialize();var proof=Activation();
        await using var connection=await f.Open();
        var evidence=new ServiceWriterActivationEvidence(proof,null,PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>throw new InvalidOperationException(),cancelled.Token));
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>null,default));
        // An upgrade/legacy migration with a missing chain cannot establish a new root.
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>evidence with{InstallPurpose=PolicyGenerationJournalV2RecordPurpose.Upgrade},default));
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>evidence with{InstallPurpose=PolicyGenerationJournalV2RecordPurpose.LegacyMigration},default));
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>evidence with{Prior=new(proof.Identity,Guid.NewGuid())},default));
        Assert.Equal(0,await Count(connection,"SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'hostagent_secret_activation_*';"));
        await Execute(connection,"CREATE TABLE hostagent_secret_activation_unrecognized(id INTEGER);");
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>evidence,default));
        Assert.Equal(1,await Count(connection,"SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'hostagent_secret_activation_*';"));
        Assert.Equal(1,await Count(connection,"SELECT COUNT(*) FROM secret_provision_audit_v1;"));
    }

    [Fact]
    public async Task Witnessed_initial_upgrade_allows_only_exact_independently_approved_preaudit_package()
    {
        await using var f=new Fixture();await f.Initialize();var proof=Activation();
        await using var connection=await f.Open();
        var prior=new PriorCommittedSecretWriter(PreAuditWriterBaseline.InternalPrebeta121,Guid.NewGuid(),proof.CommittedAtUtc.AddMinutes(-1));
        var baseline=new PreAuditBaselineEvidence(prior.OperationId,PreAuditWriterBaseline.BaselineVersion,PreAuditWriterBaseline.BaselineMsiSha256,PreAuditWriterBaseline.BaselineManifestSha256,PreAuditWriterBaseline.BaselineSourceCommit,PreAuditWriterBaseline.BaselineSourceTree,proof.CommittedAtUtc.AddMinutes(-2));
        var allowed=new ServiceWriterActivationEvidence(proof,prior,PolicyGenerationJournalV2RecordPurpose.Upgrade,baseline);
        var bad=new[]
        {
            allowed with{Prior=prior with{Identity=prior.Identity with{ProductCode=Guid.NewGuid()}}},
            allowed with{Baseline=null},
            allowed with{Baseline=baseline with{Version=new Version(1,2,20)}},
            allowed with{Baseline=baseline with{MsiSha256=new string('F',64)}},
            allowed with{Baseline=baseline with{ManifestSha256=new string('F',64)}},
            allowed with{Baseline=baseline with{SourceCommit=new string('f',40)}},
            allowed with{Baseline=baseline with{SourceTree=new string('f',40)}},
            allowed with{Baseline=baseline with{ObservedAtUtc=proof.CommittedAtUtc}},
            allowed with{Prior=prior with{Identity=prior.Identity with{ServiceBinarySha256=new string('E',64)}}},
            allowed with{Prior=prior with{Identity=prior.Identity with{HelperBinarySha256=new string('E',64)}}},
            allowed with{Prior=prior with{OperationId=Guid.Empty}},
            allowed with{Installation=proof with{ProductVersion=new Version(1,2,21)}},
            allowed with{Installation=proof with{InstallOperationId=prior.OperationId}},
            allowed with{Installation=proof with{Identity=proof.Identity with{ProductCode=prior.Identity.ProductCode}}},
            allowed with{InstallPurpose=PolicyGenerationJournalV2RecordPurpose.LegacyMigration}
        };
        foreach(var unapproved in bad)
        {
            Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>unapproved,default));
            Assert.Equal(0,await Count(connection,"SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'hostagent_secret_activation_*';"));
        }
        Assert.True(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>allowed,default));
        Assert.Equal(1,await Count(connection,"SELECT COUNT(*) FROM hostagent_secret_activation_v2;"));
        Assert.Equal(1,await Count(connection,"SELECT COUNT(*) FROM secret_provision_audit_v1;"));
        // Once activated, the baseline cannot authorize a different root.
        var different=allowed with{Installation=Upgrade(proof,23)};
        Assert.False(SqliteHostAgentStore.CommitWitnessedActivation(connection,()=>different,default));
        Assert.Equal(0,await Count(connection,"SELECT COUNT(*) FROM hostagent_secret_activation_successor_v2;"));
    }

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
    public async Task Upgrade_preflight_reads_absence_then_exact_latest_activation_and_refuses_mismatch()
    {
        await using var f=new Fixture();await f.Initialize();var proof=Activation();
        var observed=new SecretRegisteredWriterObservation(proof.Identity.ProductCode,proof.ProductVersion,
            proof.Identity.ServiceBinarySha256,proof.Identity.HelperBinarySha256,proof.InstallOperationId,
            PolicyGenerationJournalV2RecordPurpose.Upgrade,proof.CommittedAtUtc.AddMinutes(-1),null);
        await using var c=await f.Open();
        await using(var read=c.BeginTransaction(deferred:true))
            Assert.Equal(SecretUpgradeActivationState.NoActivation,await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default));
        await using(var tx=c.BeginTransaction(deferred:false))
        {await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,proof,default);tx.Commit();}
        await using(var read=c.BeginTransaction(deferred:true))
        {
            Assert.Equal(SecretUpgradeActivationState.Activated,await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default));
            Assert.Equal(SecretUpgradeActivationState.Unverified,await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed with{InstallOperationId=Guid.NewGuid()},default));
            Assert.Equal(SecretUpgradeActivationState.Unverified,await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed with{InstallerPreflightAtUtc=proof.CommittedAtUtc.AddMinutes(1)},default));
        }
        var successor=Upgrade(proof,23);
        await using(var tx=c.BeginTransaction(deferred:false))
        {await SqliteHostAgentStore.StageSecretAuditActivationSuccessorAsync(c,tx,proof,successor,default);tx.Commit();}
        await using(var read=c.BeginTransaction(deferred:true))
            Assert.Equal(SecretUpgradeActivationState.Unverified,await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default));
    }

    [Fact]
    public async Task Upgrade_preflight_rejects_recovery_v2_without_matching_activation()
    {
        await using var f=new Fixture();await f.Initialize();await f.Migrate();var proof=Activation();
        var observed=new SecretRegisteredWriterObservation(proof.Identity.ProductCode,new Version(1,2,21),proof.Identity.ServiceBinarySha256,
            proof.Identity.HelperBinarySha256,proof.InstallOperationId,PolicyGenerationJournalV2RecordPurpose.Upgrade,proof.CommittedAtUtc,null);
        await using var c=await f.Open();await using var read=c.BeginTransaction(deferred:true);
        Assert.Equal(SecretUpgradeActivationState.Unverified,await SqliteHostAgentStore.InspectUpgradeActivationAsync(c,read,observed,default));
    }
    [Theory]
    [InlineData(21,22,(int)SecretUpgradeActivationState.NoActivation,"preaudit-baseline")]
    [InlineData(22,23,(int)SecretUpgradeActivationState.Activated,"activated-upgrade")]
    [InlineData(22,23,(int)SecretUpgradeActivationState.NoActivation,null)]
    [InlineData(21,22,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(22,23,(int)SecretUpgradeActivationState.Unverified,null)]
    [InlineData(22,22,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(22,21,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(22,24,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(21,23,(int)SecretUpgradeActivationState.NoActivation,null)]
    [InlineData(21,24,(int)SecretUpgradeActivationState.NoActivation,null)]
    [InlineData(23,24,(int)SecretUpgradeActivationState.Activated,"activated-upgrade")]
    [InlineData(23,24,(int)SecretUpgradeActivationState.NoActivation,null)]
    [InlineData(23,24,(int)SecretUpgradeActivationState.Unverified,null)]
    [InlineData(23,23,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(23,25,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(24,25,(int)SecretUpgradeActivationState.Activated,"activated-upgrade")]
    [InlineData(24,25,(int)SecretUpgradeActivationState.NoActivation,null)]
    [InlineData(24,25,(int)SecretUpgradeActivationState.Unverified,null)]
    [InlineData(24,24,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(24,23,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(24,26,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(25,26,(int)SecretUpgradeActivationState.Activated,"activated-upgrade")]
    [InlineData(25,26,(int)SecretUpgradeActivationState.NoActivation,null)]
    [InlineData(25,26,(int)SecretUpgradeActivationState.Unverified,null)]
    [InlineData(25,25,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(25,24,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(25,27,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(26,27,(int)SecretUpgradeActivationState.Activated,"activated-upgrade")]
    [InlineData(26,27,(int)SecretUpgradeActivationState.NoActivation,null)]
    [InlineData(26,27,(int)SecretUpgradeActivationState.Unverified,null)]
    [InlineData(26,26,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(26,25,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(26,28,(int)SecretUpgradeActivationState.Activated,null)]
    [InlineData(27,28,(int)SecretUpgradeActivationState.Activated,null)]
    public void Upgrade_routes_only_exact_supported_versions(int current,int next,int activation,string? route)
    {
        var observed=new SecretRegisteredWriterObservation(Guid.NewGuid(),new Version(1,2,current),new string('A',64),new string('B',64),Guid.NewGuid(),
            PolicyGenerationJournalV2RecordPurpose.FreshInstall,DateTimeOffset.UtcNow,null);
        Assert.Equal(route,SecretRegisteredWriterObserver.ClassifyUpgrade(observed,new Version(1,2,next),(SecretUpgradeActivationState)activation)?.Route);
    }
    private static CommittedSecretWriterInstallation Upgrade(CommittedSecretWriterInstallation previous, int build) => new(
        new InstallerBinaryIdentity(Guid.NewGuid(), new string('C',64), new string('D',64)),
        new Version(previous.ProductVersion.Major, previous.ProductVersion.Minor, build), Guid.NewGuid(), previous.CommittedAtUtc.AddMinutes(1));

    [Fact]
    public async Task Successor_append_preserves_first_and_audit_and_only_latest_is_active()
    {
        await using var f=new Fixture();await f.Initialize();var first=Activation();var second=Upgrade(first,23);var third=Upgrade(second,24);
        await using var c=await f.Open();
        await using(var tx=c.BeginTransaction(deferred:false))
        {await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,first,default);tx.Commit();}
        await using(var tx=c.BeginTransaction(deferred:false))
        {
            await SqliteHostAgentStore.StageSecretAuditActivationSuccessorAsync(c,tx,first,second,default);
            Assert.False(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,tx,first,default));
            Assert.True(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,tx,second,default));
            tx.Commit();
        }
        await using(var tx=c.BeginTransaction(deferred:false))
        {
            await SqliteHostAgentStore.StageSecretAuditActivationSuccessorAsync(c,tx,second,third,default);
            Assert.True(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,tx,third,default));
            tx.Rollback();
        }
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_v2;"));
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_successor_v2;"));
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM secret_provision_audit_v1;"));
        await using var read=c.BeginTransaction(deferred:false);
        Assert.True(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,read,second,default));
        Assert.False(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,read,first,default));
        Assert.False(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,read,third,default));
    }

    [Fact]
    public async Task Successor_rejects_rebinding_downgrade_duplicate_and_stale_predecessor()
    {
        await using var f=new Fixture();await f.Initialize();var first=Activation();var second=Upgrade(first,23);var third=Upgrade(second,24);
        await using var c=await f.Open();
        await using(var tx=c.BeginTransaction(deferred:false))
        {await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,first,default);tx.Commit();}
        await using(var tx=c.BeginTransaction(deferred:false))
        {
            await SqliteHostAgentStore.StageSecretAuditActivationSuccessorAsync(c,tx,first,second,default);
            foreach(var bad in new[]{third with {ProductVersion=first.ProductVersion},third with {CommittedAtUtc=second.CommittedAtUtc},
                third with {InstallOperationId=first.InstallOperationId},third with {Identity=third.Identity with {ProductCode=first.Identity.ProductCode}}})
                await Assert.ThrowsAsync<InvalidDataException>(async()=>await SqliteHostAgentStore.StageSecretAuditActivationSuccessorAsync(c,tx,second,bad,default));
            await Assert.ThrowsAsync<InvalidDataException>(async()=>await SqliteHostAgentStore.StageSecretAuditActivationSuccessorAsync(c,tx,first,third,default));
            Assert.True(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,tx,second,default));tx.Commit();
        }
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_successor_v2;"));
        await Assert.ThrowsAsync<SqliteException>(()=>Execute(c,"DELETE FROM hostagent_secret_activation_successor_v2;"));
        await Assert.ThrowsAsync<SqliteException>(()=>Execute(c,"UPDATE hostagent_secret_activation_successor_v2 SET product_version='1.2.24';"));
    }

    [Fact]
    public async Task Successor_digest_corruption_with_restored_triggers_never_activates_or_repairs()
    {
        await using var f=new Fixture();await f.Initialize();var first=Activation();var second=Upgrade(first,23);var third=Upgrade(second,24);
        await using var c=await f.Open();
        await using(var tx=c.BeginTransaction(deferred:false))
        {await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,first,default);
         await SqliteHostAgentStore.StageSecretAuditActivationSuccessorAsync(c,tx,first,second,default);tx.Commit();}
        await using var command=c.CreateCommand();command.CommandText="SELECT sql FROM sqlite_master WHERE name='hostagent_secret_activation_successor_no_update_v2';";
        var trigger=(string)(await command.ExecuteScalarAsync())!;
        await Execute(c,"DROP TRIGGER hostagent_secret_activation_successor_no_update_v2;");
        await Execute(c,"UPDATE hostagent_secret_activation_successor_v2 SET predecessor_digest='"+new string('F',64)+"';");
        await Execute(c,trigger);
        await using var check=c.BeginTransaction(deferred:false);
        Assert.False(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,check,first,default));
        Assert.False(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,check,second,default));
        await Assert.ThrowsAsync<InvalidDataException>(async()=>await SqliteHostAgentStore.StageSecretAuditActivationSuccessorAsync(c,check,second,third,default));
    }

    [Fact]
    public async Task Earlier_inert_singleton_only_shape_is_unsupported_not_silently_adopted()
    {
        await using var f=new Fixture();await f.Initialize();var first=Activation();var second=Upgrade(first,23);
        await using var c=await f.Open();
        await using(var tx=c.BeginTransaction(deferred:false))
        {await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,tx,first,default);tx.Commit();}
        // Construct the exact previously source-only shape. No real installation
        // ever activated this schema; the first supported writer requires the full chain.
        await Execute(c,"DROP TRIGGER hostagent_secret_activation_successor_no_update_v2;");
        await Execute(c,"DROP TRIGGER hostagent_secret_activation_successor_no_delete_v2;");
        await Execute(c,"DROP TABLE hostagent_secret_activation_successor_v2;");
        await using(var check=c.BeginTransaction(deferred:false))
        {
            Assert.False(await SqliteHostAgentStore.MatchesSecretAuditActivationAsync(c,check,first,default));
            await Assert.ThrowsAsync<InvalidDataException>(async()=>await SqliteHostAgentStore.StageSecretAuditActivationSuccessorAsync(c,check,first,second,default));
            await Assert.ThrowsAsync<InvalidDataException>(async()=>await SqliteHostAgentStore.StageSecretAuditActivationAsync(c,check,second,default));
            check.Commit();
        }
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM hostagent_secret_activation_v2;"));
        Assert.Equal(1,await Count(c,"SELECT COUNT(*) FROM secret_provision_audit_v1;"));
        Assert.Equal(3,await Count(c,"SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'hostagent_secret_activation_*';"));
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
