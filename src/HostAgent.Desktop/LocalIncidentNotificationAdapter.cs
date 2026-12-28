using System;
using System.Collections.Generic;
using System.Linq;
using HostAgent.Core.Dashboard;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using HostAgent.NotificationCenter.Simulation;

namespace HostAgent.Desktop;

internal sealed record LocalIncidentNotificationCandidate(
    string IncidentId,
    NotificationCategory Category,
    NotificationSeverity Severity,
    string Code,
    DateTimeOffset AtUtc);

internal sealed record LocalIncidentNotificationDenial(
    string? IncidentId,
    string Reason);

internal sealed record LocalIncidentNotificationResult
{
    public IReadOnlyList<LocalIncidentNotificationCandidate> Candidates { get; }
    public IReadOnlyList<LocalIncidentNotificationDenial> DeniedIncidents { get; }
    public IReadOnlyList<string> DenialReasons { get; }
    public bool IsDeliveryClaim => false;
    public bool CallerRevalidationRequired => true;

    internal LocalIncidentNotificationResult(
        IReadOnlyList<LocalIncidentNotificationCandidate> candidates,
        IReadOnlyList<LocalIncidentNotificationDenial> deniedIncidents,
        IReadOnlyList<string> denialReasons)
    {
        Candidates = Array.AsReadOnly(candidates.ToArray());
        DeniedIncidents = Array.AsReadOnly(deniedIncidents.ToArray());
        DenialReasons = Array.AsReadOnly(denialReasons.Distinct(StringComparer.Ordinal).ToArray());
    }
}

internal static class LocalIncidentNotificationAdapter
{
    internal const int MaximumSnapshotIncidents = 20;
    internal const int MaximumCandidates = 8;

    internal static readonly TimeSpan MaximumSnapshotAge = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan MaximumPreferenceAge = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan MaximumIncidentAge = TimeSpan.FromMinutes(3);

    internal const string CurrentTimeInvalid = "current_time_invalid";
    internal const string SnapshotMissing = "snapshot_missing";
    internal const string SnapshotDisconnected = "snapshot_disconnected";
    internal const string SnapshotDegraded = "snapshot_degraded";
    internal const string SnapshotModeUnknown = "snapshot_mode_unknown";
    internal const string SnapshotTimestampInvalid = "snapshot_timestamp_invalid";
    internal const string SnapshotTimestampFuture = "snapshot_timestamp_future";
    internal const string SnapshotStale = "snapshot_stale";
    internal const string SnapshotStateUnknown = "snapshot_state_unknown";
    internal const string IncidentsUnavailable = "incidents_unavailable";
    internal const string IncidentInputLimitExceeded = "incident_input_limit_exceeded";
    internal const string KillSwitchActive = "kill_switch_active";
    internal const string PreferencesMissing = "preferences_missing";
    internal const string PreferencesUnavailable = "preferences_unavailable";
    internal const string PreferencesTargetInvalid = "preferences_target_invalid";
    internal const string PreferencesTargetMismatch = "preferences_target_mismatch";
    internal const string PreferencesRevisionInvalid = "preferences_revision_invalid";
    internal const string PreferenceTimestampInvalid = "preference_timestamp_invalid";
    internal const string PreferenceTimestampFuture = "preference_timestamp_future";
    internal const string PreferenceStale = "preference_stale";
    internal const string PreferencesInvalid = "preferences_invalid";
    internal const string LocalInAppDisabled = "local_in_app_disabled";
    internal const string IncidentMissing = "incident_missing";
    internal const string IncidentIdInvalid = "incident_id_invalid";
    internal const string DuplicateIncidentId = "duplicate_incident_id";
    internal const string IncidentStateNotEligible = "incident_state_not_eligible";
    internal const string IncidentCodeNotAllowed = "incident_code_not_allowed";
    internal const string IncidentSeverityInvalid = "incident_severity_invalid";
    internal const string IncidentTimestampInvalid = "incident_timestamp_invalid";
    internal const string IncidentTimestampFuture = "incident_timestamp_future";
    internal const string IncidentStale = "incident_stale";
    internal const string FilteredOut = "filtered_out";
    internal const string CandidateLimitExceeded = "candidate_limit_exceeded";

