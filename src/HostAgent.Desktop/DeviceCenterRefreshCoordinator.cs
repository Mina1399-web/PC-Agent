using System;
using System.Threading;
using System.Threading.Tasks;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.Desktop;

internal sealed class DeviceCenterRefreshCoordinator
{
    private readonly Func<CancellationToken, Task<DeviceCenterSnapshot>> _read;
    private readonly object _sync = new();
    private CancellationTokenSource? _active;
    private long _generation;

    internal DeviceCenterRefreshCoordinator(Func<CancellationToken, Task<DeviceCenterSnapshot>> read) =>
        _read = read ?? throw new ArgumentNullException(nameof(read));

    internal async Task<DeviceCenterSnapshot?> RefreshAsync()
    {
        var current = new CancellationTokenSource();
        CancellationTokenSource? previous;
        long generation;
        lock (_sync)
        {
            generation = ++_generation;
            previous = _active;
            _active = current;
        }
        CancelRequest(previous);

        try
        {
            var snapshot = await _read(current.Token);
            lock (_sync)
                return generation == _generation && ReferenceEquals(current, _active) ? snapshot : null;
        }
        catch (OperationCanceledException) when (!IsCurrent(generation, current))
        {
            return null;
        }
        catch (Exception) when (!IsCurrent(generation, current))
        {
            return null;
        }
        finally
        {
            lock (_sync)
                if (ReferenceEquals(current, _active)) _active = null;
            current.Dispose();
        }
    }

    internal void Cancel()
    {
        CancellationTokenSource? active;
        lock (_sync)
        {
            ++_generation;
            active = _active;
            _active = null;
        }
        CancelRequest(active);
    }

    private bool IsCurrent(long generation, CancellationTokenSource request)
    {
        lock (_sync) return generation == _generation && ReferenceEquals(request, _active);
    }

    private static void CancelRequest(CancellationTokenSource? request)
    {
        if (request is null) return;
        try { request.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
