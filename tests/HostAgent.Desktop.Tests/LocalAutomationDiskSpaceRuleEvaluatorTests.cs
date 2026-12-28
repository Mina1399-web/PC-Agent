using System;
using System.Collections.Generic;
using HostAgent.AutomationCenter;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class LocalAutomationDiskSpaceRuleEvaluatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private const long Gigabyte = 1024L * 1024 * 1024;

    [Fact]
    public void Above_threshold_is_measured_but_not_flagged()
    {
        var result = Evaluate(Snapshot(Disk(50 * Gigabyte, 100 * Gigabyte)));

        Assert.Equal(LocalDiskSpaceRuleStatus.NotTriggered, result.Status);
        Assert.Equal("above_threshold", result.Reason);
        Assert.Equal("C:", result.Volume);
        Assert.Equal(50 * Gigabyte, result.FreeBytes);
        Assert.Equal(100 * Gigabyte, result.CapacityBytes);
        Assert.Equal(50d, result.UsedPercent);
        Assert.False(result.RouteReviewAllowed);
    }

    [Fact]
    public void Below_threshold_on_threshold_boundary_uses_observed_free_percent()
    {
        // Exactly 10 % free equals the default 10 % threshold and must not trigger.
        var atThreshold = Evaluate(Snapshot(Disk(10 * Gigabyte, 100 * Gigabyte)));
        // 4 % free is below the rule threshold and also classifies low for the recommendation route.
        var below = Evaluate(Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)));

        Assert.Equal(LocalDiskSpaceRuleStatus.NotTriggered, atThreshold.Status);
        Assert.Equal("above_threshold", atThreshold.Reason);
        Assert.Equal(LocalDiskSpaceRuleStatus.LowSpaceEvidence, below.Status);
        Assert.Equal(96d, below.UsedPercent);
        Assert.True(below.RouteReviewAllowed);
        Assert.Equal("low_free_space_review_available", below.Reason);
    }

    [Fact]
    public void Disabled_rule_reads_nothing_and_never_flags()
    {
        var result = Evaluate(Snapshot(Disk(1 * Gigabyte, 100 * Gigabyte)), [Config() with { Enabled = false }]);

        Assert.Equal(LocalDiskSpaceRuleStatus.Disabled, result.Status);
        Assert.Equal("rule_disabled", result.Reason);
        Assert.False(result.RouteReviewAllowed);
        Assert.Null(result.FreeBytes);
    }

    [Fact]
    public void Duplicate_selected_volume_is_insufficient()
    {
        var snapshot = Snapshot(Disk(1 * Gigabyte, 100 * Gigabyte), Disk(2 * Gigabyte, 100 * Gigabyte));
        var result = Evaluate(snapshot);

        Assert.Equal(LocalDiskSpaceRuleStatus.Insufficient, result.Status);
        Assert.Equal("target_ambiguous", result.Reason);
    }

    [Fact]
    public void Partial_volume_state_and_malformed_volumes_are_insufficient()
    {
        var low = Disk(1 * Gigabyte, 100 * Gigabyte);
        var partial = Evaluate(Snapshot(low) with
        {
            DataState = State(low.AtUtc) with { Disks = new ViewDataState("volumes", low.AtUtc, "partial", "incomplete_sample") }
        });
        Assert.Equal("volume_evidence_partial", partial.Reason);

        var unnormalized = Evaluate(Snapshot(low with { Drive = "C:\\" }));
        Assert.Equal("volume_evidence_partial", unnormalized.Reason);

        var invalidCapacity = Evaluate(Snapshot(low with { CapacityBytes = 0 }));
        Assert.Equal("volume_measurement_invalid", invalidCapacity.Reason);

        var freeOverCapacity = Evaluate(Snapshot(low with { FreeBytes = 200 * Gigabyte }));
        Assert.Equal("volume_measurement_invalid", freeOverCapacity.Reason);

        Assert.All([partial, unnormalized, invalidCapacity, freeOverCapacity],
            result => Assert.Equal(LocalDiskSpaceRuleStatus.Insufficient, result.Status));
    }

    [Fact]
    public void Stale_snapshot_or_volume_is_insufficient()
    {
        var staleSnapshot = Evaluate(Snapshot(Disk(1 * Gigabyte, 100 * Gigabyte)) with { GeneratedAtUtc = Now.AddMinutes(-4) });
        Assert.Equal(LocalDiskSpaceRuleStatus.Insufficient, staleSnapshot.Status);
        Assert.Equal("snapshot_not_fresh", staleSnapshot.Reason);

        var oldAt = Now.AddMinutes(-4);
        var old = Disk(1 * Gigabyte, 100 * Gigabyte) with { AtUtc = oldAt };
        var staleVolume = Evaluate((Snapshot(old) with
        {
            GeneratedAtUtc = Now,
            DataState = State(oldAt)
        }));
        Assert.Equal(LocalDiskSpaceRuleStatus.Insufficient, staleVolume.Status);
        Assert.Equal("volume_not_current", staleVolume.Reason);
    }

    [Fact]
    public void Disconnected_degraded_unknown_mode_and_kill_switch_are_blocked()
    {
        var snapshot = Snapshot(Disk(1 * Gigabyte, 100 * Gigabyte));

        var disconnected = Evaluate(snapshot, connectionState: "stale");
        var degraded = Evaluate(snapshot with { Degraded = true });
        var unknownMode = Evaluate(snapshot with { Mode = "Unknown" });
        var killSwitch = Evaluate(snapshot with { KillSwitch = true });

        Assert.Equal("source_not_connected", disconnected.Reason);
        Assert.Equal("snapshot_degraded", degraded.Reason);
        Assert.Equal("unknown_mode", unknownMode.Reason);
        Assert.Equal("kill_switch_active", killSwitch.Reason);
        Assert.All([disconnected, degraded, unknownMode, killSwitch],
            result => Assert.Equal(LocalDiskSpaceRuleStatus.Blocked, result.Status));
    }

    [Fact]
    public void Configuration_must_be_exact_valid_and_enabled()
    {
        var snapshot = Snapshot(Disk(1 * Gigabyte, 100 * Gigabyte));

        Assert.Equal("rule_configuration_missing",
            Evaluate(snapshot, [RuleConfiguration.Default(RuleId.SustainedCpuLoadGuidance) with { Enabled = true }]).Reason);
        Assert.Equal("rule_configuration_ambiguous", Evaluate(snapshot, [Config(), Config()]).Reason);
        Assert.Equal("rule_configuration_invalid", Evaluate(snapshot, [Config() with { PrimaryThreshold = 0 }]).Reason);
        Assert.Equal("rule_configuration_invalid", Evaluate(snapshot, [Config() with { PrimaryThreshold = 26 }]).Reason);
        Assert.Equal("missing_snapshot_or_configuration", Evaluate(null!).Reason);
    }

    [Fact]
    public void Low_space_without_supported_default_route_is_insufficient_not_a_claim()
    {
        var result = Evaluate(Snapshot(Disk(1 * Gigabyte, 100 * Gigabyte)),
            supportedDefaultVolume: false);

        // Evidence may still be reported, but no route and no repair claim is made.
        Assert.Equal(LocalDiskSpaceRuleStatus.LowSpaceEvidence, result.Status);
        Assert.Equal("review_route_unsupported", result.Reason);
        Assert.False(result.RouteReviewAllowed);
    }

    [Fact]
    public void Low_space_without_a_current_recommendation_cannot_offer_a_review()
    {
        // 4 % free is low for both the rule and the recommendation route. Null CPU history removes the
        // actual recommendation inputs; the observation still stands but no review may be offered.
        var snapshot = Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte)) with { RecentCpu = null! };
        var result = Evaluate(snapshot);

        Assert.Equal(LocalDiskSpaceRuleStatus.LowSpaceEvidence, result.Status);
        Assert.Equal("low_free_space_review_unavailable", result.Reason);
        Assert.False(result.RouteReviewAllowed);
    }

    [Fact]
    public void Developer_gate_hides_only_the_route_never_the_observation()
    {
        // 4 % free is low for both the rule and the recommendation route; only Developer mode differs.
        var snapshot = Snapshot(Disk(4 * Gigabyte, 100 * Gigabyte));

        var noDeveloper = Evaluate(snapshot, developerModeGate: false);
        Assert.Equal(LocalDiskSpaceRuleStatus.LowSpaceEvidence, noDeveloper.Status);
        Assert.Equal("low_free_space_review_requires_developer", noDeveloper.Reason);
        Assert.False(noDeveloper.RouteReviewAllowed);

        var developer = Evaluate(snapshot, developerModeGate: true);
        Assert.Equal("low_free_space_review_available", developer.Reason);
        Assert.True(developer.RouteReviewAllowed);
    }

    [Fact]
    public void Selected_volume_must_be_normalized_and_present()
    {
        var snapshot = Snapshot(Disk(1 * Gigabyte, 100 * Gigabyte));

        Assert.Equal("target_invalid", Evaluate(snapshot, selectedVolume: "C:\\").Reason);
        Assert.Equal("target_invalid", Evaluate(snapshot, selectedVolume: null).Reason);
        Assert.Equal("target_not_found", Evaluate(snapshot, selectedVolume: "D:").Reason);
    }

    private static LocalDiskSpaceRuleResult Evaluate(
        DashboardSnapshot snapshot,
        IReadOnlyList<RuleConfiguration>? configurations = null,
        string? connectionState = "connected",
        string? selectedVolume = "C:",
        bool supportedDefaultVolume = true,
        bool developerModeGate = true)
        => LocalAutomationDiskSpaceRuleEvaluator.Evaluate(
            snapshot, configurations ?? [Config()], connectionState, Now, selectedVolume,
            supportedDefaultVolume, developerModeGate);

    private static RuleConfiguration Config() =>
        RuleConfiguration.Default(RuleId.LowFreeSpaceMaintenancePreview) with
        {
            Enabled = true,
            PrimaryThreshold = 10
        };

    private static ViewDisk Disk(long free, long capacity) => new("C:", free, capacity, Now);

    private static ViewDataState DisksState(DateTimeOffset at) => new("volumes", at, "available", null);

    private static ViewOverviewData State(DateTimeOffset at)
    {
        var state = DisksState(at);
        return new ViewOverviewData(state, state, state, state, state, state, state);
    }

    private static DashboardSnapshot Snapshot(params ViewDisk[] disks)
    {
        var at = disks[0].AtUtc;
        return new DashboardSnapshot(Now, "Confirmation", false, false, null, null, null,
            disks, [], [], 1, [], [], [], [])
        {
            DataState = State(at)
        };
    }
}
