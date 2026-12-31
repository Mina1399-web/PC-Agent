using System.Security.Principal;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Administration;

/// <summary>
/// Validates the active v2 chain and both exact installed projections while holding the same
/// install-scope mutex as policy transitions. The lease must cover the complete privileged dispatch.
/// </summary>
internal sealed class PolicyGenerationHelperDispatchGate : IHelperPolicyGenerationGate
{
    private readonly string policyDirectory;
    private readonly SecurityIdentifier serviceSid;
    private readonly PolicyGenerationJournalV2FileStore? journal;
    private readonly Func<InstallerBinaryIdentity?>? readInstalledIdentity;
    private readonly Func<byte[]>? readServiceProjection;
    private readonly Func<byte[]>? readHelperProjection;
    private readonly Func<bool>? killSwitchOverlay;
    private readonly Func<HelperProtectedPolicyCapture?>? protectedCapture;
    private readonly Func<InstallerBinaryIdentity,bool>? verifyProtectedIdentity;

    // Legacy injected input seam is retained for existing synthetic test fixtures only.
    internal PolicyGenerationHelperDispatchGate(string policyDirectory, SecurityIdentifier serviceSid,
        PolicyGenerationJournalV2FileStore journal, Func<InstallerBinaryIdentity?> readInstalledIdentity,
        Func<byte[]> readServiceProjection, Func<byte[]> readHelperProjection, Func<bool> killSwitchOverlay)
    {
        this.policyDirectory=policyDirectory; this.serviceSid=serviceSid; this.journal=journal;
        this.readInstalledIdentity=readInstalledIdentity; this.readServiceProjection=readServiceProjection;
        this.readHelperProjection=readHelperProjection; this.killSwitchOverlay=killSwitchOverlay;
    }

    // Installed factory uses only this constructor. No path-based fallback is available.
    internal PolicyGenerationHelperDispatchGate(string policyDirectory, SecurityIdentifier serviceSid,
        Func<HelperProtectedPolicyCapture?> protectedCapture, Func<InstallerBinaryIdentity,bool> verifyProtectedIdentity)
    {
        this.policyDirectory=policyDirectory; this.serviceSid=serviceSid;
        this.protectedCapture=protectedCapture ?? throw new ArgumentNullException(nameof(protectedCapture));
        this.verifyProtectedIdentity=verifyProtectedIdentity ?? throw new ArgumentNullException(nameof(verifyProtectedIdentity));
    }

