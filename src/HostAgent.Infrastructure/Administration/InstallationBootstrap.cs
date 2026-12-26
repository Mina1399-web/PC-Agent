using System.Security.Principal;
using System.Text;
using System.Text.Json;
using HostAgent.Infrastructure.Security;
namespace HostAgent.Infrastructure.Administration;

internal enum InstallationBootstrapPhase
{
    ProofClaimed,
    ProjectionsProvisioned,
    JournalCommitted,
    IdentityCommitted
}

public sealed class InstallationBootstrapRecoveryRequiredException(string reason) : IOException(reason)
{
    public string Reason { get; } = reason;
}

public static class InstallationBootstrap
{
    public static bool TryParseProductCodeToken(string? value, out Guid productCode)
    {
        if ((Guid.TryParseExact(value, "B", out productCode) || Guid.TryParseExact(value, "D", out productCode)) &&
            productCode != Guid.Empty) return true;
        productCode = Guid.Empty;
        return false;
    }

    public static bool TryParseInitialModeToken(string? value, out OperatingMode mode)
    {
        if (value == "Shadow")
        {
            mode = OperatingMode.Shadow;
            return true;
        }
        if (value == "Confirmation")
        {
            mode = OperatingMode.Confirmation;
            return true;
        }
        mode = default;
        return false;
    }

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
        => ProvisionCore(programData, monitorSid, systemSid, identity, serviceBinaryPath, helperBinaryPath,
            bootstrapOperationId, OperatingMode.Shadow, afterPhase: null);

    public static void Provision(string programData, SecurityIdentifier monitorSid, SecurityIdentifier systemSid,
        InstallerBinaryIdentity identity, string serviceBinaryPath, string helperBinaryPath, Guid bootstrapOperationId,
        OperatingMode initialMode)
        => ProvisionCore(programData, monitorSid, systemSid, identity, serviceBinaryPath, helperBinaryPath,
            bootstrapOperationId, initialMode, afterPhase: null);

    internal static void Provision(string programData, SecurityIdentifier monitorSid, SecurityIdentifier systemSid,
        InstallerBinaryIdentity identity, string serviceBinaryPath, string helperBinaryPath, Guid bootstrapOperationId,
        Action<InstallationBootstrapPhase> afterPhase)
        => ProvisionCore(programData, monitorSid, systemSid, identity, serviceBinaryPath, helperBinaryPath,
            bootstrapOperationId, OperatingMode.Shadow, afterPhase ?? throw new ArgumentNullException(nameof(afterPhase)));

    internal static void Provision(string programData, SecurityIdentifier monitorSid, SecurityIdentifier systemSid,
        InstallerBinaryIdentity identity, string serviceBinaryPath, string helperBinaryPath, Guid bootstrapOperationId,
        OperatingMode initialMode, Action<InstallationBootstrapPhase> afterPhase)
        => ProvisionCore(programData, monitorSid, systemSid, identity, serviceBinaryPath, helperBinaryPath,
            bootstrapOperationId, initialMode, afterPhase ?? throw new ArgumentNullException(nameof(afterPhase)));

    private static void ProvisionCore(string programData, SecurityIdentifier monitorSid, SecurityIdentifier systemSid,
        InstallerBinaryIdentity identity, string serviceBinaryPath, string helperBinaryPath, Guid bootstrapOperationId,
        OperatingMode initialMode, Action<InstallationBootstrapPhase>? afterPhase)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceBinaryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(helperBinaryPath);
        if (!Enum.IsDefined(initialMode)) throw new InvalidDataException("installer_initial_mode_invalid");
        var (monitor, helper) = EnsureDirectories(programData, monitorSid, systemSid);
        var lockResult = PolicyGenerationTransactionMutex.TryAcquire(monitor, monitorSid, TimeSpan.FromSeconds(30));
        if (lockResult.Status != PolicyGenerationTransactionLockStatus.Acquired || lockResult.Lease is null)
            throw new IOException("policy_transaction_lock_unavailable");
        using var transactionLease = lockResult.Lease;

        var servicePath = Path.Combine(monitor,"service.json");
        var helperPath = Path.Combine(helper,"helper.json");
        var identityPath = Path.Combine(monitor,"policy-install-identity.json");
        var journalPath = Path.Combine(monitor,"policy-generation.journal");
        ValidateRequestedIdentity(identity, serviceBinaryPath, helperBinaryPath);

