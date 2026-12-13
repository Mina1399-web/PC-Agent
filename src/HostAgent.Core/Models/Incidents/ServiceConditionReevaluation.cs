using HostAgent.Core.Models.Telemetry;

namespace HostAgent.Core.Models.Incidents;

public sealed record ServiceConditionVerification(
    string IncidentId,
    string ServiceName,
    DateTimeOffset ActionCompletedAtUtc,
    DateTimeOffset EvaluatedAtUtc,
    string State,
    string Reason,
    DateTimeOffset? ServiceSampledAtUtc,
    DateTimeOffset? EventLogSampledAtUtc,
    DateTimeOffset? ServiceCoverageFromUtc,
    DateTimeOffset? EventLogCoverageFromUtc,
    DateTimeOffset? EventLogCoverageThroughUtc)
{
    public const string StillObserved = "still_observed";
    public const string NotObserved = "not_observed";
    public const string Unverified = "unverified";
    public static readonly TimeSpan MaximumSourceAge = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan EventWindow = TimeSpan.FromHours(24);
}

public sealed record ServiceConditionReevaluationInput(
    Incident Incident,
    ServiceRecoveryReadback ActionReadback,
    DateTimeOffset EvaluatedAtUtc,
    IReadOnlyList<TelemetrySourceSample<ProcessServiceTelemetry>> ServiceSamples,
    bool ServiceHistoryComplete,
    IReadOnlyList<TelemetrySourceSample<EventLogTelemetry>> EventLogSamples,
    bool EventLogHistoryComplete);