    public HelperPolicyGenerationGateAcquireResult Acquire()
    {
        PolicyGenerationTransactionLockResult lockResult;
        try
        {
            lockResult = PolicyGenerationTransactionMutex.TryAcquire(policyDirectory, serviceSid,
                TimeSpan.FromSeconds(30));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or InvalidOperationException)
        {
            return Unavailable("transaction_lock_unavailable");
        }

        if (lockResult.Status == PolicyGenerationTransactionLockStatus.Busy)
            return new(HelperPolicyGenerationGateStatus.Busy, "transaction_busy");
        if (lockResult.Status != PolicyGenerationTransactionLockStatus.Acquired || lockResult.Lease is null)
            return Unavailable("transaction_lock_unavailable");

        var transactionLease = lockResult.Lease;
        try
        {
            if (protectedCapture is not null)
                return AcquireProtected(transactionLease);
            PolicyGenerationJournalReadResult stored;
            try { stored = journal!.Read(); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                System.Security.SecurityException or ArgumentException or InvalidOperationException)
            {
                return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Unavailable, "journal_unavailable");
            }
            if (stored.LegacyV1ReadOnly || stored.Version2Chain is not { } chain)
                return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Unavailable, "journal_unavailable");
            if (chain.PendingRecord is not null || chain.RecoveryRequired)
                return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.RecoveryRequired, "journal_pending");
            if (chain.ActivePolicy is not { InstalledIdentity: { } installedIdentity } active ||
                chain.EffectivePolicyGeneration != active.PolicyGeneration)
                return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Unavailable, "active_policy_unavailable");

            var currentIdentity = readInstalledIdentity!();
            if (currentIdentity is null || currentIdentity != installedIdentity)
                return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Rejected, "installed_identity_mismatch");

            var serviceBytes = readServiceProjection!();
            var helperBytes = readHelperProjection!();
            var pair = InstallerProjectionPairParser.Capture(serviceBytes, helperBytes, currentIdentity);
            if (pair.State != InstallerProjectionPairState.BothPresentValidated ||
                pair.Service?.RawFileSha256 != active.ServiceProjectionSha256 ||
                pair.Helper?.RawFileSha256 != active.HelperProjectionSha256 ||
                !pair.CanonicalPolicyPayload.AsSpan().SequenceEqual(active.CanonicalPolicyPayload.AsSpan()))
                return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Rejected, "projection_pair_mismatch");

            var configuration = HelperConfiguration.Parse(helperBytes);
            var snapshot = new HelperPolicyGenerationSnapshot(
                new HelperSettings(configuration.ReadOnly, configuration.Shadow, configuration.KillSwitch,
                    configuration.ConfigurationAvailable, configuration.ExecutionTimeoutSeconds) with
                { KillSwitch = configuration.KillSwitch || killSwitchOverlay!() },
                new HelperAllowlist(configuration.Services, configuration.Processes),
                configuration.ApproverSids.ToHashSet(StringComparer.Ordinal), active.PolicyGeneration);
            return new(HelperPolicyGenerationGateStatus.Authorized, "active_policy_validated",
                new HelperPolicyGenerationDispatchLease(transactionLease, snapshot));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or InvalidOperationException or JsonException or NullReferenceException)
        {
            return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Unavailable, "policy_validation_failed");
        }
        catch (Exception) when (protectedCapture is not null)
        {
            // A protected provider or parser exception must not escape while the
            // transaction mutex is held or cause a retry through the legacy seam.
            return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Unavailable, "policy_validation_failed");
        }
    }

    // Runs only while Acquire owns the existing transaction mutex. Never authorize
    // from the diagnostic observation. Decode and validate the full legacy V2 state.
    private HelperPolicyGenerationGateAcquireResult AcquireProtected(IDisposable transactionLease)
    {
        var first = protectedCapture!();
        if (first is null)
            return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Unavailable, "journal_unavailable");
        var identity = InstalledPolicyIdentityFile.ParseCaptured(first.Capture.Content.Identity.ToArray());
        if (identity is null || !verifyProtectedIdentity!(identity))
            return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Rejected, "installed_identity_mismatch");

        var second = protectedCapture();
        if (second is null || !PolicyDiagnosticStableCaptureValidator.HelperCapturesMatch(first,second))
            return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Unavailable, "protected_capture_unavailable");
        if (!verifyProtectedIdentity(identity))
            return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Rejected, "installed_identity_mismatch");
        if (second.Marker is not null)
            return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Rejected, "kill_switch_active");

        PolicyGenerationJournalReadResult stored;
        try { stored = PolicyGenerationJournalV2FileStore.DecodeVersioned(second.Capture.Content.Journal.ToArray()); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or InvalidOperationException)
        { return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Unavailable, "journal_unavailable"); }
        if (stored.LegacyV1ReadOnly || stored.Version2Chain is not { } chain)
            return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Unavailable, "journal_unavailable");
        if (chain.PendingRecord is not null || chain.RecoveryRequired)
            return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.RecoveryRequired, "journal_pending");
        if (chain.ActivePolicy is not { InstalledIdentity: { } installedIdentity } active ||
            chain.EffectivePolicyGeneration != active.PolicyGeneration)
            return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Unavailable, "active_policy_unavailable");
        if (identity != installedIdentity)
            return DisposeAndReject(transactionLease, HelperPolicyGenerationGateStatus.Rejected, "installed_identity_mismatch");
        var serviceBytes=second.Capture.Content.Service.ToArray();
        var helperBytes=second.Capture.Content.Helper.ToArray();
        var pair=InstallerProjectionPairParser.Capture(serviceBytes,helperBytes,identity);
        if (pair.State != InstallerProjectionPairState.BothPresentValidated ||
            pair.Service?.RawFileSha256 != active.ServiceProjectionSha256 ||
            pair.Helper?.RawFileSha256 != active.HelperProjectionSha256 ||
            !pair.CanonicalPolicyPayload.AsSpan().SequenceEqual(active.CanonicalPolicyPayload.AsSpan()))
            return DisposeAndReject(transactionLease,HelperPolicyGenerationGateStatus.Rejected,"projection_pair_mismatch");

        var configuration=HelperConfiguration.Parse(helperBytes);
        var snapshot=new HelperPolicyGenerationSnapshot(
            new HelperSettings(configuration.ReadOnly,configuration.Shadow,configuration.KillSwitch,
                configuration.ConfigurationAvailable,configuration.ExecutionTimeoutSeconds),
            new HelperAllowlist(configuration.Services,configuration.Processes),
            configuration.ApproverSids.ToHashSet(StringComparer.Ordinal),active.PolicyGeneration);
        return new(HelperPolicyGenerationGateStatus.Authorized,"active_policy_validated",
            new HelperPolicyGenerationDispatchLease(transactionLease,snapshot));
    }

    private static HelperPolicyGenerationGateAcquireResult Unavailable(string reason) =>
        new(HelperPolicyGenerationGateStatus.Unavailable, reason);

    private static HelperPolicyGenerationGateAcquireResult DisposeAndReject(
        IDisposable lease, HelperPolicyGenerationGateStatus status, string reason)
    {
        lease.Dispose();
        return new(status, reason);
    }
}

