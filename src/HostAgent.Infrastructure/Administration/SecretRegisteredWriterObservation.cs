using System.Security.Principal;
using HostAgent.Infrastructure.Storage;

namespace HostAgent.Infrastructure.Administration;

// A read-only independently observed installation identity. No MSI exit result,
// activation authority, timestamp or credential is asserted by this record.
public sealed record SecretRegisteredWriterObservation(Guid ProductCode, Version ProductVersion,
    string ServiceSha256, string HelperSha256, Guid InstallOperationId, PolicyGenerationJournalV2RecordPurpose InstallPurpose,
    DateTimeOffset InstallerPreflightAtUtc, Guid? PriorOperationId);

internal enum SecretUpgradeActivationState { Unverified, NoActivation, Activated }
public enum SecretUpgradeRefusalStage
{
    None, Platform, Administrator, ServiceIdentity, Mutex, CaptureFirst, Identity,
    RegisteredVersion, CaptureSecond, StableCapture, Journal, Projection, InstallerCommit,
    InstallerPending, InstallerPreflight, TargetVersion, Activation, FinalCapture, Route,
    CaptureRoot, CaptureAncestors, CaptureServiceDirectory, CaptureHelperDirectory,
    CaptureServiceProjection, CaptureHelperProjection, CaptureIdentityFile, CaptureJournalFile,
    CaptureMarker, CaptureObjects, CaptureRead, CaptureReopen, ActivationRoot, ActivationDirectory,
    ActivationDatabase, ActivationWal, ActivationShm, ActivationJournal, ActivationObjects,
    ActivationRead, ActivationReopen, ActivationSidecarMismatch, ActivationWriteExclusion
}
public sealed record SecretUpgradePreflightResult(string Route,SecretRegisteredWriterObservation Installation);

