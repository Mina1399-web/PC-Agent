using System;
using System.Collections.Generic;
using System.Linq;
using HostAgent.AutomationCenter;
using HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

internal enum LocalCpuGuidanceStatus
{
    EligibleGuidance,
    NotTriggered,
    Insufficient,
    Disabled,
    Blocked
}

internal sealed record LocalCpuGuidanceResult(
    LocalCpuGuidanceStatus Status,
    string Reason,
    int SampleCount,
    TimeSpan ObservedSpan);

internal static class LocalAutomationCpuGuidanceEvaluator
{
    private const int MaximumSamples = 512;
    private static readonly TimeSpan MaximumGap = TimeSpan.FromSeconds(90);

    public static LocalCpuGuidanceResult Evaluate(
        DashboardSnapshot? snapshot,
        IReadOnlyList<RuleConfiguration>? configurations,
        string? connectionState,
        DateTimeOffset nowUtc)
    {
        var coverage = (Count: 0, Span: TimeSpan.Zero);
        if (snapshot is null || configurations is null || configurations.Count > 3)
            return Result(LocalCpuGuidanceStatus.Insufficient, "missing_snapshot_or_configuration", coverage);

        RuleConfiguration? configuration = null;
        var matches = 0;
        foreach (var candidate in configurations)
        {
            if (candidate is null || !candidate.IsValid(out _))
                return Result(LocalCpuGuidanceStatus.Blocked, "rule_configuration_invalid", coverage);
            if (candidate.RuleId != RuleId.SustainedCpuLoadGuidance) continue;
            configuration = candidate;
            matches++;
        }

        if (matches == 0 || configuration is null)
            return Result(LocalCpuGuidanceStatus.Blocked, "rule_configuration_missing", coverage);
        if (matches != 1)
            return Result(LocalCpuGuidanceStatus.Blocked, "rule_configuration_ambiguous", coverage);
        if (!configuration.IsValid(out _) ||
            configuration.PrimaryThreshold is < 0 or > 100 ||
            configuration.SecondaryThreshold <= 0 ||
            !double.IsFinite(configuration.SecondaryThreshold))
            return Result(LocalCpuGuidanceStatus.Blocked, "rule_configuration_invalid", coverage);
        if (!configuration.Enabled)
            return Result(LocalCpuGuidanceStatus.Disabled, "rule_disabled", coverage);

        if (snapshot.KillSwitch)
            return Result(LocalCpuGuidanceStatus.Blocked, "kill_switch_active", coverage);
        if (connectionState != "connected")
            return Result(LocalCpuGuidanceStatus.Blocked, "source_not_connected", coverage);
        if (snapshot.Degraded || snapshot.Health is null || snapshot.Health.Count > 16 || snapshot.Health.Any(item => item is null || item.Degraded))
            return Result(LocalCpuGuidanceStatus.Blocked, "snapshot_degraded", coverage);
        if (!IsKnownMode(snapshot.Mode))
            return Result(LocalCpuGuidanceStatus.Blocked, "unknown_mode", coverage);

        var reason = ValidateEvidence(snapshot, configuration.MaxEvidenceAge, nowUtc, out var points, out coverage);
        if (reason is not null)
            return Result(LocalCpuGuidanceStatus.Insufficient, reason, coverage);

        var runStart = points.Count;
        while (runStart > 0 && points[runStart - 1].Value >= configuration.PrimaryThreshold)
            runStart--;

        var runCount = points.Count - runStart;
        var runSpan = runCount > 1 ? points[^1].AtUtc - points[runStart].AtUtc : TimeSpan.Zero;
        // The dashboard sends observed one-minute minima, not a continuous waveform.
        // A short observed run cannot prove that the configured period was not met.
        if (snapshot.Cpu!.Value < configuration.PrimaryThreshold)
            return Result(LocalCpuGuidanceStatus.NotTriggered, "threshold_not_met", coverage);

        if (runSpan < TimeSpan.FromSeconds(configuration.SecondaryThreshold))
            return new(LocalCpuGuidanceStatus.Insufficient, "sustained_duration_not_proven", runCount, runSpan);

        return new(LocalCpuGuidanceStatus.EligibleGuidance, "observed_trailing_minima", runCount, runSpan);
    }

