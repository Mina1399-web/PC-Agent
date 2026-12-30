using System.Security.AccessControl;
using System.Security.Principal;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Fresh_diagnostic_handle_acl_reuses_trusted_owner_and_access_rules(bool directory)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var service = new SecurityIdentifier("S-1-5-80-1234-5678-90-12-34");
        var untrusted = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        FileSystemSecurity acl = directory ? new DirectorySecurity() : new FileSecurity();
        acl.SetOwner(system);
        acl.SetAccessRuleProtection(true, false);
        var inheritance = directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        foreach (var sid in new[] { system, admins, service })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
        Assert.True(WindowsPolicyDiagnosticHandleCapture.ValidateHandleSecurityDescriptor(
            acl.GetSecurityDescriptorBinaryForm(), service, directory));
        acl.AddAccessRule(new FileSystemAccessRule(untrusted, FileSystemRights.Read, inheritance,
            PropagationFlags.None, AccessControlType.Allow));
        Assert.False(WindowsPolicyDiagnosticHandleCapture.ValidateHandleSecurityDescriptor(
            acl.GetSecurityDescriptorBinaryForm(), service, directory));
    }

    [Fact]
    public void Fresh_diagnostic_handle_acl_rejects_missing_dacl()
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var descriptor = new RawSecurityDescriptor(ControlFlags.None, system, system, null, null);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        Assert.False(WindowsPolicyDiagnosticHandleCapture.ValidateHandleSecurityDescriptor(bytes, system, false));
    }
}
