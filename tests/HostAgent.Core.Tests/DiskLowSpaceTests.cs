using HostAgent.Core.Models.Telemetry;
using Xunit;

namespace HostAgent.Core.Tests;

public sealed class DiskLowSpaceTests
{
    [Theory]
    [InlineData(42_949_672_960, 2_147_483_648, true)]
    [InlineData(42_949_672_960, 2_148_556_195, false)]
    [InlineData(4_294_967_296, 1_073_741_823, true)]
    [InlineData(4_294_967_296, 1_073_741_824, false)]
    public void Low_space_thresholds_use_consistent_capacity_and_free_fixtures(
        long capacityBytes, long freeBytes, bool expected)
    {
        var volume = CreateVolume(capacityBytes, freeBytes);
        Assert.Equal(expected, volume.IsLowSpace);
    }

    [Fact]
    public void One_hundred_gb_with_eight_gb_free_is_not_low_space()
    {
        var volume = CreateVolume(100_000_000_000, 8_000_000_000);

        Assert.Equal(92d, volume.UsedPercent, 10);
        Assert.Equal(false, volume.IsLowSpace);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1_000, -1, 50)]
    [InlineData(1_000, 1_001, 50)]
    [InlineData(1_000, 100, -1)]
    [InlineData(1_000, 100, 101)]
    public void Invalid_volume_metrics_remain_unknown(long capacity, long free, double usedPercent)
    {
        var volume = new DiskVolumeTelemetry("C:\\", "", "NTFS", capacity, 0, free, usedPercent);
        Assert.Null(volume.IsLowSpace);
    }

    [Fact]
    public void Non_finite_used_percent_remains_unknown()
    {
        Assert.Null(CreateVolume(1_000, 100, double.NaN).IsLowSpace);
        Assert.Null(CreateVolume(1_000, 100, double.PositiveInfinity).IsLowSpace);
    }

    private static DiskVolumeTelemetry CreateVolume(long capacityBytes, long freeBytes, double? usedPercent = null)
    {
        var percent = usedPercent ?? 100d * (capacityBytes - freeBytes) / capacityBytes;
        return new("C:\\", "", "NTFS", capacityBytes, capacityBytes - freeBytes, freeBytes, percent);
    }
}
