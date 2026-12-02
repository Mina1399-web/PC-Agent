namespace HostAgent.Core.Models.Telemetry;

public enum NetworkProbeCorrelationStatus
{
    NotApplicable = 0,
    Matched = 1,
    Unmatched = 2,
    Ambiguous = 3,
    Unavailable = 4
}

public sealed record NetworkProbeAdapterCorrelation(
    NetworkProbeKind? ProbeKind,
    string? Target,
    NetworkProbeCorrelationStatus Status,
    string? AdapterId,
    string Reason);

public static class NetworkTelemetryCorrelation
{
    public static IReadOnlyList<NetworkProbeAdapterCorrelation> BindProbes(
        NetworkTelemetry telemetry)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        var adapterRows = (telemetry.Adapters ?? Array.Empty<NetworkAdapterTelemetry>())
            .OfType<NetworkAdapterTelemetry>()
            .ToArray();
        var duplicateAdapterIds = adapterRows
            .Where(static adapter => !string.IsNullOrWhiteSpace(adapter.AdapterId))
            .GroupBy(static adapter => adapter.AdapterId, StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var adapterGateways = adapterRows
            .SelectMany(adapter => (adapter.Gateways ?? Array.Empty<string>())
                .OfType<string>()
                .Where(static gateway => !string.IsNullOrWhiteSpace(gateway))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(gateway => (
                    Gateway: gateway,
                    AdapterId: adapter.AdapterId,
                    IsUp: string.Equals(adapter.Status, "Up", StringComparison.OrdinalIgnoreCase))))
            .ToArray();
        var gatewayAdapters = adapterGateways
            .Where(static item => item.IsUp)
            .GroupBy(static item => item.Gateway, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group => group
                    .Select(static item => (item.Gateway, item.AdapterId))
                    .ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var inactiveGateways = adapterGateways
            .Where(static item => !item.IsUp)
            .Select(static item => item.Gateway)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return (telemetry.Probes ?? Array.Empty<NetworkProbeResult>())
            .Select(probe => probe is null
                ? new NetworkProbeAdapterCorrelation(
                    null,
                    null,
                    NetworkProbeCorrelationStatus.Unavailable,
                    null,
                    "probe_null")
                : Correlate(probe, gatewayAdapters, inactiveGateways, duplicateAdapterIds))
            .ToArray();
    }

    private static NetworkProbeAdapterCorrelation Correlate(
        NetworkProbeResult probe,
        IReadOnlyDictionary<string, (string Gateway, string AdapterId)[]> gatewayAdapters,
        IReadOnlySet<string> inactiveGateways,
        IReadOnlySet<string> duplicateAdapterIds)
    {
        if (probe.Kind != NetworkProbeKind.Gateway)
        {
            return new(
                probe.Kind,
                probe.Target,
                NetworkProbeCorrelationStatus.NotApplicable,
                null,
                "probe_kind_has_no_adapter_identity");
        }

        if (string.IsNullOrWhiteSpace(probe.Target)
            || probe.Status != NetworkProbeStatus.Succeeded)
        {
            return new(
                probe.Kind,
                probe.Target,
                NetworkProbeCorrelationStatus.Unavailable,
                null,
                "gateway_probe_unavailable");
        }

        if (!gatewayAdapters.TryGetValue(probe.Target, out var adapterIds))
        {
            return new(
                probe.Kind,
                probe.Target,
                NetworkProbeCorrelationStatus.Unmatched,
                null,
                inactiveGateways.Contains(probe.Target)
                    ? "gateway_observed_only_on_inactive_adapter"
                    : "gateway_not_observed_on_adapter");
        }

        var distinctAdapterIds = adapterIds
            .Select(static item => item.AdapterId)
            .Where(static adapterId => !string.IsNullOrWhiteSpace(adapterId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var duplicateAdapterId = adapterIds
            .GroupBy(static item => item.AdapterId, StringComparer.OrdinalIgnoreCase)
            .Any(static group => group.Count() > 1);

        if (duplicateAdapterId
            || adapterIds.Any(static item => string.IsNullOrWhiteSpace(item.AdapterId))
            || adapterIds.Any(item => duplicateAdapterIds.Contains(item.AdapterId)))
        {
            return new(
                probe.Kind,
                probe.Target,
                NetworkProbeCorrelationStatus.Ambiguous,
                null,
                "gateway_adapter_identity_ambiguous");
        }

        return distinctAdapterIds.Length switch
        {
            1 => new(
                probe.Kind,
                probe.Target,
                NetworkProbeCorrelationStatus.Matched,
                distinctAdapterIds[0],
                "gateway_matches_one_adapter"),
            _ => new(
                probe.Kind,
                probe.Target,
                NetworkProbeCorrelationStatus.Ambiguous,
                null,
                "gateway_matches_multiple_adapters")
        };
    }
}
