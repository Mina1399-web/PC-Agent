using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using HostAgent.Core.Contracts;
using HostAgent.Core.Models.Telemetry;

namespace HostAgent.Infrastructure.Collectors;

public sealed class WindowsNetworkCollector(bool enableProbes=false) : ITelemetryCollector<NetworkTelemetry>
{
    public const int MaximumAdapters = 64;
    public const int MaximumAddressesPerAdapter = 128;
    private const string InternetProbeAddress = "1.1.1.1";
    private const string DnsProbeHost = "example.com";
    private static readonly TimeSpan PingTimeout = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan DnsTimeout = TimeSpan.FromSeconds(2);
    private const int DiagnosticProbeCount = 3;

    public string CollectorId => "network";

    public async ValueTask<CollectorResult<NetworkTelemetry>> CollectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var warnings = new List<string>();
        IReadOnlyList<NetworkAdapterTelemetry> adapters;
        try
        {
            adapters = ReadAdapters(warnings);
        }
        catch (NetworkInformationException error)
        {
            return CollectorResult<NetworkTelemetry>.Unavailable(CollectorId, now,
                error.ErrorCode == 5 ? "network_adapters_access_denied" : "network_adapters_unavailable");
        }

        var probes = new List<NetworkProbeResult>();
        if(!enableProbes)
        {
            foreach(var kind in new[]{NetworkProbeKind.Gateway,NetworkProbeKind.InternetIp,NetworkProbeKind.DnsResolution})
                probes.Add(new(kind,string.Empty,NetworkProbeStatus.Unavailable,TimeSpan.Zero,null,null,"network_probes_disabled"));
            var local=new NetworkTelemetry(adapters,probes.AsReadOnly());
            return warnings.Count==0
                ? CollectorResult<NetworkTelemetry>.Success(CollectorId,now,local)
                : CollectorResult<NetworkTelemetry>.Partial(CollectorId,now,local,warnings);
        }
        var gateway = adapters.FirstOrDefault(static adapter =>
                string.Equals(adapter.Status, OperationalStatus.Up.ToString(), StringComparison.Ordinal)
                && adapter.Gateways.Count > 0)
            ?.Gateways.FirstOrDefault();

        probes.Add(gateway is null
            ? new NetworkProbeResult(
                NetworkProbeKind.Gateway,
                string.Empty,
                NetworkProbeStatus.Unavailable,
                TimeSpan.Zero,
                null,
                null,
                "gateway_not_configured")
            : await ProbeAddressAsync(
                NetworkProbeKind.Gateway,
                gateway,
                cancellationToken));
        probes.Add(await ProbeAddressAsync(
            NetworkProbeKind.InternetIp,
            InternetProbeAddress,
            cancellationToken));
        probes.Add(await ProbeDnsAsync(DnsProbeHost, cancellationToken));

