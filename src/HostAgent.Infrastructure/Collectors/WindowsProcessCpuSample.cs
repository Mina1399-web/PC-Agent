using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.Infrastructure.Collectors;

// Creation and CPU times must come from the same Windows process object, not
// from separate PID lookups that could straddle PID reuse.
internal static class WindowsProcessCpuSample
{
    internal static ProcessTimeSample Read(int pid, ICollection<string> warnings)
    {
        if (pid <= 0) return default;
        const uint queryLimitedInformation = 0x1000;
        using var handle = OpenProcess(queryLimitedInformation, false, pid);
        if (handle.IsInvalid)
            return Unavailable(pid, Marshal.GetLastWin32Error(), warnings);
        if (!GetProcessTimes(handle, out var creation, out var exit, out var kernel, out var user))
            return Unavailable(pid, Marshal.GetLastWin32Error(), warnings);
        var sample = FromTimes(creation, exit, kernel, user);
        if (sample.Exited) return sample;
        return WithWorkingSet(sample, ReadWorkingSet(handle, pid, warnings));
    }

    internal static ProcessTimeSample FromTimes(long creation, long exit, long kernel, long user)
    {
        if (exit != 0) return new(null, null, true);
        if (creation <= 0 || kernel < 0 || user < 0 || kernel > long.MaxValue - user) return default;
        try { return new(DateTimeOffset.FromFileTime(creation).ToUniversalTime(), TimeSpan.FromTicks(kernel + user), false); }
        catch (ArgumentOutOfRangeException) { return default; }
    }

    internal static ProcessTimeSample WithWorkingSet(ProcessTimeSample sample, long? workingSetBytes)
    {
        if (sample.Exited || sample.StartedAt is null || sample.CpuTime is null) return sample;
        return sample with { WorkingSetBytes = workingSetBytes };
    }

    internal static ProcessTimeSample? VerifyEnumeratedIdentity(
        ProcessTimeSample sample,
        DateTimeOffset? startBeforeNameReadUtc,
        DateTimeOffset? startAfterCpuReadUtc,
        ICollection<string> warnings)
    {
        if (sample.StartedAt is not { } sampledStart
            || startBeforeNameReadUtc is not { } startBeforeName
            || startAfterCpuReadUtc is not { } startAfterCpuRead
            || startBeforeName != startAfterCpuRead
            || sampledStart != startBeforeName)
        {
            warnings.Add("some_process_start_times_unavailable");
            return null;
        }

        return sample;
    }

    private static ProcessTimeSample Unavailable(int pid, int nativeError, ICollection<string> warnings)
    {
        var error = new Win32Exception(nativeError);
        if (ProcessMetricFailure.Classify(error, pid) is { } warning) warnings.Add(warning);
        if (ProcessMetricFailure.ClassifyStage(error, pid, ProcessMetricReadStage.CpuTime) is { } detail)
            warnings.Add(detail);
        warnings.Add("some_process_start_times_unavailable");
        if (ProcessMetricFailure.ClassifyStage(error, pid, ProcessMetricReadStage.StartTime) is { } identity)
            warnings.Add(identity);
        return default;
    }

    private static long? ReadWorkingSet(SafeProcessHandle handle, int pid, ICollection<string> warnings)
    {
        var counters = new ProcessMemoryCounters { Size = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
        if (GetProcessMemoryInfo(handle, ref counters, counters.Size) &&
            counters.WorkingSetSize <= long.MaxValue)
            return (long)counters.WorkingSetSize;

        var error = new Win32Exception(Marshal.GetLastWin32Error());
        if (ProcessMetricFailure.Classify(error, pid) is { } warning) warnings.Add(warning);
        if (ProcessMetricFailure.ClassifyStage(error, pid, ProcessMetricReadStage.WorkingSet) is { } detail)
            warnings.Add(detail);
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(SafeProcessHandle process, ref ProcessMemoryCounters counters, uint size);
}

internal readonly record struct ProcessTimeSample(
    DateTimeOffset? StartedAt, TimeSpan? CpuTime, bool Exited, long? WorkingSetBytes = null);

internal sealed class ProcessCpuTracker
{
    private readonly Dictionary<int, Observation> previous = [];
    private readonly record struct Observation(DateTimeOffset Start, TimeSpan Cpu, DateTimeOffset At);

    internal ProcessCpuMeasurement Record(int pid, ProcessTimeSample sample, DateTimeOffset at, int processorCount)
    {
        lock (previous)
        {
            if (sample.Exited || sample.StartedAt is not { } start || start > at || sample.CpuTime is not { } cpu)
            {
                previous.Remove(pid);
                return default;
            }
            var hadPrevious = previous.TryGetValue(pid, out var old);
            previous[pid] = new(start, cpu, at);
            if (!hadPrevious || old.Start != start || at <= old.At || cpu < old.Cpu) return default;
            var percent = Math.Clamp(100d * (cpu - old.Cpu).TotalSeconds /
                ((at - old.At).TotalSeconds * Math.Max(1, processorCount)), 0, 100);
            return new(percent, old.At, at);
        }
    }

    internal void Retain(HashSet<int> seen)
    {
        lock (previous)
            foreach (var pid in previous.Keys.Where(pid => !seen.Contains(pid)).ToArray())
                previous.Remove(pid);
    }
}

internal readonly record struct ProcessCpuMeasurement(
    double? CpuUsagePercent,
    DateTimeOffset? IntervalFromUtc,
    DateTimeOffset? IntervalThroughUtc)
{
    internal bool HasInterval => CpuUsagePercent is not null
        && IntervalFromUtc is { } from && IntervalThroughUtc is { } through && from < through;
}
