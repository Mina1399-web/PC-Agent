using System.Net.NetworkInformation;
using System.Diagnostics;
using HostAgent.Infrastructure.Collectors;
using Xunit;
using Xunit.Abstractions;
using Adapter = HostAgent.Infrastructure.Collectors.WindowsNetworkInterfaceRateReader.Adapter;

namespace HostAgent.Infrastructure.Tests;

public sealed class WindowsNetworkInterfaceRateReaderTests
{
    private static readonly Guid First = new(1, 0, 0, new byte[8]);
    private static readonly Guid Second = new(2, 0, 0, new byte[8]);
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private readonly ITestOutputHelper _output;

    public WindowsNetworkInterfaceRateReaderTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Reads_each_adapter_once_and_calculates_independent_rates_from_monotonic_time()
    {
        var clock = new TestClock();
        int reads = 0, enumerations = 0;
        long received = 100, sent = 200;
        var reader = new WindowsNetworkInterfaceRateReader(clock, () =>
        {
            enumerations++;
            return [
                new(First.ToString("B"), 7, OperationalStatus.Up, () => { reads++; return new(received, sent); }),
                new(Second.ToString("B"), 8, OperationalStatus.Up, () => { reads++; return new(500, 300); })
            ];
        });

        Assert.All(reader.Read().Interfaces, rate => AssertUnavailable(rate, "waiting_for_second_sample"));
        clock.Advance(TimeSpan.FromSeconds(4));
        clock.UtcNow = Start.AddHours(-1); // Wall-clock adjustment does not affect the denominator.
        received = 148;
        sent = 232;
        var report = reader.Read();

        Assert.Equal(2, enumerations);
        Assert.Equal(4, reads);
        Assert.Equal("available", report.Status);
        Assert.Equal(clock.UtcNow, report.ObservedAtUtc);
        Assert.Equal(12d, report.Interfaces[0].ReceivedBytesPerSecond);
        Assert.Equal(8d, report.Interfaces[0].SentBytesPerSecond);
        Assert.Equal(TimeSpan.FromSeconds(4), report.Interfaces[0].Interval);
        Assert.Equal(0d, report.Interfaces[1].ReceivedBytesPerSecond);
        Assert.Equal(0d, report.Interfaces[1].SentBytesPerSecond);
        Assert.Equal("managed_windows_adapter_guid_and_ipv4_index", NetworkInterfaceRateReport.IdentityScope);
    }

    [Theory]
    [InlineData(-1, "invalid_interval")]
    [InlineData(0, "invalid_interval")]
    [InlineData(999, "invalid_interval")]
    [InlineData(1000, null)]
    [InlineData(120000, null)]
    [InlineData(120001, "sample_expired")]
    public void Interval_bounds_are_inclusive_and_stale_or_reversed_time_never_returns_zero(int milliseconds, string? reason)
    {
        var clock = new TestClock();
        var reader = new WindowsNetworkInterfaceRateReader(clock, () => [Sample(First, 7)]);
        reader.Read();
        var interval = TimeSpan.FromMilliseconds(milliseconds);
        clock.Advance(interval);

        var rate = Assert.Single(reader.Read().Interfaces);
        Assert.Equal(interval, rate.Interval);
        if (reason is null)
        {
            Assert.Null(rate.Reason);
            Assert.Equal(0d, rate.ReceivedBytesPerSecond);
            Assert.Equal(0d, rate.SentBytesPerSecond);
        }
        else AssertUnavailable(rate, reason);
    }

    [Fact]
    public void Rapid_reads_preserve_baseline_until_a_full_interval_has_elapsed()
    {
        var clock = new TestClock();
        long received = 100, sent = 200;
        var reader = new WindowsNetworkInterfaceRateReader(clock, () => [Sample(First, 7, received, sent)]);
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "waiting_for_second_sample");

