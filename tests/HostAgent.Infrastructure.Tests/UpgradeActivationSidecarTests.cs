using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;
using HostAgent.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class UpgradeActivationSidecarTests
{
    private sealed class Fixture : IDisposable
    {
        public string DirectoryPath { get; }
        public string PathToDb => Path.Combine(DirectoryPath,"host-agent.db");
        public SecurityIdentifier Sid { get; }
        public Fixture()
        {
            using var identity=WindowsIdentity.GetCurrent();
            Sid=identity.User!;
            DirectoryPath=HostAgentDataDirectory.EnsureSecure(Path.Combine(Path.GetTempPath(),"HostAgentUpgradeFixture-"+Guid.NewGuid().ToString("N")),Sid);
            using var c=Open();
            using var cmd=c.CreateCommand();
            cmd.CommandText="PRAGMA journal_mode=WAL; CREATE TABLE sample(id INTEGER); INSERT INTO sample VALUES(42);";
            cmd.ExecuteNonQuery();
        }
        public SqliteConnection Open()
        {
            var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=PathToDb,Pooling=false,DefaultTimeout=1}.ToString());
            c.Open();
            return c;
        }
        public SecretUpgradeActivationState Read(Func<string,bool,SecretUpgradeActivationState> read,out SecretUpgradeRefusalStage reason) =>
            WindowsPolicyDiagnosticHandleCapture.ReadProtectedUpgradeActivationCore(DirectoryPath,Sid,read,out reason);
        public void Dispose() => Directory.Delete(DirectoryPath,true);
    }
    private static SecretRegisteredWriterObservation Observation() =>
        new(Guid.NewGuid(),new Version(1,2,21),new string('A',64),new string('B',64),Guid.NewGuid(),
            PolicyGenerationJournalV2RecordPurpose.Upgrade,DateTimeOffset.UtcNow,null);

    [Fact]
    public void Clean_checkpointed_wal_database_is_read_without_creating_sidecars()
    {
        using var f=new Fixture();
        Assert.False(File.Exists(f.PathToDb+"-wal"));
        Assert.False(File.Exists(f.PathToDb+"-shm"));
        var before=SHA256.HashData(File.ReadAllBytes(f.PathToDb));
        var calls=0;
        var state=f.Read((path,immutable)=>
        {
            calls++;Assert.True(immutable);
            Assert.Throws<IOException>(()=>{using var writer=File.Open(path,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);});
            return SqliteHostAgentStore.ReadUpgradeActivation(path,Observation(),immutable);
        },out var reason);
        Assert.Equal(1,calls);
        Assert.Equal(SecretUpgradeActivationState.NoActivation,state);
        Assert.Equal(SecretUpgradeRefusalStage.None,reason);
        Assert.Equal(before,SHA256.HashData(File.ReadAllBytes(f.PathToDb)));
        Assert.False(File.Exists(f.PathToDb+"-wal"));
        Assert.False(File.Exists(f.PathToDb+"-shm"));
        Assert.False(File.Exists(f.PathToDb+"-journal"));
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    public void Only_one_sidecar_refuses_before_read(string suffix)
    {
        using var f=new Fixture();
        File.WriteAllBytes(f.PathToDb+suffix,[0]);
        Assert.Equal(SecretUpgradeActivationState.Unverified,f.Read((_,_)=>throw new Xunit.Sdk.XunitException("must not read"),out var reason));
        Assert.Equal(SecretUpgradeRefusalStage.ActivationSidecarMismatch,reason);
    }

    [Fact]
    public void Existing_database_writer_blocks_immutable_read()
    {
        using var f=new Fixture();
        using var writer=File.Open(f.PathToDb,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite);
        var calls=0;
        Assert.Equal(SecretUpgradeActivationState.Unverified,f.Read((_,_)=>{calls++;return SecretUpgradeActivationState.NoActivation;},out var reason));
        Assert.Equal(0,calls);
        Assert.Equal(SecretUpgradeRefusalStage.ActivationWriteExclusion,reason);
    }

    [Theory]
    [InlineData("-wal",SecretUpgradeRefusalStage.ActivationWal)]
    [InlineData("-shm",SecretUpgradeRefusalStage.ActivationShm)]
    [InlineData("-journal",SecretUpgradeRefusalStage.ActivationJournal)]
    public void New_sidecar_during_immutable_observation_refuses(string suffix,SecretUpgradeRefusalStage expected)
    {
        using var f=new Fixture();
        var calls=0;
        Assert.Equal(SecretUpgradeActivationState.Unverified,f.Read((path,immutable)=>
        { calls++;Assert.True(immutable);File.WriteAllBytes(path+suffix,[0]);return SecretUpgradeActivationState.NoActivation; },out var reason));
        Assert.Equal(1,calls);Assert.Equal(expected,reason);
    }

    [Theory]
    [InlineData("-wal",SecretUpgradeRefusalStage.ActivationWal)]
    [InlineData("-shm",SecretUpgradeRefusalStage.ActivationShm)]
    public void Sharing_violation_is_not_absence(string suffix,SecretUpgradeRefusalStage stage)
    {
        using var f=new Fixture();
        // When testing SHM, WAL must be present to reach the independent SHM probe.
        if(suffix=="-shm")File.WriteAllBytes(f.PathToDb+"-wal",[0]);
        using var locked=File.Open(f.PathToDb+suffix,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        var calls=0;
        Assert.Equal(SecretUpgradeActivationState.Unverified,f.Read((_,_)=>{calls++;return SecretUpgradeActivationState.NoActivation;},out var reason));
        Assert.Equal(0,calls);Assert.Equal(stage,reason);
    }

    [Fact]
    public void Both_real_wal_sidecars_use_normal_read_only_route()
    {
        using var f=new Fixture();
        using var writer=f.Open();
        using(var cmd=writer.CreateCommand()){cmd.CommandText="INSERT INTO sample VALUES(43);";cmd.ExecuteNonQuery();}
        Assert.True(File.Exists(f.PathToDb+"-wal"));
        Assert.True(File.Exists(f.PathToDb+"-shm"));
        var calls=0;
        Assert.Equal(SecretUpgradeActivationState.NoActivation,f.Read((path,immutable)=>
        {calls++;Assert.False(immutable);return SqliteHostAgentStore.ReadUpgradeActivation(path,Observation(),immutable);},out var reason));
        Assert.Equal(1,calls);Assert.Equal(SecretUpgradeRefusalStage.None,reason);
    }

    [Theory]
    [InlineData("-wal",SecretUpgradeRefusalStage.ActivationWal)]
    [InlineData("-shm",SecretUpgradeRefusalStage.ActivationShm)]
    public void Untrusted_sidecar_acl_is_not_absence(string suffix,SecretUpgradeRefusalStage stage)
    {
        using var f=new Fixture();
        if(suffix=="-shm")File.WriteAllBytes(f.PathToDb+"-wal",[0]);
        var file=new FileInfo(f.PathToDb+suffix);
        File.WriteAllBytes(file.FullName,[0]);
        var acl=file.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid,null),FileSystemRights.Read,AccessControlType.Allow));
        file.SetAccessControl(acl);
        var calls=0;
        Assert.Equal(SecretUpgradeActivationState.Unverified,f.Read((_,_)=>{calls++;return SecretUpgradeActivationState.NoActivation;},out var reason));
        Assert.Equal(0,calls);Assert.Equal(stage,reason);
    }

    [Fact]
    public void Immutable_db_cannot_be_replaced_and_acl_drift_refuses()
    {
        using var f=new Fixture();
        var calls=0;
        var state=f.Read((path,immutable)=>
        {
            calls++;Assert.True(immutable);
            Assert.Throws<IOException>(()=>File.Move(path,path+".replaced"));
            var file=new FileInfo(path);
            var acl=file.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid,null),FileSystemRights.Read,AccessControlType.Allow));
            file.SetAccessControl(acl);
            return SecretUpgradeActivationState.NoActivation;
        },out var reason);
        Assert.Equal(1,calls);Assert.Equal(SecretUpgradeActivationState.Unverified,state);
        Assert.Equal(SecretUpgradeRefusalStage.ActivationReopen,reason);
        Assert.True(File.Exists(f.PathToDb));
        Assert.False(File.Exists(f.PathToDb+".replaced"));
    }
}
