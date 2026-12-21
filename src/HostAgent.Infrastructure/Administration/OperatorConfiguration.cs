using System.Security.Principal;

namespace HostAgent.Infrastructure.Administration;

/// <summary>
/// Fail-closed gate for policy projection writes. The journal coordinator is not yet
/// shared with Helper authorization and does not serialize across processes, so none
/// of the CLI policy mutation commands may write service.json or helper.json yet.
/// </summary>
public static class OperatorConfiguration
{
    private static readonly HashSet<string> PolicyMutationCommands = new(StringComparer.Ordinal)
    {
        "configure", "network-probes", "kill-switch", "allow-service", "allow-process", "remove-service", "remove-process"
    };

    public static bool IsPolicyMutationCommand(string[] args) => args.Length > 0 && PolicyMutationCommands.Contains(args[0]);

    public static void Apply(string programData, SecurityIdentifier monitor, SecurityIdentifier system,
        string approverSid, string[] args)
    {
        if (IsPolicyMutationCommand(args))
            throw new InvalidOperationException("policy_configuration_changes_unavailable");
        throw new InvalidDataException("configuration_invalid");
    }
}
