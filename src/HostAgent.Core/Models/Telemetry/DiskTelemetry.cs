using System.Text.Json.Serialization;

namespace HostAgent.Core.Models.Telemetry;

public sealed record DiskTelemetry(
    IReadOnlyList<DiskVolumeTelemetry> Volumes,
    DiskIoTelemetry? IoCounters,
    IReadOnlyList<DiskHealthTelemetry> Health)
{
    // Optional for schema-1 snapshots written before per-device freshness and coverage were recorded.
    // Missing metadata is unknown and must never be treated as a healthy result.
    public DiskHealthCoverage? HealthCoverage { get; init; }
}

public sealed record DiskHealthCoverage(
    string Source,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string Status,
    string? Reason,
    int? CandidateIndexesChecked,
    int? DevicesResponded)
{
    public const string StoragePredictFailureSource = "windows.storage_predict_failure";
    public const string DeviceScoped = "device_scoped";
    public const string Unavailable = "unavailable";
    public const string BoundedIndexScan = "bounded_physical_drive_index_scan";
    public const string NoSupportedResponses = "no_supported_device_responses";
    public const string NoResponsesAccessDenied = "no_device_responses_access_denied_observed";
    public const string ReadTimeout = "read_timeout";
    public const int CandidateIndexLimit = 64;
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(5);
}

public sealed record DiskHealthReadResult(
    DiskHealthCoverage Coverage,
    IReadOnlyList<DiskHealthTelemetry> Devices);

public sealed record DiskVolumeTelemetry(
    string RootPath,
    string VolumeLabel,
    string FileSystem,
    [property: JsonRequired] long CapacityBytes,
    long UsedBytes,
    [property: JsonRequired] long FreeBytes,
    double UsedPercent)
{
    [JsonIgnore]
    public bool HasValidCapacity => CapacityBytes > 0 && FreeBytes >= 0 && FreeBytes <= CapacityBytes
        && UsedPercent is >= 0 and <= 100;

    // Matches the existing disk-capacity diagnosis: at least 95% used or less than 1 GiB free.
    // Null means the sample is invalid/unknown; this is capacity pressure, not media failure.
    [JsonIgnore]
    public bool? IsLowSpace => DiskSpacePolicy.Classify(null, CapacityBytes, FreeBytes, UsedPercent);
}

public sealed record DiskIoTelemetry(
    bool IsAvailable,
    double? ReadBytesPerSecond,
    double? WriteBytesPerSecond,
    double? AverageLatencyMilliseconds,
    string? UnavailableReason)
{
    // Fixed PDH call metadata only: no counter paths, values or exception text.
    // Old schema-1 telemetry remains readable with an empty diagnostic list.
    public IReadOnlyList<DiskIoCounterDiagnostic> Diagnostics { get; init; } = [];
}

public enum DiskIoDiagnosticStage
{
    OpenQuery,
    AddCounter,
    FirstSample,
    SecondSample,
    FormatValue,
    CloseQuery
}

public enum DiskIoDiagnosticCounter { None, Read, Write, Latency }

public sealed record DiskIoCounterDiagnostic(
    DiskIoDiagnosticStage Stage,
    DiskIoDiagnosticCounter Counter,
    uint Status,
    uint? DataStatus)
{
    // Only meaningful for API-successful, valid/new formatted native values.
    public bool? ValueFinite { get; init; }
}

public sealed record DiskHealthTelemetry(
    string DeviceId,
    string Status,
    string? FailureCode)
{
    // Null on older retained telemetry. A diagnostic requires an actual observation time.
    public DateTimeOffset? ObservedAtUtc { get; init; }
}
