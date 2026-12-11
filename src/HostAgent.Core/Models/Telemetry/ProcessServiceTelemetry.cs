namespace HostAgent.Core.Models.Telemetry;

public sealed record ProcessServiceTelemetry(
    IReadOnlyList<ProcessTelemetry> Processes,
    IReadOnlyList<ServiceTelemetry> Services,
    IReadOnlyList<ServiceStateChange> ServiceChanges)
{
    // This metadata is deliberately separate from process-list health: process paths may be
    // denied while the service catalog itself was still read completely.
    public ServiceStateCoverage? ServiceCoverage { get; init; }
}

public sealed record ServiceStateCoverage(
    string Source,
    DateTimeOffset SampledAtUtc,
    bool CatalogComplete,
    bool ChangeWindowContinuous,
    DateTimeOffset? ChangeWindowFromUtc,
    DateTimeOffset? ChangeWindowThroughUtc,
    int ServicesEnumerated,
    string? Reason)
{
    public const string ServiceControllerSource = "System.ServiceProcess.ServiceController";
    public static readonly TimeSpan MaximumSampleGap = TimeSpan.FromMinutes(2);
}

public sealed record ProcessTelemetry(
    int ProcessId,
    string ProcessName,
    string? ExecutablePath,
    double? CpuUsagePercent,
    long? MemoryBytes,
    DateTimeOffset? StartedAtUtc)
{
    // Older snapshots predate the single-handle CPU identity check.
    public bool CpuIdentityVerified { get; init; }
}

public enum HostServiceStatus
{
    Unknown,
    Stopped,
    StartPending,
    StopPending,
    Running,
    ContinuePending,
    PausePending,
    Paused
}

public enum HostServiceStartMode
{
    Unknown,
    Automatic,
    Manual,
    Disabled,
    Boot,
    System
}

public sealed record ServiceTelemetry(
    string ServiceName,
    string DisplayName,
    HostServiceStatus Status,
    HostServiceStartMode StartMode = HostServiceStartMode.Unknown,
    bool? HasTriggers = null);

public sealed record ServiceStateChange(
    string ServiceName,
    HostServiceStatus PreviousStatus,
    HostServiceStatus CurrentStatus,
    DateTimeOffset ObservedAtUtc);
