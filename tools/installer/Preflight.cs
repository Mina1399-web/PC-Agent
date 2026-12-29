using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Globalization;
using Microsoft.Win32;
using HostAgent.Infrastructure.Security;
using WixToolset.Dtf.WindowsInstaller;
public static class Preflight
{
    [CustomAction]
    public static ActionResult ValidatePolicyUpgradeState(Session session)
    {
        try
        {
            if (!String.IsNullOrEmpty(session["WIX_UPGRADE_DETECTED"]))
                InstallationTreeSecurity.ValidatePolicyUpgradeState(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
            return ActionResult.Success;
        }
        catch
        {
            session.Log("HostAgent upgrade refused because existing policy state lacks a complete v2 identity and journal. No services or product files have been changed.");
            return ActionResult.Failure;
        }
    }

    [CustomAction]
    public static ActionResult PrepareBootstrapTransaction(Session session)
    {
        try
        {
            if (!String.IsNullOrEmpty(session["DISABLEROLLBACK"]) || !String.IsNullOrEmpty(session["RollbackDisabled"]))
                throw new InvalidOperationException("bootstrap_rollback_required");
            var rawProductCode = session["ProductCode"];
            Guid productCode;
            if ((!Guid.TryParseExact(rawProductCode, "B", out productCode) &&
                 !Guid.TryParseExact(rawProductCode, "D", out productCode)) || productCode == Guid.Empty)
                throw new InvalidOperationException("bootstrap_product_code_invalid");
            var initialMode = session["HOSTAGENT_INITIAL_MODE"];
            if (initialMode != "Shadow" && initialMode != "Confirmation")
                throw new InvalidOperationException("bootstrap_initial_mode_invalid");
            var operationId = Guid.NewGuid();
            session["BOOTSTRAP_PRODUCT_CODE"] = productCode.ToString("D").ToUpperInvariant();
            session["BOOTSTRAP_OPERATION_ID"] = operationId.ToString("D").ToUpperInvariant();
            session["BOOTSTRAP_INITIAL_MODE"] = initialMode;
            return ActionResult.Success;
        }
        catch
        {
            session.Log("HostAgent policy bootstrap transaction preparation refused; MSI rollback is required.");
            return ActionResult.Failure;
        }
    }

    [CustomAction]
    public static ActionResult PrepareFreshBootstrapProof(Session session)
    {
        try
        {
            var rawProductCode = session["BOOTSTRAP_PRODUCT_CODE"];
            var rawOperationId = session["BOOTSTRAP_OPERATION_ID"];
            var mode = session["BOOTSTRAP_INITIAL_MODE"];
            Guid productCode;
            Guid operationId;
            if (!Guid.TryParseExact(rawProductCode, "D", out productCode) || productCode == Guid.Empty ||
                !String.Equals(rawProductCode, productCode.ToString("D").ToUpperInvariant(), StringComparison.Ordinal) ||
                !Guid.TryParseExact(rawOperationId, "D", out operationId) || operationId == Guid.Empty ||
                !String.Equals(rawOperationId, operationId.ToString("D").ToUpperInvariant(), StringComparison.Ordinal) ||
                (mode != "Shadow" && mode != "Confirmation"))
                throw new InvalidDataException("bootstrap_proof_tuple_invalid");
            var data = new CustomActionData();
            data.Add("ProductCode", rawProductCode);
            data.Add("OperationId", rawOperationId);
            data.Add("Mode", mode);
            session["StageFreshBootstrapProof"] = data.ToString();
            return ActionResult.Success;
        }
        catch
        {
            session.Log("HostAgent fresh-install bootstrap proof data preparation failed closed.");
            return ActionResult.Failure;
        }
    }

    [CustomAction]
    public static ActionResult StageFreshBootstrapProof(Session session)
    {
        try
        {
            using (var identity = WindowsIdentity.GetCurrent())
                if (!identity.IsSystem) throw new UnauthorizedAccessException("bootstrap_proof_system_required");
            var data = session.CustomActionData;
            var rawProductCode = data["ProductCode"];
            var rawOperationId = data["OperationId"];
            var mode = data["Mode"];
            Guid productCode;
            Guid operationId;
            if (!Guid.TryParseExact(rawProductCode, "D", out productCode) || productCode == Guid.Empty ||
                !String.Equals(rawProductCode, productCode.ToString("D").ToUpperInvariant(), StringComparison.Ordinal) ||
                !Guid.TryParseExact(rawOperationId, "D", out operationId) || operationId == Guid.Empty ||
                !String.Equals(rawOperationId, operationId.ToString("D").ToUpperInvariant(), StringComparison.Ordinal) ||
                (mode != "Shadow" && mode != "Confirmation"))
                throw new InvalidDataException("bootstrap_proof_tuple_invalid");

            var servicePath = ReadServiceBinaryPath("HostAgent");
            var helperPath = ReadServiceBinaryPath("HostAgent.Helper");
            StageProof(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), productCode,
                operationId, mode, HashBinary(servicePath), HashBinary(helperPath));
            return ActionResult.Success;
        }
        catch
        {
            session.Log("HostAgent fresh-install bootstrap proof staging failed closed.");
            return ActionResult.Failure;
        }
    }

