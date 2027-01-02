using System;
using System.Collections.Generic;
using DashboardModels = HostAgent.Core.Dashboard;
using ReportModels = HostAgent.IncidentReportCenter;

namespace HostAgent.IncidentReportCenter.Dashboard;

public static class IncidentDetailReportSourceAdapter
{
    private const int MinSupportedYear = 2020;

    public static ReportModels.IncidentReportSource? TryAdapt(
        string? requestedIncidentId,
        DashboardModels.ViewIncidentDetail? detail,
        DateTimeOffset nowUtc)
    {
        if (!IsCanonicalNGuid(requestedIncidentId) || detail is null || detail.Truncated ||
            detail.Evidence is null || detail.Evidence.Count > 16 || detail.Incident is null)
            return null;
        var now = nowUtc.ToUniversalTime();
        foreach (var evidence in detail.Evidence)
            if (evidence is null || evidence.AtUtc.Year < MinSupportedYear || evidence.AtUtc > now || (evidence.Value is double value && !double.IsFinite(value))) return null;
        var incident = detail.Incident;
        if (!string.Equals(requestedIncidentId, incident.Id, StringComparison.Ordinal) ||
            !IsKnownLifecycleState(incident.State) ||
            !TryMapSeverity(incident.Severity, out var severity) ||
            incident.Confidence is < 0 or > 100 || incident.Recurrences < 0 ||
            !TryMapKindAndScope(incident.Code, detail.ConfidenceScope, out var kind))
            return null;
        var observedAtUtc = incident.AtUtc.ToUniversalTime();
        if (observedAtUtc > now || !TryGetOpenedAtUtc(incident, now, observedAtUtc, out var openedAtUtc))
            return null;
        var evidenceItems = MapEvidence(kind, detail.Evidence, openedAtUtc, now);
        return new ReportModels.IncidentReportSource(
            Kind: kind, Severity: severity, Confidence: kind == ReportModels.IncidentKind.UnclassifiedObservation
                ? ReportModels.ReportConfidence.Unknown : ReportModels.ReportConfidence.Low,
            RecommendedAction: ReportModels.RecommendedAction.None,
            Impact: ReportModels.ReportImpact.Unknown,
            OpenedAtUtc: openedAtUtc, ObservedAtUtc: observedAtUtc,
            Evidence: evidenceItems);
    }

    public static ReportModels.IncidentReportSource Adapt(
        string? requestedIncidentId,
        DashboardModels.ViewIncidentDetail? detail,
        DateTimeOffset nowUtc)
        => TryAdapt(requestedIncidentId, detail, nowUtc)
           ?? throw new ArgumentException("The incident detail cannot be adapted safely.");

