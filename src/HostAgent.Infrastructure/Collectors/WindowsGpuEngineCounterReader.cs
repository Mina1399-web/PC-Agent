using System.Runtime.InteropServices;
using System.Text;
using HostAgent.Core.Models.Telemetry;

namespace HostAgent.Infrastructure.Collectors;

public interface IGpuEngineTelemetryReader
{
    ValueTask<GpuEngineTelemetry> ReadAsync(CancellationToken cancellationToken);
}

internal sealed record GpuEngineCounterExpansion(uint Status, IReadOnlyList<string> Paths, bool Truncated,
    string CounterPathPrefix = @"\GPU Engine(", string CounterPathSuffix = @")\Utilization Percentage");

internal interface IGpuEnginePdhApi
{
    uint OpenQuery(out IntPtr query);
    uint AddEnglishWildcardCounter(IntPtr query, string englishWildcardPath, out IntPtr counter);
    uint GetLocalizedCounterPath(IntPtr counter, out string localizedWildcardPath);
    GpuEngineCounterExpansion ExpandCounterPaths(string localizedWildcardPath);
    uint RemoveCounter(IntPtr counter);
    uint AddCounter(IntPtr query, string exactPath, out IntPtr counter);
    uint CollectQueryData(IntPtr query);
    uint ReadFormattedValue(IntPtr counter, out uint dataStatus, out double value);
    uint CloseQuery(IntPtr query);
}

/// <summary>Reads exact, independently reported GPU Engine counter instances.</summary>
public sealed partial class WindowsGpuEngineCounterReader : IGpuEngineTelemetryReader
{
    public const string Source = GpuEngineTelemetry.SourceName;
    public const int MaximumEngineInstances = 32;
    public const int MaximumProviderKeyUtf8Bytes = 128;
    private const uint Success = 0;
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhFormatDouble = 0x00000200;
    private const uint PdhValidData = 0;
    private const uint PdhNewData = 1;
    private const int MaximumExpandedPathCharacters = 1_048_576;
    private const string EnglishWildcardPath = @"\GPU Engine(*)\Utilization Percentage";

    private readonly IGpuEnginePdhApi pdh;
    private readonly TimeProvider clock;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    public WindowsGpuEngineCounterReader() : this(new PdhApi(), TimeProvider.System) { }

    internal WindowsGpuEngineCounterReader(IGpuEnginePdhApi pdh, TimeProvider clock,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.pdh = pdh ?? throw new ArgumentNullException(nameof(pdh));
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        this.delay = delay ?? ((interval, token) => Task.Delay(interval, token));
    }

