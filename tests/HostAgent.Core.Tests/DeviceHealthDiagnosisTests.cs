using HostAgent.Core.Dashboard;
using HostAgent.Core.Diagnostics;
using HostAgent.Core.Models.Diagnosis;
using HostAgent.Core.Models.Inventory;
using Xunit;

namespace HostAgent.Core.Tests;

public sealed class DeviceHealthDiagnosisTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-11T12:00:00Z");

    [Fact]
    public async Task Partial_report_keeps_each_windows_device_finding_separate_without_guessing_a_cause()
    {
        var report = new DeviceHealthReport("unhealthy",
            new(DeviceHealthReport.Source, Now, "partial", "enumeration_limit"), 10, 8,
            [
                new(Guid.Parse("4d36e96f-e325-11ce-bfc1-08002be10318"), 10, "unhealthy", "unhealthy",
                    DeviceName: "Wi-Fi Adapter\nPrimary", DeviceReference: "pnp-0123456789abcdef0123456789abcdef", IdentityStatus: "identified"),
                new(null, 28, "unhealthy", "unhealthy", IdentityStatus: "unknown")
            ]);

        var diagnosis = Assert.Single(await new DiagnosticEngine().EvaluateAsync(Evidence(Now, report)));

        Assert.Equal("device_health_problem:host", diagnosis.CorrelationKey);
        Assert.Equal("device_health_problem", diagnosis.ProbableRootCause.Code);
        Assert.Null(diagnosis.ProbableRootCause.Subject);
        Assert.Equal(DiagnosisSeverity.Warning, diagnosis.Severity);
        Assert.Equal(70, diagnosis.Confidence);
        Assert.Equal("review_device_health", diagnosis.RecommendedRemediation.RecommendationCode);
        Assert.Contains("does not establish the cause or its effect", diagnosis.ProbableRootCause.Summary,
            StringComparison.Ordinal);

        Assert.Equal(3, diagnosis.Evidence.Count);
        var reportEvidence = Assert.Single(diagnosis.Evidence, item => item.Source == "device_health.pnp");
        Assert.Contains("partial", reportEvidence.Observation, StringComparison.Ordinal);
        Assert.Contains("checked 8 of 10", reportEvidence.Observation, StringComparison.Ordinal);
        Assert.Contains("enumeration_limit", reportEvidence.Observation, StringComparison.Ordinal);
        var findings = diagnosis.Evidence.Where(item => item.Source == "device_health.pnp.finding").ToArray();
        Assert.Equal(2, findings.Length);
        Assert.Contains(findings, item => item.NumericValue == 10
            && item.Observation.Contains("pnp-0123456789abcdef0123456789abcdef", StringComparison.Ordinal));
        Assert.Contains(findings, item => item.NumericValue == 28
            && item.Observation.Contains("Device reference is unavailable", StringComparison.Ordinal));
        var namedFinding = Assert.Single(findings, item => item.NumericValue == 10);
        Assert.Equal("Wi-Fi Adapter Primary", namedFinding.DeviceHealth?.DeviceName);
        Assert.Equal("partial", namedFinding.DeviceHealth?.CoverageStatus);
        Assert.Equal(8, namedFinding.DeviceHealth?.Checked);
        Assert.Equal(10, namedFinding.DeviceHealth?.Enumerated);
        Assert.Equal("pnp-0123456789abcdef0123456789abcdef", namedFinding.DeviceHealth?.DeviceReference);
        Assert.Contains("stable during this service run; rotates after service restart", namedFinding.Observation, StringComparison.Ordinal);
        Assert.Equal("unhealthy", namedFinding.DeviceHealth?.FindingState);
        Assert.Equal("identified", namedFinding.DeviceHealth?.IdentityStatus);
        Assert.DoesNotContain('\n', namedFinding.DeviceHealth?.DeviceName ?? string.Empty);
        Assert.All(diagnosis.Evidence, item => Assert.DoesNotContain("RAW-INSTANCE-SENTINEL", item.Observation,
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task Device_incident_uses_a_stable_host_key_not_the_rotating_report_reference()
    {
        DeviceHealthReport Report(DateTimeOffset at, string reference) => new("unhealthy",
            new(DeviceHealthReport.Source, at, "available", null), 1, 1,
            [new(null, 10, "unhealthy", "unhealthy", DeviceReference: reference, IdentityStatus: "identified")]);

        var first = Assert.Single(await new DiagnosticEngine().EvaluateAsync(Evidence(Now,
            Report(Now, "pnp-0123456789abcdef0123456789abcdef"))));
        var secondAt = Now.AddMinutes(5);
        var second = Assert.Single(await new DiagnosticEngine().EvaluateAsync(Evidence(secondAt,
            Report(secondAt, "pnp-fedcba9876543210fedcba9876543210"))));

        Assert.Equal(first.CorrelationKey, second.CorrelationKey);
        Assert.Equal("device_health_problem:host", second.CorrelationKey);
    }

    [Fact]
    public async Task Stale_future_unknown_denied_and_disabled_only_reports_do_not_create_device_diagnoses()
    {
        var finding = new DeviceHealthFinding(null, 10, "unhealthy", "unhealthy");
        var reports = new[]
        {
            new DeviceHealthReport("unhealthy", new(DeviceHealthReport.Source, Now.AddMinutes(-16), "available", null), 1, 1, [finding]),
            new DeviceHealthReport("unhealthy", new(DeviceHealthReport.Source, Now.AddSeconds(1), "available", null), 1, 1, [finding]),
            new DeviceHealthReport("unhealthy", new(DeviceHealthReport.Source, Now, "unknown", "missing_sample"), 1, 1, [finding]),
            new DeviceHealthReport("unhealthy", new(DeviceHealthReport.Source, Now, "unavailable", "access_denied"), 0, 0, [finding]),
            new DeviceHealthReport("unknown", new(DeviceHealthReport.Source, Now, "partial", "incomplete_sample"), 1, 0, [finding]),
            new DeviceHealthReport("healthy", new(DeviceHealthReport.Source, Now, "available", null), 1, 1,
                [new(null, 22, "disabled", "disabled")]),
            new DeviceHealthReport("unhealthy", new(DeviceHealthReport.Source, null, "available", null), 1, 1, [finding])
        };

        foreach (var report in reports)
            Assert.Empty(await new DiagnosticEngine().EvaluateAsync(Evidence(Now, report)));
    }

    private static HostEvidence Evidence(DateTimeOffset sampledAt, DeviceHealthReport? report) =>
        new(sampledAt, null, null, null, null, null, null, [], [], report);
}
