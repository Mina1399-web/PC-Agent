using System.Security.AccessControl;
using System.Security.Principal;
using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Security;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class SecretRecoveryReadbackTests
{
    private static string Root()=>Path.Combine(Path.GetTempPath(),"HostAgentRecoveryReadback-"+Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Recovery_readback_matches_only_exact_synthetic_value_without_file_change()
    {
        using var id=WindowsIdentity.GetCurrent();var root=Root();
        try
        {
            var store=new ProtectedSecretStore(root,id.User!);
            await store.WriteAsync(SecretName.PushoverToken,"synthetic-recovery-fixture",default);
            var file=Assert.Single(Directory.GetFiles(root));
            var before=File.ReadAllBytes(file);
            var lastWrite=File.GetLastWriteTimeUtc(file);
            var acl=new FileInfo(file).GetAccessControl().GetSecurityDescriptorBinaryForm();
            Assert.True(store.VerifyExistingValue(SecretName.PushoverToken,"synthetic-recovery-fixture",default));
            Assert.False(store.VerifyExistingValue(SecretName.PushoverToken,"synthetic-recovery-fixturE",default));
            Assert.False(store.VerifyExistingValue(SecretName.HeartbeatUrl,"synthetic-recovery-fixture",default));
            Assert.Equal(before,File.ReadAllBytes(file));
            Assert.Equal(lastWrite,File.GetLastWriteTimeUtc(file));
            Assert.Equal(acl,new FileInfo(file).GetAccessControl().GetSecurityDescriptorBinaryForm());
            Assert.Single(Directory.GetFiles(root));
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    [Fact]
    public void Recovery_readback_missing_and_invalid_scope_never_create_directory_or_use_wrong_actor()
    {
        using var id=WindowsIdentity.GetCurrent();var root=Root();int calls=0;
        var store=new ProtectedSecretStore(root,id.User!,(_,_,_)=>{calls++;throw new IOException("synthetic");});
        var wrong=new ProtectedSecretStore(root,new SecurityIdentifier("S-1-5-21-1-2-3-987"),(_,_,_)=>{calls++;throw new IOException("synthetic");});
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();
        Assert.False(store.VerifyExistingValue((SecretName)(-1),"synthetic",default));
        Assert.False(store.VerifyExistingValue(SecretName.PushoverToken," ",default));
        Assert.False(store.VerifyExistingValue(SecretName.PushoverToken,new string('x',4097),default));
        Assert.False(store.VerifyExistingValue(SecretName.PushoverToken,"synthetic",cancelled.Token));
        Assert.False(wrong.VerifyExistingValue(SecretName.PushoverToken,"synthetic",default));
        Assert.Equal(0,calls);
        Assert.False(new ProtectedSecretStore(root,id.User!).VerifyExistingValue(SecretName.PushoverToken,"synthetic",default));
        Assert.False(Directory.Exists(root));
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("acl")]
    [InlineData("error")]
    [InlineData("cancel")]
    public async Task Recovery_readback_errors_or_cancel_are_false_without_changes(string scenario)
    {
        using var id=WindowsIdentity.GetCurrent();var root=Root();
        try
        {
            var store=new ProtectedSecretStore(root,id.User!);
            await store.WriteAsync(SecretName.PushoverToken,"synthetic-recovery",default);
            var file=Assert.Single(Directory.GetFiles(root));
            if(scenario=="invalid")File.WriteAllBytes(file,[1,2,3]);
            if(scenario=="acl")
            {
                var info=new FileInfo(file);var acl=info.GetAccessControl();
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid,null),FileSystemRights.Read,AccessControlType.Allow));
                info.SetAccessControl(acl);
            }
            var before=File.ReadAllBytes(file);
            var lastWrite=File.GetLastWriteTimeUtc(file);
            using var cts=new CancellationTokenSource();
            var reader=scenario switch
            {
                "error"=>new ProtectedSecretStore(root,id.User!,(_,_,_)=>throw new NotSupportedException("synthetic private")),
                "cancel"=>new ProtectedSecretStore(root,id.User!,(directory,name,principal)=>{
                    cts.Cancel();
                    return HostAgent.Infrastructure.Administration.WindowsPolicyDiagnosticHandleCapture.ReadProtectedSecretCiphertext(directory,name,principal);
                }),
                _=>store
            };
            Assert.False(reader.VerifyExistingValue(SecretName.PushoverToken,"synthetic-recovery",cts.Token));
            Assert.Equal(before,File.ReadAllBytes(file));Assert.Equal(lastWrite,File.GetLastWriteTimeUtc(file));
            Assert.Single(Directory.GetFiles(root));
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }
}
