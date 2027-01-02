using System.Text.Json.Serialization;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Security;
using HostAgent.Core.Models.Diagnosis;
using HostAgent.Core.Models.Telemetry;

namespace HostAgent.Core.Dashboard;

public sealed record ViewMetric(DateTimeOffset AtUtc, double Value);
// Each nullable value represents the corresponding 15-minute bucket from FromUtc.
public sealed record ViewDiskHistory(DateTimeOffset FromUtc, DateTimeOffset ThroughUtc,
    int BucketMinutes, IReadOnlyList<ViewDiskHistorySeries> Series);
public sealed record ViewDiskHistorySeries(string Metric, string Unit, string Source,
    string Coverage, string? CoverageReason, IReadOnlyList<double?> Values, ViewMetric? Current,
    ViewDataState CurrentState)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LatestValidSampleAtUtc { get; init; }
}
public sealed record ViewDisk(string Drive, long FreeBytes, long CapacityBytes, DateTimeOffset AtUtc)
{
    // Older payloads omit this; UsedPercent is optional and can be reconstructed from valid capacity/free values.
    public bool? IsLowSpace { get; init; }
    public double? UsedPercent { get; init; }
    public bool? LowSpaceStatus => DiskSpacePolicy.Classify(IsLowSpace, CapacityBytes, FreeBytes, UsedPercent);
}
public sealed record ViewDiskHealth(string DeviceId, string Status, string? FailureCode)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ObservedAtUtc { get; init; }
}
public sealed record ViewProcess(int Pid, string Name, double? CpuPercent, long? MemoryBytes)
{ public long? StartTimeUtcTicks {get;init;} }
public sealed record ViewProcessLoad(IReadOnlyList<ViewProcess> TopCpu, IReadOnlyList<ViewProcess> TopRam,
    int Sampled, int CpuMeasured, int RamMeasured,
    ViewDataState CpuState, ViewDataState RamState)
{
    public IReadOnlyList<ViewServiceStateChange> ServiceChanges { get; init; } = [];
    public ViewDataState? ServiceChangeData { get; init; }
}
public sealed record ViewServiceStateChange(
    string ServiceName,
    string PreviousState,
    string CurrentState,
    DateTimeOffset ObservedAtUtc);
