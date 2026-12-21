using HostAgent.Infrastructure.Administration;

namespace HostAgent.Cli;

public enum ConfigurationWorkflowStatus
{
    Declined,
    TransactionUnavailable,
    Applied,
    NoChange,
    RejectedAndPreviousPolicyRestored,
    RecoveryRequired,
    ActivePolicyUnverified
}

/// <summary>Serializes one manual configuration change across service stop, journal commit and restart.</summary>
public sealed class ConfigurationWorkflow(
    Func<string[], bool> confirm,
    Func<IDisposable?> acquireTransaction,
    Action stop,
    Func<string[], OperatorConfigurationApplyResult> apply,
    Func<bool> verifyActive,
    Action start)
{
    public ConfigurationWorkflowStatus Run(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!confirm(args)) return ConfigurationWorkflowStatus.Declined;

        // The global mutex is thread-affine. This workflow stays synchronous while it owns the lease;
        // ProductServiceLifecycle may block on its asynchronous SCM waiters without changing this owner.
        using var transaction = acquireTransaction();
        if (transaction is null) return ConfigurationWorkflowStatus.TransactionUnavailable;

        stop();
        var result = apply(args);
        if (result.Status is OperatorConfigurationApplyStatus.RecoveryRequired or OperatorConfigurationApplyStatus.Unavailable)
            return ConfigurationWorkflowStatus.RecoveryRequired;

        // Applied/NoChange must verify the new Active pair. A definitely pre-Prepare rejection may
        // restart the old pair only when it still matches the active chain.
        if (!verifyActive()) return ConfigurationWorkflowStatus.ActivePolicyUnverified;
        start();
        return result.Status switch
        {
            OperatorConfigurationApplyStatus.Applied => ConfigurationWorkflowStatus.Applied,
            OperatorConfigurationApplyStatus.NoChange => ConfigurationWorkflowStatus.NoChange,
            _ => ConfigurationWorkflowStatus.RejectedAndPreviousPolicyRestored
        };
    }
}
