using System;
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
        foreach (var evidence in detail.Evidence)
            if (evidence is null || evidence.AtUtc.Year < MinSupportedYear || evidence.AtUtc > nowUtc || (evidence.Value is double value && !double.IsFinite(value))) return null;
        var incident = detail.Incident;
        if (!string.Equals(requestedIncidentId, incident.Id, StringComparison.Ordinal) ||
            !IsKnownLifecycleState(incident.State) ||
            !TryMapSeverity(incident.Severity, out var severity) ||
            incident.Confidence is < 0 or > 100 || incident.Recurrences < 0 ||
            !TryMapKindAndScope(incident.Code, detail.ConfidenceScope, out var kind))
            return null;
        var now = nowUtc.ToUniversalTime();
        var observedAtUtc = incident.AtUtc.ToUniversalTime();
        if (observedAtUtc > now || !TryGetOpenedAtUtc(incident, now, observedAtUtc, out var openedAtUtc))
            return null;
        return new ReportModels.IncidentReportSource(
            Kind: kind, Severity: severity, Confidence: ReportModels.ReportConfidence.Low,
            RecommendedAction: ReportModels.RecommendedAction.None,
            Impact: ReportModels.ReportImpact.Unknown,
            OpenedAtUtc: openedAtUtc, ObservedAtUtc: observedAtUtc,
            Evidence: Array.Empty<ReportModels.IncidentReportEvidence>());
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
            _ => default
        };
        return kind is ReportModels.IncidentKind.DiskPressure
            or ReportModels.IncidentKind.ServiceUnavailable
            or ReportModels.IncidentKind.UnexpectedShutdown;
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
