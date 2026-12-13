using System.Net.NetworkInformation;
using System.Globalization;
using System.Text;

namespace HostAgent.Infrastructure.Collectors;

internal sealed record NetworkInterfaceRate(
    Guid? AdapterId, int? InterfaceIndex, OperationalStatus Status, DateTimeOffset ObservedAtUtc,
    TimeSpan? Interval, double? ReceivedBytesPerSecond, double? SentBytesPerSecond, string? Reason)
{
    public string? Name { get; init; }
}

internal sealed record NetworkInterfaceRateReport(
    string Status, string? Reason, DateTimeOffset ObservedAtUtc, IReadOnlyList<NetworkInterfaceRate> Interfaces)
{
    public const string Source = "NetworkInterface.GetIPStatistics";
    public const string IdentityScope = "managed_windows_adapter_guid_and_ipv4_index";
    public int OmittedInterfaces { get; init; }
}

// Reports local interface octets independently. Bridge/VPN/interface results can
// describe overlapping traffic and must not be added together.
internal sealed class WindowsNetworkInterfaceRateReader
{
    internal const int MaximumInterfaces = 64;
    internal const int MaximumNameUtf8Bytes = 48;
    internal static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaximumInterval = TimeSpan.FromMinutes(2);

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly Func<IReadOnlyList<Adapter>> _enumerate;
    private readonly int _maximumInterfaces;
    private Dictionary<Guid, Previous> _previous = [];

    internal sealed record Adapter(string Id, int? Index, OperationalStatus Status, Func<Counters> ReadCounters)
    {
        public string? Name { get; init; }
    }
    internal sealed record Counters(long Received, long Sent);
    private sealed record CounterSample(Counters Values, long Timestamp);
    private sealed record Previous(int? Index, OperationalStatus Status, CounterSample? Sample,
        CounterSample? LastSample, string? Name);

    public WindowsNetworkInterfaceRateReader(TimeProvider? clock = null)
        : this(clock ?? TimeProvider.System, EnumerateAdapters)
    {
    }

    internal WindowsNetworkInterfaceRateReader(TimeProvider clock, Func<IReadOnlyList<Adapter>> enumerate)
        : this(clock, enumerate, MaximumInterfaces)
    {
    }

    internal WindowsNetworkInterfaceRateReader(TimeProvider clock, int maximumInterfaces)
        : this(clock, EnumerateAdapters, maximumInterfaces)
    {
    }

    private WindowsNetworkInterfaceRateReader(TimeProvider clock, Func<IReadOnlyList<Adapter>> enumerate,
        int maximumInterfaces)
    {
        if (maximumInterfaces is < 1 or > MaximumInterfaces) throw new ArgumentOutOfRangeException(nameof(maximumInterfaces));
        _clock = clock;
        _enumerate = enumerate;
        _maximumInterfaces = maximumInterfaces;
    }

    public NetworkInterfaceRateReport Read()
    {
        lock (_gate)
        {
            IReadOnlyList<Adapter> adapters;
            try
            {
                adapters = _enumerate();
            }
            catch (Exception error) when (IsReadFailure(error))
            {
                _previous.Clear();
                return new("unavailable", FailureReason(error), _clock.GetUtcNow(), []);
            }

            var identified = adapters.Select(adapter => (
                Adapter: adapter, Id: Guid.TryParse(adapter.Id, out var guid) && guid != Guid.Empty ? (Guid?)guid : null
            )).ToArray();
            var ambiguousIds = identified.Where(row => row.Id.HasValue).GroupBy(row => row.Id!.Value)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
            var ambiguousIndices = adapters.Where(adapter => adapter.Index is > 0).GroupBy(adapter => adapter.Index!.Value)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
            var seen = new HashSet<Guid>();
            var current = new Dictionary<Guid, Previous>();
            var rates = new List<NetworkInterfaceRate>(_maximumInterfaces);
            var limited = false;
            var omitted = 0;

            foreach (var (adapter, id) in identified.OrderBy(row => row.Id is null).ThenBy(row => row.Id))
            {
                if (id is { } known && !seen.Add(known)) continue;
                if (rates.Count == _maximumInterfaces)
                {
                    limited = true;
                    omitted++;
                    continue;
                }

                if (id is not { } valid || adapter.Index is not > 0)
                    rates.Add(WithoutRate(id, adapter, "interface_identity_unavailable"));
                else if (ambiguousIds.Contains(valid) || ambiguousIndices.Contains(adapter.Index.Value))
                    rates.Add(WithoutRate(valid, adapter, "interface_identity_ambiguous"));
                else
                    rates.Add(Observe(valid, adapter, current));
            }

            var now = _clock.GetUtcNow();
            var missing = _previous.Where(row => !seen.Contains(row.Key)).ToArray();
            for (var index = 0; index < missing.Length; index++)
            {
                var (id, prior) = missing[index];
                if (rates.Count == _maximumInterfaces)
                {
                    limited = true;
                    omitted += missing.Length - index;
                    break;
                }
                rates.Add(new NetworkInterfaceRate(id, prior.Index, OperationalStatus.Unknown, now,
                    null, null, null, "interface_missing") { Name = prior.Name });
            }
            _previous = current;
            var status = rates.Count == 0 ? "unknown"
                : limited || rates.Any(rate => rate.Reason is not null) ? "partial" : "available";
            return new(status, limited ? "interface_limit" : rates.Count == 0 ? "no_interfaces" : null,
                now, Array.AsReadOnly(rates.ToArray())) { OmittedInterfaces = omitted };
        }
    }

