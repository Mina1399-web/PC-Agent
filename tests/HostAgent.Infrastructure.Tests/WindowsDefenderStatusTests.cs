using System.Runtime.InteropServices;
using System.Text.Json;
using HostAgent.Core.Dashboard;
using HostAgent.Service;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Core.Models.Security;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class WindowsDefenderStatusTests
{
    [Theory]
    [InlineData("Normal", "active", "available", null, true, true)]
    [InlineData("Passive Mode", "passive", "available", null, false, false)]
    [InlineData("EDR Block Mode", "edr_block", "partial", "protection_not_enabled", false, true)]
    [InlineData("SxS Passive Mode", "side_by_side_passive", "available", null, false, false)]
    public async Task Reports_only_observed_Defender_signals(
        string rawMode, string mode, string state, string? reason, bool realtime, bool onAccess)
    {
        var report = await Reader(() => new(true, rawMode, realtime, onAccess)).ReadAsync();

        Assert.Equal(state, report.State);
        Assert.Equal(reason, report.Reason);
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
    public async Task Normal_mode_with_disabled_protection_is_partial_not_active()
    {
        var report = await Reader(() => new(true, "Normal", false, true)).ReadAsync();

        Assert.Equal("partial", report.State);
        Assert.Equal("protection_not_enabled", report.Reason);
        Assert.True(report.AntimalwareServiceEnabled);
        Assert.Equal("active", report.RunningMode);
        Assert.False(report.RealTimeProtectionEnabled);
        Assert.True(report.OnAccessProtectionEnabled);
    }

    [Fact]
    public void Diagnostic_cache_projection_preserves_the_specific_partial_disabled_protection_sample()
    {
        var cache = new DefenderStatusCache();
        cache.Publish(new(WindowsDefenderStatusReader.Source, FixedClock.Now, "partial", "protection_not_enabled",
            true, "active", false, true), default);

        var projected = cache.ReadDiagnosticStatus(FixedClock.Now.AddMinutes(1));

        Assert.Equal(DefenderStatusEvidence.WindowsWmiSource, projected.Source);
        Assert.Equal("partial", projected.State);
        Assert.Equal("protection_not_enabled", projected.Reason);
        Assert.Equal("active", projected.RunningMode);
        Assert.True(projected.AntimalwareServiceEnabled);
        Assert.False(projected.RealTimeProtectionEnabled);
        Assert.True(projected.OnAccessProtectionEnabled);
        Assert.Equal(FixedClock.Now, projected.ObservedAtUtc);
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

    [Theory]
    [InlineData("Normal", true, true, true, "active")]
    [InlineData("Normal", true, false, true, "partial")]
    [InlineData("Passive Mode", true, false, false, "passive")]
    [InlineData("SxS Passive Mode", true, false, false, "passive")]
    [InlineData("Passive Mode", true, false, null, "partial")]
    [InlineData("EDR Block Mode", true, false, true, "partial")]
    [InlineData("Normal", false, false, false, "disabled")]
    public async Task Cache_projects_truthful_protection_modes(
        string rawMode, bool service, bool realtime, bool? onAccess, string expected)
    {
        var report = await Reader(() => new(service, rawMode, realtime, onAccess)).ReadAsync();
        Assert.Equal(expected, DefenderStatusCache.Project(report).State);
    }

    [Fact]
    public void Cache_exposes_access_denied_and_marks_expired_samples_stale()
    {
        var denied = DefenderStatusCache.Project(new(WindowsDefenderStatusReader.Source, FixedClock.Now,
            "unavailable", "access_denied", null, null, null, null));
        Assert.Equal("access_denied", denied.State);
        var cache = new DefenderStatusCache();
        cache.Publish(new(WindowsDefenderStatusReader.Source, FixedClock.Now.AddMinutes(-16),
            "available", null, true, "active", true, true), default);
        Assert.Equal("stale", cache.Read(FixedClock.Now).State);
    }

    [Fact]
    public void Defender_view_command_is_fixed_and_argument_free()
    {
        Assert.Equal("defender-status", ViewProtocol.Parse(ViewProtocol.Request("defender-status", new { })).Command);
        Assert.Throws<InvalidDataException>(() => ViewProtocol.Request("defender-status", new { target = "other" }));
    }

    [Fact]
    public async Task Defender_view_round_trip_is_bounded_and_projects_cached_state()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var cache = new DefenderStatusCache();
        cache.Publish(new(WindowsDefenderStatusReader.Source, FixedClock.Now, "available", null,
            true, "active", true, true), default);
        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), new FixedClock(),
            defenderStatus: cache);

        var response = await dispatcher.DispatchAsync(ViewProtocol.Request("defender-status", new { }), default);

        Assert.InRange(response.Length, 1, HelperProtocol.MaximumFrameBytes);
        using var json = JsonDocument.Parse(response);
        Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("defender-status", json.RootElement.GetProperty("code").GetString());
        Assert.Equal("active", json.RootElement.GetProperty("data").GetProperty("State").GetString());
        await using var stream = new MemoryStream();
        await HelperProtocol.WriteFrameAsync(stream, response, default);
        stream.Position = 0;
        Assert.Equal(response, await HelperProtocol.ReadFrameAsync(stream, default));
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