public static class ServiceConditionReevaluation
{
    public static ServiceConditionVerification Evaluate(ServiceConditionReevaluationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var incident = input.Incident;
        var readback = input.ActionReadback;
        var target = incident.LatestDiagnosis.ProbableRootCause.Subject;
        if (incident.State == IncidentLifecycleState.Resolved)
            return Result("incident_already_resolved");
        if (incident.LatestDiagnosis.ProbableRootCause.Code == "service_crash")
            return Result("historical_crash_remains_open");
        if (incident.LatestDiagnosis.ProbableRootCause.Code != "service_stopped")
            return Result("unsupported_original_condition");
        if (target is not { Length: > 0 and <= 128 }
            || !string.Equals(target, readback.ServiceName, StringComparison.OrdinalIgnoreCase)
            || !readback.IsValidFor(readback.RequestId, HostAgent.Core.Models.Remediation.HelperOperation.StartService,
                incident.IncidentId, target, input.EvaluatedAtUtc))
            return Result("action_readback_mismatch");

        var serviceSamples = input.ServiceSamples.OrderBy(sample => sample.SampledAtUtc).ToArray();
        var current = serviceSamples.LastOrDefault(sample => sample.SampledAtUtc <= input.EvaluatedAtUtc);
        var currentService = current?.Value?.Services.FirstOrDefault(service =>
            string.Equals(service.ServiceName, target, StringComparison.OrdinalIgnoreCase));
        if (current is not null
            && IsCompleteServiceCatalogSample(current)
            && current.SampledAtUtc > readback.ActionCompletedAtUtc
            && input.EvaluatedAtUtc - current.SampledAtUtc <= ServiceConditionVerification.MaximumSourceAge
            && currentService?.Status == HostServiceStatus.Stopped)
            return Result("service_still_stopped", ServiceConditionVerification.StillObserved, ServiceAt: current.SampledAtUtc,
                ServiceFrom: current.Value!.ServiceCoverage!.ChangeWindowFromUtc);

        foreach (var sample in serviceSamples.Where(sample => sample.SampledAtUtc > readback.ActionCompletedAtUtc
            && sample.SampledAtUtc <= input.EvaluatedAtUtc))
        {
            if (!IsCompleteServiceCatalogSample(sample)) continue;
            if (sample.Value!.ServiceChanges.Any(change =>
                string.Equals(change.ServiceName, target, StringComparison.OrdinalIgnoreCase)
                && change.PreviousStatus == HostServiceStatus.Running
                && change.CurrentStatus == HostServiceStatus.Stopped
                && change.ObservedAtUtc > readback.ActionCompletedAtUtc
                && change.ObservedAtUtc <= sample.SampledAtUtc))
                return Result("service_failure_recurred", ServiceConditionVerification.StillObserved, ServiceAt: sample.SampledAtUtc,
                    ServiceFrom: sample.Value.ServiceCoverage!.ChangeWindowFromUtc);
        }

        if (!input.ServiceHistoryComplete)
            return Result("service_history_incomplete", ServiceAt: current?.SampledAtUtc);
        if (current is null || current.Value is null || current.SampledAtUtc <= readback.ActionCompletedAtUtc)
            return Result("service_sample_not_after_action", ServiceAt: current?.SampledAtUtc);
        if (input.EvaluatedAtUtc - current.SampledAtUtc < TimeSpan.Zero
            || input.EvaluatedAtUtc - current.SampledAtUtc > ServiceConditionVerification.MaximumSourceAge)
            return Result("service_sample_stale", ServiceAt: current.SampledAtUtc);
        if (currentService is null || currentService.Status == HostServiceStatus.Unknown)
            return Result("service_target_unavailable", ServiceAt: current.SampledAtUtc);
        if (currentService.Status != HostServiceStatus.Running)
            return Result("service_state_unverified", ServiceAt: current.SampledAtUtc);

        var postActionSamples = serviceSamples.Where(sample => sample.SampledAtUtc > readback.ActionCompletedAtUtc
            && sample.SampledAtUtc <= current.SampledAtUtc).ToArray();
        var beforeAction = serviceSamples.LastOrDefault(sample => sample.SampledAtUtc <= readback.ActionCompletedAtUtc);
        if (beforeAction is null || !IsCompleteServiceCatalogSample(beforeAction)
            || readback.ActionCompletedAtUtc - beforeAction.SampledAtUtc < TimeSpan.Zero
            || readback.ActionCompletedAtUtc - beforeAction.SampledAtUtc > ServiceStateCoverage.MaximumSampleGap)
            return Result("service_history_baseline_unavailable", ServiceAt: current.SampledAtUtc);
        var beforeActionService = beforeAction.Value!.Services.FirstOrDefault(service =>
            string.Equals(service.ServiceName, target, StringComparison.OrdinalIgnoreCase));
        if (beforeActionService is null || beforeActionService.Status == HostServiceStatus.Unknown)
            return Result("service_history_baseline_unavailable", ServiceAt: current.SampledAtUtc);

        var expectedPreviousAt = beforeAction.SampledAtUtc;
        foreach (var sample in postActionSamples)
        {
            if (!IsCompleteServiceCatalogSample(sample))
                return Result("service_history_incomplete", ServiceAt: current.SampledAtUtc);
            var coverage = sample.Value!.ServiceCoverage!;
            if (!coverage.ChangeWindowContinuous
                || coverage.ChangeWindowFromUtc != expectedPreviousAt
                || coverage.ChangeWindowThroughUtc != sample.SampledAtUtc
                || sample.SampledAtUtc - expectedPreviousAt > ServiceStateCoverage.MaximumSampleGap)
                return Result("service_history_gap", ServiceAt: current.SampledAtUtc);
            var row = sample.Value.Services.FirstOrDefault(service =>
                string.Equals(service.ServiceName, target, StringComparison.OrdinalIgnoreCase));
            if (row is null || row.Status == HostServiceStatus.Unknown)
                return Result("service_target_unavailable", ServiceAt: current.SampledAtUtc);
            expectedPreviousAt = sample.SampledAtUtc;
        }

        if (!input.EventLogHistoryComplete)
            return Result("system_event_history_incomplete", ServiceAt: current.SampledAtUtc);
        var eventSamples = input.EventLogSamples.OrderBy(sample => sample.SampledAtUtc).ToArray();
        var latestEvents = eventSamples.LastOrDefault(sample => sample.SampledAtUtc <= input.EvaluatedAtUtc);
        if (latestEvents?.Value is null || latestEvents.SampledAtUtc <= readback.ActionCompletedAtUtc)
            return Result("system_event_sample_not_after_action", ServiceAt: current.SampledAtUtc,
                EventAt: latestEvents?.SampledAtUtc);
        if (!IsUsableSystemEventSample(latestEvents)
            || input.EvaluatedAtUtc - latestEvents.SampledAtUtc < TimeSpan.Zero
            || input.EvaluatedAtUtc - latestEvents.SampledAtUtc > ServiceConditionVerification.MaximumSourceAge)
            return Result("system_event_sample_unavailable", ServiceAt: current.SampledAtUtc,
                EventAt: latestEvents.SampledAtUtc);

        var eventCoverage = latestEvents.Value.SystemServiceCoverage;
        var requiredCoverageStart = latestEvents.SampledAtUtc - ServiceConditionVerification.EventWindow;
        if (eventCoverage is null
            || eventCoverage.Source != SystemServiceEventCoverage.SystemSource
            || eventCoverage.State != SystemServiceEventCoverage.Complete
            || eventCoverage.Reason is not null
            || eventCoverage.CoveredFromUtc is not { } coveredFrom
            || coveredFrom > requiredCoverageStart
            || eventCoverage.CoveredThroughUtc is not { } coveredThrough
            || coveredThrough < latestEvents.SampledAtUtc)
            return Result("system_event_coverage_incomplete", ServiceAt: current.SampledAtUtc,
                EventAt: latestEvents.SampledAtUtc, EventFrom: eventCoverage?.CoveredFromUtc,
                EventThrough: eventCoverage?.CoveredThroughUtc);

        foreach (var sample in eventSamples.Where(sample => sample.SampledAtUtc >= requiredCoverageStart
            && sample.SampledAtUtc <= latestEvents.SampledAtUtc))
        {
            if (!IsUsableSystemEventSample(sample))
                return Result("system_event_history_incomplete", ServiceAt: current.SampledAtUtc,
                    EventAt: latestEvents.SampledAtUtc, EventFrom: coveredFrom, EventThrough: coveredThrough);
            foreach (var entry in sample.Value!.Events)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.LogName))
                    return Result("system_event_record_invalid", ServiceAt: current.SampledAtUtc,
                        EventAt: latestEvents.SampledAtUtc, EventFrom: coveredFrom, EventThrough: coveredThrough);
                if (!entry.LogName.Equals("System", StringComparison.OrdinalIgnoreCase)
                    || entry.EventId is not (7031 or 7034))
                    continue;