    [CustomAction]
    public static ActionResult ValidateInstallTree(Session session)
    {
        try
        {
            using (var identity = WindowsIdentity.GetCurrent())
                if (!identity.IsSystem) throw new UnauthorizedAccessException();
            var installer = (SecurityIdentifier)new NTAccount("NT SERVICE", "TrustedInstaller").Translate(typeof(SecurityIdentifier));
            InstallationTreeSecurity.Validate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HostAgent"),
                new[] { "S-1-5-18", "S-1-5-32-544", installer.Value });
            return ActionResult.Success;
        }
        catch
        {
            session.Log("HostAgent installation tree preflight refused the target. No payload has been copied.");
            return ActionResult.Failure;
        }
    }

    private static void StageProof(string programData, Guid productCode, Guid operationId, string mode,
        string serviceHash, string helperHash)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var root = Path.GetFullPath(programData);
        ValidateProofAncestors(root);
        if (!Directory.Exists(root) || (File.GetAttributes(root) & System.IO.FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("bootstrap_proof_root_invalid");
        var directory = Path.Combine(root, "HostAgent.Bootstrap");
        if (!Directory.Exists(directory))
        {
            var security = new DirectorySecurity();
            security.SetOwner(system);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(directory, security);
        }
        ValidateProofDirectory(directory, system);
        var pending = Path.Combine(directory, operationId.ToString("N") + ".pending.json");
        var consumed = Path.Combine(directory, operationId.ToString("N") + ".consumed.json");
        if (File.Exists(consumed)) throw new InvalidDataException("bootstrap_proof_replayed");
        var issued = DateTimeOffset.UtcNow;
        var expires = issued.AddMinutes(5);
        var json = "{\"Version\":1,\"Purpose\":\"FreshInstall\",\"ProductCode\":\"" +
            productCode.ToString("D").ToUpperInvariant() + "\",\"OperationId\":\"" + operationId.ToString("D").ToUpperInvariant() +
            "\",\"Mode\":\"" + mode + "\",\"ServiceBinarySha256\":\"" + serviceHash + "\",\"HelperBinarySha256\":\"" +
            helperHash + "\",\"IssuedAtUtc\":\"" + issued.ToString("O", CultureInfo.InvariantCulture) +
            "\",\"ExpiresAtUtc\":\"" + expires.ToString("O", CultureInfo.InvariantCulture) + "\"}";
        using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var bytes = new UTF8Encoding(false).GetBytes(json);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }
        var fileSecurity = File.GetAccessControl(pending, AccessControlSections.Access | AccessControlSections.Owner);
        fileSecurity.SetOwner(system);
        File.SetAccessControl(pending, fileSecurity);
        ValidateProofFile(pending, system);
        if (!String.Equals(File.ReadAllText(pending, Encoding.UTF8), json, StringComparison.Ordinal))
            throw new IOException("bootstrap_proof_readback_failed");
    }

    private static string ReadServiceBinaryPath(string serviceName)
    {
        using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + serviceName, false))
        {
            var imagePath = key == null ? null : key.GetValue("ImagePath") as string;
            if (String.IsNullOrWhiteSpace(imagePath)) throw new InvalidDataException("bootstrap_service_image_path_missing");
            var value = Environment.ExpandEnvironmentVariables(imagePath.Trim());
            if (value.StartsWith("\"", StringComparison.Ordinal))
            {
                var closingQuote = value.IndexOf('"', 1);
                if (closingQuote <= 1) throw new InvalidDataException("bootstrap_service_image_path_invalid");
                value = value.Substring(1, closingQuote - 1);
            }
            else
            {
                var executableEnd = value.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (executableEnd < 0) throw new InvalidDataException("bootstrap_service_image_path_invalid");
                value = value.Substring(0, executableEnd + 4);
            }
            var fullPath = Path.GetFullPath(value);
            if (!File.Exists(fullPath) || (File.GetAttributes(fullPath) & System.IO.FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("bootstrap_service_binary_invalid");
            return fullPath;
        }
    }

    private static string HashBinary(string path)
    {
        using (var sha = SHA256.Create())
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    private static void ValidateProofDirectory(string directory, SecurityIdentifier system)
    {
        var info = new DirectoryInfo(directory);
        if (!info.Exists || (info.Attributes & System.IO.FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("bootstrap_proof_directory_invalid");
        var security = info.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (!security.AreAccessRulesProtected || !system.Equals(security.GetOwner(typeof(SecurityIdentifier))) || rules.Count != 1)
            throw new UnauthorizedAccessException("bootstrap_proof_directory_acl_invalid");
        var rule = rules[0] as FileSystemAccessRule;
        if (rule == null || !system.Equals(rule.IdentityReference) || rule.AccessControlType != AccessControlType.Allow ||
            rule.IsInherited || (rule.FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl)
            throw new UnauthorizedAccessException("bootstrap_proof_directory_acl_invalid");
    }

    private static void ValidateProofFile(string path, SecurityIdentifier system)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & System.IO.FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("bootstrap_proof_file_invalid");
        var security = File.GetAccessControl(path, AccessControlSections.Access | AccessControlSections.Owner);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (security.AreAccessRulesProtected || !system.Equals(security.GetOwner(typeof(SecurityIdentifier))) || rules.Count != 1)
            throw new UnauthorizedAccessException("bootstrap_proof_file_acl_invalid");
        var rule = rules[0] as FileSystemAccessRule;
        if (rule == null || !system.Equals(rule.IdentityReference) || rule.AccessControlType != AccessControlType.Allow ||
            !rule.IsInherited || (rule.FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl)
            throw new UnauthorizedAccessException("bootstrap_proof_file_acl_invalid");
    }

    private static void ValidateProofAncestors(string path)
    {
        for (var current = new DirectoryInfo(path); current != null; current = current.Parent)
            if (current.Exists && (current.Attributes & System.IO.FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("bootstrap_proof_reparse_point");
    }
}