        var identityExists = ExistingFile(identityPath);
        var journalExists = ExistingFile(journalPath);
        if (journalExists && !identityExists)
        {
            // Fresh install journal creation is the durable commit of the exact identity + projection pair.
            // A missing receipt is recoverable only from that complete, verified first-install chain.
            RecoverFreshIdentityReceipt(programData, journalPath, identityPath, servicePath, helperPath, monitorSid, systemSid,
                identity, serviceBinaryPath, helperBinaryPath, bootstrapOperationId);
            afterPhase?.Invoke(InstallationBootstrapPhase.IdentityCommitted);
            return;
        }
        if (identityExists || journalExists)
        {
            if (!identityExists || !journalExists)
                throw RecoveryRequired("policy_generation_bootstrap_partial_state");
            var storedIdentity = InstalledPolicyIdentityFile.ReadStored(identityPath, monitorSid)
                ?? throw RecoveryRequired("policy_generation_installed_identity_invalid");
            var existingStore = new PolicyGenerationJournalV2FileStore(journalPath, monitorSid);
            var stored = existingStore.Read();
            if (stored.Version2Chain is not { RecoveryRequired: false, PendingRecord: null, ActivePolicy: { } existingActive } existingChain ||
                existingActive.InstalledIdentity != storedIdentity || existingChain.EffectivePolicyGeneration != existingActive.PolicyGeneration)
                throw RecoveryRequired("policy_generation_bootstrap_existing_chain_invalid");
            var existingPair = InstallerProjectionPairParser.Capture(File.ReadAllBytes(servicePath),
                File.ReadAllBytes(helperPath), storedIdentity);
            if (existingPair.Service?.RawFileSha256 != existingActive.ServiceProjectionSha256 ||
                existingPair.Helper?.RawFileSha256 != existingActive.HelperProjectionSha256 ||
                !existingPair.CanonicalPolicyPayload.AsSpan().SequenceEqual(existingActive.CanonicalPolicyPayload.AsSpan()))
                throw RecoveryRequired("policy_generation_bootstrap_existing_projection_mismatch");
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

        if (ExistingFile(servicePath) || ExistingFile(helperPath))
            throw RecoveryRequired("policy_generation_bootstrap_existing_configuration_without_chain");

        try
        {
            FreshInstallBootstrapProof.BeginBootstrap(programData, systemSid, identity, bootstrapOperationId, initialMode,
                serviceBinaryPath, helperBinaryPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            throw RecoveryRequired("policy_generation_fresh_install_proof_invalid");
        }
        afterPhase?.Invoke(InstallationBootstrapPhase.ProofClaimed);

        var shadow = initialMode == OperatingMode.Shadow;
        var serviceJson = shadow
            ? """{"mode":"Shadow","readOnly":true,"killSwitch":false,"collectionIntervalSeconds":60,"heartbeatIntervalSeconds":60,"requestTimeoutSeconds":10,"enablePushover":false,"enableHeartbeat":false}"""
            : """{"mode":"Confirmation","readOnly":false,"killSwitch":false,"collectionIntervalSeconds":60,"heartbeatIntervalSeconds":60,"requestTimeoutSeconds":10,"enablePushover":false,"enableHeartbeat":false}""";
        var helperJson = shadow
            ? """{"readOnly":true,"shadow":true,"killSwitch":false,"executionTimeoutSeconds":15,"services":[],"processes":[],"approverSids":[]}"""
            : """{"readOnly":false,"shadow":false,"killSwitch":false,"executionTimeoutSeconds":15,"services":[],"processes":[],"approverSids":[]}""";
        CreateOnce(servicePath, monitorSid, serviceJson);
        CreateOnce(helperPath, systemSid, helperJson);
        afterPhase?.Invoke(InstallationBootstrapPhase.ProjectionsProvisioned);

        var serviceBytes = ReadProtectedProjection(servicePath, monitorSid);
        var helperBytes = ReadProtectedProjection(helperPath, systemSid);
        var store = new PolicyGenerationJournalV2FileStore(journalPath, monitorSid);
        var records = PolicyGenerationJournalV2Bootstrap.CreateFreshInstallRecords(identity, serviceBytes, helperBytes,
            DateTimeOffset.UtcNow, bootstrapOperationId);
        var created = store.InitializeFresh(records);
        if (created.Version2Chain is not { RecoveryRequired: false, PendingRecord: null, ActivePolicy: { } createdActive } createdChain ||
            createdActive.InstalledIdentity != identity || createdChain.EffectivePolicyGeneration != createdActive.PolicyGeneration)
            throw new InvalidDataException("policy_generation_bootstrap_active_readback_invalid");
        afterPhase?.Invoke(InstallationBootstrapPhase.JournalCommitted);
        try
        {
            FreshInstallBootstrapProof.CompleteBootstrap(programData, systemSid, identity, bootstrapOperationId,
                initialMode, serviceBinaryPath, helperBinaryPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            throw RecoveryRequired("policy_generation_bootstrap_proof_completion_failed");
        }

        WriteIdentityOnce(identityPath, monitorSid, identity, serviceBinaryPath, helperBinaryPath);
        afterPhase?.Invoke(InstallationBootstrapPhase.IdentityCommitted);
    }

    private static void ValidateRequestedIdentity(InstallerBinaryIdentity identity, string serviceBinaryPath,
        string helperBinaryPath)
    {
        if (!PolicyGenerationJournalV2PreflightCodec.ValidIdentity(identity) ||
            !string.Equals(InstalledPolicyIdentityFile.HashBinary(serviceBinaryPath), identity.ServiceBinarySha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(InstalledPolicyIdentityFile.HashBinary(helperBinaryPath), identity.HelperBinarySha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("policy_generation_binary_identity_mismatch");
    }

    private static void RecoverFreshIdentityReceipt(string programData, string journalPath, string identityPath, string servicePath,
        string helperPath, SecurityIdentifier monitorSid, SecurityIdentifier systemSid, InstallerBinaryIdentity identity,
        string serviceBinaryPath, string helperBinaryPath, Guid retryOperationId)
    {
        if (ExistingFile(identityPath))
            throw RecoveryRequired("policy_generation_bootstrap_identity_appeared_during_recovery");
        byte[] serviceBytes;
        byte[] helperBytes;
        PolicyGenerationJournalReadResult journalRead;
        try
        {
            serviceBytes = ReadProtectedProjection(servicePath, monitorSid);
            helperBytes = ReadProtectedProjection(helperPath, systemSid);
            journalRead = new PolicyGenerationJournalV2FileStore(journalPath, monitorSid).Read();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            throw RecoveryRequired("policy_generation_bootstrap_recovery_read_failed");
        }
        var chain = journalRead.Version2Chain;
        if (chain is not { RecoveryRequired: false, PendingRecord: null, ActivePolicy: { } active } ||
            chain.Records.Count != 2 ||
            chain.Records[0] is not { RecordKind: PolicyGenerationJournalV2RecordKind.PendingInstaller,
                RecordPurpose: PolicyGenerationJournalV2RecordPurpose.FreshInstall } pending ||
            chain.Records[1] is not { RecordKind: PolicyGenerationJournalV2RecordKind.Active,
                RecordPurpose: PolicyGenerationJournalV2RecordPurpose.InstallerCommit } committed ||
            pending.CorrelationId != committed.CorrelationId || active.InstalledIdentity != identity ||
            active.PolicyGeneration != 1 || chain.EffectivePolicyGeneration != 1)
            throw RecoveryRequired("policy_generation_bootstrap_fresh_chain_not_recoverable");

        var pair = InstallerProjectionPairParser.Capture(serviceBytes, helperBytes, identity);
        if (pair.Service?.RawFileSha256 != active.ServiceProjectionSha256 ||
            pair.Helper?.RawFileSha256 != active.HelperProjectionSha256 ||
            !pair.CanonicalPolicyPayload.AsSpan().SequenceEqual(active.CanonicalPolicyPayload.AsSpan()))
            throw RecoveryRequired("policy_generation_bootstrap_existing_projection_mismatch");
        ValidateRequestedIdentity(identity, serviceBinaryPath, helperBinaryPath);
        try
        {
            FreshInstallBootstrapProof.CompleteCommittedBootstrap(programData, systemSid,
                identity, pending.CorrelationId, pair.Service!.Service!.Mode, serviceBinaryPath, helperBinaryPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            throw RecoveryRequired("policy_generation_bootstrap_proof_recovery_failed");
        }
        WriteIdentityOnce(identityPath, monitorSid, identity, serviceBinaryPath, helperBinaryPath);
        if (retryOperationId != Guid.Empty && retryOperationId != pending.CorrelationId)
        {
            try
            {
                FreshInstallBootstrapProof.InvalidateForBootstrap(programData, systemSid, retryOperationId);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                throw RecoveryRequired("policy_generation_bootstrap_retry_proof_cleanup_failed");
            }
        }
    }

    private static bool ExistingFile(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("policy_generation_bootstrap_state_path_invalid");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static InstallationBootstrapRecoveryRequiredException RecoveryRequired(string reason) => new(reason);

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
