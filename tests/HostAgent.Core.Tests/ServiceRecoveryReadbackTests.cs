using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Remediation;
using Xunit;

namespace HostAgent.Core.Tests;

public sealed class ServiceRecoveryReadbackTests
{
    private static readonly DateTimeOffset Completed = DateTimeOffset.Parse("2026-12-10T12:00:00Z");
    private static readonly DateTimeOffset Now = Completed.AddSeconds(10);
    private const string IncidentId = "0123456789abcdef0123456789abcdef";
    private const string ServiceName = "HostAgent";
    private static readonly Guid RequestId = Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");

    [Fact]
    public void Fresh_complete_running_sample_after_action_is_bound_to_exact_incident_and_service()
    {
        Assert.True(Create().IsValidFor(RequestId, HelperOperation.StartService, IncidentId, ServiceName, Now));
        Assert.False(Create().IsValidFor(Guid.NewGuid(), HelperOperation.StartService, IncidentId, ServiceName, Now));
        Assert.False(Create().IsValidFor(RequestId, HelperOperation.RestartService, IncidentId, ServiceName, Now));
    }

    [Theory]
    [InlineData("wrong-incident", "HostAgent")]
    [InlineData("0123456789abcdef0123456789abcdef", "OtherService")]
    public void Readback_for_another_incident_or_service_is_rejected(string incidentId, string serviceName)
    {
        Assert.False(Create().IsValidFor(RequestId, HelperOperation.StartService, incidentId, serviceName, Now));
    }

    [Fact]
    public void Sample_must_be_strictly_after_completion_and_not_in_the_future()
    {
        Assert.False(Create(sampledAt: Completed).IsValidFor(RequestId, HelperOperation.StartService, IncidentId, ServiceName, Now));
        Assert.False(Create(sampledAt: Completed.AddTicks(-1)).IsValidFor(RequestId, HelperOperation.StartService, IncidentId, ServiceName, Now));
        Assert.False(Create(sampledAt: Now.AddTicks(1)).IsValidFor(RequestId, HelperOperation.StartService, IncidentId, ServiceName, Now));
    }

    [Fact]
    public void Stale_incomplete_nonrunning_or_untrusted_source_is_not_a_verified_readback()
    {
        Assert.False(Create(sampledAt: Now.Add(-ServiceRecoveryReadback.MaximumAge).AddTicks(-1))
            .IsValidFor(RequestId, HelperOperation.StartService, IncidentId, ServiceName, Now));
        Assert.False(Create(isComplete: false).IsValidFor(RequestId, HelperOperation.StartService, IncidentId, ServiceName, Now));
        Assert.False(Create(isRunning: false).IsValidFor(RequestId, HelperOperation.StartService, IncidentId, ServiceName, Now));
        Assert.False(Create(source: "untrusted").IsValidFor(RequestId, HelperOperation.StartService, IncidentId, ServiceName, Now));
    }

    private static ServiceRecoveryReadback Create(
        string incidentId = IncidentId,
        string serviceName = ServiceName,
        DateTimeOffset? completedAt = null,
        DateTimeOffset? sampledAt = null,
        bool isRunning = true,
        bool isComplete = true,
        string? source = null) => new(
            RequestId,
            HelperOperation.StartService,
            incidentId,
            serviceName,
            completedAt ?? Completed,
            sampledAt ?? Completed.AddSeconds(1),
            isRunning,
            isComplete,
            source ?? ServiceRecoveryReadback.ServiceControllerSource);
}
