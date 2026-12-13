using HostAgent.Core.Contracts;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Security;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HostAgent.Service;

public sealed partial class DashboardDispatcher
{
    private const int NetworkAdapterLimit = ViewNetworkDiagnostics.MaximumAdapterCount;
    private WindowsNetworkInterfaceRateReader _networkInterfaceRateReader = new();

    internal DashboardDispatcher(IHostAgentStore store, ServiceConfiguration configuration,
        AgentRuntimeHealth health, TimeProvider clock, WindowsNetworkInterfaceRateReader networkInterfaceRateReader)
        : this(store, configuration, health, clock)
    {
        _networkInterfaceRateReader = networkInterfaceRateReader;
    }

    private async ValueTask<ViewNetworkDiagnostics> ReadNetworkDiagnostics(DateTimeOffset now, CancellationToken token)
    {
        var sample = await Latest<NetworkTelemetry>("network", now, token);
        var configuration = sample.Describe("network");
        var adapters = sample.Value?.Adapters;
        var adapterLimitReached = (adapters is not null && adapters.Count > NetworkAdapterLimit)
            || sample.HasWarning("network_adapter_list_truncated");
        var rows = new List<ViewNetworkAdapter>(NetworkAdapterLimit);
        if (adapters is not null)
        {
            foreach (var adapter in adapters.Take(NetworkAdapterLimit))
            {
                if (adapter is null)
                {
                    configuration = configuration with { Status = "partial", Reason = "incomplete_sample" };
                    continue;
                }

                var status = Enum.TryParse<OperationalStatus>(adapter.Status, out var parsed) && Enum.IsDefined(parsed)
                    ? parsed : OperationalStatus.Unknown;
                var gateways = CountAddressFamilies(adapter.Gateways);
                var dns = CountAddressFamilies(adapter.DnsServers);
                if (status == OperationalStatus.Unknown || gateways.Ipv4 is null || dns.Ipv4 is null)
                    configuration = configuration with { Status = "partial", Reason = "incomplete_sample" };
                rows.Add(new(status.ToString(), adapter.Gateways?.Count, adapter.DnsServers?.Count)
                {
                    AdapterId = string.IsNullOrWhiteSpace(adapter.AdapterId) ? null : adapter.AdapterId,
                    Ipv4GatewayCount = gateways.Ipv4,
                    Ipv6GatewayCount = gateways.Ipv6,
                    Ipv4DnsCount = dns.Ipv4,
                    Ipv6DnsCount = dns.Ipv6
                });
            }
            if (adapterLimitReached)
                configuration = configuration with { Status = "partial", Reason = "incomplete_sample" };
            if (sample.HasWarning("some_network_adapter_details_access_denied"))
                configuration = configuration with { Status = "partial", Reason = "access_denied" };
            else if (sample.HasWarning("network_adapter_list_truncated")
                || sample.HasWarning("network_adapter_addresses_truncated"))
                configuration = configuration with { Status = "partial", Reason = "incomplete_sample" };
        }
        else if (sample.Value is not null)
        {
            configuration = configuration with { Status = "unknown", Reason = "missing_sample" };
        }

        var rateReport = _networkInterfaceRateReader.Read();
        var rates = rateReport.Interfaces.Select(rate => new ViewNetworkInterfaceRate(
            string.IsNullOrWhiteSpace(rate.Name) ? null : rate.Name,
            rate.Status.ToString(), rate.ObservedAtUtc, rate.Interval,
            rate.ReceivedBytesPerSecond, rate.SentBytesPerSecond, rate.Reason)
        {
            AdapterId = rate.AdapterId?.ToString("D"),
            InterfaceIndex = rate.InterfaceIndex
        }).ToArray();

        return new ViewNetworkDiagnostics(configuration, rows, adapterLimitReached,
            Enum.GetValues<NetworkProbeKind>().Select(kind => NetworkProbe(sample, kind)).ToArray())
        {
            RateState = new(NetworkInterfaceRateReport.Source, rateReport.ObservedAtUtc,
                rateReport.Status, rateReport.Reason),
            Rates = rates,
            RateIdentityScope = NetworkInterfaceRateReport.IdentityScope
        };
    }

    private static (int? Ipv4, int? Ipv6) CountAddressFamilies(IReadOnlyList<string>? addresses)
    {
        if (addresses is null) return default;

        var ipv4 = 0;
        var ipv6 = 0;
        foreach (var text in addresses)
        {
            // A malformed entry makes the split uncertain, even when some entries can be parsed.
            if (text is null || text.Contains('[') || !IPAddress.TryParse(text, out var address))
                return default;

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                // The collector stores dotted decimal, so abbreviated or non-decimal forms are ambiguous here.
                if (text != address.ToString()) return default;
                ipv4++;
            }
            else if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                ipv6++;
            }
            else
            {
                return default;
            }
        }

        return (ipv4, ipv6);
    }

    private static ViewNetworkDiagnosticProbe NetworkProbe(SourceSample<NetworkTelemetry> sample, NetworkProbeKind kind)
    {
        var source = kind == NetworkProbeKind.DnsResolution ? "DNS" : "ICMP";
        var state = sample.Describe(source);
        ViewNetworkDiagnosticProbe Result(ViewDataState data, double? milliseconds = null, double? loss = null) =>
            new(kind.ToString(), data, milliseconds, loss);

        if (sample.Value is null) return Result(state);
        var matches = sample.Value.Probes?.Where(item => item?.Kind == kind).Take(2).ToArray();
        if (matches is not [var probe] || probe is null)
            return Result(state with { Status = "unknown", Reason = matches?.Length > 1 ? "invalid_sample" : "missing_sample" });

        if (probe.Status == NetworkProbeStatus.Succeeded)
        {
            var elapsed = probe.LatencyMilliseconds is >= 0 and < double.PositiveInfinity ? probe.LatencyMilliseconds : null;
            var loss = kind != NetworkProbeKind.DnsResolution && probe.PacketLossPercent is >= 0 and < 100
                ? probe.PacketLossPercent : null;
            if (elapsed is null || (kind != NetworkProbeKind.DnsResolution && loss is null))
                return Result(state with { Status = "partial", Reason = "invalid_sample" }, elapsed, loss);
            return Result(state with { Status = loss > 0 ? "partial" : "available", Reason = loss > 0 ? "response_loss" : null },
                elapsed, loss);
        }

        var reason = probe.FailureCode switch
        {
            "network_probes_disabled" => "probe_disabled",
            "gateway_not_configured" => "gateway_missing",
            "access_denied" or "network_adapters_access_denied" => "access_denied",
            "invalid_ip_address" => "invalid_sample",
            _ when probe.Status == NetworkProbeStatus.TimedOut => "read_timeout",
            _ => "collector_unavailable"
        };
        var measuredLoss = kind != NetworkProbeKind.DnsResolution
            && probe.Status is (NetworkProbeStatus.Failed or NetworkProbeStatus.TimedOut)
            && probe.PacketLossPercent == 100 ? probe.PacketLossPercent : null;
        return Result(state with { Status = Enum.IsDefined(probe.Status) ? "unavailable" : "unknown", Reason = reason },
            loss: measuredLoss);
    }
}