    private static string? ValidateEvidence(
        DashboardSnapshot snapshot,
        TimeSpan maximumAge,
        DateTimeOffset nowUtc,
        out IReadOnlyList<ViewMetric> points,
        out (int Count, TimeSpan Span) coverage)
    {
        points = Array.Empty<ViewMetric>();
        coverage = (0, TimeSpan.Zero);

        if (nowUtc <= DateTimeOffset.UnixEpoch || snapshot.GeneratedAtUtc <= DateTimeOffset.UnixEpoch ||
            !ViewFreshness.IsFresh(snapshot.GeneratedAtUtc, nowUtc) || nowUtc - snapshot.GeneratedAtUtc > maximumAge)
            return "snapshot_not_fresh";
        if (snapshot.Cpu is not { } current ||
            !IsPercent(current.Value) || current.AtUtc <= DateTimeOffset.UnixEpoch ||
            current.AtUtc > snapshot.GeneratedAtUtc ||
            !ViewFreshness.IsFresh(current.AtUtc, nowUtc) || nowUtc - current.AtUtc > maximumAge)
            return "current_cpu_not_current";
        if (snapshot.DataState?.Cpu is not { Status: "available", Source: "GetSystemTimes", Reason: null } state ||
            !state.HasCurrentData(nowUtc) || state.AtUtc != current.AtUtc)
            return "cpu_state_not_current";
        if (snapshot.RecentCpu is null || snapshot.RecentCpu.Count == 0)
            return "cpu_history_missing";
        if (snapshot.RecentCpu.Count > MaximumSamples)
            return "sample_limit_exceeded";

        var samples = snapshot.RecentCpu;
        for (var index = 0; index < samples.Count; index++)
        {
            var sample = samples[index];
            if (sample is null || sample.AtUtc <= DateTimeOffset.UnixEpoch)
                return "invalid_sample";
            if (sample.AtUtc > snapshot.GeneratedAtUtc)
                return "future_sample";
            if (!IsPercent(sample.Value))
                return "invalid_sample";
            if (index > 0)
            {
                var previous = samples[index - 1];
                if (sample.AtUtc <= previous.AtUtc)
                    return "samples_not_chronological";
                if (sample.AtUtc - previous.AtUtc > MaximumGap ||
                    sample.AtUtc.UtcTicks / TimeSpan.TicksPerMinute != previous.AtUtc.UtcTicks / TimeSpan.TicksPerMinute + 1)
                    return "sample_gap_or_bucket_mismatch";
            }
        }

        // DashboardDispatcher.MinuteMinimum timestamps the bucket by the latest
        // sample; its minimum can legitimately be lower than the current sample.
        if (samples[^1].AtUtc != current.AtUtc || samples[^1].Value > current.Value)
            return "current_cpu_mismatch";

        // The dashboard may retain older minute buckets beyond this rule's configured
        // evidence window. Only a contiguous fresh tail can prove sustained duration.
        var freshStart = 0;
        var oldestAllowed = nowUtc - maximumAge;
        while (freshStart < samples.Count - 1 && samples[freshStart].AtUtc < oldestAllowed)
            freshStart++;

        points = samples.Skip(freshStart).ToArray();
        coverage = (points.Count, points[^1].AtUtc - points[0].AtUtc);
        return null;
    }

    private static bool IsPercent(double value) => double.IsFinite(value) && value is >= 0 and <= 100;

    private static bool IsKnownMode(string? mode) => mode is "Shadow" or "Confirmation";

    private static LocalCpuGuidanceResult Result(
        LocalCpuGuidanceStatus status,
        string reason,
        (int Count, TimeSpan Span) coverage)
        => new(status, reason, coverage.Count, coverage.Span);
}
