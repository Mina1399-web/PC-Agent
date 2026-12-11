using HostAgent.Core.Models.Security;

namespace HostAgent.Core.Contracts;

/// <summary>Reads the latest cached Secure Boot sample; implementations must not start a new probe.</summary>
public interface ISecureBootStatusEvidenceSource
{
    SecureBootStatusEvidence ReadDiagnosticStatus(DateTimeOffset nowUtc);
}