public static class HelperPolicyGenerationGateFactory
{
    /// <summary>Creates the installed gate. Missing bootstrap journal or identity data remains deny-by-default.</summary>
    public static IHelperPolicyGenerationGate CreateInstalled(
        string servicePolicyDirectory, string helperPolicyDirectory, SecurityIdentifier serviceSid,
        string? helperBinaryPathOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicePolicyDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(helperPolicyDirectory);
        ArgumentNullException.ThrowIfNull(serviceSid);
        var serviceDirectory = Path.GetFullPath(servicePolicyDirectory);
        var helperDirectory = Path.GetFullPath(helperPolicyDirectory);
        var helperBinaryPath = helperBinaryPathOverride ?? Environment.ProcessPath;
        // Fixed package locations only. A different path must not silently capture the
        // real installation or fall back to path-based validation for another directory.
        var root=Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        var fixedService=Path.Combine(root,"HostAgent");
        var fixedHelper=Path.Combine(root,"HostAgent.Helper");
        var fixedHelperBinary=Path.Combine(Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)),
            "HostAgent","Helper","HostAgent.Helper.exe");
        var fixedDirectories=string.Equals(serviceDirectory,fixedService,StringComparison.OrdinalIgnoreCase) &&
            string.Equals(helperDirectory,fixedHelper,StringComparison.OrdinalIgnoreCase);
        return new PolicyGenerationHelperDispatchGate(serviceDirectory,serviceSid,
            () => fixedDirectories ? WindowsPolicyDiagnosticHandleCapture.TryCaptureForHelper(serviceSid) : null,
            expected => helperBinaryPath is not null &&
                string.Equals(Path.GetFullPath(helperBinaryPath),fixedHelperBinary,StringComparison.OrdinalIgnoreCase) &&
                WindowsPolicyDiagnosticHandleCapture.VerifyFixedInstalledBinaries(expected));
    }
}

