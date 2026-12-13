using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Remediation;
using Xunit;

namespace HostAgent.Core.Tests;

public sealed class ProcessIdentityReadbackTests
{
    private static readonly DateTimeOffset Completed = DateTimeOffset.Parse("2026-12-11T12:00:00Z");
    private static readonly DateTimeOffset Now = Completed.AddSeconds(10);
    private const string IncidentId = "0123456789abcdef0123456789abcdef";
    private const int ProcessId = 1234;
    private const long StartTicks = 639010368000000000;
    private static readonly Guid RequestId = Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");

    [Theory]
    [InlineData(ProcessIdentityReadbackState.Present)]
    [InlineData(ProcessIdentityReadbackState.OriginalIdentityNotObserved)]
    [InlineData(ProcessIdentityReadbackState.Unknown)]
    public void Fresh_sample_is_bound_to_exact_incident_and_process(ProcessIdentityReadbackState state)
    {
        Assert.True(Create(state).IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Now));
        Assert.False(Create(state).IsValidFor(Guid.NewGuid(), HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Now));
        Assert.False(Create(state).IsValidFor(RequestId, HelperOperation.StartService, IncidentId, ProcessId, StartTicks, Now));
        Assert.False(Create(state).IsValidFor(RequestId, HelperOperation.TerminateProcess, "fedcba9876543210fedcba9876543210", ProcessId, StartTicks, Now));
        Assert.False(Create(state).IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId + 1, StartTicks, Now));
        Assert.False(Create(state).IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks + 1, Now));
    }

    [Fact]
    public void Sample_must_be_strictly_after_completion_not_future_or_stale()
    {
        Assert.False(Create(sampledAt: Completed).IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Now));
        Assert.False(Create(sampledAt: Completed.AddTicks(-1)).IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Now));
        Assert.False(Create(sampledAt: Now.AddTicks(1)).IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Now));
        Assert.False(Create(sampledAt: Now - ProcessIdentityReadback.MaximumAge - TimeSpan.FromTicks(1))
            .IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Now));
        Assert.False(Create(completedAt: Now.AddTicks(1)).IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Now));
    }

    [Fact]
    public void Unknown_is_a_valid_bounded_observation_but_never_means_identity_absent()
    {
        var readback = Create(ProcessIdentityReadbackState.Unknown, reason: "access_denied");
        Assert.True(readback.IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Now));
        Assert.Equal(ProcessIdentityReadbackState.Unknown, readback.State);
        Assert.Equal("access_denied", readback.Reason);
    }

    [Fact]
    public void State_and_reason_must_agree()
    {
        var impossiblePresent = Create(ProcessIdentityReadbackState.Present, reason: "process_not_found");
        var impossibleAbsent = Create(ProcessIdentityReadbackState.OriginalIdentityNotObserved, reason: "access_denied");

        Assert.False(impossiblePresent.IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Now));
        Assert.False(impossibleAbsent.IsValidFor(RequestId, HelperOperation.TerminateProcess, IncidentId, ProcessId, StartTicks, Now));
    }

    private static ProcessIdentityReadback Create(
        ProcessIdentityReadbackState state = ProcessIdentityReadbackState.Present,
        string incidentId = IncidentId,
        int processId = ProcessId,
        long startTicks = StartTicks,
        DateTimeOffset? completedAt = null,
        DateTimeOffset? sampledAt = null,
        string? reason = null,
        string? source = null) => new(RequestId, HelperOperation.TerminateProcess, incidentId, processId, startTicks,
            completedAt ?? Completed, sampledAt ?? Completed.AddSeconds(1), state,
            reason ?? state switch
            {
                ProcessIdentityReadbackState.Present => "same_identity_running",
                ProcessIdentityReadbackState.OriginalIdentityNotObserved => "process_not_found",
                _ => "readback_unavailable"
            }, source ?? ProcessIdentityReadback.WindowsProcessHandleSource);
}
