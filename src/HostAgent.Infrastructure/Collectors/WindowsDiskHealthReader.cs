using System.Runtime.InteropServices;
using HostAgent.Core.Models.Telemetry;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.Infrastructure.Collectors;

public interface IDiskHealthReader
{
    ValueTask<DiskHealthReadResult> ReadAsync(CancellationToken cancellationToken);
}

internal interface IWindowsDiskHealthNativeQuery
{
    SafeFileHandle CreateFile(string path, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile, out int error);

    bool DeviceIoControl(SafeFileHandle handle, uint controlCode, IntPtr input, uint inputLength,
        byte[] output, uint outputLength, out uint bytesReturned, IntPtr overlapped, out int error);
}

// Read-only Windows failure prediction. Unsupported devices yield no claim of health.
// One native probe at a time; a stalled driver cannot accumulate worker threads.
public sealed partial class WindowsDiskHealthReader : IDiskHealthReader
{
    private const int AccessDenied = 5;
    private readonly object _gate = new();
    private readonly IWindowsDiskHealthNativeQuery _nativeQuery;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _readTimeout;
    private Task<DiskHealthReadResult>? _pending;
    private DateTimeOffset _started;

    public WindowsDiskHealthReader()
        : this(new WindowsDiskHealthNativeQuery(), static () => DateTimeOffset.UtcNow, TimeSpan.FromSeconds(3))
    {
    }

    internal WindowsDiskHealthReader(
        IWindowsDiskHealthNativeQuery nativeQuery,
        Func<DateTimeOffset> utcNow,
        TimeSpan readTimeout)
    {
        _nativeQuery = nativeQuery;
        _utcNow = utcNow;
        _readTimeout = readTimeout;
    }

    public async ValueTask<DiskHealthReadResult> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<DiskHealthReadResult> pending;
        lock (_gate)
        {
            if (_pending is null || _pending.IsCompleted && _utcNow() - _started > DiskHealthCoverage.MaximumAge)
            {
                _started = _utcNow();
                _pending = Task.Run(Probe);
            }
            pending = _pending;
        }
        try { return await pending.WaitAsync(_readTimeout, cancellationToken); }
        catch (TimeoutException) { return Unavailable(DiskHealthCoverage.ReadTimeout); }
    }

    private DiskHealthReadResult Probe()
    {
        var requestedAtUtc = _utcNow();
        var results = new List<DiskHealthTelemetry>();
        var accessDeniedObserved = false;
        for (var index = 0; index < DiskHealthCoverage.CandidateIndexLimit; index++)
        {
            var device = "PhysicalDrive" + index;
            using var handle = _nativeQuery.CreateFile(@"\\.\" + device, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero, out var openError);
            if (handle.IsInvalid)
            {
                accessDeniedObserved |= openError == AccessDenied;
                continue;
            }
            var buffer = new byte[516]; // STORAGE_PREDICT_FAILURE: ULONG plus 512 vendor bytes.
            const uint predictFailure = 0x002D1100;
            var queried = _nativeQuery.DeviceIoControl(handle, predictFailure, IntPtr.Zero, 0, buffer, (uint)buffer.Length, out var returned, IntPtr.Zero, out var queryError);
            if (!queried || returned != buffer.Length)
            {
                accessDeniedObserved |= queryError == AccessDenied;
                continue;
            }
            var failed = BitConverter.ToUInt32(buffer, 0) != 0;
            results.Add(new(device, failed ? "FailurePredicted" : "NoFailurePredicted", failed ? "smart_failure_predicted" : null)
            { ObservedAtUtc = _utcNow() });
        }
        var completedAtUtc = _utcNow();
        var devices = results.AsReadOnly();
        var coverage = new DiskHealthCoverage(
            DiskHealthCoverage.StoragePredictFailureSource,
            requestedAtUtc,
            completedAtUtc,
            devices.Count == 0 ? DiskHealthCoverage.Unavailable : DiskHealthCoverage.DeviceScoped,
            devices.Count == 0 ? (accessDeniedObserved ? DiskHealthCoverage.NoResponsesAccessDenied : DiskHealthCoverage.NoSupportedResponses) : DiskHealthCoverage.BoundedIndexScan,
            DiskHealthCoverage.CandidateIndexLimit,
            devices.Count);
        return new DiskHealthReadResult(coverage, devices);
    }

    private DiskHealthReadResult Unavailable(string reason) => new(
        new DiskHealthCoverage(
            DiskHealthCoverage.StoragePredictFailureSource,
            _utcNow(),
            null,
            DiskHealthCoverage.Unavailable,
            reason,
            null,
            null),
        Array.Empty<DiskHealthTelemetry>());

    private sealed class WindowsDiskHealthNativeQuery : IWindowsDiskHealthNativeQuery
    {
        public SafeFileHandle CreateFile(string path, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
            uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile, out int error)
        {
            var handle = WindowsDiskHealthReader.CreateFile(path, desiredAccess, shareMode, securityAttributes, creationDisposition, flagsAndAttributes, templateFile);
            // Capture the native error before any disposal or further call can overwrite the thread's last error.
            error = handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
            return handle;
        }

        public bool DeviceIoControl(SafeFileHandle handle, uint controlCode, IntPtr input, uint inputLength,
            byte[] output, uint outputLength, out uint bytesReturned, IntPtr overlapped, out int error)
        {
            var succeeded = WindowsDiskHealthReader.DeviceIoControl(handle, controlCode, input, inputLength, output, outputLength, out bytesReturned, overlapped);
            // Capture the native error before the caller can make any other native call on this thread.
            error = succeeded ? 0 : Marshal.GetLastPInvokeError();
            return succeeded;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, uint inputLength,
        [Out] byte[] output, uint outputLength, out uint returned, IntPtr overlapped);
}
