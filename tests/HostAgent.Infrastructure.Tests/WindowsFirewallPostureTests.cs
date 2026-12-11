using System.Reflection;
using System.Runtime.InteropServices;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Service;
using System.Text.Json;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class WindowsFirewallPostureTests
{
    [Fact]
    public void Active_profiles_are_read_individually_with_actual_local_values()
    {
        var policy = new FakePolicy(() => 0x5, flag => flag == 1);
        var report = Read(policy);

        Assert.Equal("windows_firewall_inetfwpolicy2", report.Source);
        Assert.Equal("local_settings", report.Scope);
        Assert.Equal(FixedClock.Now, report.ObservedAtUtc);
        Assert.Equal(0x5, report.ActiveProfileMask);
        Assert.Equal("available", report.State);
        Assert.Equal(new[] { 1, 4 }, policy.Queries);
        Assert.Equal(new[]
        {
            new LocalFirewallProfile("domain", true, "available", null),
            new LocalFirewallProfile("public", false, "available", null)
        }, report.Profiles);
        Assert.True(policy.Disposed);
    }

    [Theory]
    [InlineData(0, "no_active_profiles")]
    [InlineData(8, "unknown_profile_bits")]
    public void No_known_active_profile_leaves_values_unknown(int mask, string reason)
    {
        var policy = new FakePolicy(() => mask, _ => throw new InvalidOperationException());
        var report = Read(policy);

        Assert.Equal(mask, report.ActiveProfileMask);
        Assert.Equal("unknown", report.State);
        Assert.Equal(reason, report.Reason);
        Assert.Empty(report.Profiles);
        Assert.Empty(policy.Queries);
    }

    [Fact]
    public void Unknown_profile_bits_keep_only_the_known_observation()
    {
        var policy = new FakePolicy(() => 0xA, _ => true);
        var report = Read(policy);

        Assert.Equal(0xA, report.ActiveProfileMask);
        Assert.Equal("partial", report.State);
        Assert.Equal("unknown_profile_bits", report.Reason);
        Assert.Equal(new[] { 2 }, policy.Queries);
        Assert.Equal(new LocalFirewallProfile("private", true, "available", null), Assert.Single(report.Profiles));
    }

    [Fact]
    public void Denial_for_one_profile_preserves_other_successful_reads()
    {
        var policy = new FakePolicy(() => 0x7, flag => flag == 2
            ? throw new TargetInvocationException(new COMException(null, unchecked((int)0x80070005)))
            : flag == 4);
        var report = Read(policy);

        Assert.Equal("partial", report.State);
        Assert.Equal("profile_read_incomplete", report.Reason);
        Assert.Equal(new[] { 1, 2, 4 }, policy.Queries);
        Assert.Equal(new[]
        {
            new LocalFirewallProfile("domain", false, "available", null),
            new LocalFirewallProfile("private", null, "unavailable", "access_denied"),
            new LocalFirewallProfile("public", true, "available", null)
        }, report.Profiles);
    }

    [Fact]
    public void Unavailable_service_does_not_supply_a_mask_or_an_enabled_value()
    {
        var policy = new FakePolicy(() => throw new COMException(null, unchecked((int)0x80070426)), _ => false);
        var report = Read(policy);

        Assert.Equal("unavailable", report.State);
        Assert.Equal("service_unavailable", report.Reason);
        Assert.Null(report.ActiveProfileMask);
        Assert.Empty(report.Profiles);
        Assert.Empty(policy.Queries);
        Assert.True(policy.Disposed);
    }

    [Fact]
    public void Unexpected_provider_failure_is_reported_as_unknown()
    {
        var policy = new FakePolicy(() => throw new InvalidOperationException("unexpected provider failure"), _ => false);
        var report = Read(policy);

        Assert.Equal("unknown", report.State);
        Assert.Equal("policy_read_failed", report.Reason);
        Assert.Null(report.ActiveProfileMask);
        Assert.Empty(report.Profiles);
        Assert.True(policy.Disposed);
    }

    [Fact]
    public async Task Firewall_view_projects_bounded_cached_profiles_and_rejects_arguments()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var cache = new FirewallPostureCache();
        cache.Publish(new(WindowsFirewallPostureReader.Source, FixedClock.Now, "local_settings", "partial",
            "profile_read_incomplete", 7,
            [new("domain", true, "available", null), new("private", null, "unavailable", "access_denied"),
             new("public", false, "available", null), new("extra", true, "available", null)]), default);
        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), new FixedClock(),
            firewallPosture: cache);

        var response = await dispatcher.DispatchAsync(ViewProtocol.Request("firewall-posture", new { }), default);
        using var json = JsonDocument.Parse(response);
        Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("partial", json.RootElement.GetProperty("data").GetProperty("State").GetString());
        Assert.Equal(3, json.RootElement.GetProperty("data").GetProperty("Profiles").GetArrayLength());
        Assert.Equal("access_denied", json.RootElement.GetProperty("data").GetProperty("Profiles")[1].GetProperty("Reason").GetString());
        var diagnosticRows = cache.ReadDiagnosticStatus(FixedClock.Now);
        Assert.Equal(3, diagnosticRows.Count);
        Assert.Equal("public", diagnosticRows[2].Profile);
        Assert.False(diagnosticRows[2].LocalEnabled);
        Assert.Equal("partial", diagnosticRows[2].State);
        Assert.Equal("profile_read_incomplete", diagnosticRows[2].Reason);
        await using var stream = new MemoryStream();
        await HelperProtocol.WriteFrameAsync(stream, response, default);
        stream.Position = 0;
        Assert.Equal(response, await HelperProtocol.ReadFrameAsync(stream, default));
        Assert.Throws<InvalidDataException>(() => ViewProtocol.Parse(ViewProtocol.Request("firewall-posture", new { value = 1 })));
    }

    [Fact]
    public void Firewall_cache_marks_old_and_future_observations_stale()
    {
        var cache = new FirewallPostureCache();
        cache.Publish(new(WindowsFirewallPostureReader.Source, FixedClock.Now.AddMinutes(-16), "local_settings",
            "available", null, 1, [new("domain", true, "available", null)]), default);
        Assert.Equal("stale", cache.Read(FixedClock.Now).State);
        cache.Publish(new(WindowsFirewallPostureReader.Source, FixedClock.Now.AddMinutes(1), "local_settings",
            "available", null, 1, [new("domain", true, "available", null)]), default);
        Assert.Equal("stale", cache.Read(FixedClock.Now).State);
        Assert.Empty(cache.Read(FixedClock.Now).Profiles);
        Assert.Empty(cache.ReadDiagnosticStatus(FixedClock.Now));
    }

    private static LocalFirewallPosture Read(FakePolicy policy) =>
        new WindowsFirewallPostureReader(() => policy, new FixedClock()).Read();

    private sealed class FixedClock : TimeProvider
    {
        internal static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakePolicy(Func<int> readMask, Func<int, bool> readEnabled) : ILocalFirewallPolicy
    {
        internal List<int> Queries { get; } = [];
        internal bool Disposed { get; private set; }
        public int CurrentProfileTypes => readMask();

        public bool ReadLocalEnabled(int profile)
        {
            Queries.Add(profile);
            return readEnabled(profile);
        }

        public void Dispose() => Disposed = true;
    }
}