public static class SecretRegisteredWriterObserver
{
    // The trusted install orchestrator must itself have launched the verified MSI
    // and observed exit 0 BEFORE calling this. The CLI exposes only observation;
    // direct invocation cannot activate the writer or create a commit receipt.
    public static SecretRegisteredWriterObservation? Observe()
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return null;
            using var user=WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator)) return null;
            var sid=(SecurityIdentifier)new NTAccount("NT SERVICE","HostAgent").Translate(typeof(SecurityIdentifier));
            var serviceDirectory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"HostAgent");
            var result=PolicyGenerationTransactionMutex.TryAcquire(serviceDirectory,sid,TimeSpan.FromSeconds(5));
            using var lease=result.Lease;
            if(result.Status!=PolicyGenerationTransactionLockStatus.Acquired||lease is null||lease.WasAbandoned)return null;
            return Capture(() => WindowsPolicyDiagnosticHandleCapture.TryCaptureForHelper(sid),
                PolicyDiagnosticInspection.ReadRegisteredInstalledVersion);
        }
        catch(Exception) { return null; }
    }

    public static SecretUpgradePreflightResult? ObserveUpgrade(Version target) => ObserveUpgrade(target,out _);

    public static SecretUpgradePreflightResult? ObserveUpgrade(Version target,out SecretUpgradeRefusalStage reason)
    {
        reason=SecretUpgradeRefusalStage.Platform;
        try
        {
            if(!OperatingSystem.IsWindows()||!Environment.Is64BitProcess)return null;
            reason=SecretUpgradeRefusalStage.Administrator;
            using var user=WindowsIdentity.GetCurrent();
            if(!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))return null;
            reason=SecretUpgradeRefusalStage.ServiceIdentity;
            var sid=(SecurityIdentifier)new NTAccount("NT SERVICE","HostAgent").Translate(typeof(SecurityIdentifier));
            var directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"HostAgent");
            reason=SecretUpgradeRefusalStage.Mutex;
            var result=PolicyGenerationTransactionMutex.TryAcquire(directory,sid,TimeSpan.FromSeconds(5));
            using var lease=result.Lease;
            if(result.Status!=PolicyGenerationTransactionLockStatus.Acquired||lease is null||lease.WasAbandoned)return null;
            SecretRegisteredWriterObservation? ObserveCurrent(out SecretUpgradeRefusalStage stage)
            {
                var detail=SecretUpgradeRefusalStage.None;
                var observed=Capture(()=>WindowsPolicyDiagnosticHandleCapture.TryCaptureForHelper(sid,out detail),
                    PolicyDiagnosticInspection.ReadRegisteredInstalledVersion,out stage);
                if(observed is null && detail!=SecretUpgradeRefusalStage.None &&
                    stage is SecretUpgradeRefusalStage.CaptureFirst or SecretUpgradeRefusalStage.CaptureSecond)
                    stage=detail;
                return observed;
            }
            var current=ObserveCurrent(out reason);
            if(current is null)return null;
            reason=SecretUpgradeRefusalStage.TargetVersion;
            if(target<=current.ProductVersion)return null;
            reason=SecretUpgradeRefusalStage.Activation;
            var activation=WindowsPolicyDiagnosticHandleCapture.ReadProtectedUpgradeActivation(sid,(path,immutable)=>SqliteHostAgentStore.ReadUpgradeActivation(path,current,immutable),out var activationStage);
            reason=SecretUpgradeRefusalStage.FinalCapture;
            var final=ObserveCurrent(out var finalStage);
            if(final!=current){if(final is null)reason=finalStage;return null;}
            reason=SecretUpgradeRefusalStage.Route;
            var classified=ClassifyUpgrade(current,target,activation);
            if(classified is null && activation==SecretUpgradeActivationState.Unverified)
                reason=activationStage==SecretUpgradeRefusalStage.None?SecretUpgradeRefusalStage.Activation:activationStage;
            if(classified is not null)reason=SecretUpgradeRefusalStage.None;
            return classified;
        }
        catch(Exception){return null;}
    }

    internal static SecretUpgradePreflightResult? ClassifyUpgrade(SecretRegisteredWriterObservation current,Version target,SecretUpgradeActivationState activation)
    {
        // Explicit release lanes. The exact pre-audit package hashes are checked
        // independently by the wrapper, before its protected proof is created.
        if(target<=current.ProductVersion)return null;
        if(activation==SecretUpgradeActivationState.NoActivation&&current.ProductVersion==new Version(1,2,21)&&target==new Version(1,2,22))return new("preaudit-baseline",current);
        if(activation==SecretUpgradeActivationState.Activated&&((current.ProductVersion==new Version(1,2,22)&&target==new Version(1,2,23))||(current.ProductVersion==new Version(1,2,23)&&target==new Version(1,2,24))||(current.ProductVersion==new Version(1,2,24)&&target==new Version(1,2,25))||(current.ProductVersion==new Version(1,2,25)&&target==new Version(1,2,26))||(current.ProductVersion==new Version(1,2,26)&&target==new Version(1,2,27))))return new("activated-upgrade",current);
        return null;
    }
    internal static SecretRegisteredWriterObservation? Capture(Func<HelperProtectedPolicyCapture?> take,
        Func<InstallerBinaryIdentity,Version?> readRegisteredVersion) => Capture(take,readRegisteredVersion,out _);

    internal static SecretRegisteredWriterObservation? Capture(Func<HelperProtectedPolicyCapture?> take,
        Func<InstallerBinaryIdentity,Version?> readRegisteredVersion,out SecretUpgradeRefusalStage reason)
    {
        reason=SecretUpgradeRefusalStage.CaptureFirst;
        try
        {
            var first=take();if(first is null)return null;
            reason=SecretUpgradeRefusalStage.Identity;
            var identity=InstalledPolicyIdentityFile.ParseCaptured(first.Capture.Content.Identity.ToArray());
            if(identity is null)return null;
            reason=SecretUpgradeRefusalStage.RegisteredVersion;
            var version=readRegisteredVersion(identity);
            if(version is null||version.Build<0||version.Revision!=-1||version.Major>255||version.Minor>255||version.Build>65535)return null;
            reason=SecretUpgradeRefusalStage.CaptureSecond;
            var second=take();if(second is null)return null;
            reason=SecretUpgradeRefusalStage.StableCapture;
            if(!PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(first,second)||
                readRegisteredVersion(identity)!=version)return null;
            reason=SecretUpgradeRefusalStage.Journal;
            var bytes=second.Capture.Content;
            var stored=PolicyGenerationJournalV2FileStore.DecodeVersioned(bytes.Journal.ToArray());
            if(stored.LegacyV1ReadOnly||stored.Version2Chain is not { RecoveryRequired:false, PendingRecord:null, ActivePolicy: { } active } chain||
                active.InstalledIdentity!=identity||chain.EffectivePolicyGeneration!=active.PolicyGeneration)return null;
            reason=SecretUpgradeRefusalStage.Projection;
            var pair=InstallerProjectionPairParser.Capture(bytes.Service.ToArray(),bytes.Helper.ToArray(),identity);
            if(pair.State!=InstallerProjectionPairState.BothPresentValidated||pair.Service?.RawFileSha256!=active.ServiceProjectionSha256||
                pair.Helper?.RawFileSha256!=active.HelperProjectionSha256||
                !pair.CanonicalPolicyPayload.AsSpan().SequenceEqual(active.CanonicalPolicyPayload.AsSpan()))return null;
            // A rollback is not evidence that the target MSI committed. Ordinary
            // policy changes after the last installer commit are allowed.
            reason=SecretUpgradeRefusalStage.InstallerCommit;
            var commit=chain.Records.LastOrDefault(record => record.RecordKind is PolicyGenerationJournalV2RecordKind.PendingInstaller or
                PolicyGenerationJournalV2RecordKind.InstallerRollback||record.RecordKind==PolicyGenerationJournalV2RecordKind.Active&&
                record.RecordPurpose==PolicyGenerationJournalV2RecordPurpose.InstallerCommit);
            if(commit is not { RecordKind:PolicyGenerationJournalV2RecordKind.Active, RecordPurpose:PolicyGenerationJournalV2RecordPurpose.InstallerCommit }||
                commit.TargetIdentity!=identity||commit.CorrelationId==Guid.Empty)return null;
            // The validated journal codec binds the commit to its pending event,
            // but also ensure the observed current op is that exact reference.
            reason=SecretUpgradeRefusalStage.InstallerPending;
            var pending=chain.Records.SingleOrDefault(record=>record.JournalSequence==commit.ReferencedJournalSequence);
            if(pending is not { RecordKind:PolicyGenerationJournalV2RecordKind.PendingInstaller }||
                pending.RecordPurpose is not (PolicyGenerationJournalV2RecordPurpose.FreshInstall or PolicyGenerationJournalV2RecordPurpose.Upgrade or PolicyGenerationJournalV2RecordPurpose.LegacyMigration)||
                pending.CorrelationId!=commit.CorrelationId||pending.TargetIdentity!=identity)return null;
            reason=SecretUpgradeRefusalStage.InstallerPreflight;
            if(pending.PreflightSnapshot is not { } preflight)return null;
            var prior=pending.SourceIdentity is { } source?chain.Records.LastOrDefault(record=>record.JournalSequence<pending.JournalSequence&&
                record.RecordKind==PolicyGenerationJournalV2RecordKind.Active&&record.RecordPurpose==PolicyGenerationJournalV2RecordPurpose.InstallerCommit&&
                record.TargetIdentity==source):null;
            reason=SecretUpgradeRefusalStage.None;
            return new(identity.ProductCode,version,identity.ServiceBinarySha256,identity.HelperBinarySha256,commit.CorrelationId,
                pending.RecordPurpose,preflight.CapturedAtUtc,prior?.CorrelationId);
        }
        catch(Exception){return null;}
    }
}
