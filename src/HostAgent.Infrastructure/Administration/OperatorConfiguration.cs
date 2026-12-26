using System.Security.Principal;
using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Administration;

public enum OperatorConfigurationApplyStatus
{
    Applied,
    NoChange,
    Rejected,
    RecoveryRequired,
    Unavailable
}

public sealed record OperatorConfigurationApplyResult(
    OperatorConfigurationApplyStatus Status,
    string Reason,
    ulong? EffectiveGeneration = null);

/// <summary>Routes the only enabled CLI projection change through the v2 journal transaction.</summary>
public static class OperatorConfiguration
{
    private static readonly HashSet<string> PolicyMutationCommands = new(StringComparer.Ordinal)
    {
        "configure", "network-probes", "kill-switch", "allow-service", "allow-process", "remove-service", "remove-process"
    };

    public static bool IsPolicyMutationCommand(string[] args) => args.Length > 0 && PolicyMutationCommands.Contains(args[0]);

    public static bool IsValidConfigurationCommand(string[] args) => args.Length == 4 && args[0] == "configure" &&
        Enum.TryParse<OperatingMode>(args[1], ignoreCase: false, out var mode) && Enum.IsDefined(mode) &&
        (args[1] == nameof(OperatingMode.Shadow) || args[1] == nameof(OperatingMode.Confirmation)) &&
        TryOnOff(args[2], out _) && TryOnOff(args[3], out _);

    /// <summary>
    /// Holds the cross-process transaction mutex across service stop, projection commit, active readback,
    /// and Helper-then-Service startup. Callers must acquire and dispose on the same thread.
    /// </summary>
    public static IDisposable? TryEnterTransaction(string programData, SecurityIdentifier monitor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(programData);
        ArgumentNullException.ThrowIfNull(monitor);
        var directory = Path.Combine(Path.GetFullPath(programData), "HostAgent");
        var result = PolicyGenerationTransactionMutex.TryAcquire(directory, monitor, TimeSpan.FromSeconds(30));
        return result.Status == PolicyGenerationTransactionLockStatus.Acquired ? result.Lease : null;
    }

    public static bool IsActivePairVerified(string programData, SecurityIdentifier monitor)
        => ReadActivePolicyGeneration(programData, monitor) is not null;

    public static ulong? ReadActivePolicyGeneration(string programData, SecurityIdentifier monitor)
    {
        try
        {
            var serviceDirectory = Path.Combine(Path.GetFullPath(programData), "HostAgent");
            var helperDirectory = Path.Combine(Path.GetFullPath(programData), "HostAgent.Helper");
            var helperBinaryPath = InstalledPolicyIdentityFile.ReadServiceBinaryPath("HostAgent.Helper");
            if (helperBinaryPath is null) return null;
            var gate = HelperPolicyGenerationGateFactory.CreateInstalled(serviceDirectory, helperDirectory, monitor,
                helperBinaryPath);
            var result = gate.Acquire();
            using (result.Lease)
                return result.Status == HelperPolicyGenerationGateStatus.Authorized && result.Lease is not null
                    ? result.Lease.Snapshot.EffectiveGeneration
                    : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public static OperatorConfigurationApplyResult Apply(string programData, SecurityIdentifier monitor,
        SecurityIdentifier system, string approverSid, string[] args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(programData);
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentNullException.ThrowIfNull(system);
        if (!IsValidConfigurationCommand(args) || string.IsNullOrWhiteSpace(approverSid))
            return new(OperatorConfigurationApplyStatus.Rejected, "configuration_invalid");
        try { _ = new SecurityIdentifier(approverSid); }
        catch (ArgumentException) { return new(OperatorConfigurationApplyStatus.Rejected, "configuration_invalid"); }

        var mode = Enum.Parse<OperatingMode>(args[1], ignoreCase: false);
        var pushover = TryOnOff(args[2], out var parsedPushover) && parsedPushover;
        var heartbeat = TryOnOff(args[3], out var parsedHeartbeat) && parsedHeartbeat;
        var serviceDirectory = Path.Combine(Path.GetFullPath(programData), "HostAgent");
        var helperDirectory = Path.Combine(Path.GetFullPath(programData), "HostAgent.Helper");
        var servicePath = Path.Combine(serviceDirectory, "service.json");
        var helperPath = Path.Combine(helperDirectory, "helper.json");
        var journal = new PolicyGenerationJournalV2FileStore(
            Path.Combine(serviceDirectory, "policy-generation.journal"), monitor);
        var coordinator = new PolicyGenerationApplyCoordinator(journal,
            kind => ReadProjection(kind == InstallerProjectionKind.Service ? servicePath : helperPath,
                kind == InstallerProjectionKind.Service ? monitor : system),
            (kind, bytes) => WriteProjection(kind == InstallerProjectionKind.Service ? servicePath : helperPath,
                kind == InstallerProjectionKind.Service ? monitor : system, bytes),
            () => PolicyGenerationTransactionMutex.TryAcquire(serviceDirectory, monitor, TimeSpan.FromSeconds(30)));
        var result = coordinator.Apply(mode, pushover, heartbeat, approverSid);
        return result.Status switch
        {
            PolicyGenerationApplyStatus.Applied => new(OperatorConfigurationApplyStatus.Applied, result.Reason, result.EffectiveGeneration),
            PolicyGenerationApplyStatus.NoChange => new(OperatorConfigurationApplyStatus.NoChange, result.Reason, result.EffectiveGeneration),
            PolicyGenerationApplyStatus.Rejected or PolicyGenerationApplyStatus.Busy => new(OperatorConfigurationApplyStatus.Rejected, result.Reason, result.EffectiveGeneration),
            PolicyGenerationApplyStatus.RecoveryRequired or PolicyGenerationApplyStatus.JournalInitializationRequired =>
                new(OperatorConfigurationApplyStatus.RecoveryRequired, result.Reason, result.EffectiveGeneration),
            _ => new(OperatorConfigurationApplyStatus.Unavailable, result.Reason, result.EffectiveGeneration)
        };
    }

    private static byte[] ReadProjection(string path, SecurityIdentifier expectedOwner)
    {
        HelperProtectedFiles.ValidateExisting(path, expectedOwner);
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("policy_projection_file_missing_or_reparse");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > 16_384) throw new InvalidDataException("policy_projection_length_invalid");
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)stream.Length));
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("policy_projection_length_changed");
        return bytes;
    }

    private static void WriteProjection(string path, SecurityIdentifier expectedOwner, byte[] bytes)
    {
        if (bytes.Length is < 1 or > 16_384) throw new InvalidDataException("policy_projection_length_invalid");
        HelperProtectedFiles.ValidateExisting(path, expectedOwner);
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("policy_projection_file_missing_or_reparse");
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None,
            bufferSize: 4096, FileOptions.WriteThrough))
        {
            stream.SetLength(0);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        HelperProtectedFiles.ValidateExisting(path, expectedOwner);
    }

    private static bool TryOnOff(string value, out bool enabled)
    {
        enabled = value switch { "on" => true, "off" => false, _ => false };
        return value is "on" or "off";
    }
}
