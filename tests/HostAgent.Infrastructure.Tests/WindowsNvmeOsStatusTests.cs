using HostAgent.Infrastructure.Collectors;
using Xunit;
using RawRow = HostAgent.Infrastructure.Collectors.WindowsNvmeOsStatusReader.RawRow;

namespace HostAgent.Infrastructure.Tests;

public sealed class WindowsNvmeOsStatusTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-31T12:00:00Z");
    private static RawRow Row(uint number = 0, ushort bus = 17, ushort health = 0) => new(number, bus, health, new ushort[] { 53264 });

    [Theory]
    [InlineData(0, NvmeOsHealth.Healthy)]
    [InlineData(1, NvmeOsHealth.Warning)]
    [InlineData(2, NvmeOsHealth.Unhealthy)]
    [InlineData(5, NvmeOsHealth.Unknown)]
    [InlineData(500, NvmeOsHealth.Unknown)]
    public void Os_health_is_distinct_from_smart_and_only_nvme_is_reported(int health, NvmeOsHealth expected)
    {
        var result = WindowsNvmeOsStatusReader.Project([Row(9, 7), Row(3, health: (ushort)health)], At);
        Assert.Equal(NvmeOsStatus.Available, result.Status);
        Assert.Equal(At, result.ObservedAtUtc);
        var row = Assert.Single(result.Disks);
        Assert.Equal(3u, row.Number);
        Assert.Equal(expected, row.Health);
        Assert.Equal(new ushort[] { 53264 }, row.OperationalCodes);
        Assert.Equal("MSFT_Disk", NvmeOsStatusReport.Source);
        Assert.True(result.IsCurrentAt(At.AddSeconds(1)));
        Assert.False(result.IsCurrentAt(At.AddMinutes(4)));
        Assert.False(result.IsCurrentAt(At.AddSeconds(-1)));
    }

    [Fact]
    public void Missing_malformed_duplicate_and_unbounded_samples_are_not_healthy()
    {
        var valid = Row();
        RawRow[][] invalid = [[], [null!], [valid, Row()], [valid, Row(0, 7)], [valid with { Number = "0" }],
            [valid with { BusType = null }], [valid with { HealthStatus = null }],
            [valid with { OperationalStatus = null }], [valid with { OperationalStatus = new ushort[] { 2, 2 } }],
            [valid with { OperationalStatus = new ushort[17] }], Enumerable.Range(0,65).Select(i => Row((uint)i)).ToArray()];
        foreach (var rows in invalid)
        {
            var result = WindowsNvmeOsStatusReader.Project(rows, At);
            Assert.Equal(NvmeOsStatus.Unknown, result.Status);
            Assert.Empty(result.Disks);
        }
        var none = WindowsNvmeOsStatusReader.Project([Row(1, 7)], At);
        Assert.Equal(NvmeOsStatus.NoNvmeDisk, none.Status);
        Assert.Empty(none.Disks);
    }

    [Fact]
    public async Task Timeout_and_concurrent_read_do_not_start_another_WMI_query()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var calls = 0;
        var reader = new WindowsNvmeOsStatusReader(TimeProvider.System, () =>
        { Interlocked.Increment(ref calls); entered.Set(); release.Wait(TimeSpan.FromSeconds(5)); return [Row()]; }, TimeSpan.FromMilliseconds(100));
        try
        {
            var waiting = reader.ReadAsync(default).AsTask();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(NvmeOsStatus.Unknown, (await waiting).Status);
            Assert.Equal(NvmeOsStatus.Unknown, (await reader.ReadAsync(default)).Status);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task Cancellation_while_query_in_flight_keeps_single_owned_slot_until_query_finishes()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var calls = 0;
        var reader = new WindowsNvmeOsStatusReader(TimeProvider.System, () =>
        { Interlocked.Increment(ref calls); entered.Set(); release.Wait(TimeSpan.FromSeconds(5)); return [Row()]; }, TimeSpan.FromSeconds(3));
        using var cts = new CancellationTokenSource();
        try
        {
            var waiting = reader.ReadAsync(cts.Token).AsTask();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.Equal(NvmeOsStatus.Unknown, (await reader.ReadAsync(default)).Status);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task Cancellation_before_read_never_invokes_query_and_denial_is_unknown()
    {
        var calls = 0;
        var reader = new WindowsNvmeOsStatusReader(TimeProvider.System, () =>
        { Interlocked.Increment(ref calls); throw new UnauthorizedAccessException(); }, TimeSpan.FromSeconds(2));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(cts.Token).AsTask());
        Assert.Equal(0, calls);
        var denied = await reader.ReadAsync(default);
        Assert.Equal(NvmeOsStatus.Unknown, denied.Status);
        Assert.Empty(denied.Disks);
    }
}
