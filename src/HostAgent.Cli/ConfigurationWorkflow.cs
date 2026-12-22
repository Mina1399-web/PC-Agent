using HostAgent.Infrastructure.Administration;

namespace HostAgent.Cli;

public enum ConfigurationWorkflowStatus
{
    Declined,
    TransactionUnavailable,
    Applied,
    NoChange,
    RejectedAndPreviousPolicyRestored,
    StopFailedAndPreviousPolicyRestored,
    ApplyFailedAndPreviousPolicyRestored,
    PolicySavedAfterApplyException,
    PolicySavedServicesStartFailed,
    RecoveryRequired,
    ActivePolicyUnverified
}

/// <summary>Serializes one manual configuration change across service stop, journal commit and restart.</summary>
public sealed class ConfigurationWorkflow(
    Func<string[], bool> confirm,
    Func<IDisposable?> acquireTransaction,
    Action stop,
    Func<string[], OperatorConfigurationApplyResult> apply,
    Func<ulong?> readActiveGeneration,
    Action start,
    Func<string>? describeServices = null)
{
    public string? LastFailure { get; private set; }
    public string? LastServiceStates { get; private set; }
    public ulong? LastPolicyGeneration { get; private set; }

    public ConfigurationWorkflowStatus Run(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        LastFailure = null;
        LastServiceStates = null;
        LastPolicyGeneration = null;
        if (!confirm(args)) return ConfigurationWorkflowStatus.Declined;

        // The global mutex is thread-affine. This workflow stays synchronous while it owns the lease;
        // ProductServiceLifecycle may block on its asynchronous SCM waiters without changing this owner.
        IDisposable? acquired;
        try { acquired = acquireTransaction(); }
        catch (Exception error)
        {
            LastFailure = error.GetType().Name;
            return ConfigurationWorkflowStatus.TransactionUnavailable;
        }
        using var transaction = acquired;
        if (transaction is null) return ConfigurationWorkflowStatus.TransactionUnavailable;

        var priorGeneration = TryReadActiveGeneration();
        if (priorGeneration is null)
        {
            CaptureServiceStates();
            return ConfigurationWorkflowStatus.ActivePolicyUnverified;
        }

        try { stop(); }
        catch (Exception error)
        {
            LastFailure = error.GetType().Name;
            return RestoreVerifiedActive(priorGeneration.Value, ConfigurationWorkflowStatus.StopFailedAndPreviousPolicyRestored);
        }

        OperatorConfigurationApplyResult result;
        try { result = apply(args); }
        catch (Exception error)
        {
            // An escaping apply exception may have happened before or after Prepare. Only a fresh
            // exact Active identity/projection readback can distinguish the safe old-policy case.
            LastFailure = error.GetType().Name;
            var effectiveGeneration = TryReadActiveGeneration();
            if (effectiveGeneration == priorGeneration)
            {
                if (!StartCommittedPolicy()) return ConfigurationWorkflowStatus.RecoveryRequired;
                CaptureServiceStates();
                return ConfigurationWorkflowStatus.ApplyFailedAndPreviousPolicyRestored;
            }
            if (effectiveGeneration is { } committedGeneration && committedGeneration > priorGeneration.Value)
            {
                LastPolicyGeneration = committedGeneration;
                return StartCommittedPolicy() ? ConfigurationWorkflowStatus.PolicySavedAfterApplyException
                    : ConfigurationWorkflowStatus.PolicySavedServicesStartFailed;
            }
            CaptureServiceStates();
            return ConfigurationWorkflowStatus.RecoveryRequired;
        }
        LastPolicyGeneration = result.EffectiveGeneration;
        if (result.Status is OperatorConfigurationApplyStatus.RecoveryRequired or OperatorConfigurationApplyStatus.Unavailable)
        {
            CaptureServiceStates();
            return ConfigurationWorkflowStatus.RecoveryRequired;
        }

        // A successful/rejected outcome must leave the exact expected generation active.
        var expectedGeneration = result.Status switch
        {
            OperatorConfigurationApplyStatus.Applied => result.EffectiveGeneration is { } applied && applied > priorGeneration.Value
                ? applied : (ulong?)null,
            OperatorConfigurationApplyStatus.NoChange or OperatorConfigurationApplyStatus.Rejected => priorGeneration,
            _ => null
        };
        if (expectedGeneration is null || TryReadActiveGeneration() != expectedGeneration)
        {
            CaptureServiceStates();
            return ConfigurationWorkflowStatus.ActivePolicyUnverified;
        }
        if (!StartCommittedPolicy()) return ConfigurationWorkflowStatus.PolicySavedServicesStartFailed;
        return result.Status switch
        {
            OperatorConfigurationApplyStatus.Applied => ConfigurationWorkflowStatus.Applied,
            OperatorConfigurationApplyStatus.NoChange => ConfigurationWorkflowStatus.NoChange,
            _ => ConfigurationWorkflowStatus.RejectedAndPreviousPolicyRestored
        };
    }

    private ConfigurationWorkflowStatus RestoreVerifiedActive(ulong priorGeneration,
        ConfigurationWorkflowStatus restoredStatus) => RestartVerifiedPolicy(priorGeneration, restoredStatus);

    private ConfigurationWorkflowStatus RestartVerifiedPolicy(ulong expectedGeneration,
        ConfigurationWorkflowStatus restoredStatus)
    {
        if (TryReadActiveGeneration() != expectedGeneration)
        {
            CaptureServiceStates();
            return ConfigurationWorkflowStatus.RecoveryRequired;
        }
        if (!StartCommittedPolicy()) return ConfigurationWorkflowStatus.RecoveryRequired;
        CaptureServiceStates();
        return restoredStatus;
    }

    private bool StartCommittedPolicy()
    {
        try { start(); return true; }
        catch (Exception error)
        {
            LastFailure = error.GetType().Name;
            CaptureServiceStates();
            return false;
        }
    }

    private ulong? TryReadActiveGeneration()
    {
        try { return readActiveGeneration(); }
        catch (Exception error)
        {
            LastFailure = error.GetType().Name;
            return null;
        }
    }

    private void CaptureServiceStates()
    {
        if (describeServices is null)
        {
            LastServiceStates = "service_state_unavailable";
            return;
        }
        try { LastServiceStates = describeServices(); }
        catch { LastServiceStates = "service_state_unavailable"; }
    }
}