    public async ValueTask<GpuEngineTelemetry> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IntPtr query = IntPtr.Zero;
        try
        {
            var status = pdh.OpenQuery(out query);
            if (status != Success || query == IntPtr.Zero)
                return Unavailable("counter_query_unavailable");

            status = pdh.AddEnglishWildcardCounter(query, EnglishWildcardPath, out var wildcardCounter);
            if (status != Success || wildcardCounter == IntPtr.Zero)
                return Unavailable("counter_provider_unavailable");
            status = pdh.GetLocalizedCounterPath(wildcardCounter, out var localizedWildcardPath);
            if (status != Success || string.IsNullOrWhiteSpace(localizedWildcardPath))
                return Unavailable("counter_provider_unavailable");
            var localWildcardPath = NormalizeLocalPath(localizedWildcardPath);
            if (localWildcardPath is null)
                return Unavailable("counter_provider_unavailable");
            var expansion = pdh.ExpandCounterPaths(localWildcardPath);
            if (expansion.Status != Success)
                return expansion.Truncated || expansion.Status == PdhMoreData
                    ? new(Source, "partial", clock.GetUtcNow(), "provider_instance_limit", [])
                    : Unavailable("counter_provider_unavailable");
            if (pdh.RemoveCounter(wildcardCounter) != Success)
                return Unavailable("counter_provider_unavailable");

            var paths = expansion.Paths.Take(MaximumEngineInstances).Select(NormalizeLocalPath).ToArray();
            var enumerationPartial = expansion.Truncated || expansion.Paths.Count > paths.Length;
            var partial = enumerationPartial;
            var rows = new List<GpuEngineUtilization>(paths.Length);
            var duplicateKeys = paths.Where(path => path is not null).GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var usablePaths = new List<(string Path, int RowIndex)>();

            foreach (var path in paths)
            {
                if (path is null
                    || !path.StartsWith(expansion.CounterPathPrefix, StringComparison.OrdinalIgnoreCase)
                    || !path.EndsWith(expansion.CounterPathSuffix, StringComparison.OrdinalIgnoreCase)
                    || !HasBoundedOpaqueKey(path, expansion.CounterPathPrefix, expansion.CounterPathSuffix))
                {
                    partial = true;
                    enumerationPartial = true;
                    continue;
                }
                if (duplicateKeys.Contains(path))
                {
                    partial = true;
                    enumerationPartial = true;
                    rows.Add(new(path, "unknown", "duplicate_provider_key", null));
                    continue;
                }
                usablePaths.Add((path, rows.Count));
                rows.Add(new(path, "unavailable", "counter_not_sampled", null));
            }

            if (usablePaths.Count == 0)
                return paths.Length == 0 && !partial
                    ? Unavailable("no_engine_counters")
                    : new(Source, partial ? "partial" : "unavailable", clock.GetUtcNow(),
                        partial ? "incomplete_counter_enumeration" : "no_valid_engine_counters", Array.AsReadOnly(rows.ToArray()));

            var handles = new List<(int RowIndex, IntPtr Counter)>(usablePaths.Count);
            foreach (var (path, rowIndex) in usablePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                status = pdh.AddCounter(query, path, out var counter);
                if (status == Success && counter != IntPtr.Zero)
                    handles.Add((rowIndex, counter));
                else
                {
                    partial = true;
                    rows[rowIndex] = new(path, "unavailable", "counter_instance_unavailable", null);
                }
            }

            if (handles.Count == 0)
                return new(Source, partial ? "partial" : "unavailable", clock.GetUtcNow(),
                    partial ? enumerationPartial ? "incomplete_counter_enumeration" : "incomplete_counter_sample" : "counter_instances_unavailable",
                    Array.AsReadOnly(rows.ToArray()));

            status = pdh.CollectQueryData(query);
            if (status != Success) return Unavailable("counter_sample_unavailable");
            await delay(TimeSpan.FromSeconds(1), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            status = pdh.CollectQueryData(query);
            if (status != Success) return Unavailable("counter_sample_unavailable");

            var usableValues = 0;
            foreach (var (rowIndex, counter) in handles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                status = pdh.ReadFormattedValue(counter, out var dataStatus, out var value);
                var existing = rows[rowIndex];
                if (status == Success && (dataStatus is PdhValidData or PdhNewData)
                    && double.IsFinite(value) && value is >= 0 and <= 100)
                {
                    rows[rowIndex] = existing with { State = "available", Reason = null, UtilizationPercent = value };
                    usableValues++;
                }
                else
                {
                    partial = true;
                    rows[rowIndex] = existing with { State = "unavailable", Reason = "invalid_counter_sample", UtilizationPercent = null };
                }
            }

            var observedAtUtc = clock.GetUtcNow();
            var state = partial ? usableValues > 0 ? "partial" : "unavailable" : "available";
            var reason = partial ? enumerationPartial ? "incomplete_counter_enumeration"
                : usableValues > 0 ? "incomplete_counter_sample" : "counter_sample_unavailable" : null;
            return new(Source, state, observedAtUtc, reason, Array.AsReadOnly(rows.ToArray()));
        }
        catch (DllNotFoundException)
        {
            return Unavailable("counter_provider_unavailable");
        }
        catch (EntryPointNotFoundException)
        {
            return Unavailable("counter_provider_unavailable");
        }
        finally
        {
            if (query != IntPtr.Zero) _ = pdh.CloseQuery(query);
        }
    }

