using HostAgent.Core.Orchestration;
using HostAgent.Infrastructure.Storage;
using HostAgent.Service;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class ServiceWarningEventsTests
{
    [Fact]
    public void Warning_producers_have_distinct_nonzero_event_ids()
    {
        EventId[] ids = [ServiceWarningEvents.CollectorStatus, ServiceWarningEvents.BaselineDegraded,
            ServiceWarningEvents.SnapshotIgnored, ServiceWarningEvents.CollectionWorker,
            ServiceWarningEvents.OutboundWorker, ServiceWarningEvents.HeartbeatWorker,
            ServiceWarningEvents.ShutdownHeartbeat, ServiceWarningEvents.ViewDispatchFailure,
            ServiceWarningEvents.ViewDispatchSlow, ServiceWarningEvents.ViewPipeFailure,
            ServiceWarningEvents.ViewWorkerFailure, ServiceWarningEvents.AdminConnectionRejected];
        Assert.All(ids, id => Assert.InRange(id.Id, 1, 65535));
        Assert.Equal(ids.Length, ids.Select(id => id.Id).Distinct().Count());
        Assert.All(ids, id => Assert.False(string.IsNullOrEmpty(id.Name)));
    }

    [Fact]
    public void Duplicate_state_has_periodic_summary_but_changes_and_resets_report_immediately()
    {
        var clock = new TestClock();
        var gate = new WarningRepeatLimiter(clock);
        Assert.True(gate.ShouldReport("cpu", "denied", out var suppressed));
        Assert.Equal(0, suppressed);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(gate.ShouldReport("cpu", "denied", out _));
        Assert.True(gate.ShouldReport("disk", "denied", out _));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(gate.ShouldReport("cpu", "changed", out suppressed));
        Assert.Equal(1, suppressed);
        Assert.False(gate.ShouldReport("cpu", "changed", out _));
        clock.Advance(WarningRepeatLimiter.RepeatInterval);
        Assert.True(gate.ShouldReport("cpu", "changed", out suppressed));
        Assert.Equal(1, suppressed);
        gate.Reset("cpu");
        Assert.True(gate.ShouldReport("cpu", "changed", out suppressed));
        Assert.Equal(0, suppressed);
    }

    [Fact]
    public void Capacity_exhaustion_and_backward_timestamp_fail_open_for_logging()
    {
        var clock = new TestClock();
        var gate = new WarningRepeatLimiter(clock);
        for (var index = 0; index < WarningRepeatLimiter.MaximumScopes; index++)
            Assert.True(gate.ShouldReport(index.ToString(), "state", out _));
        Assert.True(gate.ShouldReport("overflow", "state", out _));
        Assert.True(gate.ShouldReport("overflow", "state", out _));
        Assert.False(gate.ShouldReport("0", "state", out _));
        clock.Advance(TimeSpan.FromTicks(-1));
        Assert.True(gate.ShouldReport("0", "state", out var suppressed));
        Assert.Equal(1, suppressed);
    }

    [Fact]
    public async Task Collection_observational_duplicates_are_bounded_but_actual_failures_and_unknown_reasons_are_not()
    {
        // LogResult alone does not read or initialize the synthetic store.
        await using var store = new SqliteHostAgentStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid()+".db"));
        using var processor = new DiagnosticCycleProcessor(store);
        var logger = new RecordingLogger();
        using var coordinator = new CollectionCoordinator(store, [], processor, logger);
        var initial = new CollectorCycleResult("process-services", CollectorCycleStatus.Partial, null, 0, null)
        {
            WarningCodes = ["process_start_time_access_denied", "some_process_start_times_unavailable"]
        };
        coordinator.LogResult(initial);
        coordinator.LogResult(initial with { WarningCodes = ["some_process_start_times_unavailable", "process_start_time_access_denied"] });
        Assert.Single(logger.Events);
        Assert.Equal(ServiceWarningEvents.CollectorStatus, logger.Events[0].Id);
        Assert.Contains("process_start_time_access_denied", logger.Events[0].Message);
        coordinator.LogResult(initial with { WarningCodes = ["process_name_access_denied"] });
        Assert.Equal(2, logger.Events.Count);
        Assert.Contains("previously suppressed duplicate observations 1", logger.Events[1].Message);
        coordinator.LogResult(initial with { WarningCodes = ["process_name_access_denied", "process_name_access_denied"] });
        Assert.Equal(3, logger.Events.Count); // changed reason count is also a changed state
        const string privateFixture = "unrecognized-private-fixture-text";
        var unknown = initial with { WarningCodes = [privateFixture] };
        coordinator.LogResult(unknown);
        coordinator.LogResult(unknown);
        Assert.Equal(5, logger.Events.Count);
        Assert.DoesNotContain(logger.Events, item => item.Message.Contains(privateFixture, StringComparison.Ordinal));
        coordinator.LogResult(initial with { Status = CollectorCycleStatus.Unavailable });
        coordinator.LogResult(initial with { Status = CollectorCycleStatus.Unavailable });
        Assert.Equal(7, logger.Events.Count);
        coordinator.LogResult(initial with { Status = CollectorCycleStatus.Failed, FailureCode = "collector_exception" });
        coordinator.LogResult(initial with { Status = CollectorCycleStatus.Failed, FailureCode = "collector_exception" });
        Assert.Equal(2, logger.Events.Count(e => e.Level == LogLevel.Error));
        coordinator.LogResult(initial);
        coordinator.LogResult(initial);
        coordinator.LogResult(initial with { Status = CollectorCycleStatus.Succeeded });
        coordinator.LogResult(initial);
        Assert.Equal(11, logger.Events.Count);
    }

    private sealed class TestClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(TimeSpan by) => _timestamp += by.Ticks;
    }

    private sealed class RecordingLogger : ILogger<CollectionCoordinator>
    {
        internal readonly List<(LogLevel Level, EventId Id, string Message)> Events = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Events.Add((logLevel, eventId, formatter(state, exception)));
        }
    }
}
