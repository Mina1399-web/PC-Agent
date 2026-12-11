using HostAgent.Core.Models.Baseline;
using HostAgent.Core.Models.Inventory;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Core.Models.Security;
using System.Text.Json.Serialization;

namespace HostAgent.Core.Models.Diagnosis;

public enum DiagnosisSeverity
{
    Information,
    Warning,
    High,
    Critical
}

public sealed record DiagnosticEvidence(
    string EvidenceId,
    string Source,
    string Observation,
    double? NumericValue,
    DateTimeOffset ObservedAtUtc)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeviceHealthEvidenceDetail? DeviceHealth { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DefenderStatusEvidence? DefenderStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SecureBootStatusEvidence? SecureBootStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FirewallPostureEvidence? FirewallPosture { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DiskHealthEvidenceDetail? DiskHealth { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProcessCpuContributorEvidenceDetail? ProcessCpuContributor { get; init; }
}

// Safe, structured PnP evidence for the incident view. The raw PnP instance ID
// is intentionally never part of a diagnosis or persisted incident.
public sealed record DeviceHealthEvidenceDetail(
    string CoverageStatus,
    string? CoverageReason,
    int Checked,
    int Enumerated,
    string? DeviceName,
    Guid? DeviceClass,
    uint? ProblemCode,
    string? DeviceReference,
    string? FindingState = null,
    string? IdentityStatus = null);

public sealed record DiskHealthEvidenceDetail(
    string Source,
    string DeviceId,
    string Status,
    string FailureCode,
    DateTimeOffset DeviceObservedAtUtc,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset CompletedAtUtc,
    string CoverageStatus,
    string CoverageReason,
    int CandidateIndexesChecked,
    int DevicesResponded);

public sealed record ProcessCpuContributorEvidenceDetail(
    string Source,
    string ProcessSnapshotStatus,
    int ProcessId,
    string ProcessName,
    DateTimeOffset ProcessStartedAtUtc,
    double CpuUsagePercent,
    DateTimeOffset CpuIntervalFromUtc,
    DateTimeOffset CpuIntervalThroughUtc,
    DateTimeOffset ProcessSnapshotStartedAtUtc,
    DateTimeOffset ProcessSnapshotCompletedAtUtc,
    int ProcessesEnumerated,
    int CpuIntervalsMeasured);

public sealed record ProbableRootCause(
    string Code,
    string Summary,
    string? Subject);

public sealed record RemediationRecommendation(
    string RecommendationCode,
    string Summary);

public sealed record HostEvidence(
    DateTimeOffset SampledAtUtc,
    SystemTelemetry? System,
    CpuMemoryTelemetry? CpuMemory,
    DiskTelemetry? Disk,
    ProcessServiceTelemetry? ProcessServices,
    NetworkTelemetry? Network,
    EventLogTelemetry? EventLog,
    IReadOnlyList<BaselineAssessment> Baselines,
    IReadOnlyList<MetricSample> RecentMetrics,
    DeviceHealthReport? DeviceHealth = null,
    DefenderStatusEvidence? DefenderStatus = null,
    SecureBootStatusEvidence? SecureBootStatus = null,
    IReadOnlyList<FirewallPostureEvidence>? FirewallPosture = null);

public sealed record Diagnosis(
    string DiagnosisId,
    string CorrelationKey,
    DateTimeOffset ObservedAtUtc,
    DiagnosisSeverity Severity,
    int Confidence,
    IReadOnlyList<DiagnosticEvidence> Evidence,
    ProbableRootCause ProbableRootCause,
    IReadOnlyList<string> SecondarySymptoms,
    RemediationRecommendation RecommendedRemediation,
    IncidentLifecycleState IncidentState);
