namespace HostAgent.Core.Models.Telemetry;

public sealed record TelemetrySourceSample<T>(
    DateTimeOffset SampledAtUtc,
    CollectorStatus Status,
    T? Value) where T : class
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
