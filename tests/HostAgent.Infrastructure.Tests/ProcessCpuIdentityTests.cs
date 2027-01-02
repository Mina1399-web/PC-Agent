using HostAgent.Infrastructure.Collectors;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class ProcessCpuIdentityTests
{
    [Fact]
    public void Recycled_pid_needs_new_baseline_and_zero_is_a_valid_rate()
    {
        var tracker=new ProcessCpuTracker();
        var time=new DateTimeOffset(2026,11,21,12,0,0,TimeSpan.Zero);
        var first=new ProcessTimeSample(time.AddDays(-1),TimeSpan.FromSeconds(10),false);
        Assert.False(tracker.Record(42,first,time,4).HasInterval);
        var firstInterval=tracker.Record(42,first,time.AddSeconds(1),4);
        Assert.True(firstInterval.HasInterval);
        Assert.Equal(0d,firstInterval.CpuUsagePercent);
        Assert.Equal(time,firstInterval.IntervalFromUtc);
        Assert.Equal(time.AddSeconds(1),firstInterval.IntervalThroughUtc);

        var replacement=new ProcessTimeSample(time.AddSeconds(1),TimeSpan.FromSeconds(30),false);
        Assert.False(tracker.Record(42,replacement,time.AddSeconds(2),4).HasInterval);
        var replacementInterval=tracker.Record(42,replacement with{CpuTime=TimeSpan.FromSeconds(32)},time.AddSeconds(3),4);
        Assert.True(replacementInterval.HasInterval);
        Assert.Equal(50d,replacementInterval.CpuUsagePercent);
        Assert.Equal(time.AddSeconds(2),replacementInterval.IntervalFromUtc);
        Assert.Equal(time.AddSeconds(3),replacementInterval.IntervalThroughUtc);
    }

    [Fact]
    public void Unknown_or_exited_process_forgets_its_previous_baseline()
    {
        var tracker=new ProcessCpuTracker();
        var time=new DateTimeOffset(2026,11,21,12,0,0,TimeSpan.Zero);
        var sample=new ProcessTimeSample(time.AddMinutes(-1),TimeSpan.FromSeconds(10),false);
        Assert.False(tracker.Record(7,sample,time,2).HasInterval);
        Assert.False(tracker.Record(7,new(null,sample.CpuTime,false),time.AddSeconds(1),2).HasInterval);
        Assert.False(tracker.Record(7,sample,time.AddSeconds(2),2).HasInterval);
        Assert.False(tracker.Record(7,sample with{Exited=true},time.AddSeconds(3),2).HasInterval);
        Assert.False(tracker.Record(7,sample,time.AddSeconds(4),2).HasInterval);
        tracker.Retain([]);
        Assert.False(tracker.Record(7,sample,time.AddSeconds(5),2).HasInterval);
    }

    [Fact]
    public void Native_times_reject_exited_and_unidentifiable_samples()
    {
        var start=new DateTimeOffset(2026,11,21,12,0,0,TimeSpan.Zero);
        var creation=start.ToFileTime();
        Assert.True(WindowsProcessCpuSample.FromTimes(creation,creation+1,5,7).Exited);
        Assert.Null(WindowsProcessCpuSample.FromTimes(0,0,5,7).StartedAt);
        Assert.Null(WindowsProcessCpuSample.FromTimes(creation,0,long.MaxValue,7).CpuTime);
        var observation=WindowsProcessCpuSample.FromTimes(creation,0,5,7);
        Assert.Equal(start,observation.StartedAt);
        Assert.Equal(TimeSpan.FromTicks(12),observation.CpuTime);
    }

    [Fact]
    public void Working_set_is_only_attached_to_an_identified_process()
    {
        var start = new DateTimeOffset(2026,11,21,12,0,0,TimeSpan.Zero);
        var identified = new ProcessTimeSample(start, TimeSpan.FromTicks(12), false);
        var unknown = new ProcessTimeSample(null, null, false);

        Assert.Equal(1234, WindowsProcessCpuSample.WithWorkingSet(identified, 1234).WorkingSetBytes);
        Assert.Null(WindowsProcessCpuSample.WithWorkingSet(unknown, 1234).WorkingSetBytes);
    }

    [Fact]
    public void Recycled_pid_cannot_pair_an_enumerated_name_with_a_different_cpu_identity()
    {
        var oldStart=new DateTimeOffset(2026,11,21,12,0,0,TimeSpan.Zero);
        var newStart=oldStart.AddSeconds(1);
        var replacement=new ProcessTimeSample(newStart,TimeSpan.FromSeconds(30),false);
        var warnings=new List<string>();

        Assert.Null(WindowsProcessCpuSample.VerifyEnumeratedIdentity(
            replacement,oldStart,oldStart,warnings));
        Assert.Contains("some_process_start_times_unavailable",warnings);

        warnings.Clear();
        Assert.Null(WindowsProcessCpuSample.VerifyEnumeratedIdentity(
            replacement,oldStart,newStart,warnings));
        Assert.Contains("some_process_start_times_unavailable",warnings);

        var matching=WindowsProcessCpuSample.VerifyEnumeratedIdentity(
            replacement,newStart,newStart,warnings);
        Assert.Equal(replacement,matching);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Denied_start_time_keeps_observed_name_and_memory_without_action_identity(bool beforeDenied)
    {
        var tracker = new ProcessCpuTracker();
        var now = new DateTimeOffset(2027,1,1,12,0,0,TimeSpan.Zero);
        var sample = new ProcessTimeSample(now.AddMinutes(-1),TimeSpan.FromSeconds(10),false,999);
        tracker.Record(42,sample,now.AddSeconds(-1),4);
        var warnings = new List<string>();
        var reads = 0;
        var row = WindowsProcessServicesCollector.ReadProcessObservation(42,
            () => ++reads == (beforeDenied ? 1 : 2) ? throw new System.ComponentModel.Win32Exception(5) : sample.StartedAt!.Value,
            () => "synthetic", () => 1234,
            () => beforeDenied ? throw new InvalidOperationException("native sample must not be read") : sample,
            () => throw new InvalidOperationException("path must not be read"), tracker, () => now, 4, warnings);
        Assert.NotNull(row);
        Assert.Equal(42,row.ProcessId);
        Assert.Equal("synthetic",row.ProcessName);
        Assert.Equal(1234L,row.MemoryBytes);
        Assert.Null(row.CpuUsagePercent);
        Assert.Null(row.StartedAtUtc);
        Assert.Null(row.ExecutablePath);
        Assert.Null(row.CpuIntervalFromUtc);
        Assert.Null(row.CpuIntervalThroughUtc);
        Assert.False(row.CpuIdentityVerified);
        Assert.Contains("process_start_time_access_denied",warnings);
        Assert.Contains("some_process_start_times_unavailable",warnings);
        Assert.Contains("some_process_metrics_access_denied",warnings);
        Assert.False(tracker.Record(42,sample,now.AddSeconds(1),4).HasInterval);
    }

    [Fact]
    public void Missing_snapshot_memory_keeps_name_without_inventing_a_value()
    {
        var now = new DateTimeOffset(2027,1,1,12,0,0,TimeSpan.Zero);
        var warnings = new List<string>();
        var row = WindowsProcessServicesCollector.ReadProcessObservation(42,
            () => throw new System.ComponentModel.Win32Exception(5), () => "synthetic", () => null,
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(),
            new ProcessCpuTracker(), () => now, 4, warnings);
        Assert.NotNull(row);
        Assert.Equal("synthetic",row.ProcessName);
        Assert.Null(row.MemoryBytes);
        Assert.Null(row.StartedAtUtc);
        Assert.False(row.CpuIdentityVerified);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Known_exit_or_reused_pid_never_attaches_enumeration_snapshot_fields(bool exited)
    {
        var tracker = new ProcessCpuTracker();
        var now = new DateTimeOffset(2027,1,1,12,0,0,TimeSpan.Zero);
        var sample = new ProcessTimeSample(now.AddMinutes(-1),TimeSpan.FromSeconds(10),false,999);
        tracker.Record(42,sample,now.AddSeconds(-1),4);
        var row = WindowsProcessServicesCollector.ReadProcessObservation(42,
            () => sample.StartedAt!.Value, () => "synthetic", () => throw new InvalidOperationException(),
            () => exited ? new ProcessTimeSample(null,null,true) : sample with { StartedAt = now.AddSeconds(-1) },
            () => throw new InvalidOperationException(), tracker, () => now, 4, new List<string>());
        Assert.Null(row);
        Assert.False(tracker.Record(42,sample,now.AddSeconds(1),4).HasInterval);
    }

    [Fact]
    public void Matched_identity_preserves_native_working_set_and_real_cpu_interval()
    {
        var tracker = new ProcessCpuTracker();
        var now = new DateTimeOffset(2027,1,1,12,0,0,TimeSpan.Zero);
        var sample = new ProcessTimeSample(now.AddMinutes(-1),TimeSpan.FromSeconds(10),false,999);
        tracker.Record(42,sample,now.AddSeconds(-1),4);
        var warnings = new List<string>();
        var row = WindowsProcessServicesCollector.ReadProcessObservation(42,
            () => sample.StartedAt!.Value, () => "synthetic", () => throw new InvalidOperationException(),
            () => sample with { CpuTime = TimeSpan.FromSeconds(11) }, () => null,
            tracker, () => now, 4, warnings);
        Assert.NotNull(row);
        Assert.True(row.CpuIdentityVerified);
        Assert.Equal(sample.StartedAt,row.StartedAtUtc);
        Assert.Equal(999L,row.MemoryBytes);
        Assert.Equal(25d,row.CpuUsagePercent);
        Assert.Equal(now.AddSeconds(-1),row.CpuIntervalFromUtc);
        Assert.Equal(now,row.CpuIntervalThroughUtc);
        Assert.Empty(warnings);
    }
}
