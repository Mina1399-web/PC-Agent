using System;
using System.Collections.Generic;
using System.Text.Json;
using Adapter = HostAgent.IncidentReportCenter.Dashboard.IncidentDetailReportSourceAdapter;
using DashboardModels = HostAgent.Core.Dashboard;
using ReportModels = HostAgent.IncidentReportCenter;
using Xunit;

namespace HostAgent.IncidentReportCenter.Dashboard.Tests;

public sealed class IncidentDetailReportSourceAdapterTests
{
    private const string IncidentId = "0123456789abcdef0123456789abcdef";
    private const string OtherId = "fedcba9876543210fedcba9876543210";
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    private static DashboardModels.ViewIncidentDetail Create(
        string? code = "disk_capacity", string? scope = "probable_cause_estimate",
        string? state = "Active", string? severity = "Warning", string? id = IncidentId,
        int confidence = 72, DateTimeOffset? atUtc = null, DateTimeOffset? occurrence = null,
        DateTimeOffset? created = null, bool omitOccurrence = false, bool omitCreated = false,
        bool truncated = false, IReadOnlyList<DashboardModels.ViewEvidence>? evidence = null,
        bool nullEvidence = false, string? service = null, string? disk = null)
    {
        var incident = new DashboardModels.ViewIncident(id!, state!, code!, confidence, severity!,
            atUtc ?? Now.AddMinutes(-5), 2)
        {
            AffectedService = service, AffectedDisk = disk,
            OccurrenceStartedAtUtc = omitOccurrence ? null : occurrence ?? Now.AddMinutes(-20),
            CreatedAtUtc = omitCreated ? null : created ?? Now.AddMinutes(-25)
        };
        return new DashboardModels.ViewIncidentDetail(incident, scope!,
            nullEvidence ? null! : evidence ?? Array.Empty<DashboardModels.ViewEvidence>(), truncated);
    }

    [Theory]
    [InlineData("disk_capacity", "probable_cause_estimate", ReportModels.IncidentKind.DiskPressure)]
    [InlineData("service_stopped", "probable_cause_estimate", ReportModels.IncidentKind.ServiceUnavailable)]
    [InlineData("service_crash", "probable_cause_estimate", ReportModels.IncidentKind.ServiceUnavailable)]
    [InlineData("unexpected_shutdown_event", "direct_observation", ReportModels.IncidentKind.UnexpectedShutdown)]
    public void Maps_Known_Code_And_Scope(string code, string scope, ReportModels.IncidentKind kind)
    {
        var source = Assert.IsType<ReportModels.IncidentReportSource>(Adapter.TryAdapt(IncidentId, Create(code, scope), Now));
        Assert.Equal(kind, source.Kind);
        Assert.Equal(ReportModels.IncidentSeverity.Warning, source.Severity);
        Assert.Equal(ReportModels.ReportConfidence.Low, source.Confidence);
        Assert.Equal(ReportModels.ReportImpact.Unknown, source.Impact);
        Assert.Equal(ReportModels.RecommendedAction.None, source.RecommendedAction);
        Assert.Equal(Now.AddMinutes(-20), source.OpenedAtUtc);
        Assert.Equal(Now.AddMinutes(-5), source.ObservedAtUtc!.Value);
        Assert.Empty(source.Evidence);
        Assert.Null(source.UntrustedIncidentId);
    }

