namespace HostAgent.Core.Models.Telemetry;

/// <summary>One unaggregated Windows GPU Engine counter instance.</summary>
public sealed record GpuEngineUtilization(
    string ProviderKey,
    string State,
    string? Reason,
    double? UtilizationPercent);

/// <summary>
/// A bounded snapshot of exact GPU Engine provider instances. Values are per
/// engine and are deliberately not combined into adapter or host totals.
/// </summary>
public sealed record GpuEngineTelemetry(
    string Source,
    string State,
    DateTimeOffset? ObservedAtUtc,
    string? Reason,
    IReadOnlyList<GpuEngineUtilization> Engines)
{
    public const string SourceName = @"PDH \GPU Engine(*)\Utilization Percentage";
}