    private static bool IsCanonicalNGuid(string? value)
        => !string.IsNullOrEmpty(value) && Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty
           && string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);

    private static bool IsKnownLifecycleState(string? value)
        => value is "Detected" or "Active" or "Acknowledged" or "RemediationProposed"
            or "RemediationPendingApproval" or "Remediating" or "Resolved" or "Failed" or "Escalated";

    private static bool TryMapSeverity(string? value, out ReportModels.IncidentSeverity severity)
    {
        severity = value switch
        {
            "Information" => ReportModels.IncidentSeverity.Information,
            "Warning" => ReportModels.IncidentSeverity.Warning,
            "High" => ReportModels.IncidentSeverity.High,
            "Critical" => ReportModels.IncidentSeverity.Critical,
            _ => default
        };
        return value is "Information" or "Warning" or "High" or "Critical";
    }

    private static bool TryMapKindAndScope(string? code, string? scope, out ReportModels.IncidentKind kind)
    {
        kind = code switch
        {
            "disk_capacity" when scope is "probable_cause_estimate" => ReportModels.IncidentKind.DiskPressure,
            "service_stopped" or "service_crash" when scope is "probable_cause_estimate"
                => ReportModels.IncidentKind.ServiceUnavailable,
            "unexpected_shutdown_event" when scope is "direct_observation"
                => ReportModels.IncidentKind.UnexpectedShutdown,
            // Known dispatcher-projected observations without a supported, typed report model.
            // Preserve only generic evidence; never infer a cause, unit, action or identity.
            "cpu_host_saturation" or "cpu_process_saturation" or "memory_pressure" or "device_health_problem"
                or "whea_event_recorded" or "gateway_failure" or "dns_failure" or "internet_connectivity_failure"
                or "gateway_unreachable" or "dns_resolution_failure" or "internet_unreachable" or "network_unavailable"
                when scope is "probable_cause_estimate" => ReportModels.IncidentKind.UnclassifiedObservation,
            "disk_failure_predicted" or "defender_protection_limited" or "secure_boot_not_enabled" or "firewall_profile_disabled"
                when scope is "direct_observation" => ReportModels.IncidentKind.UnclassifiedObservation,
            "windows_bugcheck" or "bugcheck_irql_not_less_or_equal" when scope is "stop_code_classification_only"
                => ReportModels.IncidentKind.UnclassifiedObservation,
            "other_diagnosis" when scope is "probable_cause_estimate" or "direct_observation" or "stop_code_classification_only"
                => ReportModels.IncidentKind.UnclassifiedObservation,
            _ => default
        };
        return kind is ReportModels.IncidentKind.DiskPressure
            or ReportModels.IncidentKind.ServiceUnavailable
            or ReportModels.IncidentKind.UnexpectedShutdown
            or ReportModels.IncidentKind.UnclassifiedObservation;
    }

    // Dashboard evidence exposes redacted source categories, not original metric semantics.
    // Never pass numeric values, raw messages, identifiers or structured private metadata through.
    // Coverage is unknown because the dashboard contract has no per-item coverage proof.
    private static IReadOnlyList<ReportModels.IncidentReportEvidence> MapEvidence(
        ReportModels.IncidentKind kind, IReadOnlyList<DashboardModels.ViewEvidence> evidence,
        DateTimeOffset openedAtUtc, DateTimeOffset nowUtc)
    {
        var mapped = new List<ReportModels.IncidentReportEvidence>();
        foreach (var item in evidence)
        {
            var timestamp = item.AtUtc.ToUniversalTime();
            // Preserve the report's current valid time range; do not rewrite evidence timestamps.
            if (timestamp < openedAtUtc || timestamp > nowUtc) continue;
            var evidenceKind = (kind, item.Source) switch
            {
                (ReportModels.IncidentKind.DiskPressure, "disk") => ReportModels.EvidenceKind.DiskFreeSpace,
                (ReportModels.IncidentKind.ServiceUnavailable, "service") => ReportModels.EvidenceKind.ServiceState,
                (ReportModels.IncidentKind.ServiceUnavailable or ReportModels.IncidentKind.DiskPressure or
                    ReportModels.IncidentKind.UnexpectedShutdown, "eventlog") => ReportModels.EvidenceKind.RecordedEvent,
                (ReportModels.IncidentKind.UnclassifiedObservation, "eventlog") => ReportModels.EvidenceKind.RecordedEvent,
                (ReportModels.IncidentKind.UnclassifiedObservation, "diagnostic" or "cpu" or "memory" or "disk" or "service" or
                    "defender.protection" or "secure_boot_status" or "firewall.profile.domain" or
                    "firewall.profile.private" or "firewall.profile.public" or "device_health_summary" or
                    "device_health_finding") => ReportModels.EvidenceKind.RecordedObservation,
                _ => (ReportModels.EvidenceKind?)null
            };
            if (evidenceKind is { } safeKind)
                mapped.Add(new(safeKind, ReportModels.EvidenceCoverage.Unknown, timestamp));
        }
        return mapped;
    }

    private static bool TryGetOpenedAtUtc(
        DashboardModels.ViewIncident incident, DateTimeOffset nowUtc, DateTimeOffset observedAtUtc,
        out DateTimeOffset openedAtUtc)
    {
        openedAtUtc = default;
        var occurrence = incident.OccurrenceStartedAtUtc;
        var created = incident.CreatedAtUtc;
        if (occurrence is null && created is null)
            return false;
        if (occurrence is { } o && !IsSupportedStartTimestamp(o, nowUtc, observedAtUtc))
            return false;
        if (created is { } c && !IsSupportedStartTimestamp(c, nowUtc, observedAtUtc))
            return false;
        if (occurrence is { } occurrenceAt && created is { } createdAt && occurrenceAt < createdAt)
            return false;
        openedAtUtc = (occurrence ?? created)!.Value.ToUniversalTime();
        if (incident.UpdatedAtUtc is { } updated && (updated < observedAtUtc || updated > nowUtc))
            return false;
        if (incident.ResolvedAtUtc is { } resolved && (resolved < openedAtUtc || resolved > nowUtc))
            return false;
        return true;
    }

    private static bool IsSupportedStartTimestamp(DateTimeOffset candidate, DateTimeOffset nowUtc, DateTimeOffset observedAtUtc)
    {
        var utc = candidate.ToUniversalTime();
        return utc.Year >= MinSupportedYear && utc <= nowUtc && utc <= observedAtUtc;
    }
}
