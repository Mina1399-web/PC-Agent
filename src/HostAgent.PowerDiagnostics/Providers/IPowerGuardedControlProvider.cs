using HostAgent.PowerDiagnostics.Models;

namespace HostAgent.PowerDiagnostics.Providers;

/// <summary>
/// Opt-in capability for providers that can apply an already confirmed, typed payload under a
/// verifiable expected-state gate. Providers that do not implement this interface fail closed with
/// <see cref="PowerGuardedExecutionDenialReason.GuardedProviderUnavailable"/>; the legacy
/// <see cref="IPowerDataProvider.SetActivePlanAsync"/> / SetTimeoutAsync methods are never used by the
/// confirmed-execution service path because they cannot verify the confirmed target immediately
/// before writing.
/// </summary>
public interface IPowerGuardedControlProvider
{
    /// <summary>
    /// Applies a confirmed plan change. The confirmed preview is the only accepted target; the
    /// implementation must use the exact service-issued one-use context, re-verify the active scheme immediately before mutating and must not retry
    /// or roll back. It must return <c>Succeeded</c> only for an exact active-scheme readback.
    /// </summary>
    Task<PowerGuardedExecutionResult> ExecuteGuardedPlanChangeAsync(
        PowerControlConfirmedPayload confirmedPayload,
        PowerGuardedExecutionContext context,
        CancellationToken cancellationToken);

    /// <summary>
    /// Applies a confirmed timeout change to the exact confirmed target and value. The implementation
    /// must use the exact service-issued one-use context, re-verify the active scheme and current value immediately before mutating and must not
    /// retry or roll back. It must return <c>Succeeded</c> only for an exact value readback.
    /// </summary>
    Task<PowerGuardedExecutionResult> ExecuteGuardedTimeoutChangeAsync(
        PowerControlConfirmedPayload confirmedPayload,
        PowerGuardedExecutionContext context,
        CancellationToken cancellationToken);
}
