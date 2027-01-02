using Microsoft.Extensions.Logging;

namespace HostAgent.Service;

// Stable EventLog discriminators. Do not rely on Windows' rendered message to
// identify a producer: the installed message-resource template may be unavailable.
internal static class ServiceWarningEvents
{
    internal static readonly EventId CollectorStatus = new(2101, nameof(CollectorStatus));
    internal static readonly EventId BaselineDegraded = new(2102, nameof(BaselineDegraded));
    internal static readonly EventId SnapshotIgnored = new(2103, nameof(SnapshotIgnored));
    internal static readonly EventId CollectionWorker = new(2104, nameof(CollectionWorker));
    internal static readonly EventId OutboundWorker = new(2201, nameof(OutboundWorker));
    internal static readonly EventId HeartbeatWorker = new(2202, nameof(HeartbeatWorker));
    internal static readonly EventId ShutdownHeartbeat = new(2203, nameof(ShutdownHeartbeat));
    internal static readonly EventId ViewDispatchFailure = new(2301, nameof(ViewDispatchFailure));
    internal static readonly EventId ViewDispatchSlow = new(2302, nameof(ViewDispatchSlow));
    internal static readonly EventId ViewPipeFailure = new(2303, nameof(ViewPipeFailure));
    internal static readonly EventId ViewWorkerFailure = new(2304, nameof(ViewWorkerFailure));
    internal static readonly EventId AdminConnectionRejected = new(2305, nameof(AdminConnectionRejected));
}

// Only use for repeated observational warning states, never for individual
// errors or security/authorization events. A changed state is always emitted.
internal sealed class WarningRepeatLimiter(TimeProvider clock)
{
    internal static readonly TimeSpan RepeatInterval = TimeSpan.FromMinutes(15);
    internal const int MaximumScopes = 64;
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _states = new(StringComparer.Ordinal);
    private readonly record struct Entry(string State, long ReportedAt, int Repeats);

    internal bool ShouldReport(string scope, string state, out int suppressedRepeats)
    {
        lock (_sync)
        {
            var now = clock.GetTimestamp();
            suppressedRepeats = 0;
            if (!_states.TryGetValue(scope, out var previous))
            {
                // Capacity exhaustion is deliberately fail-open for logging.
                if (_states.Count < MaximumScopes) _states.Add(scope, new(state, now, 0));
                return true;
            }
            var elapsed = clock.GetElapsedTime(previous.ReportedAt, now);
            if (string.Equals(previous.State, state, StringComparison.Ordinal) &&
                elapsed >= TimeSpan.Zero && elapsed < RepeatInterval)
            {
                _states[scope] = previous with { Repeats = previous.Repeats == int.MaxValue ? int.MaxValue : previous.Repeats + 1 };
                return false;
            }
            suppressedRepeats = previous.Repeats;
            _states[scope] = new(state, now, 0);
            return true;
        }
    }

    internal void Reset(string scope)
    {
        lock (_sync) _states.Remove(scope);
    }
}
