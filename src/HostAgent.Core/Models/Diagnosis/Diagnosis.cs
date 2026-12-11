using HostAgent.Core.Models.Baseline;
using HostAgent.Core.Models.Inventory;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Core.Models.Security;
using System.Security.Cryptography;
using System.Text;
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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WerEventEvidenceReference? WerEvent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SavedWindowsEventReference? SavedWindowsEvent { get; init; }
}

// A local, persisted pointer to one WER record. The fingerprint is deliberately
// excluded: Windows log identity is the contextual machine/log/provider/record/time tuple.
public sealed record WerEventEvidenceReference(
    string MachineName,
    string LogName,
    string Provider,
    long RecordId,
    int EventId,
    DateTimeOffset OccurredAtUtc)
{
    private const string WerProvider = "Microsoft-Windows-WER-SystemErrorReporting";

    public static WerEventEvidenceReference? From(EventLogEntryMetadata? entry)
    {
        if (entry is null || entry.RecordId is not (> 0) || entry.EventId != 1001
            || !string.Equals(entry.LogName, "System", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(entry.Provider, WerProvider, StringComparison.OrdinalIgnoreCase)
            || entry.OccurredAtUtc is not { } occurredAt || occurredAt == default
            || !IsSafeMachineName(entry.MachineName))
            return null;

        return new(entry.MachineName, entry.LogName, entry.Provider, entry.RecordId.Value, entry.EventId,
            occurredAt.ToUniversalTime());
    }

    public bool IsValid() => RecordId > 0 && EventId == 1001
        && string.Equals(LogName, "System", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Provider, WerProvider, StringComparison.OrdinalIgnoreCase)
        && IsSafeMachineName(MachineName) && OccurredAtUtc != default;

    public bool Matches(EventLogEntryMetadata? entry) => IsValid() && entry is not null
        && entry.RecordId == RecordId && entry.EventId == EventId
        && string.Equals(entry.LogName, LogName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(entry.Provider, Provider, StringComparison.OrdinalIgnoreCase)
        && string.Equals(entry.MachineName, MachineName, StringComparison.OrdinalIgnoreCase)
        && entry.OccurredAtUtc is { } occurredAt && occurredAt.ToUniversalTime() == OccurredAtUtc.ToUniversalTime();

    private static bool IsSafeMachineName(string? value) => value is { Length: > 0 and <= 255 }
        && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
}

// Exact persisted System-log identity for explicitly supported saved Windows event observations.
public sealed record SavedWindowsEventReference(
    string MachineName,
    string LogName,
    string Provider,
    long RecordId,
    int EventId,
    DateTimeOffset OccurredAtUtc)
{
    public static SavedWindowsEventReference? From(EventLogEntryMetadata? entry)
    {
        if (entry is null || entry.RecordId is not (> 0) || entry.OccurredAtUtc is not { } occurredAt
            || occurredAt == default || !IsSafeMachineName(entry.MachineName)
            || !string.Equals(entry.LogName, "System", StringComparison.OrdinalIgnoreCase)
            || !IsSupportedPair(entry.Provider, entry.EventId))
            return null;

        return new(entry.MachineName, entry.LogName, entry.Provider, entry.RecordId.Value, entry.EventId,
            occurredAt.ToUniversalTime());
    }

    public bool IsValid() => RecordId > 0 && OccurredAtUtc != default
        && string.Equals(LogName, "System", StringComparison.OrdinalIgnoreCase)
        && IsSafeMachineName(MachineName) && IsSupportedPair(Provider, EventId);

    public bool Matches(EventLogEntryMetadata? entry) => IsValid() && entry is not null
        && entry.RecordId == RecordId && entry.EventId == EventId
        && string.Equals(entry.LogName, LogName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(entry.Provider, Provider, StringComparison.OrdinalIgnoreCase)
        && string.Equals(entry.MachineName, MachineName, StringComparison.OrdinalIgnoreCase)
        && entry.OccurredAtUtc is { } occurredAt
        && occurredAt.ToUniversalTime() == OccurredAtUtc.ToUniversalTime();

    public string CorrelationKey()
    {
        if (!IsValid()) throw new InvalidOperationException("The saved Windows event identity is invalid.");
        var identity = string.Join('\n', MachineName.ToUpperInvariant(), LogName, Provider, EventId, RecordId,
            OccurredAtUtc.ToUniversalTime().Ticks);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static bool IsSupportedPair(string provider, int eventId) =>
        eventId == 41 && string.Equals(provider, "Microsoft-Windows-Kernel-Power", StringComparison.Ordinal)
        || eventId == 6008 && string.Equals(provider, "EventLog", StringComparison.Ordinal)
        || eventId == 18 && string.Equals(provider, "Microsoft-Windows-WHEA-Logger", StringComparison.Ordinal);

    private static bool IsSafeMachineName(string? value) => value is { Length: > 0 and <= 255 }
        && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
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
