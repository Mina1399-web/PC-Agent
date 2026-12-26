using System.Security.Principal;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class OperatorConfigurationTests
{
    [Fact]
    public void Only_exact_configure_arguments_are_accepted_and_other_projection_writers_remain_blocked()
    {
        WithRoot((root, sid) =>
        {
            var servicePath = Path.Combine(root, "HostAgent", "service.json");
            var helperPath = Path.Combine(root, "HostAgent.Helper", "helper.json");
            var paths = new[] { servicePath, helperPath };
            var before = paths.Select(File.ReadAllBytes).ToArray();
            Assert.True(OperatorConfiguration.IsValidConfigurationCommand(["configure", "Shadow", "on", "off"]));
            Assert.False(OperatorConfiguration.IsValidConfigurationCommand(["configure", "shadow", "on", "off"]));
            Assert.False(OperatorConfiguration.IsValidConfigurationCommand(["configure", "Confirmation", "yes", "off"]));

            var commands = new[]
            {
                new[] { "kill-switch", "on" },
                new[] { "kill-switch", "off" },
                new[] { "network-probes", "on" },
                new[] { "network-probes", "off" },
                new[] { "allow-service", "print", "Spooler", "RestartService" },
                new[] { "allow-process", "demo", Path.Combine(root, "missing.exe") },
                new[] { "remove-service", "print" },
                new[] { "remove-process", "demo" }
            };

            foreach (var args in commands)
            {
                Assert.True(OperatorConfiguration.IsPolicyMutationCommand(args));
                var result = OperatorConfiguration.Apply(root, sid, sid, sid.Value, args);
                Assert.Equal(OperatorConfigurationApplyStatus.Rejected, result.Status);
            }

            Assert.False(OperatorConfiguration.IsPolicyMutationCommand(["incident", "id"]));
            for (var index = 0; index < paths.Length; index++)
                Assert.Equal(before[index], File.ReadAllBytes(paths[index]));
        });
    }

    [Fact]
    public void Same_mode_notification_change_is_journaled_and_keeps_helper_projection_byte_identical()
    {
        WithFreshRoot((root, sid, identity, serviceBinary, helperBinary) =>
        {
            var serviceDirectory = Path.Combine(root, "HostAgent");
            var journalPath = Path.Combine(serviceDirectory, "policy-generation.journal");
            var helperPath = Path.Combine(root, "HostAgent.Helper", "helper.json");
            var helperBefore = File.ReadAllBytes(helperPath);

            var applied = OperatorConfiguration.Apply(root, sid, sid, sid.Value,
                ["configure", "Shadow", "on", "off"]);

            Assert.Equal(OperatorConfigurationApplyStatus.Applied, applied.Status);
            Assert.Equal(2UL, applied.EffectiveGeneration);
            Assert.Equal(helperBefore, File.ReadAllBytes(helperPath));
            var store = new PolicyGenerationJournalV2FileStore(journalPath, sid);
            var chain = Assert.IsType<PolicyGenerationJournalV2Chain>(store.Read().Version2Chain);
            Assert.Equal(2UL, chain.EffectivePolicyGeneration);
            Assert.Equal(identity, chain.ActivePolicy!.InstalledIdentity);
            Assert.True(ServiceConfiguration.LoadSafe(Path.Combine(serviceDirectory, "service.json"), sid).EnablePushover);
            var pair = InstallerProjectionPairParser.Capture(File.ReadAllBytes(Path.Combine(serviceDirectory, "service.json")),
                File.ReadAllBytes(helperPath), identity);
            Assert.Equal(pair.Service!.RawFileSha256, chain.ActivePolicy.ServiceProjectionSha256);
            Assert.Equal(pair.Helper!.RawFileSha256, chain.ActivePolicy.HelperProjectionSha256);

            var unchanged = OperatorConfiguration.Apply(root, sid, sid, sid.Value,
                ["configure", "Shadow", "on", "off"]);

            Assert.Equal(OperatorConfigurationApplyStatus.NoChange, unchanged.Status);
            Assert.Equal(2UL, unchanged.EffectiveGeneration);
            Assert.Equal(helperBefore, File.ReadAllBytes(helperPath));
        });
    }

    private static void WithRoot(Action<string, SecurityIdentifier> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "operator-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sid = WindowsIdentity.GetCurrent().User!;
            InstallationBootstrap.Provision(root, sid, sid);
            test(root, sid);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void WithFreshRoot(Action<string, SecurityIdentifier, InstallerBinaryIdentity, string, string> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "operator-config-v2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sid = WindowsIdentity.GetCurrent().User!;
            var serviceBinary = Path.Combine(root, "HostAgent.exe");
            var helperBinary = Path.Combine(root, "HostAgent.Helper.exe");
            File.WriteAllBytes(serviceBinary, [1, 2, 3]);
            File.WriteAllBytes(helperBinary, [4, 5, 6]);
            var identity = new InstallerBinaryIdentity(Guid.NewGuid(), InstalledPolicyIdentityFile.HashBinary(serviceBinary),
                InstalledPolicyIdentityFile.HashBinary(helperBinary));
            var operationId = Guid.NewGuid();
            FreshInstallBootstrapProof.StageForTest(root, sid, identity, operationId, OperatingMode.Shadow,
                serviceBinary, helperBinary);
            InstallationBootstrap.Provision(root, sid, sid, identity, serviceBinary, helperBinary, operationId);
            test(root, sid, identity, serviceBinary, helperBinary);
        }
        finally { Directory.Delete(root, true); }
    }
}
