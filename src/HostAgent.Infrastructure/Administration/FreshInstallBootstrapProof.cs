using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Administration;

public static class FreshInstallBootstrapProof
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private sealed record Proof(int Version, string Purpose, string ProductCode, string OperationId, string Mode,
        string ServiceBinarySha256, string HelperBinarySha256, DateTimeOffset IssuedAtUtc, DateTimeOffset ExpiresAtUtc);

    internal static void StageForTest(string programData, SecurityIdentifier systemSid, InstallerBinaryIdentity identity,
        Guid operationId, OperatingMode mode, string serviceBinaryPath, string helperBinaryPath,
        DateTimeOffset? nowUtc = null) =>
        StageCore(programData, systemSid, identity, operationId, mode, serviceBinaryPath, helperBinaryPath, nowUtc);

    private static void StageCore(string programData, SecurityIdentifier systemSid, InstallerBinaryIdentity identity,
        Guid operationId, OperatingMode mode, string serviceBinaryPath, string helperBinaryPath, DateTimeOffset? nowUtc)
    {
        ValidateTuple(identity, operationId, mode, serviceBinaryPath, helperBinaryPath);
        var directory = EnsureDirectory(programData, systemSid);
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var proof = new Proof(1, "FreshInstall", identity.ProductCode.ToString("D").ToUpperInvariant(),
            operationId.ToString("D").ToUpperInvariant(), mode.ToString(), identity.ServiceBinarySha256,
            identity.HelperBinarySha256, now, now.Add(Lifetime));
        var path = PendingPath(directory, operationId);
        if (File.Exists(ConsumedPath(directory, operationId)))
            throw new InvalidDataException("fresh_bootstrap_proof_replayed");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, proof);
            stream.Flush(flushToDisk: true);
        }
        var fileSecurity = new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        fileSecurity.SetOwner(systemSid);
        new FileInfo(path).SetAccessControl(fileSecurity);
        if (!Read(path, systemSid).Equals(proof)) throw new IOException("fresh_bootstrap_proof_readback_failed");
    }

    internal static void Consume(string programData, SecurityIdentifier systemSid, InstallerBinaryIdentity identity,
        Guid operationId, OperatingMode mode, string serviceBinaryPath, string helperBinaryPath,
        DateTimeOffset? nowUtc = null)
    {
        ValidateTuple(identity, operationId, mode, serviceBinaryPath, helperBinaryPath);
        var directory = ValidateDirectory(programData, systemSid);
        var pending = PendingPath(directory, operationId);
        var consumed = ConsumedPath(directory, operationId);
        if (File.Exists(consumed)) throw new InvalidDataException("fresh_bootstrap_proof_replayed");
        var proof = Read(pending, systemSid);
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var expected = new Proof(1, "FreshInstall", identity.ProductCode.ToString("D").ToUpperInvariant(),
            operationId.ToString("D").ToUpperInvariant(), mode.ToString(), identity.ServiceBinarySha256,
            identity.HelperBinarySha256, proof.IssuedAtUtc, proof.ExpiresAtUtc);
        if (proof.Version != 1 || proof.Purpose != "FreshInstall" || proof.ProductCode != expected.ProductCode ||
            proof.OperationId != expected.OperationId || proof.Mode != expected.Mode ||
            !StringComparer.OrdinalIgnoreCase.Equals(proof.ServiceBinarySha256, expected.ServiceBinarySha256) ||
            !StringComparer.OrdinalIgnoreCase.Equals(proof.HelperBinarySha256, expected.HelperBinarySha256) ||
            proof.IssuedAtUtc > now || proof.IssuedAtUtc < now.Subtract(Lifetime) ||
            proof.ExpiresAtUtc <= now || proof.ExpiresAtUtc > now.Add(Lifetime) ||
            proof.ExpiresAtUtc <= proof.IssuedAtUtc || proof.ExpiresAtUtc - proof.IssuedAtUtc > Lifetime)
            throw new InvalidDataException("fresh_bootstrap_proof_mismatch_or_expired");
        File.Move(pending, consumed, overwrite: false);
    }

    public static void Invalidate(string programData, SecurityIdentifier systemSid, Guid operationId)
    {
        if (systemSid != new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null))
            throw new UnauthorizedAccessException("fresh_bootstrap_proof_system_sid_required");
        InvalidateCore(programData, systemSid, operationId);
    }

    internal static void InvalidateForTest(string programData, SecurityIdentifier systemSid, Guid operationId) =>
        InvalidateCore(programData, systemSid, operationId);

    private static void InvalidateCore(string programData, SecurityIdentifier systemSid, Guid operationId)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("fresh_bootstrap_operation_invalid", nameof(operationId));
        var directory = Path.Combine(Path.GetFullPath(programData), "HostAgent.Bootstrap");
        if (!Directory.Exists(directory)) return;
        _ = ValidateDirectory(programData, systemSid);
        foreach (var path in new[] { PendingPath(directory, operationId), ConsumedPath(directory, operationId) })
        {
            if (!File.Exists(path)) continue;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("fresh_bootstrap_proof_reparse_point");
            File.Delete(path);
        }
    }

    private static void ValidateTuple(InstallerBinaryIdentity identity, Guid operationId, OperatingMode mode,
        string serviceBinaryPath, string helperBinaryPath)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.ProductCode == Guid.Empty || operationId == Guid.Empty || !Enum.IsDefined(mode) ||
            !StringComparer.OrdinalIgnoreCase.Equals(InstalledPolicyIdentityFile.HashBinary(serviceBinaryPath), identity.ServiceBinarySha256) ||
            !StringComparer.OrdinalIgnoreCase.Equals(InstalledPolicyIdentityFile.HashBinary(helperBinaryPath), identity.HelperBinarySha256))
            throw new InvalidDataException("fresh_bootstrap_proof_identity_invalid");
    }

    private static string EnsureDirectory(string programData, SecurityIdentifier systemSid)
    {
        ArgumentNullException.ThrowIfNull(systemSid);
        var root = Path.GetFullPath(programData);
        ValidateAncestors(root);
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("fresh_bootstrap_proof_root_invalid");
        var directory = Path.Combine(root, "HostAgent.Bootstrap");
        if (!Directory.Exists(directory))
        {
            var security = new DirectorySecurity();
            security.SetOwner(systemSid);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            FileSystemAclExtensions.CreateDirectory(security, directory);
        }
        return ValidateDirectory(programData, systemSid);
    }

    private static string ValidateDirectory(string programData, SecurityIdentifier systemSid)
    {
        var directory = Path.Combine(Path.GetFullPath(programData), "HostAgent.Bootstrap");
        ValidateAncestors(Path.GetFullPath(programData));
        var info = new DirectoryInfo(directory);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("fresh_bootstrap_proof_directory_invalid");
        ValidateDirectorySecurity(info.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), systemSid);
        return directory;
    }

    internal static void ValidateDirectorySecurity(DirectorySecurity security, SecurityIdentifier systemSid)
    {
        if (!security.AreAccessRulesProtected || security.GetOwner(typeof(SecurityIdentifier)) != systemSid)
            throw new UnauthorizedAccessException("fresh_bootstrap_proof_acl_invalid");
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (rules.Length != 1 || rules[0].IdentityReference != systemSid || rules[0].AccessControlType != AccessControlType.Allow ||
            (rules[0].FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl || rules[0].IsInherited)
            throw new UnauthorizedAccessException("fresh_bootstrap_proof_acl_invalid");
    }

    private static Proof Read(string path, SecurityIdentifier systemSid)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new FileNotFoundException("fresh_bootstrap_proof_missing_or_invalid", path);
        ValidateProofFileSecurity(new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), systemSid);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        if (stream.Length is < 1 or > 4096) throw new InvalidDataException("fresh_bootstrap_proof_size_invalid");
        return JsonSerializer.Deserialize<Proof>(stream) ?? throw new InvalidDataException("fresh_bootstrap_proof_invalid");
    }

    internal static void ValidateProofFileSecurity(FileSecurity security, SecurityIdentifier systemSid)
    {
        if (security.AreAccessRulesProtected || security.GetOwner(typeof(SecurityIdentifier)) != systemSid)
            throw new UnauthorizedAccessException("fresh_bootstrap_proof_file_acl_invalid");
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (rules.Length != 1 || rules[0].IdentityReference != systemSid || rules[0].AccessControlType != AccessControlType.Allow ||
            (rules[0].FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl || !rules[0].IsInherited)
            throw new UnauthorizedAccessException("fresh_bootstrap_proof_file_acl_invalid");
    }

    private static string PendingPath(string directory, Guid id) => Path.Combine(directory, id.ToString("N") + ".pending.json");
    private static string ConsumedPath(string directory, Guid id) => Path.Combine(directory, id.ToString("N") + ".consumed.json");

    private static void ValidateAncestors(string path)
    {
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("fresh_bootstrap_proof_reparse_point");
    }
}
