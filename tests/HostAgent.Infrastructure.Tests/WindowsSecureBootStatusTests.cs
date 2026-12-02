using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class WindowsSecureBootStatusTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 12, 2, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Projects_numeric_registry_values_without_aggregate_verdict()
    {
        var report = WindowsSecureBootStatusReader.Project(1, 1, ObservedAt);

        Assert.Equal(WindowsSecureBootStatusReader.Source, report.Source);
        Assert.Equal("available", report.State);
        Assert.Null(report.Reason);
        Assert.True(report.Enabled);
        Assert.True(report.Capable);
    }

    [Fact]
    public void Missing_values_are_unavailable_with_explicit_reason()
    {
        var report = WindowsSecureBootStatusReader.Project(null, null, ObservedAt);

        Assert.Equal("unavailable", report.State);
        Assert.Equal("status_value_missing", report.Reason);
        Assert.Null(report.Enabled);
        Assert.Null(report.Capable);
    }

    [Fact]
    public void Secure_boot_view_request_requires_an_empty_body()
    {
        var request = ViewProtocol.Request("secure-boot-status", new { });

        Assert.Equal("secure-boot-status", ViewProtocol.Parse(request).Command);
        Assert.Throws<InvalidDataException>(() =>
            ViewProtocol.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new { version = 1, command = "secure-boot-status", body = new { value = 1 } })));
    }
}
