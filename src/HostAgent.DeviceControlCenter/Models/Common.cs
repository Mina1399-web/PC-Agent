namespace HostAgent.DeviceControlCenter.Models;

public enum DeviceStatus
{
    Available,
    Partial,
    NotSupported,
    Unavailable,
    Stale,
    Error,
}

public enum IssueSeverity
{
    Info,
    Warning,
    Error,
}

public enum CapabilityState
{
    Supported,
    NotSupported,
    Unknown,
}

public sealed record DeviceIdentity(string Kind, string StableId, string? ContainerId = null)
{
    public override string ToString() => $"{Kind}|{StableId}";
}

public sealed record DeviceIssue(string Code, IssueSeverity Severity, string? TargetId = null, bool IsBlocking = false);

public abstract record DeviceRecord
{
    public required DeviceIdentity Identity { get; init; }

    public required string DisplayName { get; init; }

    public required DeviceStatus Status { get; init; }

    public required DateTimeOffset MeasuredAt { get; init; }

    public required string Source { get; init; }

    public string? IdentityFingerprint { get; init; }

    public string? LimitationCode { get; init; }

    public IReadOnlyList<DeviceIssue> Issues { get; init; } = [];
}

public enum OperationOutcome
{
    Accepted,
    Confirmed,
    Rejected,
    Failed,
    Unsupported,
    StaleIdentity,
    Cancelled,
    ReadbackFailed,
    ConfirmationRequired,
    SimulationBlocked,
}

public sealed record OperationResult(
    OperationOutcome Outcome,
    string ActionCode,
    string? TargetId,
    DateTimeOffset Timestamp,
    string? MessageCode = null,
    string? Detail = null,
    string? ReadbackSummary = null)
{
    public bool SystemMayHaveChanged { get; init; }

    public bool IsConfirmed => Outcome == OperationOutcome.Confirmed;

    public bool IsAccepted => Outcome is OperationOutcome.Accepted or OperationOutcome.Confirmed;

    public bool IsSuccess => IsAccepted;
}