    private NetworkInterfaceRate Observe(Guid id, Adapter adapter, Dictionary<Guid, Previous> current)
    {
        _previous.TryGetValue(id, out var prior);
        var identityChanged = prior is not null ? prior.Index != adapter.Index
            : _previous.Any(row => row.Key != id && row.Value.Index == adapter.Index);
        var stateChanged = prior is not null && prior.Status != adapter.Status;
        current[id] = new(adapter.Index, adapter.Status, null, null, adapter.Name);
        if (adapter.Status != OperationalStatus.Up)
            return WithoutRate(id, adapter, stateChanged ? "interface_state_changed" : "interface_not_up");

        Counters counters;
        try
        {
            counters = adapter.ReadCounters();
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            return WithoutRate(id, adapter, FailureReason(error));
        }
        var timestamp = _clock.GetTimestamp();
        var now = _clock.GetUtcNow();
        if (counters.Received < 0 || counters.Sent < 0)
            return WithoutRate(id, adapter, "invalid_counter");
        var sample = new CounterSample(counters, timestamp);
        current[id] = new(adapter.Index, adapter.Status, sample, sample, adapter.Name);

        if (identityChanged) return WithoutRate(id, adapter, "interface_identity_changed");
        if (stateChanged) return WithoutRate(id, adapter, "interface_state_changed");
        if (prior?.Sample is not { } previous) return WithoutRate(id, adapter, "waiting_for_second_sample");
        var interval = _clock.GetElapsedTime(previous.Timestamp, timestamp);
        if (prior.LastSample is not { } last || _clock.GetElapsedTime(last.Timestamp, timestamp) <= TimeSpan.Zero)
            return WithoutRate(id, adapter, "invalid_interval", interval);
        if (interval > MaximumInterval) return WithoutRate(id, adapter, "sample_expired", interval);
        if (counters.Received < last.Values.Received || counters.Sent < last.Values.Sent)
            return WithoutRate(id, adapter, "counter_decreased", interval);
        if (interval < MinimumInterval)
        {
            current[id] = prior with { LastSample = sample };
            return WithoutRate(id, adapter, "invalid_interval", interval);
        }

        return new NetworkInterfaceRate(id, adapter.Index, adapter.Status, now, interval,
            (counters.Received - previous.Values.Received) / interval.TotalSeconds,
            (counters.Sent - previous.Values.Sent) / interval.TotalSeconds, null) { Name = adapter.Name };
    }

    private NetworkInterfaceRate WithoutRate(Guid? id, Adapter adapter, string reason, TimeSpan? interval = null) =>
        new NetworkInterfaceRate(id, adapter.Index, adapter.Status, _clock.GetUtcNow(), interval,
            null, null, reason) { Name = adapter.Name };

    private static IReadOnlyList<Adapter> EnumerateAdapters()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(CreateAdapter).ToArray();
    }

    private static Adapter CreateAdapter(NetworkInterface adapter)
    {
        // On Windows GetIPStatistics uses the IPv4 IfIndex from the same
        // managed enumeration object. It returns zeroes for index 0 and
        // does not expose the GUID/LUID from the queried native row.
        int? index = adapter.Supports(NetworkInterfaceComponent.IPv4)
            ? adapter.GetIPProperties().GetIPv4Properties()?.Index : null;
        return new Adapter(adapter.Id, index, adapter.OperationalStatus, () =>
        {
            var statistics = adapter.GetIPStatistics();
            return new(statistics.BytesReceived, statistics.BytesSent);
        }) { Name = SanitizeName(adapter.Name) };
    }

    internal static string? SanitizeName(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var result = new StringBuilder();
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate)
                continue;
            var text = rune.ToString();
            var count = Encoding.UTF8.GetByteCount(text);
            if (bytes + count > MaximumNameUtf8Bytes) break;
            result.Append(text);
            bytes += count;
        }
        var sanitized = result.ToString().Trim();
        return sanitized.Length == 0 ? null : sanitized;
    }

    private static bool IsReadFailure(Exception error) =>
        error is NetworkInformationException or UnauthorizedAccessException or NotSupportedException;

    private static string FailureReason(Exception error) => error switch
    {
        UnauthorizedAccessException => "access_denied",
        NetworkInformationException { NativeErrorCode: 5 or 10013 } => "access_denied",
        NetworkInformationException { NativeErrorCode: 1168 } => "interface_missing",
        NotSupportedException => "unsupported_source",
        _ => "counter_unavailable"
    };
}
