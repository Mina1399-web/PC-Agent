using System.Reflection;
using System.Runtime.InteropServices;
using HostAgent.Infrastructure.Collectors;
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
