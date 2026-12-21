using System.Security.Principal;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class OperatorConfigurationTests
{
    [Fact]
    public void Policy_mutation_commands_fail_closed_before_any_projection_write()
    {
        WithRoot((root, sid) =>
        {
            var servicePath = Path.Combine(root, "HostAgent", "service.json");
            var helperPath = Path.Combine(root, "HostAgent.Helper", "helper.json");
            var paths = new[] { servicePath, helperPath };
            var before = paths.Select(File.ReadAllBytes).ToArray();
            var commands = new[]
            {
                new[] { "configure", "Shadow", "on", "off" },
                new[] { "configure", "Confirmation", "off", "on" },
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
                var error = Assert.Throws<InvalidOperationException>(() =>
                    OperatorConfiguration.Apply(root, sid, sid, sid.Value, args));
                Assert.Equal("policy_configuration_changes_unavailable", error.Message);
            }

            Assert.False(OperatorConfiguration.IsPolicyMutationCommand(["incident", "id"]));
            for (var index = 0; index < paths.Length; index++)
                Assert.Equal(before[index], File.ReadAllBytes(paths[index]));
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
}
