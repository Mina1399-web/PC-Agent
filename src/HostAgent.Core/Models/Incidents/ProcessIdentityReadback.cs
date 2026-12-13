namespace HostAgent.Core.Models.Incidents;

using HostAgent.Core.Models.Remediation;

public enum ProcessIdentityReadbackState
{
    Unknown = 0,
    Present = 1,
    OriginalIdentityNotObserved = 2
}

/// <summary>
/// A short-lived, exact-process observation after a typed action. It does not
/// attribute why a process ended and cannot resolve the incident by itself.
/// </summary>
public sealed record ProcessIdentityReadback(
    Guid RequestId,
    HelperOperation Operation,
    string IncidentId,
    int ProcessId,
    long StartTimeUtcTicks,
    DateTimeOffset ActionCompletedAtUtc,
    DateTimeOffset SampledAtUtc,
    ProcessIdentityReadbackState State,
    string Reason,
    string Source)
{
    public const string WindowsProcessHandleSource = "windows.process-handle.GetProcessTimes";
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(3);

    public bool IsValidFor(Guid requestId, HelperOperation operation, string incidentId, int processId,
        long startTimeUtcTicks, DateTimeOffset nowUtc)
    {
        if (requestId == Guid.Empty || RequestId != requestId
            || operation != HelperOperation.TerminateProcess || Operation != operation
            || !Guid.TryParseExact(incidentId, "N", out var parsedIncident) || parsedIncident == Guid.Empty
            || !string.Equals(IncidentId, incidentId, StringComparison.Ordinal)
            || processId <= 4 || ProcessId != processId
            || startTimeUtcTicks <= 0 || startTimeUtcTicks > DateTimeOffset.MaxValue.UtcTicks
            || StartTimeUtcTicks != startTimeUtcTicks
            || !HasConsistentStateAndReason()
            || !string.Equals(Source, WindowsProcessHandleSource, StringComparison.Ordinal)
            || ActionCompletedAtUtc > nowUtc
            || SampledAtUtc <= ActionCompletedAtUtc
            || SampledAtUtc > nowUtc)
            return false;

        var age = nowUtc - SampledAtUtc;
        return age >= TimeSpan.Zero && age <= MaximumAge;
    }

    private bool HasConsistentStateAndReason() => State switch
    {
        ProcessIdentityReadbackState.Present => Reason == "same_identity_running",
        ProcessIdentityReadbackState.OriginalIdentityNotObserved =>
            Reason is "process_not_found" or "process_id_reused" or "same_identity_exited",
        ProcessIdentityReadbackState.Unknown =>
            Reason is "readback_unavailable" or "invalid_incident" or "invalid_target"
                or "sample_not_after_action" or "access_denied" or "identity_unavailable"
                or "invalid_operation_correlation",
        _ => false
    };
}
