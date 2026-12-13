using HostAgent.Core.Models.Remediation;

namespace HostAgent.Core.Models.Incidents;

/// <summary>
/// A short-lived, target-bound observation made after the service recovery action completed.
/// This is deliberately separate from incident diagnosis evidence and cannot resolve an incident.
/// </summary>
public sealed record ServiceRecoveryReadback(
    Guid RequestId,
    HelperOperation Operation,
    string IncidentId,
    string ServiceName,
    DateTimeOffset ActionCompletedAtUtc,
    DateTimeOffset SampledAtUtc,
    bool IsRunning,
    bool IsComplete,
    string Source)
{
    public const string ServiceControllerSource = "System.ServiceProcess.ServiceController";
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(3);

    public bool IsValidFor(Guid requestId, HelperOperation operation, string incidentId, string serviceName, DateTimeOffset nowUtc)
    {
        if (requestId == Guid.Empty || RequestId != requestId
            || operation != HelperOperation.StartService || Operation != operation
            || !Guid.TryParseExact(incidentId, "N", out var parsedIncident) || parsedIncident == Guid.Empty
            || !string.Equals(IncidentId, incidentId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(serviceName)
            || !string.Equals(ServiceName, serviceName, StringComparison.OrdinalIgnoreCase)
            || !IsRunning || !IsComplete
            || !string.Equals(Source, ServiceControllerSource, StringComparison.Ordinal)
            || ActionCompletedAtUtc > nowUtc
            || SampledAtUtc <= ActionCompletedAtUtc
            || SampledAtUtc > nowUtc)
            return false;

        var age = nowUtc - SampledAtUtc;
        return age >= TimeSpan.Zero && age <= MaximumAge;
    }
}
