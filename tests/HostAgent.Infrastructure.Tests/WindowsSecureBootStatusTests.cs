using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Service;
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
    public void Invalid_registry_value_stays_unknown_instead_of_becoming_false()
    {
        var report = WindowsSecureBootStatusReader.Project(2, 0, ObservedAt);

        Assert.Equal("available", report.State);
        Assert.Null(report.Enabled);
        Assert.False(report.Capable);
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

    [Fact]
    public void Cache_hides_stale_values_and_projects_access_denied()
    {
        var cache = new SecureBootStatusCache();
        cache.Publish(new(WindowsSecureBootStatusReader.Source, ObservedAt, "available", null, true, true),
            CancellationToken.None);

        var stale = cache.Read(ObservedAt.AddMinutes(16));
        Assert.Equal("stale", stale.State);
        Assert.Null(stale.Enabled);
        Assert.Null(stale.Capable);

        cache.Publish(new(WindowsSecureBootStatusReader.Source, ObservedAt, "unavailable",
            "access_denied", null, null), CancellationToken.None);
        Assert.Equal("access_denied", cache.Read(ObservedAt.AddMinutes(1)).State);
    }

    [Fact]
    public void Diagnostic_evidence_source_reads_the_existing_cache_without_another_collection()
    {
        var cache = new SecureBootStatusCache();
        cache.Publish(new(WindowsSecureBootStatusReader.Source, ObservedAt, "available", null, false, true),
            CancellationToken.None);

        var evidence = cache.ReadDiagnosticStatus(ObservedAt.AddMinutes(1));

        Assert.Equal(WindowsSecureBootStatusReader.Source, evidence.Source);
        Assert.Equal("available", evidence.State);
        Assert.Equal(ObservedAt, evidence.ObservedAtUtc);
        Assert.Null(evidence.Reason);
        Assert.False(evidence.Enabled);
        Assert.True(evidence.Capable);

        var staleEvidence = cache.ReadDiagnosticStatus(ObservedAt.AddMinutes(16));
        Assert.Equal("stale", staleEvidence.State);
        Assert.Null(staleEvidence.Enabled);
        Assert.Null(staleEvidence.Capable);
    }
}
