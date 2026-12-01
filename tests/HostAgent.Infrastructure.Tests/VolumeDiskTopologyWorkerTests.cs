using System.Reflection;
using HostAgent.Core.Dashboard;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Service;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class VolumeDiskTopologyWorkerTests
{
    private const string VolumeA = @"\\?\Volume{aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa}\";
    private const string VolumeB = @"\\?\Volume{bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb}\";
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Partial_refresh_preserves_observation_scope_even_when_disk_number_repeats()
    {
        var cache = new CacheFixture();
        var first = Report(Now.AddMinutes(-30), "available", null, VolumeA);
        var second = Report(Now, "partial", "access_denied", VolumeB);
        cache.Publish(first, Now);
        cache.Publish(second, Now);

        var snapshot = cache.Read(Now);
        Assert.Equal(second.ObservationId, snapshot.ObservationId);
        Assert.Equal(second.State, snapshot.State);
        Assert.Same(second, snapshot.Current);
        Assert.Same(first, snapshot.Prior);
        Assert.NotEqual(first.ObservationId, second.ObservationId);
        var current = Assert.Single(snapshot.Current!.Volumes);
        var prior = Assert.Single(snapshot.Prior!.Volumes);
        Assert.Equal(VolumeB, current.VolumeGuidPath);
        Assert.Equal(VolumeA, prior.VolumeGuidPath);
        Assert.Equal(7u, Assert.Single(current.DiskNumbers));
        Assert.Equal(7u, Assert.Single(prior.DiskNumbers));
        Assert.Equal("os_visible_observation", current.DiskNumberScope);
        Assert.Equal("unknown", current.UnderlyingMediaStatus);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("access_denied")]
    [InlineData("unsupported_source")]
    public void Provider_failure_preserves_its_provenance_and_separates_the_prior_map(string reason)
    {
        var cache = new CacheFixture();
        var first = Report(Now.AddMinutes(-30), "available", null, VolumeA);
        var attempt = Report(Now, "unavailable", reason);
        cache.Publish(first, Now);
        cache.Publish(attempt, Now);

        var snapshot = cache.Read(Now);
        Assert.Equal(attempt.ObservationId, snapshot.ObservationId);
        Assert.Equal(attempt.State, snapshot.State);
        Assert.Null(snapshot.Current);
        Assert.Same(first, snapshot.Prior);
    }

    [Fact]
    public void Expired_report_remains_whole_as_prior_at_the_age_boundary()
    {
        var cache = new CacheFixture();
        var sample = Report(Now, "available", null, VolumeA);
        cache.Publish(sample, Now);

        Assert.Same(sample, cache.Read(Now.AddHours(2)).Current);

        var expired = cache.Read(Now.AddHours(2).AddTicks(1));
        Assert.Equal(sample.ObservationId, expired.ObservationId);
        Assert.Equal(sample.State.Source, expired.State.Source);
        Assert.Equal(Now, expired.State.AtUtc);
        Assert.Equal("stale", expired.State.Status);
        Assert.Equal("sample_expired", expired.State.Reason);
        Assert.Null(expired.Current);
        Assert.Same(sample, expired.Prior);

        var lateCache = new CacheFixture();
        lateCache.Publish(sample, Now.AddHours(3));
        var late = lateCache.Read(Now.AddHours(3));
        Assert.Equal("sample_expired", late.State.Reason);
        Assert.Null(late.Current);
        Assert.Same(sample, late.Prior);
    }

    [Fact]
    public void Future_or_undated_report_cannot_become_current_or_replace_valid_prior()
    {
        var cache = new CacheFixture();
        var prior = Report(Now.AddMinutes(-30), "available", null, VolumeA);
        var future = Report(Now.AddMinutes(1), "available", null, VolumeB);
        cache.Publish(prior, Now);
        cache.Publish(future, Now);
        var snapshot = cache.Read(Now.AddMinutes(2));
        Assert.Equal(future.ObservationId, snapshot.ObservationId);
        Assert.Equal(future.State.AtUtc, snapshot.State.AtUtc);
        Assert.Equal("invalid_sample_time", snapshot.State.Reason);
        Assert.Null(snapshot.Current);
        Assert.Same(prior, snapshot.Prior);

        var undated = Report(null, "partial", null, VolumeB);
        cache.Publish(undated, Now.AddMinutes(2));
        snapshot = cache.Read(Now.AddMinutes(2));
        Assert.Equal(undated.ObservationId, snapshot.ObservationId);
        Assert.Equal("invalid_sample_time", snapshot.State.Reason);
        Assert.Null(snapshot.Current);
        Assert.Same(prior, snapshot.Prior);
    }

    [Fact]
    public void Read_ejects_future_current_before_a_later_publish_can_make_it_prior()
    {
        var cache = new CacheFixture();
        var prior = Report(Now.AddMinutes(-30), "available", null, VolumeA);
        var future = Report(Now.AddMinutes(1), "available", null, VolumeB);
        cache.Publish(prior, Now);
        cache.Publish(future, Now.AddMinutes(1));

        var rejected = cache.Read(Now);
        Assert.Equal(future.ObservationId, rejected.ObservationId);
        Assert.Equal(future.State.Source, rejected.State.Source);
        Assert.Equal("invalid_sample_time", rejected.State.Reason);
        Assert.Null(rejected.Current);
        Assert.Same(prior, rejected.Prior);

        var valid = Report(Now, "partial", "access_denied", VolumeB);
        cache.Publish(valid, Now);
        var snapshot = cache.Read(Now);

        Assert.Equal(valid.ObservationId, snapshot.ObservationId);
        Assert.Equal(valid.State, snapshot.State);
        Assert.Same(valid, snapshot.Current);
        Assert.Same(prior, snapshot.Prior);
        Assert.NotSame(future, snapshot.Prior);
        Assert.Equal(prior.ObservationId, snapshot.Prior!.ObservationId);
    }

    [Fact]
    public void Worker_timeout_uses_worker_provenance_and_canceled_refresh_cannot_overwrite_it()
    {
        var cache = new CacheFixture();
        Assert.Equal("waiting_for_sample", cache.Read(Now).State.Reason);
        var sample = Report(Now.AddMinutes(-30), "available", null, VolumeA);
        cache.Publish(sample, Now);
        cache.PublishUnavailable(Now, "read_timeout");

        var before = cache.Read(Now);
        var error = Assert.Throws<TargetInvocationException>(() =>
            cache.Publish(Report(Now, "available", null, VolumeB), Now, new CancellationToken(true)));
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        var after = cache.Read(Now);

        Assert.Equal(before, after);
        Assert.Null(after.ObservationId);
        Assert.Equal("volume_disk_topology_worker", after.State.Source);
        Assert.Equal(Now, after.State.AtUtc);
        Assert.Equal("unavailable", after.State.Status);
        Assert.Equal("read_timeout", after.State.Reason);
        Assert.Null(after.Current);
        Assert.Same(sample, after.Prior);
    }

    [Fact]
    public async Task Worker_reads_and_publishes_an_observation_under_normal_dependency_injection()
    {
        var clock = new CycleClock();
        var native = new NativeFixture();
        using var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton(new WindowsVolumeDiskTopologyReader(native, clock, TimeSpan.FromSeconds(3)))
            .AddSingleton(CacheFixture.CacheType)
            .BuildServiceProvider();
        var workerType = typeof(ResilientWorker).Assembly.GetType("HostAgent.Service.VolumeDiskTopologyWorker", true)!;
        using var worker = (BackgroundService)ActivatorUtilities.CreateInstance(services, workerType);
        var cache = new CacheFixture(services.GetRequiredService(CacheFixture.CacheType));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await clock.IntervalStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var snapshot = cache.Read(Now);
            var current = Assert.IsType<VolumeDiskTopologyReport>(snapshot.Current);
            Assert.Equal(current.ObservationId, snapshot.ObservationId);
            Assert.Equal(WindowsVolumeDiskTopologyReader.Source, snapshot.State.Source);
            Assert.Equal(VolumeA, Assert.Single(current.Volumes).VolumeGuidPath);
            Assert.Null(snapshot.Prior);
            Assert.Equal(1, native.Reads);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StopAsync(stop.Token);
        }
    }

    private static VolumeDiskTopologyReport Report(DateTimeOffset? at, string status, string? reason, string? volume = null)
    {
        var state = new ViewDataState(WindowsVolumeDiskTopologyReader.Source, at, status, reason);
        return new(Guid.NewGuid(), state, volume is null ? 0 : 1, volume is null ? 0 : 1,
            volume is null ? [] : [new(volume, [7u], state)]);
    }

    private sealed class CacheFixture
    {
        public static readonly Type CacheType =
            typeof(ResilientWorker).Assembly.GetType("HostAgent.Service.VolumeDiskTopologyCache", true)!;

        private readonly object cache;

        public CacheFixture(object? instance = null) => cache = instance ?? Activator.CreateInstance(CacheType)!;

        public Snapshot Read(DateTimeOffset now)
        {
            var snapshot = CacheType.GetMethod("Read")!.Invoke(cache, [now])!;
            var type = snapshot.GetType();
            return new((Guid?)type.GetProperty("ObservationId")!.GetValue(snapshot),
                (ViewDataState)type.GetProperty("State")!.GetValue(snapshot)!,
                (VolumeDiskTopologyReport?)type.GetProperty("Current")!.GetValue(snapshot),
                (VolumeDiskTopologyReport?)type.GetProperty("Prior")!.GetValue(snapshot));
        }

        public void Publish(VolumeDiskTopologyReport report, DateTimeOffset now, CancellationToken token = default) =>
            CacheType.GetMethod("Publish")!.Invoke(cache, [report, now, token]);

        public void PublishUnavailable(DateTimeOffset now, string reason) =>
            CacheType.GetMethod("PublishUnavailable")!.Invoke(cache, [now, reason]);
    }

    private sealed record Snapshot(Guid? ObservationId, ViewDataState State,
        VolumeDiskTopologyReport? Current, VolumeDiskTopologyReport? Prior);

    private sealed class CycleClock : TimeProvider
    {
        public TaskCompletionSource IntervalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime >= TimeSpan.FromMinutes(20))
                IntervalStarted.TrySetResult();
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class NativeFixture : IWindowsVolumeDiskTopologyNativeApi
    {
        public int Reads { get; private set; }
        public NativeVolumeEnumeration EnumerateVolumes(int maximumVolumes)
        {
            Reads++;
            return new([VolumeA], true);
        }

        public VolumeExtentQuery QueryExtents(string volumeGuidPath, int extentCapacity) =>
            new(VolumeExtentQueryStatus.Success, 1, [7u]);
    }
}