    private GpuEngineTelemetry Unavailable(string reason) =>
        new(Source, "unavailable", clock.GetUtcNow(), reason, []);

    // PDH may return \\LOCALHOST\Object(instance)\Counter for a local wildcard.
    // Never pass a machine-qualified path to PDH or expose the machine in a provider key.
    private static string? NormalizeLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path[0] != '\\') return null;
        if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return path;
        var localPrefix = @"\\" + Environment.MachineName + @"\";
        if (!path.StartsWith(localPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var localPath = path[(localPrefix.Length - 1)..];
        return localPath.Length > 1 && localPath[1] != '\\' ? localPath : null;
    }

    private static bool HasBoundedOpaqueKey(string path, string prefix, string suffix)
    {
        if (prefix.Length == 0 || suffix.Length == 0 || path.Length <= prefix.Length + suffix.Length)
            return false;
        var key = path.AsSpan(prefix.Length, path.Length - prefix.Length - suffix.Length);
        return key.Length > 0 && Encoding.UTF8.GetByteCount(key) <= MaximumProviderKeyUtf8Bytes
            && key.ToString().All(character => !char.IsControl(character)
                && character is not ('\\' or '(' or ')'));
    }

    private sealed class PdhApi : IGpuEnginePdhApi
    {
        private const uint MaximumCounterInfoBytes = 1_048_576;

        public GpuEngineCounterExpansion ExpandCounterPaths(string localizedWildcard)
        {
            var instanceMarker = localizedWildcard.IndexOf("(*)", StringComparison.Ordinal);
            if (instanceMarker < 0 || localizedWildcard.IndexOf("(*)", instanceMarker + 3, StringComparison.Ordinal) >= 0)
                return new(0xC0000BC6, [], false);

            var prefix = localizedWildcard[..(instanceMarker + 1)];
            var suffix = localizedWildcard[(instanceMarker + 2)..];
            uint required = 0;
            var status = PdhMethods.PdhExpandWildCardPath(null, localizedWildcard, IntPtr.Zero, ref required, 0);
            if (status != PdhMoreData)
                return new(status, [], false, prefix, suffix);
            if (required == 0 || required > MaximumExpandedPathCharacters)
                return new(PdhMoreData, [], true, prefix, suffix);

            var bytes = checked((int)required * sizeof(char));
            var buffer = Marshal.AllocHGlobal(bytes);
            try
            {
                var capacity = required;
                status = PdhMethods.PdhExpandWildCardPath(null, localizedWildcard, buffer, ref capacity, 0);
                if (status != Success) return new(status, [], false, prefix, suffix);

                var paths = new List<string>();
                var offset = 0;
                while (offset + sizeof(char) <= bytes)
                {
                    if (Marshal.ReadInt16(buffer, offset) == 0) break;
                    var value = Marshal.PtrToStringUni(IntPtr.Add(buffer, offset));
                    if (string.IsNullOrEmpty(value)) break;
                    paths.Add(value);
                    offset += (value.Length + 1) * sizeof(char);
                    if (paths.Count > MaximumEngineInstances)
                        return new(Success, paths.Take(MaximumEngineInstances).ToArray(), true, prefix, suffix);
                }
                return new(Success, paths, false, prefix, suffix);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        public uint OpenQuery(out IntPtr query) => PdhMethods.PdhOpenQuery(null, 0, out query);
        public uint AddEnglishWildcardCounter(IntPtr query, string englishWildcardPath, out IntPtr counter) =>
            PdhMethods.PdhAddEnglishCounter(query, englishWildcardPath, 0, out counter);

        public uint GetLocalizedCounterPath(IntPtr counter, out string localizedWildcardPath)
        {
            localizedWildcardPath = string.Empty;
            uint infoBytes = 0;
            var status = PdhMethods.PdhGetCounterInfo(counter, false, ref infoBytes, IntPtr.Zero);
            if (status != PdhMoreData || infoBytes == 0 || infoBytes > MaximumCounterInfoBytes)
                return status;

            var info = Marshal.AllocHGlobal(checked((int)infoBytes));
            try
            {
                status = PdhMethods.PdhGetCounterInfo(counter, false, ref infoBytes, info);
                if (status != Success) return status;
                var fullPathOffset = Marshal.OffsetOf<PdhCounterInfo>(nameof(PdhCounterInfo.FullPath)).ToInt32();
                localizedWildcardPath = Marshal.PtrToStringUni(Marshal.ReadIntPtr(info, fullPathOffset)) ?? string.Empty;
                return string.IsNullOrWhiteSpace(localizedWildcardPath) ? 0xC0000BC6u : Success;
            }
            finally
            {
                Marshal.FreeHGlobal(info);
            }
        }

        public uint RemoveCounter(IntPtr counter) => PdhMethods.PdhRemoveCounter(counter);
        public uint AddCounter(IntPtr query, string exactPath, out IntPtr counter) =>
            PdhMethods.PdhAddCounter(query, exactPath, 0, out counter);
        public uint CollectQueryData(IntPtr query) => PdhMethods.PdhCollectQueryData(query);
        public uint ReadFormattedValue(IntPtr counter, out uint dataStatus, out double value)
        {
            var status = PdhMethods.PdhGetFormattedCounterValue(counter, PdhFormatDouble, out _, out var formatted);
            dataStatus = formatted.Status;
            value = formatted.DoubleValue;
            return status;
        }
        public uint CloseQuery(IntPtr query) => PdhMethods.PdhCloseQuery(query);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhCounterInfo
    {
        public uint Length;
        public uint Type;
        public uint Version;
        public uint Status;
        public int Scale;
        public int DefaultScale;
        public nuint UserData;
        public nuint QueryUserData;
        public IntPtr FullPath;
    }

    private static partial class PdhMethods
    {
        [LibraryImport("pdh.dll", EntryPoint = "PdhExpandWildCardPathW", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial uint PdhExpandWildCardPath(string? dataSource, string wildcardPath,
            IntPtr expandedPathList, ref uint pathListLength, uint flags);

        [LibraryImport("pdh.dll", EntryPoint = "PdhOpenQueryW", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial uint PdhOpenQuery(string? dataSource, nuint userData, out IntPtr query);

        [LibraryImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial uint PdhAddEnglishCounter(IntPtr query, string exactPath, nuint userData, out IntPtr counter);

        [LibraryImport("pdh.dll", EntryPoint = "PdhAddCounterW", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial uint PdhAddCounter(IntPtr query, string exactPath, nuint userData, out IntPtr counter);

        [LibraryImport("pdh.dll", EntryPoint = "PdhRemoveCounter")]
        internal static partial uint PdhRemoveCounter(IntPtr counter);

        [LibraryImport("pdh.dll", EntryPoint = "PdhGetCounterInfoW")]
        internal static partial uint PdhGetCounterInfo(IntPtr counter, [MarshalAs(UnmanagedType.U1)] bool retrieveExplainText,
            ref uint bufferSize, IntPtr buffer);

        [LibraryImport("pdh.dll", EntryPoint = "PdhCollectQueryData")]
        internal static partial uint PdhCollectQueryData(IntPtr query);

        [LibraryImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterValue")]
        internal static partial uint PdhGetFormattedCounterValue(IntPtr counter, uint format,
            out uint counterType, out PdhFormattedCounterValue value);

        [LibraryImport("pdh.dll", EntryPoint = "PdhCloseQuery")]
        internal static partial uint PdhCloseQuery(IntPtr query);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct PdhFormattedCounterValue
    {
        public uint Status;
        public double DoubleValue;
    }
}
