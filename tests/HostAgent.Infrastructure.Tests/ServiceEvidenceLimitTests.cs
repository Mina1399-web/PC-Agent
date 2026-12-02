using HostAgent.Infrastructure.Collectors;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class ServiceEvidenceLimitTests
{
    [Fact]
    public void Service_catalog_limit_is_bounded_and_explicit()
    {
        Assert.False(WindowsProcessServicesCollector.IsServiceCatalogTruncated(
            WindowsProcessServicesCollector.MaximumServices));
        Assert.True(WindowsProcessServicesCollector.IsServiceCatalogTruncated(
            WindowsProcessServicesCollector.MaximumServices + 1));
    }
}