    [Theory]
    [InlineData("disk_capacity", "direct_observation")]
    [InlineData("service_stopped", "direct_observation")]
    [InlineData("service_crash", "stop_code_classification_only")]
    [InlineData("unexpected_shutdown_event", "probable_cause_estimate")]
    [InlineData("unexpected_shutdown_event", "")]
    public void Rejects_Wrong_Real_Dispatcher_Scope(string code, string scope)
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(code, scope), Now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("disk_capacity_extra")]
    [InlineData("disk_failure_predicted")]
    [InlineData("service_stopped_extra")]
    [InlineData("service_crash_extra")]
    [InlineData("unexpected_shutdown_event_extra")]
    [InlineData("application_exit")]
    [InlineData("windows_bugcheck")]
    [InlineData("bugcheck_irql_not_less_or_equal")]
    public void Rejects_Unsupported_Or_Prefixed_Codes(string? code)
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(code), Now));
    }

    [Theory]
    [InlineData("Detected")] [InlineData("Active")] [InlineData("Acknowledged")]
    [InlineData("RemediationProposed")] [InlineData("RemediationPendingApproval")]
    [InlineData("Remediating")] [InlineData("Resolved")] [InlineData("Failed")] [InlineData("Escalated")]
    public void Accepts_Known_Lifecycle_States(string state)
    {
        Assert.IsType<ReportModels.IncidentReportSource>(Adapter.TryAdapt(IncidentId, Create(state: state), Now));
    }

    [Fact]
    public void Rejects_Null_Lifecycle_State()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(state: null), Now));
    }

    [Theory]
    [InlineData("")] [InlineData("Unknown")] [InlineData("0")] [InlineData("detected")]
    public void Rejects_Unknown_Lifecycle_States(string state)
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(state: state), Now));
    }

    [Theory]
    [InlineData("Information", ReportModels.IncidentSeverity.Information)]
    [InlineData("Warning", ReportModels.IncidentSeverity.Warning)]
    [InlineData("High", ReportModels.IncidentSeverity.High)]
    [InlineData("Critical", ReportModels.IncidentSeverity.Critical)]
    public void Maps_Known_Severities(string severity, ReportModels.IncidentSeverity expected)
    {
        var source = Assert.IsType<ReportModels.IncidentReportSource>(Adapter.TryAdapt(IncidentId, Create(severity: severity), Now));
        Assert.Equal(expected, source.Severity);
    }

    [Fact]
    public void Rejects_Null_Severity()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(severity: null), Now));
    }

    [Theory]
    [InlineData("")] [InlineData("Unknown")] [InlineData("1")] [InlineData("warning")]
    public void Rejects_Unknown_Severities(string severity)
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(severity: severity), Now));
    }

    [Fact]
    public void Rejects_Null_Requested_Id()
    {
        Assert.Null(Adapter.TryAdapt(null, Create(), Now));
    }

    [Fact]
    public void Rejects_Detail_Id_Mismatch()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(id: OtherId), Now));
    }

    [Theory]
    [InlineData("")] [InlineData(" ")] [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")] [InlineData(OtherId)]
    public void Rejects_NonCanonical_Or_Mismatched_Ids(string id)
    {
        Assert.Null(Adapter.TryAdapt(id, Create(), Now));
    }

    [Fact]
    public void Rejects_Null_Detail()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, null, Now));
    }

    [Fact]
    public void Rejects_Null_Incident()
    {
        var detail = new DashboardModels.ViewIncidentDetail(null!, "probable_cause_estimate",
            Array.Empty<DashboardModels.ViewEvidence>(), false);
        Assert.Null(Adapter.TryAdapt(IncidentId, detail, Now));
    }

    [Fact]
    public void Rejects_Null_Evidence_List()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(nullEvidence: true), Now));
    }

    [Fact]
    public void Rejects_Null_Evidence_Item()
    {
        var evidence = new DashboardModels.ViewEvidence[] { null! };
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(evidence: evidence), Now));
    }

    [Fact]
    public void Rejects_Truncated_Detail()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(truncated: true), Now));
    }

    [Fact]
    public void Uses_CreatedAtUtc_Fallback()
    {
        var source = Assert.IsType<ReportModels.IncidentReportSource>(
            Adapter.TryAdapt(IncidentId, Create(omitOccurrence: true), Now));
        Assert.Equal(Now.AddMinutes(-25), source.OpenedAtUtc);
    }

    [Fact]
    public void Rejects_Missing_Occurrence_And_Created()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId,
            Create(omitOccurrence: true, omitCreated: true), Now));
    }

    [Fact]
    public void Rejects_Future_Observed_Timestamp()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(atUtc: Now.AddSeconds(1)), Now));
    }

    [Fact]
    public void Rejects_Future_Occurrence_Timestamp()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(occurrence: Now.AddSeconds(1)), Now));
    }

    [Fact]
    public void Rejects_Future_Created_Timestamp()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId,
            Create(omitOccurrence: true, created: Now.AddSeconds(1)), Now));
    }

    [Fact]
    public void Rejects_Reversed_Occurrence_Timestamp()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId,
            Create(atUtc: Now.AddMinutes(-5), occurrence: Now.AddMinutes(-4)), Now));
    }

    [Fact]
    public void Rejects_Reversed_Created_Timestamp()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId,
            Create(omitOccurrence: true, atUtc: Now.AddMinutes(-5), created: Now.AddMinutes(-4)), Now));
    }

    [Fact]
    public void Rejects_Stale_Occurrence_Timestamp()
    {
        var stale = new DateTimeOffset(2019, 12, 31, 23, 59, 59, TimeSpan.Zero);
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(occurrence: stale), Now));
    }

    [Fact]
    public void Rejects_Stale_Created_Timestamp()
    {
        var stale = new DateTimeOffset(2019, 12, 31, 23, 59, 59, TimeSpan.Zero);
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(omitOccurrence: true, created: stale), Now));
    }

    [Fact]
    public void Rejects_Default_Observed_Timestamp()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(atUtc: DateTimeOffset.MinValue), Now));
    }

    [Fact]
    public void Rejects_Invalid_Unused_Start_Timestamp()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId,
            Create(occurrence: Now.AddMinutes(-20), created: Now.AddSeconds(1)), Now));
    }

    [Fact]
    public void Normalizes_Timestamps_To_Utc()
    {
        var now = new DateTimeOffset(2026, 12, 27, 13, 0, 0, TimeSpan.FromHours(1));
        var source = Assert.IsType<ReportModels.IncidentReportSource>(
            Adapter.TryAdapt(IncidentId,
                Create(atUtc: now.AddMinutes(-5), occurrence: now.AddMinutes(-20)), now));
        Assert.Equal(new DateTimeOffset(2026, 12, 27, 11, 40, 0, TimeSpan.Zero), source.OpenedAtUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 27, 11, 55, 0, TimeSpan.Zero), source.ObservedAtUtc!.Value);
    }

    [Theory]
    [InlineData(-1)] [InlineData(101)]
    public void Rejects_Out_Of_Range_Confidence(int confidence)
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(confidence: confidence), Now));
    }

    [Fact]
    public void Omits_Evidence_Raw_Strings_And_Untrusted_Fields()
    {
        var evidence = new[]
        {
            new DashboardModels.ViewEvidence("SENTINEL_EVENTLOG_SOURCE", 42.5, Now.AddMinutes(-4)),
            new DashboardModels.ViewEvidence("disk", 99.0, Now.AddMinutes(-3))
        };
        var detail = Create(service: "SENTINEL_SERVICE_NAME",
            disk: "C:\\SENTINEL\\disk-name.vhdx", evidence: evidence);
        var source = Assert.IsType<ReportModels.IncidentReportSource>(
            Adapter.TryAdapt(IncidentId, detail, Now));
        var json = JsonSerializer.Serialize(source);
        var mapped = Assert.Single(source.Evidence);
        Assert.Equal(ReportModels.EvidenceKind.DiskFreeSpace, mapped.Kind);
        Assert.Null(mapped.NumericValue);
        Assert.Null(mapped.UntrustedRawMessage);
        Assert.Equal(ReportModels.ReportConfidence.Low, source.Confidence);
        Assert.Equal(ReportModels.ReportImpact.Unknown, source.Impact);
        Assert.Null(source.UntrustedIncidentId);
        Assert.Null(source.UntrustedCorrelationKey);
        Assert.Null(source.UntrustedMachineName);
        Assert.Null(source.UntrustedUserName);
        Assert.Null(source.UntrustedRawDescription);
        Assert.Null(source.UntrustedRawJson);
        Assert.Null(source.UntrustedSourcePath);
        Assert.False(json.Contains(IncidentId, StringComparison.Ordinal));
        Assert.False(json.Contains("SENTINEL", StringComparison.Ordinal));
        Assert.False(json.Contains("disk-name", StringComparison.Ordinal));
        Assert.False(json.Contains("99", StringComparison.Ordinal));
        Assert.False(json.Contains("42.5", StringComparison.Ordinal));
        Assert.False(json.Contains("probable_cause_estimate", StringComparison.Ordinal));
        Assert.False(json.Contains("direct_observation", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("service_stopped", "probable_cause_estimate", "service", ReportModels.EvidenceKind.ServiceState)]
    [InlineData("service_crash", "probable_cause_estimate", "eventlog", ReportModels.EvidenceKind.RecordedEvent)]
    [InlineData("unexpected_shutdown_event", "direct_observation", "eventlog", ReportModels.EvidenceKind.RecordedEvent)]
    [InlineData("disk_capacity", "probable_cause_estimate", "disk", ReportModels.EvidenceKind.DiskFreeSpace)]
    public void Maps_Only_Allowlisted_Evidence_Without_Raw_Values(string code, string scope, string category, ReportModels.EvidenceKind kind)
    {
        var detail = Create(code, scope, evidence: [new(category, 987654, Now.AddMinutes(-6)),
            new("SENTINEL_SOURCE", 123456, Now.AddMinutes(-4)),
            new(category, 654321, Now.AddMinutes(-30))]);
        var source = Assert.IsType<ReportModels.IncidentReportSource>(Adapter.TryAdapt(IncidentId, detail, Now));
        var evidence = Assert.Single(source.Evidence);
        Assert.Equal(kind, evidence.Kind);
        Assert.Equal(ReportModels.EvidenceCoverage.Unknown, evidence.Coverage);
        Assert.Equal(Now.AddMinutes(-6), evidence.ObservedAtUtc);
        Assert.Null(evidence.NumericValue);
        Assert.Null(evidence.UntrustedRawMessage);
        var preview = ReportModels.IncidentReportPreviewBuilder.Build(source, ReportModels.ReportLanguage.English, Now);
        Assert.DoesNotContain("SENTINEL", preview.JsonPreview);
        Assert.DoesNotContain("987654", preview.JsonPreview);
        Assert.DoesNotContain("654321", preview.JsonPreview);
    }

    [Theory]
    [InlineData("probable_cause_estimate", ReportModels.ReportLanguage.English)]
    [InlineData("direct_observation", ReportModels.ReportLanguage.Czech)]
    [InlineData("probable_cause_estimate", ReportModels.ReportLanguage.German)]
    public void Other_Diagnosis_Exports_Only_Unclassified_Observation(string scope, ReportModels.ReportLanguage language)
    {
        var detail = Create("other_diagnosis", scope, confidence: 99, service: "SENTINEL_SERVICE",
            disk: "SENTINEL_PATH", evidence: [new("diagnostic", 919191, Now.AddMinutes(-6)), new("eventlog", 818181, Now.AddMinutes(-5)),
                new("SENTINEL_SOURCE", 717171, Now.AddMinutes(-4))]);
        var source = Assert.IsType<ReportModels.IncidentReportSource>(Adapter.TryAdapt(IncidentId, detail, Now));
        Assert.Equal(ReportModels.IncidentKind.UnclassifiedObservation, source.Kind);
        Assert.Equal(ReportModels.ReportConfidence.Unknown, source.Confidence);
        Assert.Equal(ReportModels.ReportImpact.Unknown, source.Impact);
        Assert.Equal(ReportModels.RecommendedAction.None, source.RecommendedAction);
        Assert.Equal(2, source.Evidence.Count);
        Assert.Equal(ReportModels.EvidenceKind.RecordedObservation, source.Evidence[0].Kind);
        Assert.Equal(ReportModels.EvidenceKind.RecordedEvent, source.Evidence[1].Kind);
        Assert.All(source.Evidence, item => { Assert.Null(item.NumericValue); Assert.Null(item.UntrustedRawMessage); });
        var preview = ReportModels.IncidentReportPreviewBuilder.Build(source, language, Now);
        using var json = JsonDocument.Parse(preview.JsonPreview);
        Assert.Equal("UnclassifiedObservation", json.RootElement.GetProperty("incident").GetProperty("kind").GetString());
        Assert.Equal("NotEstablished", json.RootElement.GetProperty("diagnosis").GetProperty("inferredCause").GetString());
        Assert.DoesNotContain("SENTINEL", preview.JsonPreview);
        Assert.DoesNotContain("919191", preview.JsonPreview);
        Assert.DoesNotContain("818181", preview.JsonPreview);
        Assert.DoesNotContain("717171", preview.JsonPreview);
    }

    [Theory]
    [InlineData("cpu_host_saturation", "probable_cause_estimate")]
    [InlineData("cpu_process_saturation", "probable_cause_estimate")]
    [InlineData("memory_pressure", "probable_cause_estimate")]
    [InlineData("device_health_problem", "probable_cause_estimate")]
    [InlineData("whea_event_recorded", "probable_cause_estimate")]
    [InlineData("gateway_failure", "probable_cause_estimate")]
    [InlineData("dns_failure", "probable_cause_estimate")]
    [InlineData("internet_connectivity_failure", "probable_cause_estimate")]
    [InlineData("gateway_unreachable", "probable_cause_estimate")]
    [InlineData("dns_resolution_failure", "probable_cause_estimate")]
    [InlineData("internet_unreachable", "probable_cause_estimate")]
    [InlineData("network_unavailable", "probable_cause_estimate")]
    [InlineData("disk_failure_predicted", "direct_observation")]
    [InlineData("defender_protection_limited", "direct_observation")]
    [InlineData("secure_boot_not_enabled", "direct_observation")]
    [InlineData("firewall_profile_disabled", "direct_observation")]
    [InlineData("windows_bugcheck", "stop_code_classification_only")]
    [InlineData("bugcheck_irql_not_less_or_equal", "stop_code_classification_only")]
    [InlineData("other_diagnosis", "stop_code_classification_only")]
    public void Known_Dispatcher_Observations_Export_Without_Inventing_Classifications(string code, string scope)
    {
        var detail = Create(code, scope, confidence: 99, service: "SENTINEL_SERVICE", disk: "SENTINEL_PATH",
            evidence: [new("diagnostic", 919191, Now.AddMinutes(-6)), new("SENTINEL_SOURCE", 717171, Now.AddMinutes(-4))]);
        var source = Assert.IsType<ReportModels.IncidentReportSource>(Adapter.TryAdapt(IncidentId, detail, Now));
        Assert.Equal(ReportModels.IncidentKind.UnclassifiedObservation, source.Kind);
        Assert.Equal(ReportModels.ReportConfidence.Unknown, source.Confidence);
        Assert.Equal(ReportModels.ReportImpact.Unknown, source.Impact);
        Assert.Equal(ReportModels.RecommendedAction.None, source.RecommendedAction);
        var evidence = Assert.Single(source.Evidence);
        Assert.Equal(ReportModels.EvidenceKind.RecordedObservation, evidence.Kind);
        Assert.Equal(Now.AddMinutes(-6), evidence.ObservedAtUtc);
        Assert.Null(evidence.NumericValue);
        Assert.Null(evidence.UntrustedRawMessage);
        var preview = ReportModels.IncidentReportPreviewBuilder.Build(source, ReportModels.ReportLanguage.English, Now);
        Assert.DoesNotContain("SENTINEL", preview.JsonPreview);
        Assert.DoesNotContain(code, preview.JsonPreview);
        Assert.DoesNotContain(IncidentId, preview.JsonPreview);
        Assert.DoesNotContain("919191", preview.JsonPreview);
        Assert.DoesNotContain("717171", preview.JsonPreview);
        if (code != "other_diagnosis")
        {
            foreach (var otherScope in new[] { "probable_cause_estimate", "direct_observation", "stop_code_classification_only", "unknown" })
                if (otherScope != scope) Assert.Null(Adapter.TryAdapt(IncidentId, Create(code, otherScope), Now));
        }
        else Assert.Null(Adapter.TryAdapt(IncidentId, Create(code, "unknown"), Now));
    }

    [Fact]
    public void Other_Diagnosis_Rejects_Unknown_Scope()
        => Assert.Null(Adapter.TryAdapt(IncidentId, Create("other_diagnosis", "unknown"), Now));

    [Fact]
    public void Rejects_Empty_Guid_Even_When_Identities_Match()
    {
        const string empty = "00000000000000000000000000000000";
        Assert.Null(Adapter.TryAdapt(empty, Create(id: empty), Now));
    }

    [Fact]
    public void Rejects_Oversized_Or_Malformed_Evidence_Even_Though_Not_Exported()
    {
        var item = new DashboardModels.ViewEvidence("disk", 1, Now.AddMinutes(-3));
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(evidence: System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Repeat(item, 17))), Now));
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(evidence: [item with { AtUtc = Now.AddSeconds(1) }]), Now));
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(evidence: [item with { Value = double.NaN }]), Now));
    }

    [Theory]
    [InlineData("disk")]
    [InlineData("unrecognized")]
    public void Rejects_Entire_Report_With_Future_Evidence_Even_Alongside_Valid_Evidence(string futureSource)
    {
        var detail = Create(evidence: [
            new("disk", 1, Now.AddMinutes(-3)),
            new(futureSource, null, Now.AddSeconds(1).ToOffset(TimeSpan.FromHours(-2)))]);
        Assert.Null(Adapter.TryAdapt(IncidentId, detail, Now.ToOffset(TimeSpan.FromHours(1))));
    }

    [Fact]
    public void Rejects_Inconsistent_Start_And_Metadata_Timestamps()
    {
        Assert.Null(Adapter.TryAdapt(IncidentId, Create(occurrence: Now.AddMinutes(-30), created: Now.AddMinutes(-25)), Now));
        var detail = Create();
        Assert.Null(Adapter.TryAdapt(IncidentId, detail with { Incident = detail.Incident with { UpdatedAtUtc = Now.AddSeconds(1) } }, Now));
        Assert.Null(Adapter.TryAdapt(IncidentId, detail with { Incident = detail.Incident with { ResolvedAtUtc = Now.AddHours(-2) } }, Now));
    }

    [Fact]
    public void Adapt_Throws_Safe_Exception()
    {
        var detail = Create(truncated: true, service: "SENTINEL_SERVICE_NAME");
        var error = Assert.Throws<ArgumentException>(() => { _ = Adapter.Adapt(IncidentId, detail, Now); });
        Assert.False(error.Message.Contains("SENTINEL", StringComparison.Ordinal));
        Assert.False(error.Message.Contains(IncidentId, StringComparison.Ordinal));
    }
}
