using HostAgent.Core.Models.Telemetry;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Service;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class WindowsGpuEngineCounterReaderTests
{
    private static readonly DateTimeOffset SampleTime = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Read_keeps_each_opaque_provider_instance_as_an_independent_value()
    {
        const string localizedWildcard = @"\Moteur GPU(*)\Pourcentage d'utilisation";
        var prefix = @"\Moteur GPU(";
        var suffix = @")\Pourcentage d'utilisation";
        var first = CounterPath("pid_42_luid_0x00000000_0x0000A001_phys_0_eng_3", prefix, suffix);
        var second = CounterPath("pid_77_luid_0x00000000_0x0000B002_phys_0_eng_1_activité", prefix, suffix);
        var api = new FakePdhApi([first, second], [Sample(73.5), Sample(61.25)], localizedWildcard);
        var reader = CreateReader(api);

        var result = await reader.ReadAsync(CancellationToken.None);

        Assert.Equal("available", result.State);
        Assert.Equal(SampleTime, result.ObservedAtUtc);
        Assert.Equal(2, result.Engines.Count);
        Assert.Equal(first, result.Engines[0].ProviderKey);
        Assert.Equal(73.5, result.Engines[0].UtilizationPercent);
        Assert.Equal(second, result.Engines[1].ProviderKey);
        Assert.Equal(61.25, result.Engines[1].UtilizationPercent);
        Assert.Equal(2, api.AddedPaths.Count);
        Assert.Equal(new[] { first, second }, api.AddedPaths);
        Assert.Equal("open", api.Calls[0]);
        Assert.Equal("addEnglishWildcard:\\GPU Engine(*)\\Utilization Percentage", api.Calls[1]);
        Assert.Equal("getLocalizedWildcard", api.Calls[2]);
        Assert.Equal($"expand:{localizedWildcard}", api.Calls[3]);
        Assert.Equal("removeWildcard", api.Calls[4]);
        Assert.StartsWith("addExact:", api.Calls[5], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_preserves_slash_in_provider_enumerated_instance_key()
    {
        var path = CounterPath("pid_42_luid_0xA_eng_1/parent_instance");
        var api = new FakePdhApi([path], [Sample(44.5)]);

        var result = await CreateReader(api).ReadAsync(CancellationToken.None);

        Assert.Equal("available", result.State);
        Assert.Equal(path, Assert.Single(result.Engines).ProviderKey);
        Assert.Equal(path, Assert.Single(api.AddedPaths));
    }

    [Fact]
    public async Task Read_marks_an_invalid_instance_partial_without_carrying_a_value()
    {
        var first = CounterPath("pid_1_luid_0xA_eng_1");
        var second = CounterPath("pid_2_luid_0xB_eng_2");
        var api = new FakePdhApi([first, second], [Sample(20), new(0, 0xC0000BC6, 99)]);

        var result = await CreateReader(api).ReadAsync(CancellationToken.None);

        Assert.Equal("partial", result.State);
        Assert.Equal("incomplete_counter_sample", result.Reason);
        Assert.Equal("available", result.Engines[0].State);
        Assert.Equal(20, result.Engines[0].UtilizationPercent);
        Assert.Equal("unavailable", result.Engines[1].State);
        Assert.Null(result.Engines[1].UtilizationPercent);
    }

    [Fact]
    public async Task Read_caps_instances_and_reports_incomplete_enumeration()
    {
        var paths = Enumerable.Range(0, WindowsGpuEngineCounterReader.MaximumEngineInstances + 1)
            .Select(index => CounterPath($"opaque_{index}"))
            .ToArray();
        var api = new FakePdhApi(paths, Enumerable.Repeat(Sample(1), paths.Length).ToArray());

        var result = await CreateReader(api).ReadAsync(CancellationToken.None);

        Assert.Equal("partial", result.State);
        Assert.Equal("incomplete_counter_enumeration", result.Reason);
        Assert.Equal(WindowsGpuEngineCounterReader.MaximumEngineInstances, result.Engines.Count);
        Assert.Equal(WindowsGpuEngineCounterReader.MaximumEngineInstances, api.AddedPaths.Count);
    }

    [Fact]
    public async Task Read_reports_empty_enumeration_unavailable()
    {
        var result = await CreateReader(new FakePdhApi([], [])).ReadAsync(CancellationToken.None);

        Assert.Equal("unavailable", result.State);
        Assert.Equal("no_engine_counters", result.Reason);
        Assert.Empty(result.Engines);
    }

    [Fact]
    public async Task Read_rejects_malformed_and_duplicate_provider_keys_without_fabricating_values()
    {
        var valid = CounterPath("pid_1_luid_0xA_eng_1");
        var malformed = CounterPath("pid_2_\\\"luid");
        var result = await CreateReader(new FakePdhApi([valid, malformed, valid],
            [Sample(35), Sample(90), Sample(80)])).ReadAsync(CancellationToken.None);

        Assert.Equal("partial", result.State);
        Assert.Equal("incomplete_counter_enumeration", result.Reason);
        var duplicateRows = result.Engines.Where(engine => engine.Reason == "duplicate_provider_key").ToArray();
        Assert.Equal(2, duplicateRows.Length);
        Assert.All(duplicateRows, row => Assert.Null(row.UtilizationPercent));
        Assert.DoesNotContain(result.Engines, row => row.ProviderKey == malformed);
    }

    [Fact]
    public async Task Read_prefers_enumeration_reason_when_enumeration_and_sampling_are_both_incomplete()
    {
        var malformed = CounterPath("pid_2_\\\"luid");
        var valid = CounterPath("pid_1_luid_0xA_eng_1");
        var api = new FakePdhApi([malformed, valid], [new(0xC0000BC6, 0xC0000BC6, 20)]);

        var result = await CreateReader(api).ReadAsync(CancellationToken.None);

        Assert.Equal("unavailable", result.State);
        Assert.Equal("incomplete_counter_enumeration", result.Reason);
        Assert.Single(result.Engines);
        Assert.Null(result.Engines[0].UtilizationPercent);
    }

    [Fact]
    public async Task Read_reports_expansion_failure_without_adding_exact_counters()
    {
        var api = new FakePdhApi([], []) { ExpansionStatus = 0xC0000BC6 };

        var result = await CreateReader(api).ReadAsync(CancellationToken.None);

        Assert.Equal("unavailable", result.State);
        Assert.Equal("counter_provider_unavailable", result.Reason);
        Assert.Empty(api.AddedPaths);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void Cache_redacts_all_engine_values_for_invalid_or_expired_sample_time(int timeOffsetMinutes)
    {
        var cache = new GpuEngineStatusCache();
        var at = timeOffsetMinutes < 0 ? SampleTime.AddMinutes(-16) : SampleTime.AddMinutes(1);
        cache.Publish(new(WindowsGpuEngineCounterReader.Source, "available", at, null,
            [new(CounterPath("pid_1_luid_0xA_eng_1"), "available", null, 47)]), CancellationToken.None);

        var result = cache.Read(SampleTime);

        Assert.Equal(timeOffsetMinutes < 0 ? "stale" : "unknown", result.State);
        Assert.Null(result.Engines[0].UtilizationPercent);
        Assert.Equal(timeOffsetMinutes < 0 ? "sample_expired" : "invalid_sample_time", result.Reason);
    }

    [Fact]
    public void Cache_redacts_available_values_when_sample_time_is_missing()
    {
        var cache = new GpuEngineStatusCache();
        cache.Publish(new(WindowsGpuEngineCounterReader.Source, "available", null, null,
            [new(CounterPath("pid_1_luid_0xA_eng_1"), "available", null, 47)]), CancellationToken.None);

        var result = cache.Read(SampleTime);

        Assert.Equal("unknown", result.State);
        Assert.Equal("invalid_sample_time", result.Reason);
        Assert.Null(result.Engines[0].UtilizationPercent);
    }

    [Fact]
    public async Task Read_normalizes_only_exact_local_machine_qualified_paths()
    {
        var local = CounterPath("pid_42_luid_0xA_eng_1");
        var qualified = @"\\" + Environment.MachineName.ToUpperInvariant() + local;
        var foreign = @"\\" + Environment.MachineName + "-foreign" + CounterPath("foreign");
        var malformed = @"\\" + Environment.MachineName + @"\" + CounterPath("malformed");
        var api = new FakePdhApi([qualified, foreign, malformed], [Sample(44.5)]);
        var result = await CreateReader(api).ReadAsync(CancellationToken.None);
        Assert.Equal("partial", result.State);
        Assert.Equal("incomplete_counter_enumeration", result.Reason);
        Assert.Equal(local, Assert.Single(result.Engines).ProviderKey);
        Assert.Equal(44.5, Assert.Single(result.Engines).UtilizationPercent);
        Assert.Equal(local, Assert.Single(api.AddedPaths));
    }

    [Fact]
    public async Task Read_rejects_duplicate_local_and_qualified_aliases()
    {
        var local = CounterPath("pid_42_luid_0xA_eng_1");
        var qualified = @"\\" + Environment.MachineName.ToLowerInvariant() + local;
        var api = new FakePdhApi([local, qualified], []);
        var result = await CreateReader(api).ReadAsync(CancellationToken.None);
        Assert.Equal("partial", result.State);
        Assert.Equal(2, result.Engines.Count);
        Assert.All(result.Engines, row =>
        {
            Assert.Equal(local, row.ProviderKey);
            Assert.Equal("duplicate_provider_key", row.Reason);
            Assert.Null(row.UtilizationPercent);
        });
        Assert.Empty(api.AddedPaths);
    }

    [Fact]
    public async Task Read_normalizes_local_wildcard_before_expansion()
    {
        const string wildcard = @"\GPU Engine(*)\Utilization Percentage";
        var local = CounterPath("pid_42");
        var api = new FakePdhApi([local], [Sample(9)], @"\\" + Environment.MachineName + wildcard);
        var result = await CreateReader(api).ReadAsync(CancellationToken.None);
        Assert.Equal("available", result.State);
        Assert.Contains($"expand:{wildcard}", api.Calls);
        Assert.Equal(local, Assert.Single(api.AddedPaths));
    }

    [Fact]
    public async Task Read_rejects_foreign_wildcard_before_expansion()
    {
        var api = new FakePdhApi([], [], @"\\" + Environment.MachineName + @"-foreign\GPU Engine(*)\Utilization Percentage");
        var result = await CreateReader(api).ReadAsync(CancellationToken.None);
        Assert.Equal("unavailable", result.State);
        Assert.DoesNotContain(api.Calls, call => call.StartsWith("expand:", StringComparison.Ordinal));
        Assert.Empty(api.AddedPaths);
    }

    private static WindowsGpuEngineCounterReader CreateReader(FakePdhApi api) =>
        new(api, new FixedTimeProvider(SampleTime), (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });

    private static GpuEngineCounterValue Sample(double value) => new(0, 0, value);

    private static string CounterPath(string providerKey, string prefix = @"\GPU Engine(",
        string suffix = @")\Utilization Percentage") => $"{prefix}{providerKey}{suffix}";

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed record GpuEngineCounterValue(uint Status, uint DataStatus, double Value);

    private sealed class FakePdhApi(string[] paths, GpuEngineCounterValue[] values,
        string localizedWildcardPath = @"\GPU Engine(*)\Utilization Percentage") : IGpuEnginePdhApi
    {
        private int nextCounter;
        public List<string> AddedPaths { get; } = [];
        public List<string> Calls { get; } = [];

        public uint ExpansionStatus { get; init; }
        public GpuEngineCounterExpansion ExpandCounterPaths(string localizedPath)
        {
            Calls.Add($"expand:{localizedPath}");
            var marker = localizedPath.IndexOf("(*)", StringComparison.Ordinal);
            return new(ExpansionStatus, paths, false,
                marker >= 0 ? localizedPath[..(marker + 1)] : string.Empty,
                marker >= 0 ? localizedPath[(marker + 2)..] : string.Empty);
        }

        public uint OpenQuery(out IntPtr query)
        {
            Calls.Add("open");
            query = new IntPtr(1);
            return 0;
        }

        public uint AddEnglishWildcardCounter(IntPtr query, string englishWildcardPath, out IntPtr counter)
        {
            Calls.Add($"addEnglishWildcard:{englishWildcardPath}");
            counter = new IntPtr(-1);
            return 0;
        }

        public uint GetLocalizedCounterPath(IntPtr counter, out string localizedPath)
        {
            Calls.Add("getLocalizedWildcard");
            localizedPath = localizedWildcardPath;
            return 0;
        }

        public uint RemoveCounter(IntPtr counter)
        {
            Calls.Add("removeWildcard");
            return 0;
        }

        public uint AddCounter(IntPtr query, string exactPath, out IntPtr counter)
        {
            Calls.Add($"addExact:{exactPath}");
            AddedPaths.Add(exactPath);
            counter = new IntPtr(++nextCounter);
            return 0;
        }

        public uint CollectQueryData(IntPtr query) => 0;

        public uint ReadFormattedValue(IntPtr counter, out uint dataStatus, out double value)
        {
            var sample = values[counter.ToInt32() - 1];
            dataStatus = sample.DataStatus;
            value = sample.Value;
            return sample.Status;
        }

        public uint CloseQuery(IntPtr query) => 0;
    }
}