/// <summary>Reads the installer-written identity receipt; absence or malformed bytes fail closed.</summary>
public static class InstalledPolicyIdentityFile
{
    public static InstallerBinaryIdentity? Read(string path, SecurityIdentifier serviceSid,
        string? helperBinaryPath, string? serviceBinaryPath)
    {
        try
        {
            var result = ReadStored(path, serviceSid);
            if (result is null || helperBinaryPath is null || serviceBinaryPath is null)
                return null;
            return string.Equals(HashBinary(serviceBinaryPath), result.ServiceBinarySha256, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(HashBinary(helperBinaryPath), result.HelperBinarySha256, StringComparison.OrdinalIgnoreCase)
                ? result
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidDataException or InvalidOperationException or NullReferenceException)
        {
            return null;
        }
    }

    /// <summary>Reads the protected receipt without comparing it to the currently installed binaries.</summary>
    internal static InstallerBinaryIdentity? ReadStored(string path, SecurityIdentifier serviceSid)
    {
        try
        {
            HelperProtectedFiles.ValidateExisting(path, serviceSid);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < 1 or > 2048) return null;
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 2 });
            return ParseDocument(document.RootElement);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidDataException or InvalidOperationException or NullReferenceException)
        {
            return null;
        }
    }

    internal static InstallerBinaryIdentity? ParseCaptured(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > 2048) return null;
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
            return ParseDocument(document.RootElement);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or
            InvalidOperationException or NullReferenceException) { return null; }
    }

    private static InstallerBinaryIdentity? ParseDocument(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3 ||
            !root.TryGetProperty("productCode", out var productCode) || productCode.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("serviceBinarySha256", out var serviceHash) || serviceHash.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("helperBinarySha256", out var helperHash) || helperHash.ValueKind != JsonValueKind.String ||
            !Guid.TryParseExact(productCode.GetString(), "D", out var parsedProductCode))
            return null;
        var result = new InstallerBinaryIdentity(parsedProductCode, serviceHash.GetString()!, helperHash.GetString()!);
        return PolicyGenerationJournalV2PreflightCodec.ValidIdentity(result) ? result : null;
    }

    internal static void Replace(string path, SecurityIdentifier serviceSid, InstallerBinaryIdentity identity,
        string helperBinaryPath, string serviceBinaryPath)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!PolicyGenerationJournalV2PreflightCodec.ValidIdentity(identity) ||
            !string.Equals(HashBinary(serviceBinaryPath), identity.ServiceBinarySha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(HashBinary(helperBinaryPath), identity.HelperBinarySha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("policy_generation_binary_identity_mismatch");

        WriteReceipt(path, serviceSid, identity);
        if (Read(path, serviceSid, helperBinaryPath, serviceBinaryPath) != identity)
            throw new IOException("policy_generation_identity_readback_mismatch");
    }

    internal static void WriteReceipt(string path, SecurityIdentifier serviceSid, InstallerBinaryIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!PolicyGenerationJournalV2PreflightCodec.ValidIdentity(identity))
            throw new InvalidDataException("policy_generation_identity_invalid");
        HelperProtectedFiles.ValidateExisting(path, serviceSid);

        var directory = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw new InvalidDataException("policy_generation_identity_path_invalid");
        var temporaryPath = Path.Combine(directory, ".policy-install-identity." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                productCode = identity.ProductCode.ToString("D").ToUpperInvariant(),
                serviceBinarySha256 = identity.ServiceBinarySha256.ToUpperInvariant(),
                helperBinarySha256 = identity.HelperBinarySha256.ToUpperInvariant()
            });
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            HelperProtectedFiles.ValidateExisting(temporaryPath, serviceSid);
            File.Move(temporaryPath, path, overwrite: true);
            HelperProtectedFiles.ValidateExisting(path, serviceSid);
            if (ReadStored(path, serviceSid) != identity)
                throw new IOException("policy_generation_identity_readback_mismatch");
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    public static string HashBinary(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath) || (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("installed_binary_path_invalid");
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static string? ReadServiceBinaryPath(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        if (!serviceName.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_'))
            return null;
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + serviceName, writable: false);
        if (key?.GetValue("ImagePath") is not string imagePath || string.IsNullOrWhiteSpace(imagePath))
            return null;
        var value = imagePath.Trim();
        if (value.StartsWith('"'))
        {
            var closingQuote = value.IndexOf('"', 1);
            if (closingQuote <= 1) return null;
            value = value[1..closingQuote];
        }
        else
        {
            var executableEnd = value.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (executableEnd < 0) return null;
            value = value[..(executableEnd + 4)];
        }
        return Path.IsPathFullyQualified(value) ? value : null;
    }
}
