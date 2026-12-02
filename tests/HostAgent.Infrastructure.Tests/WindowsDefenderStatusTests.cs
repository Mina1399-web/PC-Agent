using System.Runtime.InteropServices;
using HostAgent.Infrastructure.Collectors;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class WindowsDefenderStatusTests
{
    [Theory]
    [InlineData("Normal", "active", true, true)]
    [InlineData("Passive Mode", "passive", false, false)]
    [InlineData("EDR Block Mode", "edr_block", false, true)]
    [InlineData("SxS Passive Mode", "side_by_side_passive", false, false)]
    public async Task Reports_only_observed_Defender_signals(
        string rawMode, string mode, bool realtime, bool onAccess)
    {
        var report = await Reader(() => new(true, rawMode, realtime, onAccess)).ReadAsync();

        Assert.Equal("available", report.State);
        Assert.Null(report.Reason);
        Assert.Equal(WindowsDefenderStatusReader.Source, report.Source);
        Assert.Equal(FixedClock.Now, report.ObservedAtUtc);
        Assert.True(report.AntimalwareServiceEnabled);
        Assert.Equal(mode, report.RunningMode);
        Assert.Equal(realtime, report.RealTimeProtectionEnabled);
        Assert.Equal(onAccess, report.OnAccessProtectionEnabled);
    }

    [Fact]
    public async Task Disabled_service_is_explicit_while_observed_values_are_retained()
    {
        var report = await Reader(() => new(false, "unrecognized", false, "False")).ReadAsync();

        Assert.Equal("disabled", report.State);
        Assert.Null(report.Reason);
        Assert.False(report.AntimalwareServiceEnabled);
        Assert.False(report.RealTimeProtectionEnabled);
        Assert.Null(report.RunningMode);
        Assert.Null(report.OnAccessProtectionEnabled);
    }

    [Fact]
    public async Task Missing_fields_stay_unknown_without_losing_a_known_field()
    {
        var report = await Reader(() => new(null, null, null, true)).ReadAsync();

        Assert.Equal("partial", report.State);
        Assert.Null(report.AntimalwareServiceEnabled);
        Assert.Null(report.RunningMode);
        Assert.Null(report.RealTimeProtectionEnabled);
        Assert.True(report.OnAccessProtectionEnabled);
    }

    [Theory]
    [InlineData(unchecked((int)0x80041010), "status_source_missing")]
    [InlineData(unchecked((int)0x80070424), "service_unavailable")]
    [InlineData(unchecked((int)0x80070005), "access_denied")]
    public async Task Unavailable_sources_supply_no_values(int hresult, string reason)
    {
        var report = await Reader(() => throw new COMException(null, hresult)).ReadAsync();

        AssertUnavailable(report, reason);
    }

    [Fact]
    public async Task Missing_instance_supplies_no_values()
    {
        AssertUnavailable(await Reader(() => null).ReadAsync(), "status_instance_missing");
    }

    [Fact]
    public async Task Timeout_keeps_the_in_progress_WMI_slot_busy()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var reader = new WindowsDefenderStatusReader(() =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult(true);
            release.Task.GetAwaiter().GetResult();
            return new(true, "Normal", true, true);
        }, new FixedClock(), TimeSpan.FromMilliseconds(50));

        try
        {
            var first = reader.ReadAsync().AsTask();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            AssertUnavailable(await first, "timeout");
            AssertUnavailable(await reader.ReadAsync(), "busy");
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { release.TrySetResult(true); }
    }

    private static void AssertUnavailable(DefenderStatus report, string reason)
    {
        Assert.Equal("unavailable", report.State);
        Assert.Equal(reason, report.Reason);
        Assert.Equal(WindowsDefenderStatusReader.Source, report.Source);
        Assert.Equal(FixedClock.Now, report.ObservedAtUtc);
        Assert.Null(report.AntimalwareServiceEnabled);
        Assert.Null(report.RunningMode);
        Assert.Null(report.RealTimeProtectionEnabled);
        Assert.Null(report.OnAccessProtectionEnabled);
    }

    private static WindowsDefenderStatusReader Reader(Func<DefenderStatusProperties?> query) =>
        new(query, new FixedClock(), TimeSpan.FromSeconds(3));

    private sealed class FixedClock : TimeProvider
    {
        public static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
