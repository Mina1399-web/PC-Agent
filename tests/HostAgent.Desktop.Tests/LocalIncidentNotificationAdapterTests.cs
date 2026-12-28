using System;
using System.Linq;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class LocalIncidentNotificationAdapterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly ViewDataState Available = new("collector", Now, "available", null);
    private static readonly string IncidentA = Guid.Parse("11111111-1111-1111-1111-111111111111").ToString("N");
    private static readonly string IncidentB = Guid.Parse("22222222-2222-2222-2222-222222222222").ToString("N");
    private static readonly string IncidentC = Guid.Parse("33333333-3333-3333-3333-333333333333").ToString("N");
    private static readonly string IncidentD = Guid.Parse("44444444-4444-4444-4444-444444444444").ToString("N");
    private static readonly string IncidentE = Guid.Parse("55555555-5555-5555-5555-555555555555").ToString("N");

    [Fact]
    public void Valid_incidents_use_exact_target_revision_and_known_code_mapping()
    {
        var snapshot = Snapshot(
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20)),
            Incident(IncidentB, "Detected", "service_stopped", "Warning", Now.AddSeconds(-10)),
            Incident(IncidentC, "Active", "firewall_profile_disabled", "Critical", Now.AddSeconds(-5)));

        var result = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences(revision: 7), Now.AddSeconds(-1), Now);

        Assert.Equal(3, result.Candidates.Count);
        Assert.Empty(result.DenialReasons);
        Assert.Empty(result.DeniedIncidents);
        Assert.False(result.IsDeliveryClaim);
        Assert.True(result.CallerRevalidationRequired);
        Assert.Equal(
            new[] { IncidentC, IncidentB, IncidentA },
            result.Candidates.Select(item => item.IncidentId).ToArray());

        var disk = result.Candidates.Single(item => item.IncidentId == IncidentA);
        Assert.Equal(NotificationCategory.Storage, disk.Category);
        Assert.Equal(NotificationSeverity.High, disk.Severity);
        Assert.Equal("disk_capacity", disk.Code);
        Assert.Equal(Now.AddSeconds(-20), disk.AtUtc);

        var service = result.Candidates.Single(item => item.IncidentId == IncidentB);
        Assert.Equal(NotificationCategory.SystemHealth, service.Category);
        Assert.Equal("service_stopped", service.Code);

        var firewall = result.Candidates.Single(item => item.IncidentId == IncidentC);
        Assert.Equal(NotificationCategory.Security, firewall.Category);
        Assert.Equal("firewall_profile_disabled", firewall.Code);
    }

    [Fact]
    public void Enabled_category_and_severity_masks_are_exact()
    {
        var snapshot = Snapshot(
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20)),
            Incident(IncidentB, "Active", "disk_capacity", "Critical", Now.AddSeconds(-15)),
            Incident(IncidentC, "Active", "service_stopped", "High", Now.AddSeconds(-10)));
        var preferences = Preferences(
            new ChannelPreference(true, new NotificationFilter(
                NotificationCategoryFilter.Storage,
                NotificationSeverityFilter.High)),
            revision: 3);

        var result = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, preferences, Now, Now);

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(IncidentA, candidate.IncidentId);
        Assert.Equal(2, result.DeniedIncidents.Count);
        Assert.Contains(result.DeniedIncidents, item =>
            item.Reason == LocalIncidentNotificationAdapter.FilteredOut);
    }

    [Fact]
    public void Disconnected_degraded_stale_and_kill_switch_fail_closed()
    {
        var snapshot = Snapshot(
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20)));
        var preferences = EnabledPreferences();

        var disconnected = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, false, preferences, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotDisconnected, disconnected.DenialReasons);

        var degraded = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with { Degraded = true }, true, preferences, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotDegraded, degraded.DenialReasons);

        var degradedComponent = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with
            {
                Health = [new ViewHealth("collectors", "collector_partial", true, ["collectors_partial"])]
            },
            true, preferences, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotDegraded, degradedComponent.DenialReasons);

        var stale = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with { GeneratedAtUtc = Now - TimeSpan.FromMinutes(4) },
            true, preferences, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotStale, stale.DenialReasons);

        var future = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with { GeneratedAtUtc = Now.AddSeconds(1) },
            true, preferences, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotTimestampFuture, future.DenialReasons);

        var killSwitch = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with { KillSwitch = true }, true, preferences, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.KillSwitchActive, killSwitch.DenialReasons);

        var unknownState = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with
            {
                DataState = new(Available, Available, Available, Available,
                    new("collector", Now, "unknown", "waiting_for_sample"),
                    Available, Available)
            },
            true, preferences, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotStateUnknown, unknownState.DenialReasons);

        var unknownStateWithoutSnapshotState = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with { DataState = null }, true, preferences, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotStateUnknown,
            unknownStateWithoutSnapshotState.DenialReasons);

        var staleState = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with
            {
                DataState = new(Available, Available, Available, Available,
                    new("collector", Now - TimeSpan.FromMinutes(4), "available", null),
                    Available, Available)
            },
            true, preferences, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotStateUnknown, staleState.DenialReasons);
    }

    [Fact]
    public void Missing_health_snapshot_fails_closed_even_when_other_evidence_is_current()
    {
        var snapshot = Snapshot(
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20)))
            with { Health = null! };

        var result = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences(), Now, Now);

        Assert.Empty(result.Candidates);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotDegraded, result.DenialReasons);

        // An explicitly empty health collection means no health component reported degradation.
        var emptyHealth = LocalIncidentNotificationAdapter.Evaluate(
            Snapshot(Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20))),
            true, EnabledPreferences(), Now, Now);
        Assert.Single(emptyHealth.Candidates);
    }

    [Fact]
    public void Missing_and_malformed_preferences_fail_closed()
    {
        var snapshot = Snapshot(
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20)));

        var missing = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, null, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesMissing, missing.DenialReasons);

        var failed = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, new NotificationPreferenceLoadResult(
                false, PersistenceCodes.Unavailable, null, null, null, NotificationPreferences.DefaultOff),
            Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesUnavailable, failed.DenialReasons);

        var unexpectedCode = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, PreferencesWithTarget(
                LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId,
                1,
                Enabled()) with { Code = PersistenceCodes.Corrupt },
            Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesUnavailable, unexpectedCode.DenialReasons);

        var wrongTarget = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, PreferencesWithTarget("other/user", 1, Enabled()), Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesTargetMismatch, wrongTarget.DenialReasons);

        var invalidTarget = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, PreferencesWithTarget("", 1, Enabled()), Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesTargetInvalid, invalidTarget.DenialReasons);

        var invalidRevision = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, PreferencesWithTarget(
                LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId, 0, Enabled()),
            Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesRevisionInvalid, invalidRevision.DenialReasons);

        var missingRevision = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences() with { Revision = null }, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesRevisionInvalid, missingRevision.DenialReasons);

        var missingPreferences = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences() with { Preferences = null }, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesMissing, missingPreferences.DenialReasons);

        var stale = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences(), Now - TimeSpan.FromMinutes(4), Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferenceStale, stale.DenialReasons);

        var future = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences(), Now.AddSeconds(1), Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferenceTimestampFuture, future.DenialReasons);

        var invalidPreferences = EnabledPreferences() with
        {
            Preferences = Enabled() with
            {
                LocalInApp = new ChannelPreference(true, new NotificationFilter(
                    (NotificationCategoryFilter)(1 << 7),
                    NotificationSeverityFilter.All))
            }
        };
        var malformed = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, invalidPreferences, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesInvalid, malformed.DenialReasons);

        var relabelled = EnabledPreferences() with
        {
            Preferences = Enabled() with
            {
                LocalInApp = new ChannelPreference(true, new NotificationFilter(
                    NotificationCategoryFilter.Storage,
                    NotificationSeverityFilter.High))
            },
            EffectivePreferences = Enabled() with
            {
                LocalInApp = new ChannelPreference(true, new NotificationFilter(
                    NotificationCategoryFilter.All,
                    NotificationSeverityFilter.All))
            }
        };
        var relabel = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, relabelled, Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferencesInvalid, relabel.DenialReasons);
    }

    [Fact]
    public void Local_in_app_disabled_denies_all_candidates()
    {
        var snapshot = Snapshot(
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20)));
        var preferences = PreferencesWithTarget(
            LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId,
            1,
            NotificationPreferences.DefaultOff);

        var result = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, preferences, Now, Now);

        Assert.Empty(result.Candidates);
        Assert.Contains(LocalIncidentNotificationAdapter.LocalInAppDisabled, result.DenialReasons);
    }

    [Fact]
    public void Unknown_duplicate_invalid_and_noncurrent_incidents_are_denied()
    {
        var snapshot = Snapshot(
            null!,
            Incident("not-a-guid", "Active", "disk_capacity", "High", Now.AddSeconds(-30)),
            Incident("00000000000000000000000000000000", "Active", "disk_capacity", "High", Now.AddSeconds(-29)),
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-27)),
            Incident(IncidentA, "Resolved", "disk_capacity", "High", Now.AddSeconds(-26)),
            Incident(IncidentB, "Active", "unknown_code", "High", Now.AddSeconds(-25)),
            Incident(IncidentC, "Active", "disk_capacity", "Fatal", Now.AddSeconds(-24)),
            Incident(IncidentD, "Resolved", "disk_capacity", "High", Now.AddSeconds(-23)),
            Incident(IncidentE, "Active", "disk_capacity", "High", Now.AddSeconds(-22)) with
            {
                ResolvedAtUtc = Now.AddSeconds(-21)
            },
            Incident("66666666666666666666666666666666", "Failed", "disk_capacity", "High", Now.AddSeconds(-20)),
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20)));

        var result = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences(), Now, Now);

        Assert.Empty(result.Candidates);
        var reasons = result.DeniedIncidents.Select(item => item.Reason).ToArray();
        Assert.Contains(LocalIncidentNotificationAdapter.IncidentMissing, reasons);
        Assert.Equal(2, reasons.Count(reason => reason == LocalIncidentNotificationAdapter.IncidentIdInvalid));
        Assert.Contains(LocalIncidentNotificationAdapter.DuplicateIncidentId, reasons);
        Assert.Contains(LocalIncidentNotificationAdapter.IncidentStateNotEligible, reasons);
        Assert.Contains(LocalIncidentNotificationAdapter.IncidentCodeNotAllowed, reasons);
        Assert.Contains(LocalIncidentNotificationAdapter.IncidentSeverityInvalid, reasons);
        Assert.DoesNotContain(result.DeniedIncidents, item => item.IncidentId == "not-a-guid");
        Assert.DoesNotContain(result.DeniedIncidents, item => item.IncidentId == "00000000000000000000000000000000");
        Assert.Equal(3, reasons.Count(reason => reason == LocalIncidentNotificationAdapter.IncidentStateNotEligible));
    }

    [Fact]
    public void Reopened_failed_and_noncurrent_lifecycle_states_are_never_candidates()
    {
        var snapshot = Snapshot(
            Incident(IncidentA, "Reopened", "disk_capacity", "High", Now.AddSeconds(-20)),
            Incident(IncidentB, "Acknowledged", "disk_capacity", "High", Now.AddSeconds(-19)),
            Incident(IncidentC, "Resolved", "disk_capacity", "High", Now.AddSeconds(-18)),
            Incident(IncidentD, "Failed", "disk_capacity", "High", Now.AddSeconds(-17)),
            Incident(IncidentE, "Active", "disk_capacity", "High", Now.AddSeconds(-16)) with
            {
                RecoveryDurationSeconds = 12
            });

        var result = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences(), Now, Now);

        Assert.Empty(result.Candidates);
        Assert.Equal(5, result.DeniedIncidents.Count(item =>
            item.Reason == LocalIncidentNotificationAdapter.IncidentStateNotEligible));
    }

    [Fact]
    public void Incident_timestamps_must_be_positive_current_and_not_future()
    {
        var snapshot = Snapshot(
            Incident(IncidentA, "Active", "disk_capacity", "High", DateTimeOffset.UnixEpoch),
            Incident(IncidentB, "Active", "disk_capacity", "High", Now.AddSeconds(1)),
            Incident(IncidentC, "Active", "disk_capacity", "High", Now - TimeSpan.FromMinutes(4)));

        var result = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences(), Now, Now);

        Assert.Empty(result.Candidates);
        var reasons = result.DeniedIncidents.Select(item => item.Reason).ToArray();
        Assert.Contains(LocalIncidentNotificationAdapter.IncidentTimestampInvalid, reasons);
        Assert.Contains(LocalIncidentNotificationAdapter.IncidentTimestampFuture, reasons);
        Assert.Contains(LocalIncidentNotificationAdapter.IncidentStale, reasons);
    }

    [Fact]
    public void Candidate_output_is_minimized_bounded_and_deterministic()
    {
        var incidents = Enumerable.Range(0, 10)
            .Select(index => Incident(
                Guid.Parse($"00000000-0000-0000-0000-{index + 1:000000000000}").ToString("N"),
                "Active",
                "service_crash",
                "High",
                Now.AddSeconds(-index)) with
            {
                AffectedService = "SecretServiceName",
                AffectedDisk = "C:",
                CreatedAtUtc = Now.AddMinutes(-10),
                UpdatedAtUtc = Now,
                OccurrenceStartedAtUtc = Now.AddMinutes(-9),
                RecoveryDurationSeconds = null
            })
            .ToArray();
        var snapshot = Snapshot(incidents);

        var result = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences(), Now, Now);

        Assert.Equal(LocalIncidentNotificationAdapter.MaximumCandidates, result.Candidates.Count);
        Assert.Contains(LocalIncidentNotificationAdapter.CandidateLimitExceeded, result.DenialReasons);
        Assert.Equal(2, result.DeniedIncidents.Count(item =>
            item.Reason == LocalIncidentNotificationAdapter.CandidateLimitExceeded));
        Assert.Equal(Now, result.Candidates[0].AtUtc);
        var readOnlyCandidates = Assert.IsAssignableFrom<System.Collections.Generic.IList<LocalIncidentNotificationCandidate>>(
            result.Candidates);
        Assert.Throws<NotSupportedException>(() => readOnlyCandidates.Add(result.Candidates[0]));
        var readOnlyDenials = Assert.IsAssignableFrom<System.Collections.Generic.IList<LocalIncidentNotificationDenial>>(
            result.DeniedIncidents);
        Assert.Throws<NotSupportedException>(() =>
            readOnlyDenials.Add(new LocalIncidentNotificationDenial(IncidentA, "test")));
        var readOnlyReasons = Assert.IsAssignableFrom<System.Collections.Generic.IList<string>>(
            result.DenialReasons);
        Assert.Throws<NotSupportedException>(() => readOnlyReasons.Add("test"));
        Assert.All(result.Candidates, candidate =>
        {
            Assert.Equal(32, candidate.IncidentId.Length);
            Assert.Equal(NotificationCategory.SystemHealth, candidate.Category);
            Assert.Equal(NotificationSeverity.High, candidate.Severity);
            Assert.Equal("service_crash", candidate.Code);
            Assert.InRange(candidate.AtUtc, Now.AddSeconds(-9), Now);
        });
        Assert.Equal(5, typeof(LocalIncidentNotificationCandidate).GetProperties().Length);
        Assert.DoesNotContain(typeof(LocalIncidentNotificationCandidate).GetProperties(),
            property => property.Name.Contains("Message", StringComparison.Ordinal) ||
                property.Name.Contains("Evidence", StringComparison.Ordinal) ||
                property.Name.Contains("Path", StringComparison.Ordinal) ||
                property.Name.Contains("Machine", StringComparison.Ordinal) ||
                property.Name.Contains("User", StringComparison.Ordinal) ||
                property.Name.Contains("Device", StringComparison.Ordinal));
        var serialized = System.Text.Json.JsonSerializer.Serialize(result.Candidates);
        Assert.DoesNotContain("SecretServiceName", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("AffectedDisk", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("Message", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("Evidence", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("Machine", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("User", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("Device", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public void Oversized_incident_input_fails_closed()
    {
        var incidents = Enumerable.Range(0, LocalIncidentNotificationAdapter.MaximumSnapshotIncidents + 1)
            .Select(index => Incident(
                Guid.Parse($"00000000-0000-0000-0000-{index + 1:000000000000}").ToString("N"),
                "Active",
                "disk_capacity",
                "High",
                Now.AddSeconds(-index)))
            .ToArray();

        var result = LocalIncidentNotificationAdapter.Evaluate(
            Snapshot(incidents), true, EnabledPreferences(), Now, Now);

        Assert.Empty(result.Candidates);
        Assert.Contains(LocalIncidentNotificationAdapter.IncidentInputLimitExceeded, result.DenialReasons);
    }

    [Fact]
    public void Snapshot_and_current_time_inputs_fail_closed_when_missing_or_invalid()
    {
        var snapshot = Snapshot(
            Incident(IncidentA, "Active", "disk_capacity", "High", Now.AddSeconds(-20)));

        var missingSnapshot = LocalIncidentNotificationAdapter.Evaluate(
            null!, true, EnabledPreferences(), Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotMissing, missingSnapshot.DenialReasons);

        var invalidSnapshotTimestamp = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with { GeneratedAtUtc = DateTimeOffset.UnixEpoch }, true, EnabledPreferences(), Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotTimestampInvalid,
            invalidSnapshotTimestamp.DenialReasons);

        var invalidNow = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences(), Now, DateTimeOffset.UnixEpoch);
        Assert.Contains(LocalIncidentNotificationAdapter.CurrentTimeInvalid, invalidNow.DenialReasons);

        var unknownMode = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with { Mode = "Unknown" }, true, EnabledPreferences(), Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotModeUnknown, unknownMode.DenialReasons);

        var missingIncidents = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with { Incidents = null! }, true, EnabledPreferences(), Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.IncidentsUnavailable, missingIncidents.DenialReasons);

        var missingDataState = LocalIncidentNotificationAdapter.Evaluate(
            snapshot with { DataState = null }, true, EnabledPreferences(), Now, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.SnapshotStateUnknown, missingDataState.DenialReasons);

        var invalidPreferenceTime = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences(), DateTimeOffset.UnixEpoch, Now);
        Assert.Contains(LocalIncidentNotificationAdapter.PreferenceTimestampInvalid, invalidPreferenceTime.DenialReasons);
    }

    [Fact]
    public void Unexpected_shutdown_and_service_crash_map_to_system_health()
    {
        var snapshot = Snapshot(
            Incident(IncidentA, "Detected", "unexpected_shutdown_event", "Warning", Now.AddSeconds(-10)),
            Incident(IncidentB, "Active", "service_crash", "High", Now.AddSeconds(-5)));

        var result = LocalIncidentNotificationAdapter.Evaluate(
            snapshot, true, EnabledPreferences(), Now, Now);

        Assert.Equal(2, result.Candidates.Count);
        Assert.Empty(result.DenialReasons);
        Assert.Empty(result.DeniedIncidents);
        Assert.All(result.Candidates, candidate =>
            Assert.Equal(NotificationCategory.SystemHealth, candidate.Category));
    }

    private static DashboardSnapshot Snapshot(params ViewIncident[] incidents) =>
        new(Now, "Shadow", true, false,
            new ViewMetric(Now, 10), new ViewMetric(Now, 20), null,
            [], [], [], 0, incidents, [], [], [])
        {
            DataState = new(Available, Available, Available, Available, Available, Available, Available)
        };

    private static ViewIncident Incident(
        string id, string state, string code, string severity, DateTimeOffset atUtc) =>
        new(id, state, code, 90, severity, atUtc, 1);

    private static NotificationPreferences Enabled() =>
        NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true);

    private static NotificationPreferenceLoadResult EnabledPreferences(long revision = 1) =>
        PreferencesWithTarget(
            LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId,
            revision,
            Enabled());

    private static NotificationPreferenceLoadResult Preferences(
        ChannelPreference localInApp, long revision) =>
        PreferencesWithTarget(
            LocalNotificationPreferenceStoreInitializer.CurrentUserTarget.TargetId,
            revision,
            NotificationPreferences.DefaultOff with { LocalInApp = localInApp });

    private static NotificationPreferenceLoadResult PreferencesWithTarget(
        string targetId, long revision, NotificationPreferences preferences) =>
        new(
            true,
            PersistenceCodes.Success,
            new NotificationPreferenceTarget(targetId),
            revision,
            preferences,
            preferences);
}
