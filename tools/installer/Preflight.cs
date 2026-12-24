using System;
using System.IO;
using System.Security.Principal;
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
            session["BOOTSTRAP_OPERATION_ID"] = Guid.NewGuid().ToString("D").ToUpperInvariant();
            return ActionResult.Success;
        }
        catch
        {
            session.Log("HostAgent policy bootstrap transaction preparation refused; MSI rollback is required.");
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
}