public sealed record ViewService(string Name, string State);
public sealed record ViewProductServiceStates(ViewDataState Evidence,
    HostServiceStatus? Service, HostServiceStatus? Helper)
{
    public const string ServiceName = "HostAgent";
    public const string HelperName = "HostAgent.Helper";
}
public sealed record ViewIncident(string Id, string State, string Code, int Confidence, string Severity, DateTimeOffset AtUtc, int Recurrences)
{
    public string? AffectedService { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AffectedDisk { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? CreatedAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? UpdatedAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? OccurrenceStartedAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ResolvedAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? RecoveryDurationSeconds { get; init; }
}
public sealed record ViewIncidentPage(IReadOnlyList<ViewIncident> Rows, IncidentHistoryCursor? Next);
public sealed record ViewHealth(string Component, string Code, bool Degraded, IReadOnlyList<string>? Reasons = null)
{ public string ReasonSummary => string.Join(", ", Reasons ?? Array.Empty<string>()); }
public sealed record ViewDefenderStatus(string Source, string State, DateTimeOffset? ObservedAtUtc, string? Reason,
    string? RunningMode, bool? AntimalwareServiceEnabled, bool? RealTimeProtectionEnabled,
    bool? OnAccessProtectionEnabled);
public sealed record ViewFirewallProfile(string Profile, bool? LocalEnabled, string State, string? Reason);
public sealed record ViewFirewallPosture(string Source, string Scope, DateTimeOffset? ObservedAtUtc,
    string State, string? Reason, int? ActiveProfileMask, IReadOnlyList<ViewFirewallProfile> Profiles);
public sealed record ViewSecureBootStatus(string Source, string State, DateTimeOffset? ObservedAtUtc,
    string? Reason, bool? Enabled, bool? Capable);
public sealed record ViewTpmStatus(string Source, string State, DateTimeOffset? ObservedAtUtc, string? Reason,
    bool? Enabled, bool? Activated, bool? Owned, string? SpecVersion);
public sealed record ViewBitLockerVolume(string? DriveLetter, string State, string? Reason,
    int? ProtectionStatus, int? ConversionStatus, int? EncryptionPercentage);
public sealed record ViewBitLockerStatus(string Source, string State, DateTimeOffset? ObservedAtUtc, string? Reason,
    IReadOnlyList<ViewBitLockerVolume> Volumes);
public sealed record ViewTpmBitLockerStatus(ViewTpmStatus Tpm, ViewBitLockerStatus BitLocker);
public sealed record ViewGpuEngineUtilization(string ProviderKey, string State, string? Reason,
    double? UtilizationPercent);
public sealed record ViewGpuEngineStatus(string Source, string State, DateTimeOffset? ObservedAtUtc,
    string? Reason, IReadOnlyList<ViewGpuEngineUtilization> Engines)
{
    public const string SourceName = GpuEngineTelemetry.SourceName;
}
public sealed record ViewEvidence(string Source, double? Value, DateTimeOffset AtUtc)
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
    public ViewWerEvent? WerEvent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ViewSavedWindowsEvent? SavedWindowsEvent { get; init; }
}
public sealed record ViewWerEvent(int EventId, long RecordId, DateTimeOffset AtUtc, uint? BugCheckCode,
    string? DumpFileName, string LogName, string Provider, IReadOnlyList<ulong> BugCheckParameters);
public sealed record ViewSavedWindowsEvent(int EventId, long RecordId, DateTimeOffset AtUtc,
    string LogName, string Provider);
public sealed record ViewIncidentDetail(ViewIncident Incident, string ConfidenceScope, IReadOnlyList<ViewEvidence> Evidence, bool Truncated)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ServiceConditionVerification? ServiceConditionVerification { get; init; }
}
public sealed record ViewEvent(int EventId, long? RecordId, DateTimeOffset AtUtc, uint? BugCheckCode, string? DumpFileName);
public sealed record ViewInvestigation(DateTimeOffset AtUtc, IReadOnlyList<ViewEvent> Events, IReadOnlyList<ViewIncident> Incidents, string Limitation)
{
    public ViewDataState? EventData { get; init; }
    public ViewDataState? SystemData { get; init; }
    public ViewSystemLifecycleEvent? LastSystemLifecycleEvent { get; init; }
}
public sealed record ViewSystemLifecycleEvent(int EventId, string Provider, DateTimeOffset? OccurredAtUtc);

// Source and reason are fixed codes. AtUtc is the source observation/attempt time.
public sealed record ViewDataState(string Source, DateTimeOffset? AtUtc, string Status, string? Reason)
{
    [JsonIgnore]
    public EvidenceProvenance Provenance => new(Source, AtUtc, Status, Reason);

    public TimeSpan? AgeAt(DateTimeOffset nowUtc) => Provenance.AgeAt(nowUtc);

    public EvidenceFreshness FreshnessAt(
        DateTimeOffset nowUtc,
        TimeSpan maximumAge) => Provenance.FreshnessAt(nowUtc, maximumAge);

    public bool HasCurrentData(DateTimeOffset now) => Status is "available" or "partial"
        && AtUtc is { } at && ViewFreshness.IsFresh(at, now);
}
public sealed record ViewOverviewData(ViewDataState Cpu, ViewDataState Memory, ViewDataState Uptime,
    ViewDataState Disks, ViewDataState Processes, ViewDataState Services, ViewDataState Network);
// Optional read-only capacity detail. Absence preserves compatibility with older peers.
public sealed record ViewPhysicalMemory(long TotalBytes, long AvailableBytes, DateTimeOffset AtUtc);
// Availability describes diagnostic metadata, never the health of the disk.
public sealed record ViewDiskIoDiagnostic(string Stage, string Counter, uint Status, uint? DataStatus, bool? ValueFinite);
public sealed record ViewDiskIoDiagnostics(DateTimeOffset? AtUtc, string Status, IReadOnlyList<ViewDiskIoDiagnostic> Records);
public sealed record ViewNetworkProbe(string Kind, string Status);
public sealed record ViewNetworkChecks(DateTimeOffset AtUtc, bool Enabled, IReadOnlyList<ViewNetworkProbe> Probes);

