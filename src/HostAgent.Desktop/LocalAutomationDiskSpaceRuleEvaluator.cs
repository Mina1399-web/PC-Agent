using System;
using System.Collections.Generic;
using System.Linq;
using HostAgent.AutomationCenter;
using HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

/// <summary>
/// The read-only outcome of evaluating the REAL low-free-space rule against a cached dashboard
/// snapshot. None of these states asserts repair eligibility, a reversible capability, a Temp
/// footprint, freed space or a successful repair; they only describe observed capacity evidence.
/// </summary>
internal enum LocalDiskSpaceRuleStatus
{
    // Capacity evidence identifies a real low-free-space condition on the exact selected volume.
    LowSpaceEvidence,
    // The selected volume has current capacity evidence but is not under the configured pressure.
    NotTriggered,
    // Evidence is present but cannot safely prove the condition (freshness, coverage, duplicates).
    Insufficient,
    // The session opt-in is off; nothing is evaluated or read.
    Disabled,
    // A hard runtime gate prevents any display (kill switch, disconnect, degraded, mode).
    Blocked
}

/// <param name="Reason">Stable, non-localized reason code.</param>
/// <param name="Volume">Exact normalized volume that produced the result, when it is safe to name.</param>
/// <param name="FreeBytes">Observed free bytes from validated authoritative evidence, when present.</param>
/// <param name="CapacityBytes">Observed capacity bytes from the same validated evidence, when present.</param>
/// <param name="UsedPercent">Derived used percentage from the same values, when valid.</param>
/// <param name="RouteReviewAllowed">True only when a separate, actual-default-volume review route may be offered.</param>
internal sealed record LocalDiskSpaceRuleResult(
    LocalDiskSpaceRuleStatus Status,
    string Reason,
    string? Volume,
    long? FreeBytes,
    long? CapacityBytes,
    double? UsedPercent,
    bool RouteReviewAllowed);

/// <summary>
/// Pure, side-effect-free evaluator for the real low-free-space rule. It only reads the passed
/// cached snapshot and configuration; it never probes disks, files, IPC or the network, and it
/// never reaches the maintenance preview. A route review is never more than an invitation: the
/// owning window must revalidate every gate and require an explicit user click.
/// </summary>
internal static class LocalAutomationDiskSpaceRuleEvaluator
{
    public static LocalDiskSpaceRuleResult Evaluate(
        DashboardSnapshot? snapshot,
        IReadOnlyList<RuleConfiguration>? configurations,
        string? connectionState,
        DateTimeOffset nowUtc,
        string? selectedVolume,
        bool supportedDefaultVolume,
        bool developerModeGate)
    {
        if (snapshot is null || configurations is null || configurations.Count > 3)
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "missing_snapshot_or_configuration");

        RuleConfiguration? configuration = null;
        var matches = 0;
        foreach (var candidate in configurations)
        {
            if (candidate is null || !candidate.IsValid(out _))
                return Result(LocalDiskSpaceRuleStatus.Blocked, "rule_configuration_invalid");
            if (candidate.RuleId != RuleId.LowFreeSpaceMaintenancePreview) continue;
            configuration = candidate;
            matches++;
        }

        if (matches == 0 || configuration is null)
            return Result(LocalDiskSpaceRuleStatus.Blocked, "rule_configuration_missing");
        if (matches != 1)
            return Result(LocalDiskSpaceRuleStatus.Blocked, "rule_configuration_ambiguous");
        if (!configuration.IsValid(out _) ||
            !double.IsFinite(configuration.PrimaryThreshold) ||
            configuration.PrimaryThreshold <= 0)
            return Result(LocalDiskSpaceRuleStatus.Blocked, "rule_configuration_invalid");
        if (!configuration.Enabled)
            return Result(LocalDiskSpaceRuleStatus.Disabled, "rule_disabled");

        if (snapshot.KillSwitch)
            return Result(LocalDiskSpaceRuleStatus.Blocked, "kill_switch_active");
        if (connectionState != "connected")
            return Result(LocalDiskSpaceRuleStatus.Blocked, "source_not_connected");
        if (!LocalAutomationTelemetryScope.CanShowReadOnlyEvidence(snapshot))
            return Result(LocalDiskSpaceRuleStatus.Blocked, "snapshot_degraded");
        if (!IsKnownMode(snapshot.Mode))
            return Result(LocalDiskSpaceRuleStatus.Blocked, "unknown_mode");

