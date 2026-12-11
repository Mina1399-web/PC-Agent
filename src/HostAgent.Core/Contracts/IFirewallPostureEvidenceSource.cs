using HostAgent.Core.Models.Security;

namespace HostAgent.Core.Contracts;

/// <summary>Reads profile rows from the latest cached firewall sample; implementations must not start a new probe.</summary>
public interface IFirewallPostureEvidenceSource
{
    IReadOnlyList<FirewallPostureEvidence> ReadDiagnosticStatus(DateTimeOffset nowUtc);
}
