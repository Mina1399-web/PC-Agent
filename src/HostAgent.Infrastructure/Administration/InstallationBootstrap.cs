using System.Security.Principal;
using System.Text;
using System.Text.Json;
using HostAgent.Infrastructure.Security;
namespace HostAgent.Infrastructure.Administration;
public static class InstallationBootstrap
{
    public static void Provision(string programData, SecurityIdentifier monitorSid, SecurityIdentifier systemSid)
    {
        var (monitor, helper) = EnsureDirectories(programData, monitorSid, systemSid);
        CreateOnce(Path.Combine(monitor,"service.json"),monitorSid,
            """{"mode":"Shadow","readOnly":true,"killSwitch":false,"collectionIntervalSeconds":60,"heartbeatIntervalSeconds":60,"requestTimeoutSeconds":10,"enablePushover":false,"enableHeartbeat":false}""");
        CreateOnce(Path.Combine(helper,"helper.json"),systemSid,
            """{"readOnly":true,"shadow":true,"killSwitch":false,"executionTimeoutSeconds":15,"services":[],"processes":[],"approverSids":[]}""");
    }

    public static void Provision(string programData, SecurityIdentifier monitorSid, SecurityIdentifier systemSid,
        InstallerBinaryIdentity identity, string serviceBinaryPath, string helperBinaryPath, Guid bootstrapOperationId = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceBinaryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(helperBinaryPath);
        var (monitor, helper) = EnsureDirectories(programData, monitorSid, systemSid);
        var lockResult = PolicyGenerationTransactionMutex.TryAcquire(monitor, monitorSid, TimeSpan.FromSeconds(30));
        if (lockResult.Status != PolicyGenerationTransactionLockStatus.Acquired || lockResult.Lease is null)
            throw new IOException("policy_transaction_lock_unavailable");
        using var transactionLease = lockResult.Lease;

        var servicePath = Path.Combine(monitor,"service.json");
        var helperPath = Path.Combine(helper,"helper.json");
        var identityPath = Path.Combine(monitor,"policy-install-identity.json");
        var journalPath = Path.Combine(monitor,"policy-generation.journal");
        var serviceCreated = CreateOnce(servicePath,monitorSid,
            """{"mode":"Shadow","readOnly":true,"killSwitch":false,"collectionIntervalSeconds":60,"heartbeatIntervalSeconds":60,"requestTimeoutSeconds":10,"enablePushover":false,"enableHeartbeat":false}""");
        var helperCreated = CreateOnce(helperPath,systemSid,
            """{"readOnly":true,"shadow":true,"killSwitch":false,"executionTimeoutSeconds":15,"services":[],"processes":[],"approverSids":[]}""");

        var identityExists = File.Exists(identityPath);
        var journalExists = File.Exists(journalPath);
        if (identityExists || journalExists)
        {
            if (!identityExists || !journalExists)
                throw new InvalidDataException("policy_generation_bootstrap_partial_state");
            var storedIdentity = InstalledPolicyIdentityFile.ReadStored(identityPath, monitorSid)
                ?? throw new InvalidDataException("policy_generation_installed_identity_invalid");
            if (!PolicyGenerationJournalV2PreflightCodec.ValidIdentity(identity) ||
                !string.Equals(InstalledPolicyIdentityFile.HashBinary(serviceBinaryPath), identity.ServiceBinarySha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(InstalledPolicyIdentityFile.HashBinary(helperBinaryPath), identity.HelperBinarySha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("policy_generation_binary_identity_mismatch");
            var existingStore = new PolicyGenerationJournalV2FileStore(journalPath, monitorSid);
            var stored = existingStore.Read();
            if (stored.Version2Chain is not { RecoveryRequired: false, PendingRecord: null, ActivePolicy: { } existingActive } existingChain ||
                existingActive.InstalledIdentity != storedIdentity || existingChain.EffectivePolicyGeneration != existingActive.PolicyGeneration)
                throw new InvalidDataException("policy_generation_bootstrap_existing_chain_invalid");
            var existingPair = InstallerProjectionPairParser.Capture(File.ReadAllBytes(servicePath),
                File.ReadAllBytes(helperPath), storedIdentity);
            if (existingPair.Service?.RawFileSha256 != existingActive.ServiceProjectionSha256 ||
                existingPair.Helper?.RawFileSha256 != existingActive.HelperProjectionSha256 ||
                !existingPair.CanonicalPolicyPayload.AsSpan().SequenceEqual(existingActive.CanonicalPolicyPayload.AsSpan()))
                throw new InvalidDataException("policy_generation_bootstrap_existing_projection_mismatch");
            if (storedIdentity == identity) return;

            var upgradeRecords = PolicyGenerationJournalV2Bootstrap.CreateUpgradeRecords(existingChain, identity,
                ReadProtectedProjection(servicePath, monitorSid), ReadProtectedProjection(helperPath, systemSid),
                DateTimeOffset.UtcNow, bootstrapOperationId);
            var pendingResult = existingStore.Append(upgradeRecords[0]);
            if (pendingResult.Status != PolicyGenerationJournalV2AppendStatus.Committed ||
                pendingResult.Readback?.Version2Chain is not { RecoveryRequired: true, PendingRecord: { } pending } pendingChain ||
                pendingChain.FinalRecordSha256 is null)
                throw new IOException("policy_generation_upgrade_pending_readback_failed");
            var activeResult = existingStore.Append(upgradeRecords[1]);
            if (activeResult.Status != PolicyGenerationJournalV2AppendStatus.Committed ||
                activeResult.Readback?.Version2Chain is not { RecoveryRequired: false, PendingRecord: null,
                    ActivePolicy: { } upgradedActive } upgradedChain || upgradedActive.InstalledIdentity != identity ||
                upgradedChain.EffectivePolicyGeneration != existingChain.EffectivePolicyGeneration)
                throw new IOException("policy_generation_upgrade_active_readback_failed");

            // The journal is authoritative first. If receipt replacement fails, services remain stopped and
            // the installer rollback custom action can append UpgradeRollback and restore the old receipt.
            InstalledPolicyIdentityFile.Replace(identityPath, monitorSid, identity, helperBinaryPath, serviceBinaryPath);
            return;
        }

        if (!serviceCreated || !helperCreated)
            throw new InvalidDataException("policy_generation_bootstrap_existing_configuration_without_chain");
        if (!PolicyGenerationJournalV2PreflightCodec.ValidIdentity(identity) ||
            !string.Equals(InstalledPolicyIdentityFile.HashBinary(serviceBinaryPath), identity.ServiceBinarySha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(InstalledPolicyIdentityFile.HashBinary(helperBinaryPath), identity.HelperBinarySha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("policy_generation_bootstrap_binary_identity_mismatch");

        WriteIdentityOnce(identityPath, monitorSid, identity, serviceBinaryPath, helperBinaryPath);
        var serviceBytes = ReadProtectedProjection(servicePath, monitorSid);
        var helperBytes = ReadProtectedProjection(helperPath, systemSid);
        var store = new PolicyGenerationJournalV2FileStore(journalPath, monitorSid);
        var records = PolicyGenerationJournalV2Bootstrap.CreateFreshInstallRecords(identity, serviceBytes, helperBytes,
            DateTimeOffset.UtcNow, bootstrapOperationId);
        var created = store.InitializeFresh(records);
        if (created.Version2Chain is not { RecoveryRequired: false, PendingRecord: null, ActivePolicy: { } createdActive } createdChain ||
            createdActive.InstalledIdentity != identity || createdChain.EffectivePolicyGeneration != createdActive.PolicyGeneration)
            throw new InvalidDataException("policy_generation_bootstrap_active_readback_invalid");
    }

    private static (string Monitor, string Helper) EnsureDirectories(
        string programData, SecurityIdentifier monitorSid, SecurityIdentifier systemSid)
    {
        var parent=new DirectoryInfo(Path.GetFullPath(programData));
        for(var cursor=parent;cursor is not null;cursor=cursor.Parent)
            if((cursor.Attributes&FileAttributes.ReparsePoint)!=0)throw new UnauthorizedAccessException("installation_reparse_point");
        var monitor=HostAgentDataDirectory.EnsureSecure(Path.Combine(parent.FullName,"HostAgent"),monitorSid);
        var helper=HostAgentDataDirectory.EnsureSecure(Path.Combine(parent.FullName,"HostAgent.Helper"),systemSid);
        HostAgentDataDirectory.EnsureSecure(Path.Combine(parent.FullName,"HostAgent.Operator"),systemSid);
        return (monitor, helper);
    }

    private static bool CreateOnce(string path,SecurityIdentifier sid,string json)
    {
        HelperProtectedFiles.ValidateExisting(path,sid);
        if(File.Exists(path))return false;
        using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        stream.Write(Encoding.UTF8.GetBytes(json));stream.Flush(flushToDisk:true);
        HelperProtectedFiles.ValidateExisting(path,sid);
        return true;
    }

    private static byte[] ReadProtectedProjection(string path, SecurityIdentifier expectedOwner)
    {
        HelperProtectedFiles.ValidateExisting(path, expectedOwner);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > 16_384) throw new InvalidDataException("policy_projection_length_invalid");
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)stream.Length));
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("policy_projection_length_changed");
        return bytes;
    }

    private static void WriteIdentityOnce(string path, SecurityIdentifier serviceSid, InstallerBinaryIdentity identity,
        string serviceBinaryPath, string helperBinaryPath)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            productCode = identity.ProductCode.ToString("D").ToUpperInvariant(),
            serviceBinarySha256 = identity.ServiceBinarySha256.ToUpperInvariant(),
            helperBinarySha256 = identity.HelperBinarySha256.ToUpperInvariant()
        });
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
            bufferSize: 4096, FileOptions.WriteThrough))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        HelperProtectedFiles.ValidateExisting(path, serviceSid);
        var readback = InstalledPolicyIdentityFile.Read(path, serviceSid, helperBinaryPath, serviceBinaryPath);
        if (readback != identity) throw new IOException("policy_generation_identity_readback_mismatch");
    }

    public static void RollbackUpgrade(string programData, SecurityIdentifier monitorSid,
        SecurityIdentifier systemSid, InstallerBinaryIdentity targetIdentity, Guid bootstrapOperationId,
        string serviceBinaryPath, string helperBinaryPath)
    {
        ArgumentNullException.ThrowIfNull(targetIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceBinaryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(helperBinaryPath);
        if (bootstrapOperationId == Guid.Empty || !PolicyGenerationJournalV2PreflightCodec.ValidIdentity(targetIdentity) ||
            !string.Equals(InstalledPolicyIdentityFile.HashBinary(serviceBinaryPath), targetIdentity.ServiceBinarySha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(InstalledPolicyIdentityFile.HashBinary(helperBinaryPath), targetIdentity.HelperBinarySha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("policy_generation_upgrade_rollback_target_identity_invalid");
        var (monitor, _) = EnsureDirectories(programData, monitorSid, systemSid);
        var lockResult = PolicyGenerationTransactionMutex.TryAcquire(monitor, monitorSid, TimeSpan.FromSeconds(30));
        if (lockResult.Status != PolicyGenerationTransactionLockStatus.Acquired || lockResult.Lease is null)
            throw new IOException("policy_transaction_lock_unavailable");
        using var transactionLease = lockResult.Lease;

        var identityPath = Path.Combine(monitor, "policy-install-identity.json");
        var journalPath = Path.Combine(monitor, "policy-generation.journal");
        if (!File.Exists(identityPath) || !File.Exists(journalPath))
            throw new InvalidDataException("policy_generation_upgrade_rollback_state_missing");
        var currentReceipt = InstalledPolicyIdentityFile.ReadStored(identityPath, monitorSid)
            ?? throw new InvalidDataException("policy_generation_upgrade_rollback_identity_invalid");

        var store = new PolicyGenerationJournalV2FileStore(journalPath, monitorSid);
        var read = store.Read();
        if (read.Version2Chain is not { } chain)
            throw new InvalidDataException("policy_generation_upgrade_rollback_chain_invalid");
        var pending = chain.PendingRecord is { RecordPurpose: PolicyGenerationJournalV2RecordPurpose.Upgrade } pendingRecord
            && pendingRecord.CorrelationId == bootstrapOperationId ? pendingRecord
            : chain.Records.LastOrDefault(record => record.RecordKind == PolicyGenerationJournalV2RecordKind.PendingInstaller &&
                record.RecordPurpose == PolicyGenerationJournalV2RecordPurpose.Upgrade && record.CorrelationId == bootstrapOperationId);
        // Fresh install rollback intentionally leaves its durable first-install chain in ProgramData;
        // only an Upgrade record can be reversed by this action.
        if (pending is null) return;
        if (pending.TargetIdentity != targetIdentity)
            throw new InvalidDataException("policy_generation_upgrade_rollback_target_mismatch");
        if (currentReceipt != pending.SourceIdentity && currentReceipt != pending.TargetIdentity ||
            chain.PendingRecord is null && chain.ActivePolicy?.InstalledIdentity != pending.TargetIdentity)
            throw new InvalidDataException("policy_generation_upgrade_rollback_not_active");
        var rollback = PolicyGenerationJournalV2Bootstrap.CreateUpgradeRollbackRecord(chain, bootstrapOperationId);
        var result = store.Append(rollback);
        if (result.Status != PolicyGenerationJournalV2AppendStatus.Committed ||
            result.Readback?.Version2Chain is not { RecoveryRequired: false, PendingRecord: null,
                ActivePolicy: { } restoredActive } restoredChain || restoredActive.InstalledIdentity != pending.SourceIdentity ||
            restoredChain.EffectivePolicyGeneration != pending.PriorPolicyGeneration)
            throw new IOException("policy_generation_upgrade_rollback_readback_failed");

        // The installer will restore the prior binaries before it starts services. The old receipt is
        // written now while both services remain stopped; a mismatching binary can never pass the Helper gate.
        InstalledPolicyIdentityFile.WriteReceipt(identityPath, monitorSid, pending.SourceIdentity
            ?? throw new InvalidDataException("policy_generation_upgrade_source_identity_missing"));
    }
}
