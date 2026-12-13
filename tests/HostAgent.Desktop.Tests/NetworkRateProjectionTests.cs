using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class NetworkRateProjectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid AdapterId = Guid.Parse("d8fb49dc-55d4-48b3-9309-d64ddff714d5");
    private const string Source = "NetworkInterface.GetIPStatistics";
    private const string Scope = "managed_windows_adapter_guid_and_ipv4_index";

    [Fact]
    public void Rates_are_attached_only_when_guid_and_ipv4_index_match_uniquely()
    {
        var diagnostics = Diagnostics(
            new ViewNetworkAdapter("Up", 1, 1) { AdapterId = AdapterId.ToString("D"), InterfaceIndex = 7 },
            new ViewNetworkAdapter("Up", 0, 0) { AdapterId = Guid.NewGuid().ToString("D"), InterfaceIndex = 8 });
        var batch = new ViewNetworkRatesReport(Source, Scope, Now, "available", null, false, 0,
        [
            new("Wi-Fi", "Up", Now, TimeSpan.FromSeconds(2), 100, 50, null, AdapterId.ToString("D"), 7),
            new("Wrong target", "Up", Now, TimeSpan.FromSeconds(2), 999, 999, null, Guid.NewGuid().ToString("D"), 9)
        ]);

        var projected = NetworkRateProjection.Attach(diagnostics, batch, Now);

        Assert.Equal(2, projected.Rates!.Count);
        Assert.Equal(100, projected.Rates[0].ReceivedBytesPerSecond);
        Assert.Null(projected.Rates[1].ReceivedBytesPerSecond);
        Assert.Equal("interface_identity_unavailable", projected.Rates[1].Reason);
        Assert.Equal("partial", projected.RateState!.Status);
    }

    [Fact]
    public void Duplicate_adapter_identity_never_selects_one_of_the_rates()
    {
        var id = AdapterId.ToString("D");
        var diagnostics = Diagnostics(
            new ViewNetworkAdapter("Up", 1, 1) { AdapterId = id, InterfaceIndex = 7 });
        var batch = new ViewNetworkRatesReport(Source, Scope, Now, "available", null, false, 0,
        [
            new("Wi-Fi", "Up", Now, TimeSpan.FromSeconds(2), 100, 50, null, id, 7),
            new("duplicate", "Up", Now, TimeSpan.FromSeconds(2), 200, 80, null, id, 7)
        ]);

        var projected = NetworkRateProjection.Attach(diagnostics, batch, Now);

        var row = Assert.Single(projected.Rates!);
        Assert.Null(row.ReceivedBytesPerSecond);
        Assert.Null(row.SentBytesPerSecond);
        Assert.Equal("interface_identity_unavailable", row.Reason);
        Assert.Equal("partial", projected.RateState!.Status);
    }

    [Fact]
    public void Partial_rate_coverage_retains_its_reported_limit_when_inventory_rows_are_unmatched()
    {
        var diagnostics = Diagnostics(
            new ViewNetworkAdapter("Up", 1, 1) { AdapterId = AdapterId.ToString("D"), InterfaceIndex = 7 });
        var batch = new ViewNetworkRatesReport(Source, Scope, Now, "partial", "interface_limit", true, 1, []);

        var projected = NetworkRateProjection.Attach(diagnostics, batch, Now);

        Assert.Equal("partial", projected.RateState!.Status);
        Assert.Equal("interface_limit", projected.RateState.Reason);
        Assert.True(projected.RateTruncated);
        Assert.Equal(1, projected.RateOmittedCount);
        var row = Assert.Single(projected.Rates!);
        Assert.Equal("interface_identity_unavailable", row.Reason);
        Assert.Null(row.ReceivedBytesPerSecond);
        Assert.Null(row.SentBytesPerSecond);
    }

    private static ViewNetworkDiagnostics Diagnostics(params ViewNetworkAdapter[] adapters) =>
        new(new("network", Now, "available", null), adapters, false, []);
}