public sealed record ViewNetworkDiagnostics(ViewDataState Configuration, IReadOnlyList<ViewNetworkAdapter> Adapters,
    bool AdapterLimitReached, IReadOnlyList<ViewNetworkDiagnosticProbe> Probes)
{
    public const int MaximumAdapterCount = 64;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ViewDataState? RateState { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ViewNetworkInterfaceRate>? Rates { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RateIdentityScope { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RateTruncated { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RateOmittedCount { get; init; }
}

public sealed record ViewNetworkRatesReport(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("scope")] string IdentityScope,
    [property: JsonPropertyName("at")] DateTimeOffset ObservedAtUtc,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("omitted")] int OmittedCount,
    [property: JsonPropertyName("rows")] IReadOnlyList<ViewNetworkRateRow> Rows);

public sealed record ViewNetworkRateRow(
    [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("at")] DateTimeOffset AtUtc,
    [property: JsonPropertyName("interval"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TimeSpan? Interval,
    [property: JsonPropertyName("receive"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ReceivedBytesPerSecond,
    [property: JsonPropertyName("sent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SentBytesPerSecond,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason,
    [property: JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AdapterId,
    [property: JsonPropertyName("if"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? InterfaceIndex);
public sealed record ViewNetworkInterfaceRate(string? Name, string Status, DateTimeOffset AtUtc,
    TimeSpan? Interval, double? ReceivedBytesPerSecond, double? SentBytesPerSecond, string? Reason)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AdapterId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? InterfaceIndex { get; init; }
}
public sealed record ViewNetworkAdapter(string Status, int? GatewayCount, int? DnsCount)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AdapterId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? InterfaceIndex { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Ipv4GatewayCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Ipv6GatewayCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Ipv4DnsCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Ipv6DnsCount { get; init; }
}
public sealed record ViewNetworkDiagnosticProbe(string Kind, ViewDataState State, double? Milliseconds, double? PacketLossPercent);
// Loaded immutable service configuration only; not credential, delivery or policy evidence.
public sealed record ViewOutboundLoadedConfiguration(bool? EnablePushover, bool? EnableHeartbeat, DateTimeOffset SampledAtUtc);
public sealed record ViewNotificationDeliveryEvent(string State, DateTimeOffset AtUtc)
{
    public string? CurrentRecordedState { get; init; }
}
public sealed record ViewNotificationDeliveryHistory(string Status, string? Reason, DateTimeOffset SampledAtUtc,
    IReadOnlyList<ViewNotificationDeliveryEvent> Events);
public sealed record DashboardSnapshot(DateTimeOffset GeneratedAtUtc, string Mode, bool ReadOnly, bool Degraded,
    ViewMetric? Cpu, ViewMetric? Memory, ViewMetric? Uptime, IReadOnlyList<ViewDisk> Disks,
    IReadOnlyList<ViewProcess> Processes, IReadOnlyList<ViewService> Services, int? ConnectedAdapters,
    IReadOnlyList<ViewIncident> Incidents, IReadOnlyList<ViewHealth> Health,
    IReadOnlyList<ViewMetric> RecentCpu, IReadOnlyList<ViewMetric> RecentMemory)
{
    public ViewOverviewData? DataState {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ViewPhysicalMemory? PhysicalMemory { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsIncidentHistory {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ViewProductServiceStates? ProductServiceStates { get; init; }
    public bool KillSwitch {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PrinterControlReady { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutomationReadOnlyEvidenceReady { get; init; }
    public ViewDiskIoDiagnostics? DiskIoDiagnostics {get;init;}
    public ViewNetworkChecks? NetworkChecks {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ViewDiskHealth>? DiskHealth {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ViewDataState? DiskHealthState {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ViewNotificationDeliveryHistory? NotificationDeliveryHistory { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ViewOutboundLoadedConfiguration? OutboundLoadedConfiguration { get; init; }
}
public enum GuidedAction { None, Storage, Apps, Startup, Investigate }
public sealed record Recommendation(string Code, string Title, string Evidence, string Benefit, string Impact,
    string Rollback, GuidedAction Action, string? IncidentId = null);

public static class ViewFreshness
{
    public static bool IsFresh(DateTimeOffset at, DateTimeOffset now) => at <= now && now - at <= TimeSpan.FromMinutes(3);
}
