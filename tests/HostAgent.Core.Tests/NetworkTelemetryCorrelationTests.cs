using HostAgent.Core.Models.Telemetry;
using Xunit;

namespace HostAgent.Core.Tests;

public sealed class NetworkTelemetryCorrelationTests
{
    [Fact]
    public void Gateway_probe_matches_only_the_adapter_that_advertises_the_gateway()
    {
        var telemetry = new NetworkTelemetry(
        [
            new("adapter-a", "Ethernet", "Ethernet", "Up", [], ["192.0.2.1"], []),
            new("adapter-b", "Wi-Fi", "Wi-Fi", "Up", [], ["192.0.2.254"], [])
        ],
        [
            new(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 1, 0, null)
        ]);

        var correlation = Assert.Single(NetworkTelemetryCorrelation.BindProbes(telemetry));

        Assert.Equal(NetworkProbeCorrelationStatus.Matched, correlation.Status);
        Assert.Equal("adapter-a", correlation.AdapterId);
        Assert.Equal("gateway_matches_one_adapter", correlation.Reason);
    }

    [Fact]
    public void Unknown_or_ambiguous_gateway_never_invents_an_adapter_identity()
    {
        var telemetry = new NetworkTelemetry(
        [
            new("adapter-a", "Ethernet", "Ethernet", "Up", [], ["192.0.2.1"], []),
            new("adapter-b", "Wi-Fi", "Wi-Fi", "Up", [], ["192.0.2.1"], [])
        ],
        [
            new(NetworkProbeKind.Gateway, "192.0.2.99", NetworkProbeStatus.Failed,
                TimeSpan.Zero, null, 100, "probe_failed"),
            new(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 1, 0, null)
        ]);

        var correlations = NetworkTelemetryCorrelation.BindProbes(telemetry);

        Assert.Equal(NetworkProbeCorrelationStatus.Unavailable, correlations[0].Status);
        Assert.Null(correlations[0].AdapterId);
        Assert.Equal(NetworkProbeCorrelationStatus.Ambiguous, correlations[1].Status);
        Assert.Null(correlations[1].AdapterId);
    }

    [Fact]
    public void Gateway_probe_ignores_down_adapters()
    {
        var telemetry = new NetworkTelemetry(
        [
            new("down", "Ethernet", "Ethernet", "Down", [], ["192.0.2.1"], []),
            new("up", "Wi-Fi", "Wi-Fi", "Up", [], ["192.0.2.2"], [])
        ],
        [
            new(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 1, 0, null)
        ]);

        var correlation = Assert.Single(NetworkTelemetryCorrelation.BindProbes(telemetry));

        Assert.Equal(NetworkProbeCorrelationStatus.Unmatched, correlation.Status);
        Assert.Null(correlation.AdapterId);
    }

    [Fact]
    public void Shared_gateway_matches_the_up_adapter_only()
    {
        var telemetry = new NetworkTelemetry(
        [
            new("down", "Ethernet", "Ethernet", "Down", [], ["192.0.2.1"], []),
            new("up", "Wi-Fi", "Wi-Fi", "Up", [], ["192.0.2.1"], [])
        ],
        [
            new(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 1, 0, null)
        ]);

        var correlation = Assert.Single(NetworkTelemetryCorrelation.BindProbes(telemetry));

        Assert.Equal(NetworkProbeCorrelationStatus.Matched, correlation.Status);
        Assert.Equal("up", correlation.AdapterId);
    }

    [Fact]
    public void Gateway_observed_only_on_down_adapter_has_distinct_reason()
    {
        var telemetry = new NetworkTelemetry(
        [
            new("down", "Ethernet", "Ethernet", "Down", [], ["192.0.2.1"], [])
        ],
        [
            new(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 1, 0, null)
        ]);

        var correlation = Assert.Single(NetworkTelemetryCorrelation.BindProbes(telemetry));

        Assert.Equal(NetworkProbeCorrelationStatus.Unmatched, correlation.Status);
        Assert.Equal("gateway_observed_only_on_inactive_adapter", correlation.Reason);
    }

    [Fact]
    public void Duplicate_adapter_id_is_ambiguous()
    {
        var telemetry = new NetworkTelemetry(
        [
            new("duplicate", "Ethernet", "Ethernet", "Up", [], ["192.0.2.1"], []),
            new("duplicate", "Wi-Fi", "Wi-Fi", "Up", [], ["192.0.2.1"], [])
        ],
        [
            new(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 1, 0, null)
        ]);

        var correlation = Assert.Single(NetworkTelemetryCorrelation.BindProbes(telemetry));

        Assert.Equal(NetworkProbeCorrelationStatus.Ambiguous, correlation.Status);
        Assert.Null(correlation.AdapterId);
    }

    [Fact]
    public void One_adapter_row_with_multiple_gateways_remains_matched()
    {
        var telemetry = new NetworkTelemetry(
        [
            new("duplicate", "Ethernet", "Ethernet", "Up", [], ["192.0.2.1", "192.0.2.2"], [])
        ],
        [
            new(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 1, 0, null)
        ]);

        var correlation = Assert.Single(NetworkTelemetryCorrelation.BindProbes(telemetry));

        Assert.Equal(NetworkProbeCorrelationStatus.Matched, correlation.Status);
        Assert.Equal("duplicate", correlation.AdapterId);
    }

