using System.Text.Json;
using System.Net.NetworkInformation;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Service;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class NetworkDiagnosticsTests
{
    private static readonly Guid FirstRateAdapter = new(101, 0, 0, new byte[8]);
    private static readonly Guid SecondRateAdapter = new(102, 0, 0, new byte[8]);
    private const string PrivateValue = "fixture-private-192.0.2.1";
    private const string AdapterIdValue = "adapter-id-001";
    private const string PrivateName = "fixture-private-adapter-name";
    private const string PrivateDescription = "fixture-private-adapter-description";
    private const string PrivateIpv4 = "192.0.2.192";
    private const string PrivateIpv6 = "fe80::a4%27";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly NetworkAdapterTelemetry Adapter =
        new(AdapterIdValue, PrivateName, PrivateDescription, "Up", [PrivateValue],
            [PrivateIpv4, PrivateIpv6], [PrivateIpv6, PrivateIpv4]) { Ipv4InterfaceIndex = 7 };

    [Fact]
    public async Task Network_diagnostics_exposes_passive_interface_rate_report()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var clock = new TestClock();
        long firstReceived = 100, firstSent = 50, secondReceived = 500, secondSent = 300;
        var reader = new WindowsNetworkInterfaceRateReader(clock, () =>
        [
            new(FirstRateAdapter.ToString("D"), 7, OperationalStatus.Up,
                () => new(firstReceived, firstSent)) { Name = "Wi-Fi" },
            new(SecondRateAdapter.ToString("D"), 8, OperationalStatus.Up,
                () => new(secondReceived, secondSent)) { Name = "VPN" }
        ]);
        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), clock, reader);

        var waiting = await Read(fixture, dispatcher);
        Assert.Equal(NetworkInterfaceRateReport.Source, waiting.RateState?.Source);
        Assert.Equal("partial", waiting.RateState?.Status);
        Assert.Equal(2, waiting.Rates?.Count);
        Assert.All(waiting.Rates!, row =>
        {
            Assert.Equal("waiting_for_second_sample", row.Reason);
            Assert.Null(row.ReceivedBytesPerSecond);
            Assert.Null(row.SentBytesPerSecond);
        });

        clock.Advance(TimeSpan.FromSeconds(2));
        firstReceived = 124; firstSent = 66; secondReceived = 700; secondSent = 400;
        var measured = await Read(fixture, dispatcher);

        Assert.Equal("available", measured.RateState?.Status);
        Assert.Collection(measured.Rates!,
            first =>
            {
                Assert.Equal("Wi-Fi", first.Name);
                Assert.Equal(12d, first.ReceivedBytesPerSecond);
                Assert.Equal(8d, first.SentBytesPerSecond);
                Assert.Equal(TimeSpan.FromSeconds(2), first.Interval);
                Assert.Equal(FirstRateAdapter.ToString("D"), first.AdapterId);
            },
            second =>
            {
                Assert.Equal("VPN", second.Name);
                Assert.Equal(100d, second.ReceivedBytesPerSecond);
                Assert.Equal(50d, second.SentBytesPerSecond);
                Assert.Equal(TimeSpan.FromSeconds(2), second.Interval);
                Assert.Equal(SecondRateAdapter.ToString("D"), second.AdapterId);
            });
    }

    [Fact]
    public async Task Network_rates_endpoint_trims_only_rows_to_keep_the_full_admin_frame_bounded()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var clock = new TestClock();
        var adapters = Enumerable.Range(1, 64).Reverse().Select(index => new WindowsNetworkInterfaceRateReader.Adapter(
            new Guid(index, 0, 0, new byte[8]).ToString("D"), index, OperationalStatus.Up,
            () => new(0, 0)) { Name = new string('"', 48) }).ToArray();
        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), clock,
            new WindowsNetworkInterfaceRateReader(clock, () => adapters));

        var bytes = await dispatcher.DispatchAsync(ViewProtocol.Request("network-rates", new { }), default);

        Assert.InRange(bytes.Length, 1, 15_360);
        using var frame = System.Text.Json.JsonDocument.Parse(bytes);
        var root = frame.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("network-rates", root.GetProperty("code").GetString());
        var data = root.GetProperty("data");
        Assert.Equal("partial", data.GetProperty("status").GetString());
        Assert.Equal("response_limit", data.GetProperty("reason").GetString());
        Assert.True(data.GetProperty("truncated").GetBoolean());
        Assert.True(data.GetProperty("omitted").GetInt32() > 0);
        Assert.Equal(64, data.GetProperty("rows").GetArrayLength() + data.GetProperty("omitted").GetInt32());
        var typed = JsonSerializer.Deserialize<ViewNetworkRatesReport>(data.GetRawText());
        Assert.NotNull(typed);
        Assert.Equal(data.GetProperty("rows").GetArrayLength(), typed.Rows.Count);
        Assert.Equal(data.GetProperty("omitted").GetInt32(), typed.OmittedCount);
        Assert.Equal(Enumerable.Range(1, typed.Rows.Count), typed.Rows.Select(row => row.InterfaceIndex!.Value));
        Assert.All(data.GetProperty("rows").EnumerateArray(), row =>
        {
            Assert.True(row.TryGetProperty("id", out _));
            Assert.True(row.TryGetProperty("if", out _));
        });
    }

    [Fact]
    public async Task Legacy_combined_overflow_preserves_configuration_and_probes_and_omits_only_rate_rows()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var clock = new FixedClock();
        var adapterIds = Enumerable.Range(1, ViewNetworkDiagnostics.MaximumAdapterCount)
            .Select(index => new Guid(index, 0, 0, new byte[8]).ToString("D")).ToArray();
        var inventory = adapterIds.Select((id, index) => Adapter with { AdapterId = id, Ipv4InterfaceIndex = index + 1 }).ToArray();
        await Save(fixture, Now, new NetworkTelemetry(inventory,
        [
            new(NetworkProbeKind.Gateway, PrivateValue, NetworkProbeStatus.Succeeded, TimeSpan.Zero, 0, 0, null),
            new(NetworkProbeKind.InternetIp, PrivateValue, NetworkProbeStatus.Unavailable, TimeSpan.Zero, null, null, "network_probes_disabled"),
            new(NetworkProbeKind.DnsResolution, PrivateValue, NetworkProbeStatus.TimedOut, TimeSpan.Zero, null, null, "dns_timed_out")
        ]));
        var reader = new WindowsNetworkInterfaceRateReader(clock, () => adapterIds.Select((id, index) =>
            new WindowsNetworkInterfaceRateReader.Adapter(id, index + 1, OperationalStatus.Up, () => new(0, 0))
                { Name = new string('"', 48) }).ToArray());
        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), clock, reader);

        var bytes = await dispatcher.DispatchAsync(ViewProtocol.Request("network-diagnostics", new { }), default);
        Assert.InRange(bytes.Length, 1, HelperProtocol.MaximumFrameBytes);
        using var frame = JsonDocument.Parse(bytes);
        Assert.True(frame.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("network-diagnostics", frame.RootElement.GetProperty("code").GetString());
        var report = Assert.IsType<ViewNetworkDiagnostics>(frame.RootElement.GetProperty("data").Deserialize<ViewNetworkDiagnostics>());
        Assert.Equal(new ViewDataState("network", Now, "available", null), report.Configuration);
        Assert.False(report.AdapterLimitReached);
        Assert.Equal(adapterIds, report.Adapters.Select(adapter => adapter.AdapterId));
        Assert.All(report.Adapters, adapter =>
        {
            Assert.Equal(2, adapter.GatewayCount);
            Assert.Equal(2, adapter.DnsCount);
        });
        Assert.Collection(report.Probes,
            gateway => { Assert.Equal("available", gateway.State.Status); Assert.Equal(0d, gateway.Milliseconds); },
            internet => Assert.Equal("probe_disabled", internet.State.Reason),
            dns => Assert.Equal("read_timeout", dns.State.Reason));
        Assert.Equal("partial", report.RateState?.Status);
        Assert.Equal("response_limit", report.RateState?.Reason);
        Assert.True(report.RateTruncated);
        Assert.True(report.RateOmittedCount > 0);
        Assert.NotEmpty(report.Rates!);
        Assert.Equal(adapterIds.Length, report.Rates!.Count + report.RateOmittedCount);
        Assert.Equal(adapterIds.Take(report.Rates.Count), report.Rates.Select(row => row.AdapterId));
    }

    [Fact]
    public async Task Split_network_diagnostics_skips_rate_reader_until_one_rates_request()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var clock = new TestClock();
        await Save(fixture, Now, new NetworkTelemetry(
            [Adapter with { AdapterId = FirstRateAdapter.ToString("B") }, Adapter], []));
        var enumerations = 0;
        var reader = new WindowsNetworkInterfaceRateReader(clock, () =>
        {
            enumerations++;
            return [new(FirstRateAdapter.ToString("D"), 7, OperationalStatus.Up, () => new(0, 0))];
        });
        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), clock, reader);

        using var diagnostics = System.Text.Json.JsonDocument.Parse(await dispatcher.DispatchAsync(
            ViewProtocol.Request("network-diagnostics", new { includeRates = false }), default));
        Assert.Equal(0, enumerations);
        var data = diagnostics.RootElement.GetProperty("data");
        Assert.False(data.TryGetProperty(nameof(ViewNetworkDiagnostics.Rates), out _));
        Assert.False(data.TryGetProperty(nameof(ViewNetworkDiagnostics.RateState), out _));
        Assert.False(data.TryGetProperty(nameof(ViewNetworkDiagnostics.RateIdentityScope), out _));
        var report = Assert.IsType<ViewNetworkDiagnostics>(data.Deserialize<ViewNetworkDiagnostics>());
        Assert.Collection(report.Adapters,
            adapter => { Assert.Equal(FirstRateAdapter.ToString("D"), adapter.AdapterId); Assert.Equal(7, adapter.InterfaceIndex); },
            adapter => Assert.Null(adapter.AdapterId));

        using var rates = System.Text.Json.JsonDocument.Parse(await dispatcher.DispatchAsync(
            ViewProtocol.Request("network-rates", new { }), default));
        Assert.Equal(1, enumerations);
        Assert.True(rates.RootElement.GetProperty("data").TryGetProperty("rows", out _));
    }

    [Fact]
    public async Task Projection_keeps_all_supported_adapters_without_private_values_or_helper_calls()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, Now, new NetworkTelemetry(Enumerable.Repeat(Adapter, 26).ToArray(),
        [
            new(NetworkProbeKind.Gateway, PrivateValue, NetworkProbeStatus.Succeeded, TimeSpan.Zero, 0, 0, null),
            new(NetworkProbeKind.InternetIp, PrivateValue, NetworkProbeStatus.Succeeded, TimeSpan.Zero, 10, 33.3, null),
            new(NetworkProbeKind.DnsResolution, PrivateValue, NetworkProbeStatus.Succeeded, TimeSpan.Zero, 0, 33.3, null)
        ]));
        var report = await Read(fixture);
        Assert.Equal("available", report.Configuration.Status);
        Assert.False(report.AdapterLimitReached);
        Assert.Equal(26, report.Adapters.Count);
        Assert.All(report.Adapters, row => Assert.Equal(new ViewNetworkAdapter("Up", 2, 2)
        {
            AdapterId = AdapterIdValue,
            Ipv4GatewayCount = 1,
            Ipv6GatewayCount = 1,
            Ipv4DnsCount = 1,
            Ipv6DnsCount = 1
        }, row));
        Assert.Equal(Now, report.Configuration.AtUtc);
        Assert.Collection(report.Probes,
            gateway => { Assert.Equal("available", gateway.State.Status); Assert.Equal(0d, gateway.Milliseconds); Assert.Equal(0d, gateway.PacketLossPercent); },
            internet => { Assert.Equal("partial", internet.State.Status); Assert.Equal("response_loss", internet.State.Reason); Assert.Equal(33.3, internet.PacketLossPercent); },
            dns => { Assert.Equal("DNS", dns.State.Source); Assert.Equal(0d, dns.Milliseconds); Assert.Null(dns.PacketLossPercent); });
        Assert.Equal(0, fixture.Helper.Calls);
        Assert.Throws<InvalidDataException>(() => ViewProtocol.Request("network-diagnostics", new { target = PrivateValue }));
    }

    [Fact]
    public async Task Projection_caps_overflow_at_64_and_preserves_partial_state()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, Now, new NetworkTelemetry(Enumerable.Repeat(Adapter, 65).ToArray(), []));

        var report = await Read(fixture);

        Assert.Equal("partial", report.Configuration.Status);
        Assert.Equal("incomplete_sample", report.Configuration.Reason);
        Assert.True(report.AdapterLimitReached);
        Assert.Equal(ViewNetworkDiagnostics.MaximumAdapterCount, report.Adapters.Count);
    }

    [Fact]
    public async Task Empty_missing_and_invalid_lists_keep_distinct_family_counts()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, Now, new
        {
            Adapters = new object[]
            {
                new { Status = "Up", Gateways = Array.Empty<string>(), DnsServers = Array.Empty<string>() },
                new { Status = "Up", Gateways = new[] { PrivateIpv4 } },
                new { Status = "Up", Gateways = new string?[] { PrivateIpv4, null }, DnsServers = new[] { PrivateIpv6 } },
                new { Status = "Up", Gateways = new[] { PrivateIpv6 }, DnsServers = new[] { PrivateIpv4, "127.1" } }
            }
        });

        var report = await Read(fixture);

        Assert.Equal("partial", report.Configuration.Status);
        Assert.Equal("incomplete_sample", report.Configuration.Reason);
        Assert.Collection(report.Adapters,
            empty => Assert.Equal(new ViewNetworkAdapter("Up", 0, 0)
            {
                Ipv4GatewayCount = 0, Ipv6GatewayCount = 0, Ipv4DnsCount = 0, Ipv6DnsCount = 0
            }, empty),
            missing => Assert.Equal(new ViewNetworkAdapter("Up", 1, null)
            {
                Ipv4GatewayCount = 1, Ipv6GatewayCount = 0
            }, missing),
            nullEntry => Assert.Equal(new ViewNetworkAdapter("Up", 2, 1)
            {
                Ipv4DnsCount = 0, Ipv6DnsCount = 1
            }, nullEntry),
            abbreviated => Assert.Equal(new ViewNetworkAdapter("Up", 1, 2)
            {
                Ipv4GatewayCount = 0, Ipv6GatewayCount = 1
            }, abbreviated));
    }

    [Fact]
    public async Task Partial_collection_keeps_its_scope_even_with_known_row_counts()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, Now, new NetworkTelemetry([Adapter], []), "some_network_adapter_details_access_denied");

        var report = await Read(fixture);

        Assert.Equal("partial", report.Configuration.Status);
        Assert.Equal("access_denied", report.Configuration.Reason);
        var row = Assert.Single(report.Adapters);
        Assert.Equal(AdapterIdValue, row.AdapterId);
        Assert.Equal(1, row.Ipv4DnsCount);
    }

    [Fact]
    public async Task Adapter_truncation_warning_preserves_partial_network_state()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, Now, new NetworkTelemetry([Adapter], []),
            "network_adapter_list_truncated");

        var report = await Read(fixture);

        Assert.Equal("partial", report.Configuration.Status);
        Assert.Equal("incomplete_sample", report.Configuration.Reason);
        Assert.Single(report.Adapters);
    }

    [Fact]
    public async Task Disabled_missing_gateway_and_timeout_keep_distinct_reasons()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, Now, new NetworkTelemetry([],
        [
            new(NetworkProbeKind.Gateway, PrivateValue, NetworkProbeStatus.Unavailable, TimeSpan.Zero, null, null, "gateway_not_configured"),
            new(NetworkProbeKind.InternetIp, PrivateValue, NetworkProbeStatus.Unavailable, TimeSpan.Zero, null, null, "network_probes_disabled"),
            new(NetworkProbeKind.DnsResolution, PrivateValue, NetworkProbeStatus.TimedOut, TimeSpan.Zero, null, null, "dns_timed_out")
        ]));
        var report = await Read(fixture);
        Assert.Equal("available", report.Configuration.Status);
        Assert.Empty(report.Adapters);
        Assert.Equal(new[] { "gateway_missing", "probe_disabled", "read_timeout" }, report.Probes.Select(x => x.State.Reason));
        Assert.All(report.Probes, probe => { Assert.Equal("unavailable", probe.State.Status); Assert.Null(probe.Milliseconds); });
    }

    [Theory]
    [InlineData("legacy", "unknown", "missing_sample")]
    [InlineData("stale", "stale", "sample_expired")]
    [InlineData("future", "unknown", "missing_sample")]
    [InlineData("denied", "unavailable", "access_denied")]
    public async Task Legacy_stale_future_and_newer_failure_do_not_publish_valid_current_data(
        string input, string status, string reason)
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        if (input == "legacy") await Save(fixture, Now, new { });
        else
        {
            var at = input == "future" ? Now.AddMinutes(1) : input == "stale" ? Now.AddMinutes(-4) : Now.AddSeconds(-1);
            await Save(fixture, at, new NetworkTelemetry([Adapter], []));
        }

        if (input == "denied")
            await fixture.Store.SaveServiceHealthAsync(new("network", Now, "Unavailable",
                """{"ErrorCode":"network_adapters_access_denied","Private":"fixture-private-192.0.2.1"}"""), default);

        var report = await Read(fixture);
        Assert.Equal(status, report.Configuration.Status);
        Assert.Equal(reason, report.Configuration.Reason);
        Assert.Empty(report.Adapters);
        Assert.All(report.Probes, probe =>
        {
            Assert.Equal(status, probe.State.Status);
            Assert.Equal(reason, probe.State.Reason);
            Assert.Null(probe.Milliseconds);
            Assert.Null(probe.PacketLossPercent);
        });
        if (input == "denied") Assert.Equal(Now, report.Configuration.AtUtc);
    }

    private static async Task Save(OperatingModeTests.Fixture fixture, DateTimeOffset at, object value,
        params string[] warnings) =>
        await fixture.Store.SaveTelemetrySnapshotAsync(new(Guid.NewGuid(), "network", 1, at,
            JsonSerializer.Serialize(new
            {
                CollectorId = "network",
                Status = (int)(warnings.Length == 0 ? CollectorStatus.Success : CollectorStatus.Partial),
                Value = value,
                Warnings = warnings
            })), default);

    private static Task<ViewNetworkDiagnostics> Read(OperatingModeTests.Fixture fixture) =>
        Read(fixture, new DashboardDispatcher(fixture.Store, new(), new(), new FixedClock()));

    private static async Task<ViewNetworkDiagnostics> Read(OperatingModeTests.Fixture fixture, DashboardDispatcher dispatcher)
    {
        var controller = new DashboardController(async (request, token) =>
        {
            var bytes = await dispatcher.DispatchAsync(request, token);
            Assert.InRange(bytes.Length, 1, HelperProtocol.MaximumFrameBytes);
            var payload = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain(PrivateName, payload);
            Assert.DoesNotContain(PrivateDescription, payload);
            Assert.DoesNotContain(PrivateIpv4, payload);
            Assert.DoesNotContain(PrivateIpv6, payload);
            using var frame = new MemoryStream();
            await HelperProtocol.WriteFrameAsync(frame, bytes, token);
            frame.Position = 0;
            return await HelperProtocol.ReadFrameAsync(frame, token);
        });
        await controller.RefreshAsync(default);
        Assert.Equal("connected", controller.State);
        var diagnostics = await controller.ReadAsync<ViewNetworkDiagnostics>("network-diagnostics", new { }, default);
        Assert.Equal("connected", controller.State);
        return Assert.IsType<ViewNetworkDiagnostics>(diagnostics);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestClock : TimeProvider
    {
        private long _timestamp;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow;
        public override long GetTimestamp() => _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan by)
        {
            _timestamp += by.Ticks;
        }
    }
}
