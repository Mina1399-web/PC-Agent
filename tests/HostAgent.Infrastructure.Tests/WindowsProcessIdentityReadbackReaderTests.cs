using System;
using System.Diagnostics;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Collectors;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class WindowsProcessIdentityReadbackReaderTests
{
    private static readonly DateTimeOffset Completed = DateTimeOffset.Parse("2026-12-11T12:00:00Z");
    private static readonly DateTimeOffset Sampled = Completed.AddSeconds(1);
    private const string IncidentId = "0123456789abcdef0123456789abcdef";
    private const int ProcessId = 1234;
    private const long StartTicks = 639010368000000000;
    private static readonly Guid RequestId = Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");

    [Fact]
    public void Same_pid_and_start_time_is_reported_as_still_present()
    {
        var readback = Read(new(ProcessIdentityReadStatus.Running, StartTicks));
        Assert.Equal(ProcessIdentityReadbackState.Present, readback.State);
        Assert.Equal("same_identity_running", readback.Reason);
        Assert.True(readback.IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Sampled));
    }

    [Theory]
    [InlineData(ProcessIdentityReadStatus.NotFound, null, "process_not_found")]
    [InlineData(ProcessIdentityReadStatus.Exited, StartTicks, "same_identity_exited")]
    [InlineData(ProcessIdentityReadStatus.Running, StartTicks + 1, "process_id_reused")]
    public void Missing_exited_or_reused_pid_only_means_original_identity_not_observed(
        ProcessIdentityReadStatus status, long? observedTicks, string reason)
    {
        var readback = Read(new(status, observedTicks));
        Assert.Equal(ProcessIdentityReadbackState.OriginalIdentityNotObserved, readback.State);
        Assert.Equal(reason, readback.Reason);
        Assert.True(readback.IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Sampled));
    }

    [Theory]
    [InlineData(ProcessIdentityReadStatus.AccessDenied, "access_denied")]
    [InlineData(ProcessIdentityReadStatus.Unknown, "readback_unavailable")]
    [InlineData(ProcessIdentityReadStatus.Running, "identity_unavailable")]
    public void Denied_or_incomplete_read_remains_unknown(ProcessIdentityReadStatus status, string reason)
    {
        var readback = Read(new(status, null));
        Assert.Equal(ProcessIdentityReadbackState.Unknown, readback.State);
        Assert.Equal(reason, readback.Reason);
    }

    [Fact]
    public void Invalid_time_or_target_never_becomes_a_conclusive_observation()
    {
        var clock = new FixedTimeProvider(Completed);
        var source = new FakeSource(new(ProcessIdentityReadStatus.NotFound));
        var reader = new WindowsProcessIdentityReadbackReader(clock, source);
        var lateAction = reader.Observe(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Sampled);
        var invalidTarget = reader.Observe(RequestId, HelperOperation.TerminateProcess, IncidentId, 3, StartTicks, Completed);
        Assert.Equal(ProcessIdentityReadbackState.Unknown, lateAction.State);
        Assert.Equal("sample_not_after_action", lateAction.Reason);
        Assert.Equal(ProcessIdentityReadbackState.Unknown, invalidTarget.State);
        Assert.Equal(0, source.ReadCount);
    }

    [Fact]
    public void Invalid_operation_correlation_never_reads_process_state()
    {
        var source = new FakeSource(new(ProcessIdentityReadStatus.NotFound));
        var reader = new WindowsProcessIdentityReadbackReader(new FixedTimeProvider(Sampled), source);
        var empty = reader.Observe(Guid.Empty, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Completed);
        var wrongOperation = reader.Observe(RequestId, HelperOperation.RestartService, IncidentId, ProcessId, StartTicks, Completed);
        Assert.Equal("invalid_operation_correlation", empty.Reason);
        Assert.Equal("invalid_operation_correlation", wrongOperation.Reason);
        Assert.Equal(0, source.ReadCount);
    }

    [Fact]
    public void Native_reader_observes_the_current_test_process_without_mutating_it()
    {
        using var process = Process.GetCurrentProcess();
        var processId = process.Id;
        var startTicks = process.StartTime.ToUniversalTime().Ticks;
        var actionCompletedAtUtc = DateTimeOffset.UtcNow.AddTicks(-1);

        var readback = new WindowsProcessIdentityReadbackReader()
            .Observe(RequestId, HelperOperation.TerminateProcess, IncidentId, processId, startTicks, actionCompletedAtUtc);

        Assert.Equal(ProcessIdentityReadbackState.Present, readback.State);
        Assert.Equal("same_identity_running", readback.Reason);
        Assert.True(readback.IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, processId, startTicks, DateTimeOffset.UtcNow));
    }

    private static ProcessIdentityReadback Read(ProcessIdentityReadObservation observation)
        => new WindowsProcessIdentityReadbackReader(new FixedTimeProvider(Sampled), new FakeSource(observation))
            .Observe(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Completed);

    private sealed class FakeSource(ProcessIdentityReadObservation result) : IProcessIdentityReadbackSource
    {
        public int ReadCount { get; private set; }
        public ProcessIdentityReadObservation Read(int processId)
        {
            Assert.Equal(ProcessId, processId);
            ReadCount++;
            return result;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