    [Fact]
    public void Duplicate_adapter_rows_sharing_id_are_ambiguous_even_when_one_is_down()
    {
        var telemetry = new NetworkTelemetry(
        [
            new("duplicate", "Ethernet", "Ethernet", "Down", [], ["192.0.2.1"], []),
            new("duplicate", "Wi-Fi", "Wi-Fi", "Up", [], ["192.0.2.2"], [])
        ],
        [
            new(NetworkProbeKind.Gateway, "192.0.2.2", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 1, 0, null)
        ]);

        var correlation = Assert.Single(NetworkTelemetryCorrelation.BindProbes(telemetry));

        Assert.Equal(NetworkProbeCorrelationStatus.Ambiguous, correlation.Status);
        Assert.Null(correlation.AdapterId);
    }

    [Fact]
    public void Duplicate_gateway_entries_on_one_adapter_are_not_ambiguous()
    {
        var telemetry = new NetworkTelemetry(
        [
            new("adapter-a", "Ethernet", "Ethernet", "Up", [],
                ["192.0.2.1", "192.0.2.1"], [])
        ],
        [
            new(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 1, 0, null)
        ]);

        var correlation = Assert.Single(NetworkTelemetryCorrelation.BindProbes(telemetry));

        Assert.Equal(NetworkProbeCorrelationStatus.Matched, correlation.Status);
        Assert.Equal("adapter-a", correlation.AdapterId);
    }

    [Fact]
    public void Gateway_matching_is_case_insensitive()
    {
        var telemetry = new NetworkTelemetry(
        [
            new("adapter-a", "Ethernet", "Ethernet", "Up", [], ["FE80::1"], [])
        ],
        [
            new(NetworkProbeKind.Gateway, "fe80::1", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 1, 0, null)
        ]);

        var correlation = Assert.Single(NetworkTelemetryCorrelation.BindProbes(telemetry));

        Assert.Equal(NetworkProbeCorrelationStatus.Matched, correlation.Status);
        Assert.Equal("adapter-a", correlation.AdapterId);
    }

    [Theory]
    [InlineData("", NetworkProbeStatus.Unavailable)]
    [InlineData("192.0.2.1", NetworkProbeStatus.Failed)]
    [InlineData("192.0.2.1", NetworkProbeStatus.TimedOut)]
    public void Unavailable_gateway_probe_is_not_reported_as_unmatched(
        string target,
        NetworkProbeStatus status)
    {
        var telemetry = new NetworkTelemetry(
        [
            new("adapter-a", "Ethernet", "Ethernet", "Up", [], ["192.0.2.1"], [])
        ],
        [
            new(NetworkProbeKind.Gateway, target, status,
                TimeSpan.Zero, null, null, "probe_unavailable")
        ]);

        var correlation = Assert.Single(NetworkTelemetryCorrelation.BindProbes(telemetry));

        Assert.Equal(NetworkProbeCorrelationStatus.Unavailable, correlation.Status);
        Assert.Null(correlation.AdapterId);
        Assert.Equal("gateway_probe_unavailable", correlation.Reason);
    }

    [Fact]
    public void Null_collections_are_empty()
    {
        var telemetry = new NetworkTelemetry(null!, null!);

        Assert.Empty(NetworkTelemetryCorrelation.BindProbes(telemetry));
    }

    [Fact]
    public void Null_elements_do_not_break_correlation()
    {
        var telemetry = new NetworkTelemetry(
            new NetworkAdapterTelemetry[]
            {
                null!,
                new("no-gateway", "Ethernet", "Ethernet", "Up", [], null!, []),
                new("adapter-a", "Ethernet", "Ethernet", "Up", [], ["192.0.2.1", null!], [])
            },
            new NetworkProbeResult[] { null!, new(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Succeeded, TimeSpan.Zero, 1, 0, null) });

        var correlations = NetworkTelemetryCorrelation.BindProbes(telemetry);

        Assert.Equal(2, correlations.Count);
        Assert.Equal(NetworkProbeCorrelationStatus.Unavailable, correlations[0].Status);
        Assert.Null(correlations[0].ProbeKind);
        Assert.Equal("probe_null", correlations[0].Reason);
        Assert.Equal(NetworkProbeCorrelationStatus.Matched, correlations[1].Status);
        Assert.Equal("adapter-a", correlations[1].AdapterId);
    }

    [Fact]
    public void Non_gateway_probes_remain_unbound()
    {
        var telemetry = new NetworkTelemetry(
            [],
        [
            new(NetworkProbeKind.InternetIp, "1.1.1.1", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 2, 0, null),
            new(NetworkProbeKind.DnsResolution, "example.com", NetworkProbeStatus.Succeeded,
                TimeSpan.Zero, 3, null, null)
        ]);

        var correlations = NetworkTelemetryCorrelation.BindProbes(telemetry);

        Assert.All(correlations, correlation =>
        {
            Assert.Equal(NetworkProbeCorrelationStatus.NotApplicable, correlation.Status);
            Assert.Null(correlation.AdapterId);
            Assert.Equal("probe_kind_has_no_adapter_identity", correlation.Reason);
        });
    }
}
