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
}