        if (string.IsNullOrEmpty(selectedVolume) || !IsNormalizedVolume(selectedVolume))
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "target_invalid");

        if (snapshot.Disks is null)
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "volume_evidence_partial");

        var volume = selectedVolume;
        var disks = snapshot.Disks;
        if (disks.Count > 8)
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "volume_list_too_large", volume);

        var sameVolume = 0;
        ViewDisk? disk = null;
        foreach (var candidate in disks)
        {
            if (candidate is null || !IsNormalizedVolume(candidate.Drive))
                return Result(LocalDiskSpaceRuleStatus.Insufficient, "volume_evidence_partial", volume);
            if (!string.Equals(candidate.Drive, volume, StringComparison.OrdinalIgnoreCase)) continue;
            sameVolume++;
            disk = candidate;
        }

        if (sameVolume == 0)
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "target_not_found", volume);
        if (sameVolume != 1)
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "target_ambiguous", volume);

        var state = snapshot.DataState?.Disks;
        if (state is null || !string.Equals(state.Source, "volumes", StringComparison.Ordinal))
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "disk_state_not_current", volume);
        if (state.Status != "available")
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "volume_evidence_partial", volume);

        if (nowUtc <= DateTimeOffset.UnixEpoch || snapshot.GeneratedAtUtc <= DateTimeOffset.UnixEpoch ||
            !ViewFreshness.IsFresh(snapshot.GeneratedAtUtc, nowUtc) ||
            nowUtc - snapshot.GeneratedAtUtc > configuration.MaxEvidenceAge)
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "snapshot_not_fresh", volume);

        var observed = disk!;
        if (observed.AtUtc <= DateTimeOffset.UnixEpoch ||
            observed.AtUtc > snapshot.GeneratedAtUtc ||
            !ViewFreshness.IsFresh(observed.AtUtc, nowUtc) ||
            nowUtc - observed.AtUtc > configuration.MaxEvidenceAge)
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "volume_not_current", volume);
        if (state.AtUtc != observed.AtUtc)
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "disk_state_not_current", volume);

        if (observed.CapacityBytes <= 0 ||
            observed.FreeBytes < 0 ||
            observed.FreeBytes > observed.CapacityBytes)
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "volume_measurement_invalid", volume);

        var usedPercent = 100d * (observed.CapacityBytes - observed.FreeBytes) / observed.CapacityBytes;
        var freePercent = 100d - usedPercent;
        if (!double.IsFinite(usedPercent) || !double.IsFinite(freePercent) || usedPercent is < 0 or > 100)
            return Result(LocalDiskSpaceRuleStatus.Insufficient, "volume_measurement_invalid", volume);

        if (!double.IsFinite(configuration.SecondaryThreshold) ||
            configuration.SecondaryThreshold is < 1 or > 100)
            return Result(LocalDiskSpaceRuleStatus.Blocked, "rule_configuration_invalid", volume);

        if (freePercent >= configuration.PrimaryThreshold)
            return Measure(LocalDiskSpaceRuleStatus.NotTriggered, "above_threshold", observed, usedPercent, routeAllowed: false);

        // Low space is observed, but a review route is offered only when every existing gate agrees:
        // the volume is the supported default volume, the actual recommendation is current, and
        // Developer mode is enabled. The observation itself never asserts repair eligibility.
        // Partial dashboard data can only present evidence; the old global gate
        // is still mandatory before any separate maintenance review is offered.
        if (!LocalAutomationTelemetryScope.IsGloballyHealthy(snapshot))
            return Measure(LocalDiskSpaceRuleStatus.LowSpaceEvidence, "low_free_space_review_policy_restricted", observed, usedPercent, routeAllowed: false);
        if (!supportedDefaultVolume)
            return Measure(LocalDiskSpaceRuleStatus.LowSpaceEvidence, "review_route_unsupported", observed, usedPercent, routeAllowed: false);
        if (!HasCurrentLowSpaceRecommendation(snapshot, volume, nowUtc))
            return Measure(LocalDiskSpaceRuleStatus.LowSpaceEvidence, "low_free_space_review_unavailable", observed, usedPercent, routeAllowed: false);

        return developerModeGate
            ? Measure(LocalDiskSpaceRuleStatus.LowSpaceEvidence, "low_free_space_review_available", observed, usedPercent, routeAllowed: true)
            : Measure(LocalDiskSpaceRuleStatus.LowSpaceEvidence, "low_free_space_review_requires_developer", observed, usedPercent, routeAllowed: false);
    }

    private static bool HasCurrentLowSpaceRecommendation(DashboardSnapshot snapshot, string volume, DateTimeOffset now)
    {
        // Reuse the existing recommendation route verbatim; never re-implement its classification.
        if (snapshot.RecentCpu is null || snapshot.RecentMemory is null || snapshot.Incidents is null ||
            snapshot.Disks is null ||
            snapshot.RecentCpu.Any(item => item is null) || snapshot.RecentMemory.Any(item => item is null) ||
            snapshot.Incidents.Any(item => item is null) || snapshot.Disks.Any(item => item is null))
            return false;
        var code = "disk_space:" + volume;
        return new RecommendationEngine().Evaluate(snapshot, now).Any(card => card.Code == code);
    }

    private static bool IsKnownMode(string? mode) => mode is "Shadow" or "Confirmation";

    private static bool IsNormalizedVolume(string? drive) =>
        drive is { Length: 2 } && char.IsAsciiLetter(drive[0]) && drive[1] == ':';

    private static LocalDiskSpaceRuleResult Result(
        LocalDiskSpaceRuleStatus status,
        string reason,
        string? volume = null) => new(status, reason, volume, null, null, null, false);

    private static LocalDiskSpaceRuleResult Measure(
        LocalDiskSpaceRuleStatus status,
        string reason,
        ViewDisk disk,
        double usedPercent,
        bool routeAllowed) =>
        new(status, reason, disk.Drive, disk.FreeBytes, disk.CapacityBytes, usedPercent, routeAllowed);
}
