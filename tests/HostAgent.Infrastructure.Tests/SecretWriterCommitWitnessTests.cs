using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Theory]
    [InlineData("fresh")]
    [InlineData("active")]
    [InlineData("committed")]
    [InlineData("second-upgrade")]
    [InlineData("pending")]
    [InlineData("rollback")]
    public void Service_witness_state_matches_current_committed_installer_op(string scenario)
    {
        var capture=scenario switch
        {
            "fresh"=>StableDiagnosticCapture(),"active"=>ActiveDiagnosticCapture(),
            _=>WriterCapture(DiagnosticUpgradedContent(scenario))
        };
        var bytes=capture.Content;
        var version=new Version(1,2,22);
        var actual=SecretWriterCommitWitness.ObserveServiceState(bytes.Service.ToArray(),bytes.Identity.ToArray(),bytes.Journal.ToArray(),_=>version);
        if(scenario is "pending" or "rollback"){Assert.Null(actual);return;}
        var admin=SecretRegisteredWriterObserver.Capture(()=>new(capture,null),_=>version);
        Assert.NotNull(admin);Assert.Equal(admin,actual);
        var modified=bytes.Service.ToArray().Concat(new byte[]{32}).ToArray();
        Assert.Null(SecretWriterCommitWitness.ObserveServiceState(modified,bytes.Identity.ToArray(),bytes.Journal.ToArray(),_=>version));
        Assert.Null(SecretWriterCommitWitness.ObserveServiceState(bytes.Service.ToArray(),bytes.Identity.ToArray(),bytes.Journal.ToArray(),_=>null));
    }

    [Fact]
    public void Service_witness_predecessor_comes_from_exact_validated_prior_install_commit()
    {
        var fresh=StableDiagnosticCapture().Content;
        Assert.NotNull(SecretWriterCommitWitness.ObserveServiceState(fresh.Service.ToArray(),fresh.Identity.ToArray(),fresh.Journal.ToArray(),
            _=>new Version(1,2,22),out var noPrior,out var freshPurpose));
        Assert.Null(noPrior);Assert.Equal(PolicyGenerationJournalV2RecordPurpose.FreshInstall,freshPurpose);
        var upgraded=DiagnosticUpgradedContent("committed");
        Assert.NotNull(SecretWriterCommitWitness.ObserveServiceState(upgraded.Service.ToArray(),upgraded.Identity.ToArray(),upgraded.Journal.ToArray(),
            _=>new Version(1,2,23),out var prior,out var upgradePurpose));
        var chain=PolicyGenerationJournalV2FileStore.DecodeVersioned(upgraded.Journal.ToArray()).Version2Chain!;
        var previous=chain.Records.First(record=>record.RecordPurpose==PolicyGenerationJournalV2RecordPurpose.InstallerCommit);
        Assert.NotNull(prior);Assert.Equal(PolicyGenerationJournalV2RecordPurpose.Upgrade,upgradePurpose);Assert.Equal(previous.TargetIdentity,prior.Identity);Assert.Equal(previous.CorrelationId,prior.OperationId);
    }

    [Fact]
    public void Prior_baseline_witness_requires_exact_package_version_and_preupgrade_time()
    {
        var time=new DateTimeOffset(2026,12,31,20,0,0,TimeSpan.Zero);
        var prior=new PriorCommittedSecretWriter(PreAuditWriterBaseline.InternalPrebeta121,Guid.NewGuid(),time.AddMinutes(1));
        var payload=new Dictionary<string,object>
        {
            ["format"]=1,["purpose"]="hostagent-preaudit-baseline",["productCode"]=prior.Identity.ProductCode.ToString("D"),
            ["productVersion"]="1.2.21",["serviceSha256"]=prior.Identity.ServiceBinarySha256,["helperSha256"]=prior.Identity.HelperBinarySha256,
            ["priorOperationId"]=prior.OperationId.ToString("D"),["msiSha256"]=PreAuditWriterBaseline.BaselineMsiSha256,
            ["manifestSha256"]=PreAuditWriterBaseline.BaselineManifestSha256,["sourceCommit"]=PreAuditWriterBaseline.BaselineSourceCommit,
            ["sourceTree"]=PreAuditWriterBaseline.BaselineSourceTree,["observedAtUtc"]=time.ToString("O",System.Globalization.CultureInfo.InvariantCulture)
        };
        byte[] Bytes()=>JsonSerializer.SerializeToUtf8Bytes(payload);
        var proof=PreAuditWriterBaseline.Parse(Bytes(),prior);
        Assert.NotNull(proof);Assert.Equal(time,proof.ObservedAtUtc);
        foreach(var key in payload.Keys.ToArray())
        {
            var value=payload[key];payload[key]="invalid";
            Assert.Null(PreAuditWriterBaseline.Parse(Bytes(),prior));payload[key]=value;
        }
        Assert.Null(PreAuditWriterBaseline.Parse(Bytes(),prior with{UpgradePreflightAtUtc=time.AddSeconds(-1)}));
        Assert.Null(PreAuditWriterBaseline.Parse(Bytes(),prior with{UpgradePreflightAtUtc=null}));
        Assert.Null(PreAuditWriterBaseline.Parse(Bytes(),prior with{OperationId=Guid.NewGuid()}));
    }

    [Fact]
    public void Service_witness_exact_schema_binding_and_time()
    {
        var capture=StableDiagnosticCapture();
        var expected=SecretRegisteredWriterObserver.Capture(()=>new(capture,null),_=>new Version(1,2,22))!;
        var time=new DateTimeOffset(2026,12,31,20,0,0,TimeSpan.Zero);
        var record=new Dictionary<string,object>
        {
            ["format"]=1,["purpose"]="hostagent-writer-msi-commit",["productCode"]=expected.ProductCode.ToString("D"),
            ["productVersion"]=expected.ProductVersion.ToString(3),["serviceSha256"]=expected.ServiceSha256,
            ["helperSha256"]=expected.HelperSha256,["installOperationId"]=expected.InstallOperationId.ToString("D"),
            ["committedAtUtc"]=time.ToString("O",System.Globalization.CultureInfo.InvariantCulture)
        };
        byte[] Bytes()=>JsonSerializer.SerializeToUtf8Bytes(record);
        var result=SecretWriterCommitWitness.Parse(Bytes(),expected,time);
        Assert.NotNull(result);Assert.Equal(expected.InstallOperationId,result.InstallOperationId);
        Assert.Equal(time,result.CommittedAtUtc);
        Assert.Null(SecretWriterCommitWitness.Parse(Bytes(),expected,time.AddSeconds(-1)));
        foreach(var key in record.Keys.ToArray())
        {
            var original=record[key];record[key]="invalid";
            Assert.Null(SecretWriterCommitWitness.Parse(Bytes(),expected,time));
            record[key]=original;
        }
        var duplicate=Encoding.UTF8.GetString(Bytes()).Insert(1,"\"format\":1,");
        Assert.Null(SecretWriterCommitWitness.Parse(Encoding.UTF8.GetBytes(duplicate),expected,time));
        record["extra"]=false;Assert.Null(SecretWriterCommitWitness.Parse(Bytes(),expected,time));
    }

    [Fact]
    public void Service_witness_acl_is_exact_admin_owner_with_service_read_only()
    {
        var admins=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
        var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
        var service=new SecurityIdentifier("S-1-5-80-1234-5678-90-12-34");
        var other=new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid,null);
        FileSecurity Security(SecurityIdentifier owner,FileSystemRights serviceRights)
        {
            var acl=new FileSecurity();acl.SetOwner(owner);acl.SetAccessRuleProtection(true,false);
            foreach(var sid in new[]{admins,system})
                acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(service,serviceRights,AccessControlType.Allow));
            return acl;
        }
        bool Valid(FileSecurity acl)=>WindowsPolicyDiagnosticHandleCapture.ValidateCommitWitnessDescriptor(acl.GetSecurityDescriptorBinaryForm(),service);
        Assert.True(Valid(Security(admins,FileSystemRights.ReadAndExecute)));
        Assert.False(Valid(Security(system,FileSystemRights.ReadAndExecute)));
        Assert.False(Valid(Security(service,FileSystemRights.ReadAndExecute)));
        Assert.False(Valid(Security(admins,FileSystemRights.FullControl)));
        Assert.False(Valid(Security(admins,FileSystemRights.Read)));
        var extra=Security(admins,FileSystemRights.ReadAndExecute);
        extra.AddAccessRule(new FileSystemAccessRule(other,FileSystemRights.Read,AccessControlType.Allow));
        Assert.False(Valid(extra));
        var inherited=Security(admins,FileSystemRights.ReadAndExecute);
        inherited.SetAccessRuleProtection(false,false);Assert.False(Valid(inherited));
    }

    [Fact]
    public void Service_witness_requires_two_identical_native_captures()
    {
        var sample=StableDiagnosticCapture();
        var expected=SecretRegisteredWriterObserver.Capture(()=>new(sample,null),_=>new Version(1,2,22))!;
        var installation=new HostAgent.Infrastructure.Storage.CommittedSecretWriterInstallation(
            new(expected.ProductCode,expected.ServiceSha256,expected.HelperSha256),expected.ProductVersion,expected.InstallOperationId,
            new DateTimeOffset(2026,12,31,20,0,0,TimeSpan.Zero));
        var first=new ServiceWriterWitnessCapture(installation,[sample.Before.Service],"same",null,PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Assert.Equal(installation,SecretWriterCommitWitness.MatchStable(()=>first));
        var count=0;
        Assert.Null(SecretWriterCommitWitness.MatchStable(()=>++count==1?first:first with{ContentSha256="different"}));
        count=0;
        Assert.Null(SecretWriterCommitWitness.MatchStable(()=>++count==1?first:first with{Stamps=[sample.Before.Service with{FileId=999}]}));
        count=0;
        Assert.Null(SecretWriterCommitWitness.MatchStable(()=>++count==1?first:null));
    }
}
