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
    PolicySavedServicesStartFailed,
    ServicesStartedForCommittedPolicy,
    RecoveryRequired,
    ActivePolicyUnverified
}

/// <summary>Serializes one manual configuration change across service stop, journal commit and restart.</summary>
public sealed class ConfigurationWorkflow(
    Func<string[], bool> confirm,
    Func<IDisposable?> acquireTransaction,
    Action<Action<string>,Action<string>> stop,
    Func<string[], OperatorConfigurationApplyResult> apply,
    Func<ulong?> readActiveGeneration,
    Action start,
    Func<string>? describeServices = null,
    Func<IReadOnlySet<string>>? captureInitiallyRunning = null,
    Action<IReadOnlySet<string>>? restorePreviouslyRunning = null,
    Action? retryStartMissing = null)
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

        IReadOnlySet<string> initiallyRunning;
        try { initiallyRunning = captureInitiallyRunning?.Invoke() ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
        catch (Exception error)
        {
            LastFailure = error.GetType().Name;
            CaptureServiceStates();
            return ConfigurationWorkflowStatus.ActivePolicyUnverified;
        }

        var stoppedByWorkflow=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stopCompletionUncertain=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            stop(name=>stopCompletionUncertain.Add(name),name=>
            {
                stopCompletionUncertain.Remove(name);
                stoppedByWorkflow.Add(name);
            });
        }
        catch (Exception error)
        {
            LastFailure = error.GetType().Name;
            if (stopCompletionUncertain.Count>0)
            {
                CaptureServiceStates();
                return ConfigurationWorkflowStatus.RecoveryRequired;
            }
            return RestoreVerifiedActive(priorGeneration.Value, Intersect(stoppedByWorkflow,initiallyRunning),
                ConfigurationWorkflowStatus.StopFailedAndPreviousPolicyRestored);
        }

        OperatorConfigurationApplyResult result;
        try { result = apply(args); }
        catch (Exception error)
        {
            // An escaping apply exception has no transaction identity readback. A higher generation
            // may belong to another request, so only the exact old Active generation is restartable.
            LastFailure = error.GetType().Name;
            var effectiveGeneration = TryReadActiveGeneration();
            LastPolicyGeneration = effectiveGeneration;
            if (effectiveGeneration == priorGeneration)
            {
                if (!RestorePreviouslyRunning(Intersect(stoppedByWorkflow,initiallyRunning))) return ConfigurationWorkflowStatus.RecoveryRequired;
                CaptureServiceStates();
                return ConfigurationWorkflowStatus.ApplyFailedAndPreviousPolicyRestored;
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
        return result.Status switch
        {
            OperatorConfigurationApplyStatus.Applied => StartCommittedPolicy()
                ? ConfigurationWorkflowStatus.Applied
                : ConfigurationWorkflowStatus.PolicySavedServicesStartFailed,
            OperatorConfigurationApplyStatus.NoChange => RestoreAfterNoChange(Intersect(stoppedByWorkflow,initiallyRunning)),
            _ => RestoreAfterRejected(Intersect(stoppedByWorkflow,initiallyRunning))
        };
    }

    public ConfigurationWorkflowStatus RetryStart(string[] args, ulong expectedGeneration)
    {
        ArgumentNullException.ThrowIfNull(args);
        LastFailure = null;
        LastServiceStates = null;
        LastPolicyGeneration = null;
        if (expectedGeneration == 0 || !confirm(args)) return ConfigurationWorkflowStatus.Declined;

        IDisposable? acquired;
        try { acquired = acquireTransaction(); }
        catch (Exception error)
        {
            LastFailure = error.GetType().Name;
            return ConfigurationWorkflowStatus.TransactionUnavailable;
        }
        using var transaction = acquired;
        if (transaction is null) return ConfigurationWorkflowStatus.TransactionUnavailable;

        var activeGeneration = TryReadActiveGeneration();
        LastPolicyGeneration = activeGeneration;
        if (activeGeneration != expectedGeneration)
        {
            CaptureServiceStates();
            return ConfigurationWorkflowStatus.RecoveryRequired;
        }
        if (retryStartMissing is null)
        {
            LastFailure = "retry_start_unavailable";
            CaptureServiceStates();
            return ConfigurationWorkflowStatus.PolicySavedServicesStartFailed;
        }
        try { retryStartMissing(); }
        catch (Exception error)
        {
            LastFailure = error.GetType().Name;
            CaptureServiceStates();
            return ConfigurationWorkflowStatus.PolicySavedServicesStartFailed;
        }
        if (TryReadActiveGeneration() != expectedGeneration)
        {
            CaptureServiceStates();
            return ConfigurationWorkflowStatus.RecoveryRequired;
        }
        CaptureServiceStates();
        return ConfigurationWorkflowStatus.ServicesStartedForCommittedPolicy;
    }

    private ConfigurationWorkflowStatus RestoreVerifiedActive(ulong priorGeneration, IReadOnlySet<string> initiallyRunning,
        ConfigurationWorkflowStatus restoredStatus) => RestartVerifiedPolicy(priorGeneration, initiallyRunning, restoredStatus);

    private ConfigurationWorkflowStatus RestartVerifiedPolicy(ulong expectedGeneration, IReadOnlySet<string> initiallyRunning,
        ConfigurationWorkflowStatus restoredStatus)
    {
        if (TryReadActiveGeneration() != expectedGeneration)
        {
            CaptureServiceStates();
            return ConfigurationWorkflowStatus.RecoveryRequired;
        }
        if (!RestorePreviouslyRunning(initiallyRunning)) return ConfigurationWorkflowStatus.RecoveryRequired;
        CaptureServiceStates();
        return restoredStatus;
    }

    private ConfigurationWorkflowStatus RestoreAfterNoChange(IReadOnlySet<string> initiallyRunning)
    {
        if (!RestorePreviouslyRunning(initiallyRunning)) return ConfigurationWorkflowStatus.RecoveryRequired;
        return ConfigurationWorkflowStatus.NoChange;
    }

    private ConfigurationWorkflowStatus RestoreAfterRejected(IReadOnlySet<string> initiallyRunning)
    {
        if (!RestorePreviouslyRunning(initiallyRunning)) return ConfigurationWorkflowStatus.RecoveryRequired;
        return ConfigurationWorkflowStatus.RejectedAndPreviousPolicyRestored;
    }

    private bool RestorePreviouslyRunning(IReadOnlySet<string> initiallyRunning)
    {
        try
        {
            if (restorePreviouslyRunning is null)
            {
                LastFailure = "verified_service_restore_unavailable";
                CaptureServiceStates();
                return false;
            }
            restorePreviouslyRunning(initiallyRunning);
            return true;
        }
        catch (Exception error)
        {
            LastFailure = error.GetType().Name;
            CaptureServiceStates();
            return false;
        }
    }

    private static IReadOnlySet<string> Intersect(IReadOnlySet<string> stopped, IReadOnlySet<string> initiallyRunning)
        => stopped.Where(initiallyRunning.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);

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
