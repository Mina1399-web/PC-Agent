using HostAgent.Core.Models.Diagnosis;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Telemetry;
using Xunit;

namespace HostAgent.Core.Tests;

public sealed class ServiceConditionReevaluationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-11T12:00:00Z");

    [Fact]
    public void Complete_fresh_target_matched_post_action_evidence_can_report_condition_not_observed()
    {
        var input = CreateInput();

        var result = ServiceConditionReevaluation.Evaluate(input);

        Assert.Equal(ServiceConditionVerification.NotObserved, result.State);
        Assert.Equal(input.Incident.IncidentId, result.IncidentId);
        Assert.Equal("Spooler", result.ServiceName);
        Assert.Equal("condition_not_observed", result.Reason);
        Assert.Equal(Now.AddSeconds(-30), result.ServiceSampledAtUtc);
        Assert.Equal(Now.AddSeconds(-10), result.EventLogSampledAtUtc);
    }

    [Fact]
    public void Fresh_complete_same_target_still_stopped_is_reported_as_still_observed()
    {
        var input = CreateInput(serviceStatus: HostServiceStatus.Stopped,
            eventLogSamples: [], eventLogHistoryComplete: false);

        var result = ServiceConditionReevaluation.Evaluate(input);

        Assert.True(result.State == ServiceConditionVerification.StillObserved, result.Reason);
        Assert.Equal("service_still_stopped", result.Reason);
    }

    [Fact]
    public void Missing_or_short_System_coverage_never_becomes_not_observed()
    {
        var input = CreateInput(eventCoverageFrom: Now.AddHours(-23));

        var result = ServiceConditionReevaluation.Evaluate(input);

        Assert.Equal(ServiceConditionVerification.Unverified, result.State);
        Assert.Equal("system_event_coverage_incomplete", result.Reason);
    }

    [Fact]
    public void Pre_action_service_sample_never_verifies_the_condition_after_action()
    {
        var input = CreateInput(serviceSampleAt: Now.AddSeconds(-130));

        var result = ServiceConditionReevaluation.Evaluate(input);

        Assert.Equal(ServiceConditionVerification.Unverified, result.State);
        Assert.Equal("service_sample_not_after_action", result.Reason);
    }

    [Fact]
    public void Historical_service_crash_is_not_cleared_by_a_running_readback()
    {
        var input = CreateInput(rootCause: "service_crash");

        var result = ServiceConditionReevaluation.Evaluate(input);

        Assert.Equal(ServiceConditionVerification.Unverified, result.State);
        Assert.Equal("historical_crash_remains_open", result.Reason);
    }

    [Fact]
    public void Stale_action_readback_cannot_authorize_condition_reevaluation()
    {
        var input = CreateInput();
        input = input with
        {
            ActionReadback = input.ActionReadback with
            {
                ActionCompletedAtUtc = Now.AddMinutes(-5),
                SampledAtUtc = Now.AddMinutes(-4).AddSeconds(-59)
            }
        };

        var result = ServiceConditionReevaluation.Evaluate(input);

        Assert.Equal(ServiceConditionVerification.Unverified, result.State);
        Assert.Equal("action_readback_mismatch", result.Reason);
    }

    [Fact]
    public void A_gap_in_service_catalog_samples_cannot_be_reported_as_not_observed()
    {
        var input = CreateInput();
        var latest = input.ServiceSamples[1];
        var value = latest.Value!;
        input = input with
        {
            ServiceSamples = [input.ServiceSamples[0], latest with
            {
                Value = value with
                {
                    ServiceCoverage = value.ServiceCoverage! with { ChangeWindowContinuous = false }
                }
            }]
        };

        var result = ServiceConditionReevaluation.Evaluate(input);

        Assert.Equal(ServiceConditionVerification.Unverified, result.State);
        Assert.Equal("service_history_gap", result.Reason);
    }

    [Fact]
    public void System_event_coverage_partial_for_another_log_does_not_hide_complete_System_coverage()
    {
        var input = CreateInput();
        input = input with
        {
            EventLogSamples = [input.EventLogSamples[0] with
            {
                Status = CollectorStatus.Partial,
                Warnings = ["event_log_application_unavailable"]
            }]
        };

        var result = ServiceConditionReevaluation.Evaluate(input);

        Assert.Equal(ServiceConditionVerification.NotObserved, result.State);
    }

    [Fact]
    public void System_event_warning_keeps_the_condition_unverified()
    {
        var input = CreateInput();
        input = input with
        {
            EventLogSamples = [input.EventLogSamples[0] with
            {
                Status = CollectorStatus.Partial,
                Warnings = ["event_log_system_truncated"]
            }]
        };

        var result = ServiceConditionReevaluation.Evaluate(input);

        Assert.Equal(ServiceConditionVerification.Unverified, result.State);
        Assert.Equal("system_event_sample_unavailable", result.Reason);
    }

    [Fact]
    public void Matching_SCM_crash_record_does_not_claim_the_service_condition_is_still_observed_or_fixed()
    {
        var input = CreateInput();
        var sample = input.EventLogSamples[0];
        var crash = new EventLogEntryMetadata("System", "Service Control Manager", 42, 7031, "Error",
            Now.AddHours(-2), "host") { AffectedServiceName = "Print Spooler" };
        input = input with
        {
            EventLogSamples = [sample with { Value = sample.Value! with { Events = [crash] } }]
        };

        var result = ServiceConditionReevaluation.Evaluate(input);

        Assert.Equal(ServiceConditionVerification.Unverified, result.State);
        Assert.Equal("historical_crash_evidence_present", result.Reason);
    }

    [Fact]
    public void Matching_SCM_crash_record_without_a_timestamp_cannot_be_ignored()
    {
        var input = CreateInput();
        var sample = input.EventLogSamples[0];
        var crash = new EventLogEntryMetadata("System", "Service Control Manager", 42, 7031, "Error",
            null, "host") { AffectedServiceName = "Print Spooler" };
        input = input with
        {
            EventLogSamples = [sample with { Value = sample.Value! with { Events = [crash] } }]
        };

        var result = ServiceConditionReevaluation.Evaluate(input);

        Assert.Equal(ServiceConditionVerification.Unverified, result.State);
        Assert.Equal("system_event_time_unavailable", result.Reason);
    }

    private static ServiceConditionReevaluationInput CreateInput(
        HostServiceStatus serviceStatus = HostServiceStatus.Running,
        string rootCause = "service_stopped",
        DateTimeOffset? serviceSampleAt = null,
        DateTimeOffset? eventCoverageFrom = null,
        IReadOnlyList<TelemetrySourceSample<EventLogTelemetry>>? eventLogSamples = null,
        bool eventLogHistoryComplete = true)
    {
        var incidentId = Guid.Parse("c5c6e37e-5db4-4fdc-bc35-71a91faf3334").ToString("N");
        var actionCompleted = Now.AddSeconds(-110);
        var readbackAt = Now.AddMinutes(-1);
        var serviceAt = serviceSampleAt ?? Now.AddSeconds(-30);
        var priorServiceAt = Now.AddSeconds(-120);
        var incident = new Incident(incidentId, "service_failure:SPOOLER", IncidentLifecycleState.Active,
            Now.AddHours(-1), Now.AddMinutes(-1), 0,
            new Diagnosis("service_failure:SPOOLER", "service_failure:SPOOLER", Now.AddMinutes(-1),
                DiagnosisSeverity.High, 88, [], new ProbableRootCause(rootCause, "Service condition", "Spooler"),
                [], new RemediationRecommendation("inspect_service_failure", "Review service"), IncidentLifecycleState.Active), []);
        var serviceBefore = ServiceTelemetrySample(priorServiceAt, HostServiceStatus.Running,
            continuous: false, changeFrom: null);
        var serviceAfter = ServiceTelemetrySample(serviceAt, serviceStatus,
            continuous: serviceSampleAt is null, changeFrom: serviceSampleAt is null ? priorServiceAt : null);
        var eventAt = Now.AddSeconds(-10);
        var events = eventLogSamples ?? [new TelemetrySourceSample<EventLogTelemetry>(eventAt, CollectorStatus.Success,
            new EventLogTelemetry(eventAt, [], [])
            {
                SystemServiceCoverage = new SystemServiceEventCoverage(SystemServiceEventCoverage.SystemSource,
                    SystemServiceEventCoverage.Complete, eventCoverageFrom ?? eventAt.AddHours(-24), eventAt, null)
            })];

        return new ServiceConditionReevaluationInput(incident,
            new ServiceRecoveryReadback(Guid.NewGuid(), HostAgent.Core.Models.Remediation.HelperOperation.StartService,
                incidentId, "Spooler", actionCompleted, readbackAt, true, true,
                ServiceRecoveryReadback.ServiceControllerSource),
            Now,
            [serviceBefore, serviceAfter],
            ServiceHistoryComplete: true,
            events,
            EventLogHistoryComplete: eventLogHistoryComplete);
    }

    private static TelemetrySourceSample<ProcessServiceTelemetry> ServiceTelemetrySample(
        DateTimeOffset at, HostServiceStatus status, bool continuous, DateTimeOffset? changeFrom) =>
        new(at, CollectorStatus.Success,
            new ProcessServiceTelemetry([], [new ServiceTelemetry("Spooler", "Print Spooler", status)], [])
            {
                ServiceCoverage = new ServiceStateCoverage(ServiceStateCoverage.ServiceControllerSource, at,
                    CatalogComplete: true, ChangeWindowContinuous: continuous, changeFrom, at, 1, null)
            });
}
