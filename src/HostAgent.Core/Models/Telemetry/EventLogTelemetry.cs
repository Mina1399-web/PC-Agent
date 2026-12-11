namespace HostAgent.Core.Models.Telemetry;

public sealed record EventLogTelemetry(
    DateTimeOffset CollectedAtUtc,
    IReadOnlyList<EventLogEntryMetadata> Events,
    IReadOnlyList<CollectorCheckpoint> Checkpoints) : ICheckpointedTelemetry
{
    public SystemServiceEventCoverage? SystemServiceCoverage { get; init; }
}

public sealed record SystemServiceEventCoverage(
    string Source,
    string State,
    DateTimeOffset? CoveredFromUtc,
    DateTimeOffset? CoveredThroughUtc,
    string? Reason)
{
    // The existing collector query covers Windows warning/error/critical records from System,
    // including the SCM 7031/7034 events used by the service-failure diagnosis.
    public const string SystemSource = "Windows.EventLog.System.Level1To3";
    public const string Complete = "complete";
    public const string Incomplete = "incomplete";
}

public sealed record EventLogEntryMetadata(
    string LogName,
    string Provider,
    long? RecordId,
    int EventId,
    string Level,
    DateTimeOffset? OccurredAtUtc,
    string MachineName)
{
    public string? AffectedServiceName { get; init; }
    public string? EventFingerprint { get; init; }
    public uint? BugCheckCode { get; init; }
    public IReadOnlyList<ulong> BugCheckParameters { get; init; } = [];
    public string? CrashDumpFileName { get; init; }
}
