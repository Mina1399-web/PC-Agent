using System.Management;
using System.Runtime.InteropServices;
using System.Security;

namespace HostAgent.Infrastructure.Collectors;

public enum NvmeOsStatus { Available, NoNvmeDisk, Unknown }
public enum NvmeOsHealth { Healthy, Warning, Unhealthy, Unknown }
public sealed record NvmeOsDiskRow(uint Number, NvmeOsHealth Health, IReadOnlyList<ushort> OperationalCodes);
public sealed record NvmeOsStatusReport(NvmeOsStatus Status, DateTimeOffset ObservedAtUtc,
    IReadOnlyList<NvmeOsDiskRow> Disks)
{
    public const string Source = "MSFT_Disk";
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(3);
    public bool IsCurrentAt(DateTimeOffset now) => ObservedAtUtc <= now && now - ObservedAtUtc <= MaximumAge;
}

public interface INvmeOsStatusReader
{
    ValueTask<NvmeOsStatusReport> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>Local Windows-reported OS disk status, explicitly not SMART or physical disk identity.
/// A timed-out caller cannot accumulate WMI work; one tracked query may be in flight.</summary>
public sealed class WindowsNvmeOsStatusReader : INvmeOsStatusReader
{
    internal const int MaximumRows = 64;
    private const int MaximumOperationalCodes = 16;
    private readonly object gate = new();
    private readonly TimeProvider clock;
    private readonly Func<RawRow[]> query;
    private readonly TimeSpan timeout;
    private Task<NvmeOsStatusReport>? pending;

    public WindowsNvmeOsStatusReader() : this(TimeProvider.System, Query, TimeSpan.FromSeconds(3)) { }

    internal WindowsNvmeOsStatusReader(TimeProvider clock, Func<RawRow[]> query, TimeSpan timeout)
    { this.clock = clock; this.query = query; this.timeout = timeout; }

    public async ValueTask<NvmeOsStatusReport> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<NvmeOsStatusReport> work;
        lock (gate)
        {
            // Return unknown while a previous canceled/timed-out query still owns the slot.
            if (pending is { IsCompleted: false }) return Unknown(clock.GetUtcNow());
            work = pending = Task.Run(ReadOnce);
        }
        try
        {
            var result = await work.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result.IsCurrentAt(clock.GetUtcNow()) ? result : Unknown(clock.GetUtcNow());
        }
        catch (TimeoutException) { return Unknown(clock.GetUtcNow()); }
    }

    private NvmeOsStatusReport ReadOnce()
    {
        try { var rows = query(); return Project(rows, clock.GetUtcNow()); }
        catch (Exception error) when (error is ManagementException or COMException or UnauthorizedAccessException
            or SecurityException or TimeoutException or InvalidOperationException or ArgumentException)
        { return Unknown(clock.GetUtcNow()); }
    }

    internal static NvmeOsStatusReport Project(IReadOnlyList<RawRow> raw, DateTimeOffset observedAt)
    {
        if (raw is null || raw.Count == 0 || raw.Count > MaximumRows) return Unknown(observedAt);
        var seen = new HashSet<uint>();
        var rows = new List<NvmeOsDiskRow>();
        foreach (var item in raw)
        {
            // Number is an OS disk number in this sample only, not a physical-disk association.
            if (item is null || item.Number is not uint number || item.BusType is not ushort bus || !seen.Add(number))
                return Unknown(observedAt);
            if (bus != 17) continue;
            if (item.HealthStatus is not ushort health || item.OperationalStatus is not ushort[] codes ||
                codes.Length is < 1 or > MaximumOperationalCodes || codes.Distinct().Count() != codes.Length)
                return Unknown(observedAt);
            rows.Add(new(number, health switch
            {
                0 => NvmeOsHealth.Healthy,
                1 => NvmeOsHealth.Warning,
                2 => NvmeOsHealth.Unhealthy,
                _ => NvmeOsHealth.Unknown
            }, Array.AsReadOnly(codes.ToArray())));
        }
        return new(rows.Count == 0 ? NvmeOsStatus.NoNvmeDisk : NvmeOsStatus.Available,
            observedAt, Array.AsReadOnly(rows.OrderBy(r => r.Number).ToArray()));
    }

    private static NvmeOsStatusReport Unknown(DateTimeOffset now) => new(NvmeOsStatus.Unknown, now, []);

    private static RawRow[] Query()
    {
        var options = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(2), ReturnImmediately = true,
            Rewindable = false, BlockSize = 1 };
        using var search = new ManagementObjectSearcher(@"\\.\root\Microsoft\Windows\Storage",
            "SELECT Number,BusType,HealthStatus,OperationalStatus FROM MSFT_Disk", options);
        using var results = search.Get();
        var rows = new List<RawRow>(MaximumRows + 1);
        foreach (ManagementObject item in results)
        {
            using (item)
                rows.Add(new(item["Number"], item["BusType"], item["HealthStatus"], item["OperationalStatus"]));
            if (rows.Count > MaximumRows) break;
        }
        return rows.ToArray();
    }

    internal sealed record RawRow(object? Number, object? BusType, object? HealthStatus, object? OperationalStatus);
}