    internal static LocalIncidentNotificationResult Evaluate(
        DashboardSnapshot? snapshot,
        bool connected,
        NotificationPreferenceLoadResult? preferences,
        DateTimeOffset preferenceAcquiredAtUtc,
        DateTimeOffset nowUtc)
    {
        if (!IsPositiveTimestamp(nowUtc))
        {
            return Deny(CurrentTimeInvalid);
        }

        var now = nowUtc.ToUniversalTime();
        if (snapshot is null)
        {
            return Deny(SnapshotMissing);
        }

        var reasons = new List<string>();
        if (!connected)
        {
            reasons.Add(SnapshotDisconnected);
        }

        if (snapshot.Degraded || snapshot.Health is null ||
            snapshot.Health.Any(item => item is null || item.Degraded))
        {
            reasons.Add(SnapshotDegraded);
        }

        if (snapshot.Mode is not ("Shadow" or "Confirmation"))
        {
            reasons.Add(SnapshotModeUnknown);
        }

        if (!IsPositiveTimestamp(snapshot.GeneratedAtUtc))
        {
            reasons.Add(SnapshotTimestampInvalid);
        }
        else
        {
            var generatedAt = snapshot.GeneratedAtUtc.ToUniversalTime();
            if (generatedAt > now)
            {
                reasons.Add(SnapshotTimestampFuture);
            }
            else if (now - generatedAt > MaximumSnapshotAge)
            {
                reasons.Add(SnapshotStale);
            }
        }

        if (snapshot.KillSwitch)
        {
            reasons.Add(KillSwitchActive);
        }

        if (!HasCurrentDataState(snapshot.DataState, now))
        {
            reasons.Add(SnapshotStateUnknown);
        }

        if (snapshot.Incidents is null)
        {
            reasons.Add(IncidentsUnavailable);
        }
        else if (snapshot.Incidents.Count > MaximumSnapshotIncidents)
        {
            reasons.Add(IncidentInputLimitExceeded);
        }

        AddPreferenceDenials(preferences, preferenceAcquiredAtUtc, now, reasons);

        if (reasons.Count > 0)
        {
            return new LocalIncidentNotificationResult(
                Array.Empty<LocalIncidentNotificationCandidate>(),
                Array.Empty<LocalIncidentNotificationDenial>(),
                reasons);
        }

        var incidents = snapshot.Incidents!;
        var effective = preferences!.EffectivePreferences;
        var filter = effective.LocalInApp.Filter;
        var candidates = new List<LocalIncidentNotificationCandidate>();
        var denials = new List<LocalIncidentNotificationDenial>();
        var duplicateIds = incidents.Where(item => item is not null && IsCanonicalIncidentId(item.Id))
            .GroupBy(item => item.Id, StringComparer.Ordinal).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);

        foreach (var incident in incidents)
        {
            if (incident is null)
            {
                denials.Add(new LocalIncidentNotificationDenial(null, IncidentMissing));
                continue;
            }

            if (!IsCanonicalIncidentId(incident.Id))
            {
                denials.Add(new LocalIncidentNotificationDenial(null, IncidentIdInvalid));
                continue;
            }

            var incidentId = incident.Id;
            if (duplicateIds.Contains(incidentId))
            {
                denials.Add(new LocalIncidentNotificationDenial(incidentId, DuplicateIncidentId));
                continue;
            }

            if (incident.State is not ("Detected" or "Active") ||
                incident.ResolvedAtUtc is not null ||
                incident.RecoveryDurationSeconds is not null)
            {
                denials.Add(new LocalIncidentNotificationDenial(incidentId, IncidentStateNotEligible));
                continue;
            }

            if (!TryMapCategory(incident.Code, out var category, out var canonicalCode))
            {
                denials.Add(new LocalIncidentNotificationDenial(incidentId, IncidentCodeNotAllowed));
                continue;
            }

            if (!TryMapSeverity(incident.Severity, out var severity))
            {
                denials.Add(new LocalIncidentNotificationDenial(incidentId, IncidentSeverityInvalid));
                continue;
            }

            if (!IsPositiveTimestamp(incident.AtUtc))
            {
                denials.Add(new LocalIncidentNotificationDenial(incidentId, IncidentTimestampInvalid));
                continue;
            }

            var atUtc = incident.AtUtc.ToUniversalTime();
            if (atUtc > now || atUtc > snapshot.GeneratedAtUtc.ToUniversalTime())
            {
                denials.Add(new LocalIncidentNotificationDenial(incidentId, IncidentTimestampFuture));
                continue;
            }

            if (now - atUtc > MaximumIncidentAge)
            {
                denials.Add(new LocalIncidentNotificationDenial(incidentId, IncidentStale));
                continue;
            }

            if (filter is null || !filter.Matches(category, severity))
            {
                denials.Add(new LocalIncidentNotificationDenial(incidentId, FilteredOut));
                continue;
            }

            candidates.Add(new LocalIncidentNotificationCandidate(
                incidentId,
                category,
                severity,
                canonicalCode,
                atUtc));
        }

        var ordered = candidates
            .OrderByDescending(candidate => candidate.AtUtc)
            .ThenBy(candidate => candidate.IncidentId, StringComparer.Ordinal)
            .ToArray();
        if (ordered.Length > MaximumCandidates)
        {
            reasons.Add(CandidateLimitExceeded);
            foreach (var omitted in ordered.Skip(MaximumCandidates))
            {
                denials.Add(new LocalIncidentNotificationDenial(omitted.IncidentId, CandidateLimitExceeded));
            }

            ordered = ordered.Take(MaximumCandidates).ToArray();
        }

