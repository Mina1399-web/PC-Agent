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
            verify: () => { calls.Add("verify-active"); return true; });

        Assert.Equal(ConfigurationWorkflowStatus.Applied,workflow.Run(["configure", "Confirmation", "off", "on"]));

        Assert.Equal(new[] { "acquire", "stop-service", "stop-helper", "apply", "verify-active", "start-helper", "start-service" }, calls);
    }

    [Theory]
    [InlineData(OperatorConfigurationApplyStatus.RecoveryRequired, false, ConfigurationWorkflowStatus.RecoveryRequired, false)]
    [InlineData(OperatorConfigurationApplyStatus.Unavailable, false, ConfigurationWorkflowStatus.RecoveryRequired, false)]
    [InlineData(OperatorConfigurationApplyStatus.Applied, false, ConfigurationWorkflowStatus.ActivePolicyUnverified, true)]
    public void Indeterminate_or_unverified_policy_never_restarts_services(
        OperatorConfigurationApplyStatus status, bool verify, ConfigurationWorkflowStatus expected, bool verifyCalled)
    {
        var calls = new List<string>();
        var workflow = Create(_ => true, calls,
            apply: _ => new(status, "synthetic", null),
            verify: () => { calls.Add("verify-active"); return verify; });

        var result = workflow.Run(["configure", "Shadow", "off", "off"]);

        Assert.DoesNotContain("start-helper",calls);
        Assert.Equal(expected,result);
        Assert.Equal(verifyCalled,calls.Contains("verify-active"));
        Assert.DoesNotContain("start-service", calls);
    }

    [Fact]
    public void Pre_prepare_rejection_restarts_only_after_old_active_pair_is_verified()
    {
        var calls = new List<string>();
        var workflow = Create(_ => true, calls,
            apply: _ => { calls.Add("apply"); return new(OperatorConfigurationApplyStatus.Rejected, "rejected_before_prepare"); },
            verify: () => { calls.Add("verify-active"); return true; });

        Assert.Equal(ConfigurationWorkflowStatus.RejectedAndPreviousPolicyRestored,
            workflow.Run(["configure", "Shadow", "off", "off"]));

        Assert.Equal(new[] { "acquire", "stop-service", "stop-helper", "apply", "verify-active", "start-helper", "start-service" }, calls);
    }

    private static ConfigurationWorkflow Create(Func<string[], bool> confirm, List<string> calls,
        Func<string[], OperatorConfigurationApplyResult>? apply = null,
        Func<bool>? verify = null,
        Func<IDisposable?>? acquire = null) => new(
            confirm,
            acquire ?? (() => { calls.Add("acquire"); return new EmptyLease(); }),
            () => { calls.Add("stop-service"); calls.Add("stop-helper"); },
            apply ?? (_ => { calls.Add("apply"); return new(OperatorConfigurationApplyStatus.NoChange, "unchanged"); }),
            verify ?? (() => { calls.Add("verify-active"); return true; }),
            () => { calls.Add("start-helper"); calls.Add("start-service"); });

    private sealed class EmptyLease : IDisposable { public void Dispose() { } }
}
