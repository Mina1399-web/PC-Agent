using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Theory]
    [InlineData("fresh")]
    [InlineData("active")]
    [InlineData("upgrade")]
    [InlineData("second-upgrade")]
    public void Registered_writer_observation_binds_exact_current_installer_commit_without_claiming_msi_exit(string scenario)
    {
        var capture= scenario switch
        {
            "fresh" => StableDiagnosticCapture(),
            "active" => ActiveDiagnosticCapture(),
            _ => WriterCapture(DiagnosticUpgradedContent(scenario=="second-upgrade"?scenario:"committed"))
        };
        var expected=scenario switch {"upgrade"=>UpgradeTargetIdentity,"second-upgrade"=>SourceIdentity,_=>TargetIdentity};
        var version=new Version(1,2,22);
        var result=SecretRegisteredWriterObserver.Capture(()=>new(capture,null),id=>id==expected?version:null,out var reason);
        Assert.Equal(SecretUpgradeRefusalStage.None,reason);
        Assert.NotNull(result);Assert.Equal(expected.ProductCode,result.ProductCode);Assert.Equal(version,result.ProductVersion);
        Assert.Equal(expected.ServiceBinarySha256,result.ServiceSha256);Assert.Equal(expected.HelperBinarySha256,result.HelperSha256);
        var chain=PolicyGenerationJournalV2FileStore.DecodeVersioned(capture.Content.Journal.ToArray()).Version2Chain!;
        var commit=chain.Records.Last(record=>record.RecordPurpose==PolicyGenerationJournalV2RecordPurpose.InstallerCommit);
        Assert.Equal(commit.CorrelationId,result.InstallOperationId);
        var pending=chain.Records.Single(record=>record.JournalSequence==commit.ReferencedJournalSequence);
        Assert.Equal(pending.RecordPurpose,result.InstallPurpose);Assert.Equal(pending.PreflightSnapshot!.CapturedAtUtc,result.InstallerPreflightAtUtc);
        if(scenario is "fresh" or "active")Assert.Null(result.PriorOperationId);
        else Assert.Equal(chain.Records.Last(record=>record.JournalSequence<pending.JournalSequence&&
            record.RecordPurpose==PolicyGenerationJournalV2RecordPurpose.InstallerCommit&&record.TargetIdentity==pending.SourceIdentity).CorrelationId,result.PriorOperationId);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("rollback")]
    public void Registered_writer_observation_refuses_pending_or_rolled_back_installation(string scenario)
    {
        var capture=WriterCapture(DiagnosticUpgradedContent(scenario));
        Assert.Null(SecretRegisteredWriterObserver.Capture(()=>new(capture,null),_=>new Version(1,2,22)));
    }

    [Fact]
    public void Registered_writer_observation_refuses_changed_path_version_and_noncanonical_version()
    {
        var capture=StableDiagnosticCapture();var counter=0;
        Assert.Null(SecretRegisteredWriterObserver.Capture(()=>new(capture,null),_=>new Version(1,2,22,0)));
        Assert.Null(SecretRegisteredWriterObserver.Capture(()=>new(capture,null),_=>new Version(1,2,++counter)));
        counter=0;
        var changedSet=capture.Before with { Identity=capture.Before.Identity with { FileId=99 } };
        var changed=capture with { Before=changedSet,After=changedSet };
        Assert.Null(SecretRegisteredWriterObserver.Capture(()=>new(++counter==1?capture:changed,null),_=>new Version(1,2,22)));
    }

    [Fact]
    public void Registered_writer_observation_reports_only_fixed_refusal_stage()
    {
        var capture=StableDiagnosticCapture();
        Assert.Null(SecretRegisteredWriterObserver.Capture(()=>null,_=>new Version(1,2,22),out var reason));
        Assert.Equal(SecretUpgradeRefusalStage.CaptureFirst,reason);
        Assert.Null(SecretRegisteredWriterObserver.Capture(()=>new(capture,null),_=>null,out reason));
        Assert.Equal(SecretUpgradeRefusalStage.RegisteredVersion,reason);
        var count=0;
        Assert.Null(SecretRegisteredWriterObserver.Capture(()=>++count==1?new(capture,null):null,_=>new Version(1,2,22),out reason));
        Assert.Equal(SecretUpgradeRefusalStage.CaptureSecond,reason);
        count=0;
        Assert.Null(SecretRegisteredWriterObserver.Capture(()=>new(capture,null),_=>new Version(1,2,++count),out reason));
        Assert.Equal(SecretUpgradeRefusalStage.StableCapture,reason);
        Assert.Null(SecretRegisteredWriterObserver.Capture(()=>throw new IOException("synthetic private text"),_=>new Version(1,2,22),out reason));
        Assert.Equal(SecretUpgradeRefusalStage.CaptureFirst,reason);
    }

    private static PolicyDiagnosticHandleCapture WriterCapture(PolicyDiagnosticCapturedContent content)
    {
        var baseline=StableDiagnosticCapture();
        var stamps=baseline.Before with { Service=baseline.Before.Service with { Length=(ulong)content.Service.Length },
            Helper=baseline.Before.Helper with { Length=(ulong)content.Helper.Length },
            Identity=baseline.Before.Identity with { Length=(ulong)content.Identity.Length },
            Journal=baseline.Before.Journal with { Length=(ulong)content.Journal.Length } };
        return new(stamps,stamps,content);
    }
}
