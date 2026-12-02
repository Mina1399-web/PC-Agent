using HostAgent.Infrastructure.Collectors;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class NetworkEvidenceLimitTests
{
    [Fact]
    public void Address_limit_is_bounded_and_reports_truncation()
    {
        var warnings = new List<string>();
        var addresses = Enumerable.Range(0, WindowsNetworkCollector.MaximumAddressesPerAdapter + 1)
            .Select(index => $"192.0.2.{index % 254 + 1}");

        var bounded = WindowsNetworkCollector.LimitAddresses(addresses, warnings);

        Assert.Equal(WindowsNetworkCollector.MaximumAddressesPerAdapter, bounded.Count);
        Assert.Equal(new[] { "network_adapter_addresses_truncated" }, warnings);
    }
}
