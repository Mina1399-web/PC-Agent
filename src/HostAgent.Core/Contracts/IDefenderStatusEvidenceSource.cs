using HostAgent.Core.Models.Security;

namespace HostAgent.Core.Contracts;

/// <summary>Reads the latest cached Defender sample; implementations must not start a new probe.</summary>
public interface IDefenderStatusEvidenceSource
{
    DefenderStatusEvidence ReadDiagnosticStatus(DateTimeOffset nowUtc);
}