        clock.Advance(TimeSpan.FromMilliseconds(500));
        received = 110;
        sent = 205;
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "invalid_interval");

        clock.Advance(TimeSpan.FromMilliseconds(500));
        received = 130;
        sent = 215;
        var rate = Assert.Single(reader.Read().Interfaces);
        Assert.Null(rate.Reason);
        Assert.Equal(TimeSpan.FromSeconds(1), rate.Interval);
        Assert.Equal(30d, rate.ReceivedBytesPerSecond);
        Assert.Equal(15d, rate.SentBytesPerSecond);
    }

    [Fact]
    public void Counter_decrease_during_a_short_interval_starts_a_new_baseline()
    {
        var clock = new TestClock();
        long received = 100, sent = 200;
        var reader = new WindowsNetworkInterfaceRateReader(clock, () => [Sample(First, 7, received, sent)]);
        reader.Read();

        clock.Advance(TimeSpan.FromMilliseconds(500));
        received = 10;
        sent = 20;
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "counter_decreased");

        clock.Advance(TimeSpan.FromMilliseconds(500));
        received = 110;
        sent = 220;
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "invalid_interval");

        clock.Advance(TimeSpan.FromMilliseconds(500));
        received = 120;
        sent = 225;
        var rate = Assert.Single(reader.Read().Interfaces);
        Assert.Null(rate.Reason);
        Assert.Equal(TimeSpan.FromSeconds(1), rate.Interval);
        Assert.Equal(110d, rate.ReceivedBytesPerSecond);
        Assert.Equal(205d, rate.SentBytesPerSecond);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Counter_falling_after_a_short_intermediate_read_discards_both_rates(bool receiveFalls)
    {
        var clock = new TestClock();
        long received = 100, sent = 200;
        var reader = new WindowsNetworkInterfaceRateReader(clock, () => [Sample(First, 7, received, sent)]);
        reader.Read();

        clock.Advance(TimeSpan.FromMilliseconds(500));
        received = receiveFalls ? 1000 : 110;
        sent = receiveFalls ? 210 : 1000;
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "invalid_interval");

        clock.Advance(TimeSpan.FromMilliseconds(500));
        received = 120;
        sent = 220;
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "counter_decreased");

        clock.Advance(TimeSpan.FromSeconds(1));
        received = 130;
        sent = 230;
        var rate = Assert.Single(reader.Read().Interfaces);
        Assert.Null(rate.Reason);
        Assert.Equal(10d, rate.ReceivedBytesPerSecond);
        Assert.Equal(10d, rate.SentBytesPerSecond);
    }

    [Fact]
    public void Reversed_time_after_a_short_intermediate_read_discards_the_old_baseline()
    {
        var clock = new TestClock();
        long received = 100;
        var reader = new WindowsNetworkInterfaceRateReader(clock, () => [Sample(First, 7, received, 0)]);
        reader.Read();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        received = 200;
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "invalid_interval");
        clock.Advance(TimeSpan.FromMilliseconds(-250));
        received = 250;
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "invalid_interval");
        clock.Advance(TimeSpan.FromSeconds(1));
        received = 300;
        var rate = Assert.Single(reader.Read().Interfaces);
        Assert.Null(rate.Reason);
        Assert.Equal(50d, rate.ReceivedBytesPerSecond);
    }

    [Fact]
    public void Either_decreasing_counter_requires_a_fresh_baseline_for_both_directions()
    {
        var clock = new TestClock();
        long received = 100, sent = 200;
        var reader = new WindowsNetworkInterfaceRateReader(clock, () => [Sample(First, 7, received, sent)]);
        reader.Read();
        clock.Advance();
        received = 90;
        sent = 210;
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "counter_decreased");

        clock.Advance();
        received = 96;
        sent = 214;
        var rate = Assert.Single(reader.Read().Interfaces);
        Assert.Equal(6d, rate.ReceivedBytesPerSecond);
        Assert.Equal(4d, rate.SentBytesPerSecond);

        clock.Advance();
        received = -1;
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "invalid_counter");
        clock.Advance();
        received = 110;
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "waiting_for_second_sample");
    }

    [Fact]
    public void Missing_adapter_is_reported_once_and_its_return_starts_a_new_baseline()
    {
        var clock = new TestClock();
        Adapter[] adapters = [Sample(First, 7)];
        var reader = new WindowsNetworkInterfaceRateReader(clock, () => adapters);
        reader.Read();
        clock.Advance();
        adapters = [];
        var missing = Assert.Single(reader.Read().Interfaces);
        Assert.Equal(First, missing.AdapterId);
        AssertUnavailable(missing, "interface_missing");
        Assert.Empty(reader.Read().Interfaces);

        clock.Advance();
        adapters = [Sample(First, 7, 100, 100)];
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "waiting_for_second_sample");
    }

    [Fact]
    public void Index_or_guid_change_breaks_identity_and_operational_change_breaks_comparability()
    {
        var clock = new TestClock();
        var adapter = Sample(First, 7);
        var reader = new WindowsNetworkInterfaceRateReader(clock, () => [adapter]);
        reader.Read();
        clock.Advance();
        adapter = Sample(First, 8, 100, 100);
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "interface_identity_changed");

        clock.Advance();
        adapter = Sample(Second, 8, 200, 200);
        var replaced = reader.Read().Interfaces;
        AssertUnavailable(Assert.Single(replaced, rate => rate.AdapterId == Second), "interface_identity_changed");
        AssertUnavailable(Assert.Single(replaced, rate => rate.AdapterId == First), "interface_missing");

        clock.Advance();
        adapter = adapter with { Status = OperationalStatus.Down, ReadCounters = () => throw new InvalidOperationException() };
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "interface_state_changed");
        clock.Advance();
        adapter = Sample(Second, 8, 300, 300);
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "interface_state_changed");
    }

    [Fact]
    public void Unverified_and_ambiguous_indices_never_call_the_counter_source()
    {
        var clock = new TestClock();
        var reader = new WindowsNetworkInterfaceRateReader(clock, () =>
        [
            new(First.ToString(), 0, OperationalStatus.Up, UnexpectedRead),
            new(Guid.NewGuid().ToString(), null, OperationalStatus.Up, UnexpectedRead),
            new("not-a-guid", 42, OperationalStatus.Up, UnexpectedRead),
            new(Second.ToString(), 42, OperationalStatus.Up, UnexpectedRead),
            new(Guid.Empty.ToString(), 50, OperationalStatus.Up, UnexpectedRead)
        ]);

        var results = reader.Read().Interfaces;
        AssertUnavailable(Assert.Single(results, rate => rate.AdapterId == First), "interface_identity_unavailable");
        AssertUnavailable(Assert.Single(results, rate => rate.AdapterId == Second), "interface_identity_ambiguous");
        Assert.All(results.Where(rate => rate.AdapterId is null), rate => AssertUnavailable(rate, "interface_identity_unavailable"));
    }

    [Fact]
    public void Duplicate_guid_and_index_are_never_combined_or_sampled()
    {
        var clock = new TestClock();
        var reader = new WindowsNetworkInterfaceRateReader(clock, () =>
        [
            new(First.ToString(), 7, OperationalStatus.Up, UnexpectedRead),
            new(First.ToString("B"), 8, OperationalStatus.Up, UnexpectedRead),
            new(Second.ToString(), 8, OperationalStatus.Up, UnexpectedRead)
        ]);

        var rates = reader.Read().Interfaces;
        Assert.Equal(2, rates.Count);
        Assert.All(rates, rate => AssertUnavailable(rate, "interface_identity_ambiguous"));
    }

    [Fact]
    public void A_denied_counter_or_failed_enumeration_invalidates_the_preceding_read()
    {
        var clock = new TestClock();
        var adapter = Sample(First, 7);
        var denyEnumeration = false;
        var reader = new WindowsNetworkInterfaceRateReader(clock, () => denyEnumeration
            ? throw new UnauthorizedAccessException() : [adapter]);
        reader.Read();
        clock.Advance();
        adapter = adapter with { ReadCounters = () => throw new NetworkInformationException(5) };
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "access_denied");
        clock.Advance();
        adapter = Sample(First, 7, 100, 100);
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "waiting_for_second_sample");

        denyEnumeration = true;
        var report = reader.Read();
        Assert.Equal("unavailable", report.Status);
        Assert.Equal("access_denied", report.Reason);
        Assert.Empty(report.Interfaces);
        denyEnumeration = false;
        clock.Advance();
        AssertUnavailable(Assert.Single(reader.Read().Interfaces), "waiting_for_second_sample");
    }

    [Theory]
    [InlineData(16, 16, 0)]
    [InlineData(17, 17, 0)]
    [InlineData(64, 64, 0)]
    [InlineData(65, 64, 1)]
    public void Bounds_counter_reads_and_reports_omitted_interfaces(int inputCount, int expectedCount, int expectedOmitted)
    {
        var clock = new TestClock();
        var reads = 0;
        var adapters = Enumerable.Range(1, inputCount).Reverse().Select(index => new Adapter(
            new Guid(index, 0, 0, new byte[8]).ToString(), index, OperationalStatus.Up,
            () => { reads++; return new(0, 0); })).ToArray();
        var reader = new WindowsNetworkInterfaceRateReader(clock, () => adapters);

        var report = reader.Read();

        // A first read is intentionally not a rate-bearing success: it is waiting for a second sample.
        Assert.Equal("partial", report.Status);
        Assert.Equal(expectedOmitted == 0 ? null : "interface_limit", report.Reason);
        Assert.Equal(expectedOmitted, report.OmittedInterfaces);
        Assert.Equal(expectedCount, report.Interfaces.Count);
        Assert.Equal(expectedCount, reads);
        Assert.Equal(Enumerable.Range(1, expectedCount).Select(index => (int?)index),
            report.Interfaces.Select(rate => rate.InterfaceIndex));
    }

    [Fact]
    public void Adapter_names_are_control_free_and_limited_by_utf8_bytes()
    {
        var value = "a\u0001\u200B" + string.Concat(Enumerable.Repeat("界", 18));

        var sanitized = WindowsNetworkInterfaceRateReader.SanitizeName(value);

        Assert.NotNull(sanitized);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(sanitized) <= 48);
        Assert.DoesNotContain('\u0001', sanitized);
        Assert.DoesNotContain('\u200B', sanitized);
        Assert.EndsWith("界", sanitized);
    }

    [Fact]
    public void Read_only_host_measurement_compares_reader_cost_at_16_and_64_interfaces()
    {
        if (Environment.GetEnvironmentVariable("HOSTAGENT_TEST_PASSIVE_NETWORK_RATE_COST") != "1") return;

        using var process = Process.GetCurrentProcess();
        foreach (var limit in new[] { 16, 64 })
        {
            var reader = new WindowsNetworkInterfaceRateReader(TimeProvider.System, limit);
            var elapsed = new List<double>(10);
            process.Refresh();
            var cpuBefore = process.TotalProcessorTime;
            var memoryBefore = process.WorkingSet64;
            var maximumRows = 0;
            for (var iteration = 0; iteration < 10; iteration++)
            {
                var timer = Stopwatch.StartNew();
                var report = reader.Read();
                timer.Stop();
                elapsed.Add(timer.Elapsed.TotalMilliseconds);
                maximumRows = Math.Max(maximumRows, report.Interfaces.Count);
                Assert.InRange(report.Interfaces.Count, 0, limit);
            }
            process.Refresh();
            var cpuDelta = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            var memoryDelta = process.WorkingSet64 - memoryBefore;
            elapsed.Sort();
            _output.WriteLine($"limit={limit}; max_rows={maximumRows}; median_ms={elapsed[elapsed.Count / 2]:F3}; p95_ms={elapsed[^1]:F3}; max_ms={elapsed[^1]:F3}; cpu_ms={cpuDelta:F3}; working_set_delta_bytes={memoryDelta}");
            Assert.All(elapsed, value => Assert.InRange(value, 0, 5_000));
        }
    }

    private static void AssertUnavailable(NetworkInterfaceRate rate, string reason)
    {
        Assert.Equal(reason, rate.Reason);
        Assert.Null(rate.ReceivedBytesPerSecond);
        Assert.Null(rate.SentBytesPerSecond);
    }

    private static Adapter Sample(Guid id, int index, long received = 0, long sent = 0) =>
        new(id.ToString(), index, OperationalStatus.Up, () => new(received, sent));

    private static WindowsNetworkInterfaceRateReader.Counters UnexpectedRead() => throw new InvalidOperationException();

    private sealed class TestClock : TimeProvider
    {
        private long _timestamp;
        public DateTimeOffset UtcNow { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => UtcNow;
        public override long GetTimestamp() => _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan? by = null)
        {
            var elapsed = by ?? TimeSpan.FromSeconds(1);
            UtcNow += elapsed;
            _timestamp += elapsed.Ticks;
        }
    }
}
