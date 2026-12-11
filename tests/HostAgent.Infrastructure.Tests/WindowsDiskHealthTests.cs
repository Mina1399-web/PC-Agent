using HostAgent.Core.Models.Telemetry;
using HostAgent.Infrastructure.Collectors;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class WindowsDiskHealthTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_prediction_is_preserved_and_warned_without_claiming_an_unsupported_device_is_healthy(bool failure)
    {
        var reader = new HealthReader([new("PhysicalDrive0", failure ? "FailurePredicted" : "NoFailurePredicted", failure ? "smart_failure_predicted" : null)]);
        var result = await new WindowsDiskCollector(healthReader: reader).CollectAsync(CancellationToken.None);
        Assert.NotNull(result.Value);
        Assert.Single(result.Value.Health);
        Assert.Equal(DiskHealthCoverage.StoragePredictFailureSource, result.Value.HealthCoverage!.Source);
        Assert.Equal(DiskHealthCoverage.DeviceScoped, result.Value.HealthCoverage.Status);
        Assert.Equal(DiskHealthCoverage.CandidateIndexLimit, result.Value.HealthCoverage.CandidateIndexesChecked);
        Assert.Equal(1, result.Value.HealthCoverage.DevicesResponded);
        var observedAt = result.Value.Health[0].ObservedAtUtc;
        Assert.NotNull(observedAt);
        Assert.InRange(observedAt.Value, result.Value.HealthCoverage.RequestedAtUtc, result.Value.HealthCoverage.CompletedAtUtc!.Value);
        Assert.DoesNotContain("smart_health_unavailable", result.Warnings);
        Assert.Equal(failure, result.Warnings.Contains("smart_failure_predicted"));
    }

    [Fact]
    public async Task Missing_prediction_is_unavailable_and_cancellation_is_observed()
    {
        var result = await new WindowsDiskCollector(healthReader: new HealthReader([])).CollectAsync(CancellationToken.None);
        Assert.NotNull(result.Value);
        Assert.Empty(result.Value.Health);
        Assert.Equal(DiskHealthCoverage.Unavailable, result.Value.HealthCoverage!.Status);
        Assert.Equal(DiskHealthCoverage.NoSupportedResponses, result.Value.HealthCoverage.Reason);
        Assert.Equal(0, result.Value.HealthCoverage.DevicesResponded);
        Assert.Contains("smart_health_unavailable", result.Warnings);
        using var token = new CancellationTokenSource(); token.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await new WindowsDiskHealthReader().ReadAsync(token.Token));
    }

    private sealed class HealthReader(IReadOnlyList<DiskHealthTelemetry> values) : IDiskHealthReader
    {
        public ValueTask<DiskHealthReadResult> ReadAsync(CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;
            var coverage = new DiskHealthCoverage(
                DiskHealthCoverage.StoragePredictFailureSource,
                now.AddSeconds(-1), now,
                values.Count == 0 ? DiskHealthCoverage.Unavailable : DiskHealthCoverage.DeviceScoped,
                values.Count == 0 ? DiskHealthCoverage.NoSupportedResponses : DiskHealthCoverage.BoundedIndexScan,
                DiskHealthCoverage.CandidateIndexLimit,
                values.Count);
            return ValueTask.FromResult(new DiskHealthReadResult(coverage, values.Select(value => value with { ObservedAtUtc = now }).ToArray()));
        }
    }
}
