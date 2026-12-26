using HostAgent.Cli;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class ConfigurationWorkflowTests
{
    [Fact]
    public void Declined_or_busy_configuration_does_not_stop_services()
    {
        var calls = new List<string>();
        var accepted = false;
        var workflow = Create(_ => accepted, calls, acquire: () => { calls.Add("acquire"); return null; });

        Assert.Equal(ConfigurationWorkflowStatus.Declined,workflow.Run(["configure", "Shadow", "off", "off"]));
        Assert.Empty(calls);
        accepted = true;
        Assert.Equal(ConfigurationWorkflowStatus.TransactionUnavailable,workflow.Run(["configure", "Shadow", "off", "off"]));
        Assert.Equal(new[] { "acquire" }, calls);
    }

    [Fact]
    public void Applied_policy_is_read_back_before_helper_then_service_start()
    {
        var calls = new List<string>();
        var workflow = Create(_ => true, calls,
            apply: _ => { calls.Add("apply"); return new(OperatorConfigurationApplyStatus.Applied, "committed", 2); },
            activeGeneration: Sequence(calls, 1, 2));

        Assert.Equal(ConfigurationWorkflowStatus.Applied,workflow.Run(["configure", "Confirmation", "off", "on"]));

        Assert.Equal(new[] { "acquire", "read-active", "stop-service", "stop-helper", "apply", "read-active", "start-helper", "start-service" }, calls);
    }

    [Theory]
    [InlineData(OperatorConfigurationApplyStatus.RecoveryRequired, ConfigurationWorkflowStatus.RecoveryRequired, 1)]
    [InlineData(OperatorConfigurationApplyStatus.Unavailable, ConfigurationWorkflowStatus.RecoveryRequired, 1)]
    [InlineData(OperatorConfigurationApplyStatus.Applied, ConfigurationWorkflowStatus.ActivePolicyUnverified, 2)]
    public void Indeterminate_or_unverified_policy_never_restarts_services(
        OperatorConfigurationApplyStatus status, ConfigurationWorkflowStatus expected, int activeReadCount)
    {
        var calls = new List<string>();
        var workflow = Create(_ => true, calls,
            apply: _ => new(status, "synthetic", status == OperatorConfigurationApplyStatus.Applied ? 2UL : null),
            activeGeneration: Sequence(calls, 1, 1));

        var result = workflow.Run(["configure", "Shadow", "off", "off"]);

        Assert.DoesNotContain("start-helper",calls);
        Assert.Equal(expected,result);
        Assert.Equal(activeReadCount, calls.Count(call => call == "read-active"));
        Assert.DoesNotContain("start-service", calls);
    }

    [Fact]
    public void Pre_prepare_rejection_restarts_only_after_old_active_pair_is_verified()
    {
        var calls = new List<string>();
        var workflow = Create(_ => true, calls,
            apply: _ => { calls.Add("apply"); return new(OperatorConfigurationApplyStatus.Rejected, "rejected_before_prepare"); },
            activeGeneration: Sequence(calls, 1, 1));

        Assert.Equal(ConfigurationWorkflowStatus.RejectedAndPreviousPolicyRestored,
            workflow.Run(["configure", "Shadow", "off", "off"]));

        Assert.Equal(new[] { "acquire", "read-active", "stop-service", "stop-helper", "apply", "read-active", "start-helper", "start-service" }, calls);
    }

    [Fact]
    public void Partial_stop_failure_restarts_old_pair_only_after_active_pair_verification()
    {
        var calls = new List<string>();
        var workflow = new ConfigurationWorkflow(_ => true,
            () => { calls.Add("acquire"); return new EmptyLease(); },
            (acceptedStop,confirmedStop) => { calls.Add("stop-service"); acceptedStop("HostAgent"); confirmedStop("HostAgent"); throw new IOException("helper_stop_failed"); },
            _ => { calls.Add("apply"); return new(OperatorConfigurationApplyStatus.Applied, "unexpected"); },
            Sequence(calls, 1, 1),
            () => { calls.Add("start-helper"); calls.Add("start-service"); },
            () => "HostAgent=Running;HostAgent.Helper=Running",
            () => Running("HostAgent","HostAgent.Helper"),
            running => { if(running.Contains("HostAgent.Helper"))calls.Add("start-helper"); if(running.Contains("HostAgent"))calls.Add("start-service"); });

        Assert.Equal(ConfigurationWorkflowStatus.StopFailedAndPreviousPolicyRestored,
            workflow.Run(["configure", "Shadow", "off", "off"]));

        Assert.Equal(new[] { "acquire", "read-active", "stop-service", "read-active", "start-service" }, calls);
        Assert.Equal("IOException", workflow.LastFailure);
        Assert.Equal("HostAgent=Running;HostAgent.Helper=Running", workflow.LastServiceStates);
        Assert.Null(workflow.LastPolicyGeneration);
    }

    [Fact]
    public void Partial_stop_failure_with_pending_or_mismatched_policy_never_restarts()
    {
        var calls = new List<string>();
        var workflow = new ConfigurationWorkflow(_ => true,
            () => new EmptyLease(),
            (_,_) => throw new IOException("helper_stop_failed"),
            _ => throw new Xunit.Sdk.XunitException("apply must not run"),
            Sequence(calls, 1, 2),
            () => calls.Add("start"),
            () => "HostAgent=Stopped;HostAgent.Helper=Running",
            () => Running("HostAgent","HostAgent.Helper"),
            running => calls.Add("restore:"+string.Join(',',running.OrderBy(x=>x))));

        Assert.Equal(ConfigurationWorkflowStatus.RecoveryRequired, workflow.Run(["configure", "Shadow", "off", "off"]));
        Assert.Equal(new[] { "read-active", "read-active" }, calls);
        Assert.DoesNotContain("restore:HostAgent,HostAgent.Helper", calls);
        Assert.Equal("HostAgent=Stopped;HostAgent.Helper=Running", workflow.LastServiceStates);
    }

    [Fact]
    public void Escaping_apply_exception_restarts_only_when_old_active_pair_is_verified()
    {
        var calls = new List<string>();
        var workflow = Create(_ => true, calls,
            apply: _ => { calls.Add("apply"); throw new IOException("pre_prepare_failure"); },
            activeGeneration: Sequence(calls, 1, 1));

        Assert.Equal(ConfigurationWorkflowStatus.ApplyFailedAndPreviousPolicyRestored,
            workflow.Run(["configure", "Shadow", "off", "off"]));
        Assert.Equal(new[] { "acquire", "read-active", "stop-service", "stop-helper", "apply", "read-active", "start-helper", "start-service" }, calls);
        Assert.Equal("IOException", workflow.LastFailure);
    }

    [Fact]
    public void Accepted_stop_with_wait_timeout_is_uncertain_and_never_claims_restored()
    {
        var calls=new List<string>();
        var workflow=new ConfigurationWorkflow(_=>true,()=>new EmptyLease(),
            (acceptedStop,_)=>{calls.Add("stop-service");acceptedStop("HostAgent");throw new TimeoutException("stop_wait_timeout");},
            _=>throw new Xunit.Sdk.XunitException("apply must not run"),
            Sequence(calls,9),()=>calls.Add("start-both"),
            ()=>"HostAgent=Stopped;HostAgent.Helper=Running",
            ()=>Running("HostAgent","HostAgent.Helper"),
            running=>calls.Add("restore:"+string.Join(',',running.OrderBy(x=>x))));

        Assert.Equal(ConfigurationWorkflowStatus.RecoveryRequired,
            workflow.Run(["configure","Shadow","off","off"]));
        Assert.Equal("TimeoutException",workflow.LastFailure);
        Assert.Equal(new[]{"read-active","stop-service"},calls);
        Assert.Equal("HostAgent=Stopped;HostAgent.Helper=Running",workflow.LastServiceStates);
    }

    [Fact]
    public void Old_active_recovery_restores_only_services_that_were_running_before_stop()
    {
        var calls=new List<string>();
        var workflow=new ConfigurationWorkflow(_=>true,
            ()=>new EmptyLease(),
            (acceptedStop,confirmedStop)=>{calls.Add("stop");acceptedStop("HostAgent.Helper");confirmedStop("HostAgent.Helper");},
            _=>throw new IOException("before_prepare"),
            Sequence(calls,4,4),
            ()=>calls.Add("start-both"),
            ()=>"HostAgent=Stopped;HostAgent.Helper=Stopped",
            ()=>Running("HostAgent.Helper"),
            running=>
            {
                Assert.Contains("HostAgent.Helper",running);
                Assert.DoesNotContain("HostAgent",running);
                calls.Add("start-helper-only");
            });

        Assert.Equal(ConfigurationWorkflowStatus.ApplyFailedAndPreviousPolicyRestored,
            workflow.Run(["configure","Shadow","off","off"]));
        Assert.Equal(new[]{"read-active","stop","read-active","start-helper-only"},calls);
    }

    [Fact]
    public void Escaping_apply_exception_after_prepare_is_ambiguous_and_never_restarts()
    {
        var calls = new List<string>();
        var workflow = Create(_ => true, calls,
            apply: _ => { calls.Add("apply"); throw new IOException("prepare_may_have_committed"); },
            activeGeneration: Sequence(calls, 1, null));

        Assert.Equal(ConfigurationWorkflowStatus.RecoveryRequired,
            workflow.Run(["configure", "Confirmation", "off", "on"]));
        Assert.Equal(new[] { "acquire", "read-active", "stop-service", "stop-helper", "apply", "read-active" }, calls);
        Assert.DoesNotContain("start-helper", calls);
        Assert.DoesNotContain("start-service", calls);
    }

    [Fact]
    public void Escaping_apply_exception_with_unrelated_higher_active_generation_never_restarts()
    {
        var calls=new List<string>();
        var workflow=Create(_=>true,calls,
            apply:_=>{calls.Add("apply");throw new IOException("commit_identity_unavailable");},
            activeGeneration:Sequence(calls,5,6));

        Assert.Equal(ConfigurationWorkflowStatus.RecoveryRequired,
            workflow.Run(["configure","Confirmation","off","on"]));
        Assert.Equal(6UL,workflow.LastPolicyGeneration);
        Assert.Equal(new[]{"acquire","read-active","stop-service","stop-helper","apply","read-active"},calls);
        Assert.DoesNotContain("start-helper",calls);
        Assert.DoesNotContain("start-service",calls);
    }

    [Fact]
    public void Apply_is_not_attempted_when_initial_active_pair_cannot_be_verified()
    {
        var calls = new List<string>();
        var workflow = Create(_ => true, calls,
            apply: _ => { calls.Add("apply"); return new(OperatorConfigurationApplyStatus.Applied, "unexpected", 2); },
            activeGeneration: Sequence(calls, (ulong?)null));

        Assert.Equal(ConfigurationWorkflowStatus.ActivePolicyUnverified,
            workflow.Run(["configure", "Confirmation", "off", "on"]));
        Assert.Equal(new[] { "acquire", "read-active" }, calls);
        Assert.DoesNotContain("stop-service", calls);
        Assert.DoesNotContain("apply", calls);
    }

    [Fact]
    public void Active_policy_start_failure_is_reported_and_retry_does_not_rewrite_policy()
    {
        var calls = new List<string>();
        var applyCount = 0;
        var startCount = 0;
        var retryStartCount=0;
        var activeGenerations = new Queue<ulong?>([1, 12, 12, 12]);
        var workflow = new ConfigurationWorkflow(_ => true,
            () => { calls.Add("acquire"); return new EmptyLease(); },
            (acceptedStop,confirmedStop) => { calls.Add("stop"); acceptedStop("HostAgent"); confirmedStop("HostAgent"); acceptedStop("HostAgent.Helper"); confirmedStop("HostAgent.Helper"); },
            _ =>
            {
                applyCount++;
                calls.Add(applyCount == 1 ? "apply-commit" : "apply-no-change");
                return applyCount == 1
                    ? new(OperatorConfigurationApplyStatus.Applied, "committed", 12)
                    : new(OperatorConfigurationApplyStatus.NoChange, "already_active", 12);
            },
            () => { calls.Add("read-active"); return activeGenerations.Dequeue(); },
            () =>
            {
                startCount++;
                calls.Add("start-helper");
                if (startCount == 1) throw new IOException("service_start_failed");
                calls.Add("start-service");
            },
            () => "HostAgent=Stopped;HostAgent.Helper=Running",
            () => Running("HostAgent","HostAgent.Helper"),
            _=>throw new Xunit.Sdk.XunitException("retry must not use rollback start"),
            ()=>{retryStartCount++;calls.Add("retry-start-missing");});

        Assert.Equal(ConfigurationWorkflowStatus.PolicySavedServicesStartFailed,
            workflow.Run(["configure", "Confirmation", "off", "on"]));
        Assert.Equal(12UL, workflow.LastPolicyGeneration);
        Assert.Equal("HostAgent=Stopped;HostAgent.Helper=Running", workflow.LastServiceStates);

        Assert.Equal(ConfigurationWorkflowStatus.ServicesStartedForCommittedPolicy,
            workflow.RetryStart(["configure","retry-start","12"],12));
        Assert.Equal(1, applyCount);
        Assert.Equal(1, startCount);
        Assert.Equal(1,retryStartCount);
        Assert.Equal(new[]
        {
            "acquire", "read-active", "stop", "apply-commit", "read-active", "start-helper",
            "acquire", "read-active", "retry-start-missing", "read-active"
        }, calls);
    }

    [Fact]
    public void Retry_start_rejects_a_different_active_generation_without_starting_services()
    {
        var calls=new List<string>();
        var workflow=new ConfigurationWorkflow(_=>true,()=>new EmptyLease(),(_,_)=>calls.Add("stop"),
            _=>{calls.Add("apply");return new(OperatorConfigurationApplyStatus.NoChange,"unexpected",7);},
            Sequence(calls,8),()=>calls.Add("start-both"),retryStartMissing:()=>calls.Add("retry-start"));

        Assert.Equal(ConfigurationWorkflowStatus.RecoveryRequired,
            workflow.RetryStart(["configure","retry-start","7"],7));
        Assert.Equal(new[]{"read-active"},calls);
    }

    private static ConfigurationWorkflow Create(Func<string[], bool> confirm, List<string> calls,
        Func<string[], OperatorConfigurationApplyResult>? apply = null,
        Func<ulong?>? activeGeneration = null,
        Func<IDisposable?>? acquire = null) => new(
            confirm,
            acquire ?? (() => { calls.Add("acquire"); return new EmptyLease(); }),
            (acceptedStop,confirmedStop) => { calls.Add("stop-service"); acceptedStop("HostAgent"); confirmedStop("HostAgent"); calls.Add("stop-helper"); acceptedStop("HostAgent.Helper"); confirmedStop("HostAgent.Helper"); },
            apply ?? (_ => { calls.Add("apply"); return new(OperatorConfigurationApplyStatus.NoChange, "unchanged"); }),
            activeGeneration ?? (() => { calls.Add("read-active"); return 1; }),
            () => { calls.Add("start-helper"); calls.Add("start-service"); },
            () => "HostAgent=Running;HostAgent.Helper=Running",
            () => Running("HostAgent","HostAgent.Helper"),
            running=>{if(running.Contains("HostAgent.Helper"))calls.Add("start-helper");if(running.Contains("HostAgent"))calls.Add("start-service");});

    private static Func<ulong?> Sequence(List<string> calls, params ulong?[] values)
    {
        var remaining = new Queue<ulong?>(values);
        return () => { calls.Add("read-active"); return remaining.Dequeue(); };
    }

    private static IReadOnlySet<string> Running(params string[] names)=>new HashSet<string>(names,StringComparer.OrdinalIgnoreCase);

    private sealed class EmptyLease : IDisposable { public void Dispose() { } }
}
