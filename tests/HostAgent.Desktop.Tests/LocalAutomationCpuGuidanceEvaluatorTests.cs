using HostAgent.AutomationCenter;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class LocalAutomationCpuGuidanceEvaluatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Eligible_requires_only_the_contiguous_trailing_run()
    {
        var samples = Samples(10, 90, 90, 90);

        var result = Evaluate(Snapshot(samples));

        Assert.Equal(LocalCpuGuidanceStatus.EligibleGuidance, result.Status);
        Assert.Equal("observed_trailing_minima", result.Reason);
        Assert.Equal(3, result.SampleCount);
        Assert.Equal(TimeSpan.FromSeconds(120), result.ObservedSpan);
    }

    [Fact]
    public void Threshold_failure_is_not_triggered_but_unproven_duration_is_insufficient()
    {
        var below = Evaluate(Snapshot(Samples(79, 79, 79)));
        var shortRun = Evaluate(Snapshot(Samples(10, 90, 90)));

        Assert.Equal(LocalCpuGuidanceStatus.NotTriggered, below.Status);
        Assert.Equal("threshold_not_met", below.Reason);
        Assert.Equal(LocalCpuGuidanceStatus.Insufficient, shortRun.Status);
        Assert.Equal("sustained_duration_not_proven", shortRun.Reason);
    }

    [Fact]
    public void Configuration_is_exact_valid_and_enabled()
    {
        var snapshot = Snapshot(Samples(90, 90, 91));
        var disabled = Evaluate(snapshot, [Config() with { Enabled = false }]);
        var missing = Evaluate(snapshot, [RuleConfiguration.Default(RuleId.ReversibleSyntheticCacheReset)]);
        var invalid = Evaluate(snapshot, [Config() with { PrimaryThreshold = 49 }]);
        var duplicate = Evaluate(snapshot, [Config(), Config()]);

        Assert.Equal(LocalCpuGuidanceStatus.Disabled, disabled.Status);
        Assert.Equal("rule_disabled", disabled.Reason);
        Assert.Equal("rule_configuration_missing", missing.Reason);
        Assert.Equal("rule_configuration_invalid", invalid.Reason);
        Assert.Equal("rule_configuration_ambiguous", duplicate.Reason);
    }

    [Fact]
    public void Runtime_gates_are_blocked()
    {
        var snapshot = Snapshot(Samples(90, 90, 91));

        Assert.Equal("kill_switch_active", Evaluate(snapshot with { KillSwitch = true }).Reason);
        Assert.Equal("source_not_connected", Evaluate(snapshot, connectionState: "stale").Reason);
        Assert.Equal("snapshot_degraded", Evaluate(snapshot with { Degraded = true }).Reason);
        Assert.Equal("unknown_mode", Evaluate(snapshot with { Mode = "Unknown" }).Reason);
        Assert.All(
            [Evaluate(snapshot with { KillSwitch = true }), Evaluate(snapshot, connectionState: "stale"),
             Evaluate(snapshot with { Degraded = true }), Evaluate(snapshot with { Mode = "Unknown" })],
            result => Assert.Equal(LocalCpuGuidanceStatus.Blocked, result.Status));
    }

    [Fact]
    public void Missing_or_untrustworthy_evidence_is_insufficient()
    {
        var valid = Snapshot(Samples(90, 90, 91));

        var stale = Evaluate(valid with { GeneratedAtUtc = Now.AddMinutes(-4) });
        var mismatch = Evaluate(valid with { Cpu = new ViewMetric(Now, 90) });
        var future = Evaluate(valid with { Cpu = new ViewMetric(Now.AddSeconds(1), 91) });
        var duplicate = Evaluate(valid with
        {
            RecentCpu = [new(Now.AddSeconds(-30), 90), new(Now.AddSeconds(-30), 90), new(Now, 91)]
        });
        var gap = Evaluate(valid with
        {
            RecentCpu = [new(Now.AddSeconds(-200), 90), new(Now.AddSeconds(-30), 90), new(Now, 91)]
        });
        var tooMany = Evaluate(valid with
        {
            RecentCpu = Enumerable.Range(0, 513)
                .Select(index => new ViewMetric(Now.AddSeconds(index - 512), 90))
                .ToArray()
        });

        Assert.Equal("snapshot_not_fresh", stale.Reason);
        Assert.Equal("current_cpu_mismatch", mismatch.Reason);
        Assert.Equal("current_cpu_not_current", future.Reason);
        Assert.Equal("samples_not_chronological", duplicate.Reason);
        Assert.Equal("sample_gap_or_bucket_mismatch", gap.Reason);
        Assert.Equal("sample_limit_exceeded", tooMany.Reason);
        Assert.All([stale, mismatch, future, duplicate, gap, tooMany],
            result => Assert.Equal(LocalCpuGuidanceStatus.Insufficient, result.Status));
    }

    [Fact]
    public void Actual_minute_minimum_can_be_lower_than_latest_current_cpu()
    {
        var snapshot = Snapshot(Samples(85, 86, 87)) with { Cpu = new ViewMetric(Now, 99) };
        var result = Evaluate(snapshot);
        Assert.Equal(LocalCpuGuidanceStatus.EligibleGuidance, result.Status);
        Assert.Equal(TimeSpan.FromMinutes(2), result.ObservedSpan);
        Assert.Equal(LocalCpuGuidanceStatus.Insufficient,
            Evaluate(snapshot with { Cpu = new ViewMetric(Now, 86) }).Status);
    }

    [Fact]
    public void Stale_minimum_cannot_extend_the_proven_sustained_duration()
    {
        var snapshot = Snapshot(Samples(90, 90, 90));
        var configuration = Config() with
        {
            MaxEvidenceAge = TimeSpan.FromMinutes(1),
            SecondaryThreshold = 120
        };

        var result = Evaluate(snapshot, [configuration]);

        Assert.Equal(LocalCpuGuidanceStatus.Insufficient, result.Status);
        Assert.Equal("sustained_duration_not_proven", result.Reason);
        Assert.Equal(2, result.SampleCount);
        Assert.Equal(TimeSpan.FromMinutes(1), result.ObservedSpan);
    }

    [Fact]
    public void Rejects_partial_malformed_or_conflicting_actual_evidence()
    {
        var snapshot = Snapshot(Samples(90, 90, 90));
        Assert.Equal("snapshot_degraded", Evaluate(snapshot with { Health = null! }).Reason);
        Assert.Equal("cpu_state_not_current", Evaluate(snapshot with
        {
            DataState = snapshot.DataState! with { Cpu = snapshot.DataState!.Cpu with { Status = "partial" } }
        }).Reason);
        Assert.Equal("cpu_state_not_current", Evaluate(snapshot with
        {
            DataState = snapshot.DataState! with { Cpu = snapshot.DataState!.Cpu with { AtUtc = Now.AddSeconds(-1) } }
        }).Reason);
        Assert.Equal("invalid_sample", Evaluate(snapshot with { RecentCpu = [null!, new(Now, 90)] }).Reason);
        Assert.Equal("invalid_sample", Evaluate(snapshot with { RecentCpu = [new(Now.AddMinutes(-1), double.NaN), new(Now, 90)] }).Reason);
        Assert.Equal("sample_gap_or_bucket_mismatch", Evaluate(snapshot with
        {
            RecentCpu = [new(Now.AddMinutes(-1), 90), new(Now.AddSeconds(-30), 90), new(Now, 90)]
        }).Reason);
        Assert.Equal(LocalCpuGuidanceStatus.Insufficient,
            Evaluate(snapshot, [Config() with { SecondaryThreshold = 3600 }]).Status);
    }

    private static LocalCpuGuidanceResult Evaluate(
        DashboardSnapshot snapshot,
        IReadOnlyList<RuleConfiguration>? configurations = null,
        string? connectionState = "connected")
        => LocalAutomationCpuGuidanceEvaluator.Evaluate(
            snapshot, configurations ?? [Config()], connectionState, Now);

    private static RuleConfiguration Config() =>
        RuleConfiguration.Default(RuleId.SustainedCpuLoadGuidance) with
        {
            Enabled = true,
            PrimaryThreshold = 80,
            SecondaryThreshold = 120
        };

    private static DashboardSnapshot Snapshot(IReadOnlyList<ViewMetric> recent)
    {
        var cpu = recent[^1];
        var state = new ViewDataState("GetSystemTimes", cpu.AtUtc, "available", null);
        return new DashboardSnapshot(Now, "Confirmation", false, false, cpu, null, null,
            [], [], [], 1, [], [], recent, [])
        {
            DataState = new ViewOverviewData(state, state, state, state, state, state, state)
        };
    }

    private static ViewMetric[] Samples(params double[] values) =>
        values.Select((value, index) =>
            new ViewMetric(Now - TimeSpan.FromMinutes(values.Length - 1 - index), value)).ToArray();
}