                if (string.IsNullOrWhiteSpace(entry.Provider))
                    return Result("system_event_record_invalid", ServiceAt: current.SampledAtUtc,
                        EventAt: latestEvents.SampledAtUtc, EventFrom: coveredFrom, EventThrough: coveredThrough);
                if (!entry.Provider.Equals("Service Control Manager", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (entry.OccurredAtUtc is not { } occurredAt)
                    return Result("system_event_time_unavailable", ServiceAt: current.SampledAtUtc,
                        EventAt: latestEvents.SampledAtUtc, EventFrom: coveredFrom, EventThrough: coveredThrough);
                if (occurredAt > latestEvents.SampledAtUtc)
                    return Result("system_event_time_in_future", ServiceAt: current.SampledAtUtc,
                        EventAt: latestEvents.SampledAtUtc, EventFrom: coveredFrom, EventThrough: coveredThrough);
                if (occurredAt < requiredCoverageStart)
                    continue;

                var name = entry.AffectedServiceName?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                    return Result("unidentified_service_crash_present", ServiceAt: current.SampledAtUtc,
                        EventAt: latestEvents.SampledAtUtc, EventFrom: coveredFrom, EventThrough: coveredThrough);
                if (string.Equals(name, target, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, currentService.DisplayName, StringComparison.OrdinalIgnoreCase))
                    return Result("historical_crash_evidence_present", ServiceAt: current.SampledAtUtc,
                        EventAt: latestEvents.SampledAtUtc, EventFrom: coveredFrom, EventThrough: coveredThrough);
            }
        }