        var telemetry = new NetworkTelemetry(adapters, probes.AsReadOnly());
        return warnings.Count == 0
            ? CollectorResult<NetworkTelemetry>.Success(CollectorId, now, telemetry)
            : CollectorResult<NetworkTelemetry>.Partial(CollectorId, now, telemetry, warnings);
    }

    private static IReadOnlyList<NetworkAdapterTelemetry> ReadAdapters(ICollection<string> warnings)
    {
        var adapters = new List<NetworkAdapterTelemetry>(MaximumAdapters);
        var adapterListTruncated = false;
        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }
            if (adapters.Count >= MaximumAdapters)
            {
                adapterListTruncated = true;
                continue;
            }

            try
            {
                var properties = networkInterface.GetIPProperties();
                adapters.Add(new NetworkAdapterTelemetry(
                    networkInterface.Id,
                    networkInterface.Name,
                    networkInterface.Description,
                    networkInterface.OperationalStatus.ToString(),
                    LimitAddresses(properties.UnicastAddresses
                        .Select(static address => address.Address.ToString())
                        .Distinct(StringComparer.OrdinalIgnoreCase), warnings),
                    LimitAddresses(properties.GatewayAddresses
                        .Select(static gateway => gateway.Address)
                        .Where(static address => !IPAddress.Any.Equals(address) && !IPAddress.IPv6Any.Equals(address))
                        .Select(static address => address.ToString())
                        .Distinct(StringComparer.OrdinalIgnoreCase), warnings),
                    LimitAddresses(properties.DnsAddresses
                        .Select(static address => address.ToString())
                        .Distinct(StringComparer.OrdinalIgnoreCase), warnings))
                {
                    Ipv4InterfaceIndex = ReadIpv4Index(networkInterface, properties)
                });
            }
            catch (NetworkInformationException error)
            {
                warnings.Add(error.ErrorCode == 5
                    ? "some_network_adapter_details_access_denied" : "some_network_adapter_details_unavailable");
            }
        }

        if (adapterListTruncated)
            warnings.Add("network_adapter_list_truncated");

        return adapters.AsReadOnly();
    }

    private static int? ReadIpv4Index(NetworkInterface adapter, IPInterfaceProperties properties)
    {
        try
        {
            var index = adapter.Supports(NetworkInterfaceComponent.IPv4) ? properties.GetIPv4Properties()?.Index : null;
            return index is > 0 ? index : null;
        }
        catch (NetworkInformationException)
        {
            // An unavailable rate identity does not invalidate the other configuration fields.
            return null;
        }
    }

    internal static IReadOnlyList<string> LimitAddresses(IEnumerable<string> addresses, ICollection<string> warnings)
    {
        var bounded = addresses.Take(MaximumAddressesPerAdapter + 1).ToArray();
        if (bounded.Length <= MaximumAddressesPerAdapter)
            return bounded;

        warnings.Add("network_adapter_addresses_truncated");
        return bounded[..MaximumAddressesPerAdapter];
    }

    private static async ValueTask<NetworkProbeResult> ProbeAddressAsync(
        NetworkProbeKind kind,
        string target,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var attempts = 0;
        var successes = 0;
        var timedOut = 0;
        var failures = 0;
        var latencyTotal = 0d;
        if (!IPAddress.TryParse(target, out var address))
        {
            return new NetworkProbeResult(
                kind,
                target,
                NetworkProbeStatus.Unavailable,
                stopwatch.Elapsed,
                null,
                null,
                "invalid_ip_address");
        }

        for (var index = 0; index < DiagnosticProbeCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attempts++;
            using var ping = new Ping();
            try
            {
                var reply = await ping.SendPingAsync(address, (int)PingTimeout.TotalMilliseconds)
                    .WaitAsync(PingTimeout, cancellationToken);
                if (reply.Status == IPStatus.Success)
                {
                    successes++;
                    latencyTotal += reply.RoundtripTime;
                }
                else if (reply.Status == IPStatus.TimedOut)
                {
                    timedOut++;
                }
            }
            catch (TimeoutException)
            {
                timedOut++;
            }
            catch (PingException)
            {
                failures++;
            }
            catch (SocketException)
            {
                failures++;
            }
        }

        stopwatch.Stop();
        var loss = 100d * (attempts - successes) / attempts;
        var status = successes > 0
            ? NetworkProbeStatus.Succeeded
            : timedOut == attempts
                ? NetworkProbeStatus.TimedOut
                : NetworkProbeStatus.Failed;
        return new NetworkProbeResult(
            kind,
            target,
            status,
            stopwatch.Elapsed,
            successes == 0 ? null : latencyTotal / successes,
            loss,
            successes > 0 ? null : status == NetworkProbeStatus.TimedOut
                ? "probe_timed_out"
                : failures > 0 ? "probe_failed" : "probe_unavailable");
    }

    private static async ValueTask<NetworkProbeResult> ProbeDnsAsync(
        string hostName,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            _ = await Dns.GetHostAddressesAsync(hostName, cancellationToken)
                .WaitAsync(DnsTimeout, cancellationToken);
            stopwatch.Stop();
            return new NetworkProbeResult(
                NetworkProbeKind.DnsResolution,
                hostName,
                NetworkProbeStatus.Succeeded,
                stopwatch.Elapsed,
                stopwatch.Elapsed.TotalMilliseconds,
                null,
                null);
        }
        catch (TimeoutException)
        {
            stopwatch.Stop();
            return new NetworkProbeResult(
                NetworkProbeKind.DnsResolution,
                hostName,
                NetworkProbeStatus.TimedOut,
                stopwatch.Elapsed,
                null,
                null,
                "dns_timed_out");
        }
        catch (SocketException)
        {
            stopwatch.Stop();
            return new NetworkProbeResult(
                NetworkProbeKind.DnsResolution,
                hostName,
                NetworkProbeStatus.Failed,
                stopwatch.Elapsed,
                null,
                null,
                "dns_resolution_failed");
        }
    }
}