        return new LocalIncidentNotificationResult(ordered, denials, reasons);
    }

    private static LocalIncidentNotificationResult Deny(params string[] reasons) =>
        new(
            Array.Empty<LocalIncidentNotificationCandidate>(),
            Array.Empty<LocalIncidentNotificationDenial>(),
            reasons);

    private static void AddPreferenceDenials(
        NotificationPreferenceLoadResult? load,
        DateTimeOffset acquiredAtUtc,
        DateTimeOffset now,
        List<string> reasons)
    {
        if (load is null)
        {
            reasons.Add(PreferencesMissing);
            return;
        }

        if (!load.Succeeded ||
            !string.Equals(load.Code, PersistenceCodes.Success, StringComparison.Ordinal))
        {
            reasons.Add(PreferencesUnavailable);
            return;
        }

        if (load.Target is null || !NotificationPreferenceTarget.IsValid(load.Target.TargetId))
        {
            reasons.Add(PreferencesTargetInvalid);
        }
        else if (!string.Equals(
                     load.Target.TargetId,
                     LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId,
                     StringComparison.Ordinal))
        {
            reasons.Add(PreferencesTargetMismatch);
        }

        if (load.Revision is not > 0)
        {
            reasons.Add(PreferencesRevisionInvalid);
        }

        if (!IsPositiveTimestamp(acquiredAtUtc))
        {
            reasons.Add(PreferenceTimestampInvalid);
        }
        else
        {
            var acquired = acquiredAtUtc.ToUniversalTime();
            if (acquired > now)
            {
                reasons.Add(PreferenceTimestampFuture);
            }
            else if (now - acquired > MaximumPreferenceAge)
            {
                reasons.Add(PreferenceStale);
            }
        }

        var persisted = load.Preferences;
        var effective = load.EffectivePreferences;
        if (persisted is null || effective is null)
        {
            reasons.Add(PreferencesMissing);
            return;
        }

        if (!NotificationPreferencesValidator.Validate(persisted).IsValid ||
            !NotificationPreferencesValidator.Validate(effective).IsValid)
        {
            reasons.Add(PreferencesInvalid);
            return;
        }

        if (!object.Equals(persisted, effective))
        {
            reasons.Add(PreferencesInvalid);
            return;
        }

        if (!effective.LocalInApp.Enabled)
        {
            reasons.Add(LocalInAppDisabled);
        }
    }

    private static bool HasCurrentDataState(ViewOverviewData? state, DateTimeOffset now) =>
        state is not null &&
        state.Cpu is { } cpu && cpu.HasCurrentData(now) &&
        state.Memory is { } memory && memory.HasCurrentData(now) &&
        state.Uptime is { } uptime && uptime.HasCurrentData(now) &&
        state.Disks is { } disks && disks.HasCurrentData(now) &&
        state.Processes is { } processes && processes.HasCurrentData(now) &&
        state.Services is { } services && services.HasCurrentData(now) &&
        state.Network is { } network && network.HasCurrentData(now);

    private static bool TryMapCategory(
        string? code,
        out NotificationCategory category,
        out string canonicalCode)
    {
        switch (code)
        {
            case "disk_capacity":
                category = NotificationCategory.Storage;
                canonicalCode = "disk_capacity";
                return true;
            case "service_stopped":
                category = NotificationCategory.SystemHealth;
                canonicalCode = "service_stopped";
                return true;
            case "service_crash":
                category = NotificationCategory.SystemHealth;
                canonicalCode = "service_crash";
                return true;
            case "unexpected_shutdown_event":
                category = NotificationCategory.SystemHealth;
                canonicalCode = "unexpected_shutdown_event";
                return true;
            case "firewall_profile_disabled":
                category = NotificationCategory.Security;
                canonicalCode = "firewall_profile_disabled";
                return true;
            default:
                category = default;
                canonicalCode = string.Empty;
                return false;
        }
    }

    private static bool TryMapSeverity(string? value, out NotificationSeverity severity)
    {
        switch (value)
        {
            case "Information":
                severity = NotificationSeverity.Information;
                return true;
            case "Warning":
                severity = NotificationSeverity.Warning;
                return true;
            case "High":
                severity = NotificationSeverity.High;
                return true;
            case "Critical":
                severity = NotificationSeverity.Critical;
                return true;
            default:
                severity = default;
                return false;
        }
    }

    private static bool IsCanonicalIncidentId(string? value) =>
        !string.IsNullOrEmpty(value) &&
        Guid.TryParseExact(value, "N", out var parsed) &&
        parsed != Guid.Empty &&
        string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);

    private static bool IsPositiveTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime() > DateTimeOffset.UnixEpoch;
}