        return Result("condition_not_observed", ServiceConditionVerification.NotObserved,
            current.SampledAtUtc, latestEvents.SampledAtUtc, beforeAction.SampledAtUtc, coveredFrom, coveredThrough);

        ServiceConditionVerification Result(string reason,
            string state = ServiceConditionVerification.Unverified,
            DateTimeOffset? ServiceAt = null,
            DateTimeOffset? EventAt = null,
            DateTimeOffset? ServiceFrom = null,
            DateTimeOffset? EventFrom = null,
            DateTimeOffset? EventThrough = null) => new(
                incident.IncidentId,
                readback.ServiceName,
                readback.ActionCompletedAtUtc,
                input.EvaluatedAtUtc,
                state,
                reason,
                ServiceAt,
                EventAt,
                ServiceFrom,
                EventFrom,
                EventThrough);
    }

    private static bool IsCompleteServiceCatalogSample(TelemetrySourceSample<ProcessServiceTelemetry> sample)
    {
        var coverage = sample.Value?.ServiceCoverage;
        var services = sample.Value?.Services;
        var changes = sample.Value?.ServiceChanges;
        if (sample.Status is not (CollectorStatus.Success or CollectorStatus.Partial)
            || coverage is not { CatalogComplete: true, Reason: null }
            || coverage.Source != ServiceStateCoverage.ServiceControllerSource
            || coverage.SampledAtUtc != sample.SampledAtUtc
            || services is null || changes is null || coverage.ServicesEnumerated != services.Count
            || services.Any(service => service is null || string.IsNullOrWhiteSpace(service.ServiceName)
                || service.ServiceName.Length > 128 || !Enum.IsDefined(service.Status)
                || service.Status == HostServiceStatus.Unknown)
            || services.Select(service => service.ServiceName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != services.Count)
            return false;

        if (coverage.ChangeWindowContinuous
            && (coverage.ChangeWindowFromUtc is not { } from
                || coverage.ChangeWindowThroughUtc != sample.SampledAtUtc
                || from > sample.SampledAtUtc
                || sample.SampledAtUtc - from > ServiceStateCoverage.MaximumSampleGap))
            return false;
        if (!coverage.ChangeWindowContinuous && changes.Count > 0) return false;
        if (changes.Any(change => change is null || string.IsNullOrWhiteSpace(change.ServiceName)
            || change.ServiceName.Length > 128 || !Enum.IsDefined(change.PreviousStatus)
            || !Enum.IsDefined(change.CurrentStatus) || change.CurrentStatus == HostServiceStatus.Unknown
            || coverage.ChangeWindowFromUtc is not { } from || change.ObservedAtUtc < from
            || change.ObservedAtUtc > sample.SampledAtUtc))
            return false;
        return true;
    }

    private static bool IsUsableSystemEventSample(TelemetrySourceSample<EventLogTelemetry> sample)
    {
        var coverage = sample.Value?.SystemServiceCoverage;
        return sample.Status is CollectorStatus.Success or CollectorStatus.Partial
            && sample.Warnings is not null
            && !sample.Warnings.Any(warning => warning is null
                || warning.StartsWith("event_log_system_", StringComparison.Ordinal))
            && sample.Value?.Events is not null
            && sample.Value.Events.All(entry => entry is not null
                && !string.IsNullOrWhiteSpace(entry.LogName)
                && entry.EventId >= 0)
            && coverage is { State: SystemServiceEventCoverage.Complete, Reason: null }
            && coverage.Source == SystemServiceEventCoverage.SystemSource
            && coverage.CoveredThroughUtc == sample.SampledAtUtc;
    }
}
