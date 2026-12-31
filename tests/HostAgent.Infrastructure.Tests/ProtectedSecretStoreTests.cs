using System.Security.Principal;
using System.Security.AccessControl;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Security;
using Xunit;
namespace HostAgent.Infrastructure.Tests;
public sealed class ProtectedSecretStoreTests
{
    [Fact]
    public void Protected_but_invalid_configuration_falls_back_to_shadow_without_crashing_startup()
    {
        using var identity=WindowsIdentity.GetCurrent();
        var root=Root();
        try
        {
            HostAgentDataDirectory.EnsureSecure(root,identity.User!);
            var path=Path.Combine(root,"service.json");
            File.WriteAllText(path,"{}");
            var config=ServiceConfiguration.LoadSafe(path,identity.User!);
            Assert.Equal(OperatingMode.Shadow,config.Mode);
            Assert.True(config.ReadOnly);
            Assert.False(config.ConfigurationAvailable);
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }
    // Detect plaintext persistence, unprotected input acceptance, and permissive secret-file ACLs.
    [Fact]
    public async Task Synthetic_secret_round_trips_dpapi_and_only_ciphertext_reaches_disk()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var root = Root();
        try
        {
            var store = new ProtectedSecretStore(root, identity.User!);
            await store.WriteAsync(SecretName.PushoverToken, "synthetic-dpapi-fixture", default);
            Assert.Equal("synthetic-dpapi-fixture", await new ProtectedSecretStore(root, identity.User!).ReadAsync(SecretName.PushoverToken, default));
            var file = Assert.Single(Directory.GetFiles(root));
            Assert.DoesNotContain("synthetic-dpapi-fixture", System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)));
            await File.WriteAllTextAsync(file, "unprotected synthetic credential");
            Assert.Null(await store.ReadAsync(SecretName.PushoverToken, default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Fact]
    public async Task Missing_invalid_enum_and_foreign_acl_fail_closed()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var root = Root();
        try
        {
            var store = new ProtectedSecretStore(root, identity.User!);
            Assert.Null(await store.ReadAsync(SecretName.PushoverUser, default));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await store.WriteAsync((SecretName)99, "synthetic", default));
            await store.WriteAsync(SecretName.HeartbeatUrl, "https://example.invalid/synthetic", default);
            var file = new FileInfo(Assert.Single(Directory.GetFiles(root)));
            var acl = file.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
            file.SetAccessControl(acl);
            Assert.Null(await store.ReadAsync(SecretName.HeartbeatUrl, default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("different_ciphertext")]
    [InlineData("denied")]
    [InlineData("invalid_data")]
    [InlineData("unexpected")]
    [InlineData("already_indeterminate")]
    [InlineData("cancelled")]
    public async Task Possible_secret_replacement_reports_indeterminate_without_retry_or_rollback(string scenario)
    {
        using var identity=WindowsIdentity.GetCurrent(); var root=Root();
        using var cts=new CancellationTokenSource(); var calls=0;
        try
        {
            var store=new ProtectedSecretStore(root,identity.User!, (directory,name,principal)=>
            {
                calls++;
                Assert.Equal(root,directory);Assert.Equal(SecretName.PushoverUser,name);Assert.Equal(identity.User,principal);
                return scenario switch
                {
                    "different_ciphertext" => new byte[] {1,2,3},
                    "denied" => throw new UnauthorizedAccessException("synthetic-private-exception"),
                    "invalid_data" => throw new InvalidDataException("synthetic-private-exception"),
                    "unexpected" => throw new NotImplementedException("synthetic-private-exception"),
                    "already_indeterminate" => throw new SecretWriteIndeterminateException(),
                    _ => CancelAndRead()
                };
                byte[] CancelAndRead()
                {
                    cts.Cancel();
                    return HostAgent.Infrastructure.Administration.WindowsPolicyDiagnosticHandleCapture.ReadProtectedSecretCiphertext(directory,name,principal);
                }
            });
            var error=await Assert.ThrowsAsync<SecretWriteIndeterminateException>(async()=>await store.WriteAsync(SecretName.PushoverUser,"synthetic-dpapi-fixture",cts.Token));
            Assert.Equal("secret_write_indeterminate",error.Message);Assert.Equal(1,calls);
            Assert.Single(Directory.GetFiles(root));
            Assert.Equal("synthetic-dpapi-fixture",await new ProtectedSecretStore(root,identity.User!).ReadAsync(SecretName.PushoverUser,default));
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }

    [Fact]
    public async Task Cancellation_before_secret_write_does_not_create_directory_or_readback()
    {
        using var identity=WindowsIdentity.GetCurrent();var root=Root();var calls=0;
        using var cts=new CancellationTokenSource();cts.Cancel();
        var store=new ProtectedSecretStore(root,identity.User!,(_,_,_)=>{calls++;throw new InvalidOperationException();});
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await store.WriteAsync(SecretName.PushoverUser,"synthetic",cts.Token));
        Assert.Equal(0,calls);Assert.False(Directory.Exists(root));
    }
    [Theory]
    [InlineData("acl")]
    [InlineData("missing")]
    public async Task Native_secret_readback_refuses_changed_protected_synthetic_file(string scenario)
    {
        using var identity=WindowsIdentity.GetCurrent();var root=Root();
        try
        {
            var store=new ProtectedSecretStore(root,identity.User!, (directory,name,principal)=>
            {
                var path=Path.Combine(directory,name+".dpapi");
                if(scenario=="acl")
                {
                    var info=new FileInfo(path);var acl=info.GetAccessControl();
                    acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid,null),FileSystemRights.Read,AccessControlType.Allow));
                    info.SetAccessControl(acl);
                }
                else File.Move(path,path+".fixture-renamed");
                return HostAgent.Infrastructure.Administration.WindowsPolicyDiagnosticHandleCapture.ReadProtectedSecretCiphertext(directory,name,principal);
            });
            var result=await Assert.ThrowsAsync<SecretWriteIndeterminateException>(async()=>await store.WriteAsync(SecretName.PushoverUser,"synthetic-dpapi-only",default));
            Assert.Equal("secret_write_indeterminate",result.Message);
            // No rollback/retry; our test mutation remains visible in the isolated fixture.
            Assert.Single(Directory.GetFiles(root));
            if(scenario=="missing")Assert.EndsWith(".fixture-renamed",Directory.GetFiles(root)[0]);
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }
    private static string Root() => Path.Combine(Path.GetTempPath(), "HostAgentSecretTests-" + Guid.NewGuid().ToString("N"));
}
