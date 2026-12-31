using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Infrastructure.Security;
using HostAgent.Infrastructure.Storage;

namespace HostAgent.Infrastructure.Administration;

internal sealed record PriorCommittedSecretWriter(InstallerBinaryIdentity Identity,Guid OperationId,DateTimeOffset? UpgradePreflightAtUtc=null);
internal sealed record ServiceWriterActivationEvidence(CommittedSecretWriterInstallation Installation,PriorCommittedSecretWriter? Prior,
    PolicyGenerationJournalV2RecordPurpose InstallPurpose,PreAuditBaselineEvidence? Baseline=null);
internal sealed record ServiceWriterWitnessCapture(CommittedSecretWriterInstallation Installation,
    ImmutableArray<PolicyDiagnosticObjectStamp> Stamps, string ContentSha256,PriorCommittedSecretWriter? Prior,
    PolicyGenerationJournalV2RecordPurpose InstallPurpose,PreAuditBaselineEvidence? Baseline=null);

// Only a service-owned, fixed-location observation may provide this evidence.
// The installer witnessed a successful MSI exit; the service independently binds
// that witness to its current exact protected V2 state and registered binaries.
internal static class SecretWriterCommitWitness
{
    internal static CommittedSecretWriterInstallation? Observe(SecurityIdentifier serviceSid)
    {
        try
        {
            if (!IsInstalledServiceActor(serviceSid)) return null;
            var directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"HostAgent");
            var result=PolicyGenerationTransactionMutex.TryAcquire(directory,serviceSid,TimeSpan.FromSeconds(5));
            using var lease=result.Lease;
            if(result.Status!=PolicyGenerationTransactionLockStatus.Acquired||lease is null||lease.WasAbandoned)return null;
            return ObserveUnderPolicyLock(serviceSid);
        }
        catch(Exception){return null;}
    }

    // Synchronous only: the caller keeps the existing thread-affine policy
    // transaction lease while observing/committing, never across an await.
    internal static CommittedSecretWriterInstallation? ObserveUnderPolicyLock(SecurityIdentifier serviceSid) =>
        ObserveEvidenceUnderPolicyLock(serviceSid)?.Installation;

    internal static ServiceWriterActivationEvidence? ObserveEvidenceUnderPolicyLock(SecurityIdentifier serviceSid) =>
        IsInstalledServiceActor(serviceSid)
            ? MatchStableEvidence(() => WindowsPolicyDiagnosticHandleCapture.TryCaptureServiceWriterWitness(serviceSid))
            : null;

    internal static bool IsInstalledServiceActor(SecurityIdentifier serviceSid)
    {
        try
        {
            if (!OperatingSystem.IsWindows()||!Environment.Is64BitProcess)return false;
            using var actor=WindowsIdentity.GetCurrent();
            var installed=(SecurityIdentifier)new NTAccount("NT SERVICE","HostAgent").Translate(typeof(SecurityIdentifier));
            var image=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"HostAgent","Service","HostAgent.Service.exe");
            return serviceSid.Equals(installed)&&actor.User is not null&&serviceSid.Equals(actor.User)&&
                string.Equals(Environment.ProcessPath,image,StringComparison.OrdinalIgnoreCase);
        }
        catch(Exception){return false;}
    }

    internal static CommittedSecretWriterInstallation? MatchStable(Func<ServiceWriterWitnessCapture?> capture) =>
        MatchStableEvidence(capture)?.Installation;

    internal static ServiceWriterActivationEvidence? MatchStableEvidence(Func<ServiceWriterWitnessCapture?> capture)
    {
        try
        {
            var first=capture();var second=capture();
            return first is not null&&second is not null&&first.Installation==second.Installation&&
                first.Prior==second.Prior&&first.InstallPurpose==second.InstallPurpose&&first.Baseline==second.Baseline&&first.ContentSha256==second.ContentSha256&&first.Stamps.AsSpan().SequenceEqual(second.Stamps.AsSpan())
                ?new(second.Installation,second.Prior,second.InstallPurpose,second.Baseline):null;
        }
        catch(Exception){return null;}
    }

    internal static SecretRegisteredWriterObservation? ObserveServiceState(byte[] serviceBytes,byte[] identityBytes,byte[] journalBytes,
        Func<InstallerBinaryIdentity,Version?> readVersion) =>
        ObserveServiceState(serviceBytes,identityBytes,journalBytes,readVersion,out _,out _);

    internal static SecretRegisteredWriterObservation? ObserveServiceState(byte[] serviceBytes,byte[] identityBytes,byte[] journalBytes,
        Func<InstallerBinaryIdentity,Version?> readVersion,out PriorCommittedSecretWriter? prior,out PolicyGenerationJournalV2RecordPurpose purpose)
    {
        prior=null;purpose=default;
        try
        {
            var identity=InstalledPolicyIdentityFile.ParseCaptured(identityBytes);
            if(identity is null)return null;
            var stored=PolicyGenerationJournalV2FileStore.DecodeVersioned(journalBytes);
            if(stored.LegacyV1ReadOnly||stored.Version2Chain is not { RecoveryRequired:false, PendingRecord:null, ActivePolicy: { } active } chain||
                active.InstalledIdentity!=identity||chain.EffectivePolicyGeneration!=active.PolicyGeneration||
                Convert.ToHexString(SHA256.HashData(serviceBytes))!=active.ServiceProjectionSha256)return null;
            var service=ServiceConfiguration.Parse(serviceBytes);
            using var payload=JsonDocument.Parse(active.CanonicalPolicyPayload.ToArray());
            var canonical=payload.RootElement;
            HelperProtocol.Exact(canonical,"schemaVersion","service","helper");
            if(canonical.GetProperty("schemaVersion").GetInt32()!=1)return null;
            var configuration=canonical.GetProperty("service");
            HelperProtocol.Exact(configuration,"mode","readOnly","killSwitch","collectionIntervalSeconds","heartbeatIntervalSeconds",
                "requestTimeoutSeconds","enablePushover","enableHeartbeat","enableNetworkProbes");
            if(configuration.GetProperty("mode").GetString()!=service.Mode.ToString()||
                configuration.GetProperty("readOnly").GetBoolean()!=service.ReadOnly||
                configuration.GetProperty("killSwitch").GetBoolean()!=service.KillSwitch||
                configuration.GetProperty("collectionIntervalSeconds").GetInt32()!=service.CollectionIntervalSeconds||
                configuration.GetProperty("heartbeatIntervalSeconds").GetInt32()!=service.HeartbeatIntervalSeconds||
                configuration.GetProperty("requestTimeoutSeconds").GetInt32()!=service.RequestTimeoutSeconds||
                configuration.GetProperty("enablePushover").GetBoolean()!=service.EnablePushover||
                configuration.GetProperty("enableHeartbeat").GetBoolean()!=service.EnableHeartbeat||
                configuration.GetProperty("enableNetworkProbes").GetBoolean()!=service.EnableNetworkProbes)return null;
            var commit=chain.Records.LastOrDefault(record=>record.RecordKind is PolicyGenerationJournalV2RecordKind.PendingInstaller or
                PolicyGenerationJournalV2RecordKind.InstallerRollback||record.RecordKind==PolicyGenerationJournalV2RecordKind.Active&&
                record.RecordPurpose==PolicyGenerationJournalV2RecordPurpose.InstallerCommit);
            if(commit is not { RecordKind:PolicyGenerationJournalV2RecordKind.Active, RecordPurpose:PolicyGenerationJournalV2RecordPurpose.InstallerCommit }||
                commit.TargetIdentity!=identity||commit.CorrelationId==Guid.Empty)return null;
            var pending=chain.Records.SingleOrDefault(record=>record.JournalSequence==commit.ReferencedJournalSequence);
            if(pending is not { RecordKind:PolicyGenerationJournalV2RecordKind.PendingInstaller }||
                pending.RecordPurpose is not (PolicyGenerationJournalV2RecordPurpose.FreshInstall or PolicyGenerationJournalV2RecordPurpose.Upgrade or PolicyGenerationJournalV2RecordPurpose.LegacyMigration)||
                pending.CorrelationId!=commit.CorrelationId||pending.TargetIdentity!=identity||pending.SourceIdentity!=commit.SourceIdentity)return null;
            var version=readVersion(identity);
            if(version is null||version.Build<0||version.Revision!=-1||version.Major>255||version.Minor>255||version.Build>65535)return null;
            // Only the latest prior installer commit to the actual upgrade source
            // can be the previous activated writer. A missing prior commit is
            // admissible only for a first activation, never for a successor.
            if(pending.SourceIdentity is { } source)
            {
                var predecessor=chain.Records.LastOrDefault(record=>record.JournalSequence<pending.JournalSequence&&
                    record.RecordKind==PolicyGenerationJournalV2RecordKind.Active&&
                    record.RecordPurpose==PolicyGenerationJournalV2RecordPurpose.InstallerCommit&&record.TargetIdentity==source);
                if(predecessor is not null&&predecessor.CorrelationId!=Guid.Empty)
                    prior=new(source,predecessor.CorrelationId,pending.PreflightSnapshot?.CapturedAtUtc);
            }
            purpose=pending.RecordPurpose;
            if(pending.PreflightSnapshot is not { } preflight)return null;
            return new(identity.ProductCode,version,identity.ServiceBinarySha256,identity.HelperBinarySha256,commit.CorrelationId,
                pending.RecordPurpose,preflight.CapturedAtUtc,prior?.OperationId);
        }
        catch(Exception){return null;}
    }

    internal static CommittedSecretWriterInstallation? Parse(byte[] bytes,SecretRegisteredWriterObservation expected,DateTimeOffset now)
    {
        try
        {
            if(bytes.Length is <1 or >2048)return null;
            using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=2});
            var root=document.RootElement;
            HelperProtocol.Exact(root,"format","purpose","productCode","productVersion","serviceSha256","helperSha256","installOperationId","committedAtUtc");
            if(root.GetProperty("format").GetInt32()!=1||root.GetProperty("purpose").GetString()!="hostagent-writer-msi-commit"||
                root.GetProperty("productCode").GetString()!=expected.ProductCode.ToString("D")||
                root.GetProperty("productVersion").GetString()!=expected.ProductVersion.ToString(3)||
                root.GetProperty("serviceSha256").GetString()!=expected.ServiceSha256||
                root.GetProperty("helperSha256").GetString()!=expected.HelperSha256||
                root.GetProperty("installOperationId").GetString()!=expected.InstallOperationId.ToString("D"))return null;
            var time=root.GetProperty("committedAtUtc").GetString();
            if(!DateTimeOffset.TryParseExact(time,"O",CultureInfo.InvariantCulture,DateTimeStyles.None,out var committed)||
                committed.Offset!=TimeSpan.Zero||committed<=DateTimeOffset.UnixEpoch||committed>now||
                committed.ToString("O",CultureInfo.InvariantCulture)!=time)return null;
            return new(new(expected.ProductCode,expected.ServiceSha256,expected.HelperSha256),expected.ProductVersion,expected.InstallOperationId,committed);
        }
        catch(Exception){return null;}
    }
}
