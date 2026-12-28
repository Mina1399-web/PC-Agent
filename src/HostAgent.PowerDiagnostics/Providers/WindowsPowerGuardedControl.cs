using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Native;

namespace HostAgent.PowerDiagnostics.Providers;

/// <summary>
/// The native APIs provide no atomic compare-and-swap. Verify the selected plan
/// and exact value immediately before each mutation, and read back immediately
/// afterward. There is still a residual race with external writers; do not retry
/// or roll back. Timeout settings require reactivation of the same active scheme.
/// </summary>
internal static class WindowsPowerGuardedControl
{
    private const string PlanOperation = "guarded_set_active_plan";
    private const string TimeoutOperation = "guarded_set_timeout";
    private const int MaximumPlanCount = 128;

    internal static PowerGuardedExecutionResult ExecutePlanChange(
        IPowerControlNativeApi native, object provider, PowerControlConfirmedPayload payload,
        PowerGuardedExecutionContext context, CancellationToken token)
    {
        if (payload is null || context is null || !context.TryClaim(provider, payload, token))
            return Denied(PlanOperation, PowerGuardedExecutionDenialReason.GrantNotIssued, "control_invalid_confirmation");
        if (payload.Operation != PowerControlConfirmedOperation.PlanChange ||
            payload.PlanChange is not { ConfirmationRequired: true } plan ||
            payload.SelectedSchemeGuid is not { } target || target == Guid.Empty ||
            plan.SelectedSchemeGuid != target || target == plan.Evidence.ActiveSchemeGuid ||
            payload.TimeoutChange is not null)
            return Denied(PlanOperation, PowerGuardedExecutionDenialReason.MalformedRequest, "control_invalid_confirmation");

        var problem = Check(context, PlanOperation);
        if (problem is not null) return problem;
        problem = ReadCatalog(native, context, PlanOperation, plan.Evidence, target, plan.SelectedPlanName);
        if (problem is not null) return problem;
        if (!TryActive(native, out var actual) || actual != plan.Evidence.ActiveSchemeGuid)
            return Denied(PlanOperation, PowerGuardedExecutionDenialReason.EvidenceChanged, "control_plan_changed", actual);

        // These checks must follow the final native read: scheduling/reading can
        // cross the expiry deadline, cancellation, or a wall-clock rollback.
        context.BeforeNativeMutationCheck();
        problem = Check(context, PlanOperation);
        if (problem is not null) return problem;
        context.MarkMutationStarted();
        var error = native.SetActiveScheme(target);
        if (error != PowerControlNativeAdapter.ErrorSuccess)
            return Outcome(context, PlanOperation, PowerGuardedExecutionOutcome.Uncertain, Win32Code(error));

        if (!TryActive(native, out actual))
            return Outcome(context, PlanOperation, PowerGuardedExecutionOutcome.Uncertain, "control_readback_failed");
        if (actual != target)
            return Outcome(context, PlanOperation, PowerGuardedExecutionOutcome.Partial, "control_readback_mismatch", actual);
        return PowerGuardedExecutionResult.SucceededResult(PlanOperation, actual, null, context.CompletedAtUtc());
    }

    internal static PowerGuardedExecutionResult ExecuteTimeoutChange(
        IPowerControlNativeApi native, object provider, PowerControlConfirmedPayload payload,
        PowerGuardedExecutionContext context, CancellationToken token)
    {
        if (payload is null || context is null || !context.TryClaim(provider, payload, token))
            return Denied(TimeoutOperation, PowerGuardedExecutionDenialReason.GrantNotIssued, "control_invalid_confirmation");
        if (payload.Operation != PowerControlConfirmedOperation.TimeoutChange ||
            payload.TimeoutChange is not { ConfirmationRequired: true } change ||
            payload.Target is not { } target || !Enum.IsDefined(target) ||
            payload.CurrentTimeout is not { } current || payload.RequestedTimeout is not { } requested ||
            payload.SelectedSchemeGuid is not null || payload.PlanChange is not null ||
            change.Target != target || change.CurrentTimeout != current || change.RequestedTimeout != requested ||
            payload.RequestedChoice != change.RequestedChoice ||
            current == requested || !TryToSeconds(current, out var currentSeconds) ||
            !TryToSeconds(requested, out var requestedSeconds) ||
            !PowerControlOptions.TimeoutChoices.Contains(change.RequestedChoice) ||
            change.RequestedChoice.IsNever != (requested.Kind == PowerTimeoutKind.Never) ||
            (uint)change.RequestedChoice.Minutes * 60 != requestedSeconds)
            return Denied(TimeoutOperation, PowerGuardedExecutionDenialReason.MalformedRequest, "control_invalid_confirmation");

        var scheme = change.Evidence.ActiveSchemeGuid;
        var (group, setting, ac) = TargetCoordinates(target);
        var problem = Check(context, TimeoutOperation);
        if (problem is not null) return problem;
        problem = ReadCatalog(native, context, TimeoutOperation, change.Evidence, null, null);
        if (problem is not null) return problem;

        if (!TryActive(native, out var active) || active != scheme)
            return Denied(TimeoutOperation, PowerGuardedExecutionDenialReason.EvidenceChanged, "control_plan_changed", active);
        if (native.ReadValueIndex(scheme, group, setting, ac, out var raw) != PowerControlNativeAdapter.ErrorSuccess)
            return Denied(TimeoutOperation, PowerGuardedExecutionDenialReason.EvidenceChanged, "control_readback_failed", active);
        if (raw != currentSeconds)
            return Denied(TimeoutOperation, PowerGuardedExecutionDenialReason.EvidenceChanged, "control_timeout_changed", active, PowerTimeout.FromRawSeconds(raw));
        if (!TryActive(native, out active) || active != scheme)
            return Denied(TimeoutOperation, PowerGuardedExecutionDenialReason.EvidenceChanged, "control_plan_changed", active);
        context.BeforeNativeMutationCheck();
        problem = Check(context, TimeoutOperation);
        if (problem is not null) return problem;
        context.MarkMutationStarted();
        var error = native.WriteValueIndex(scheme, group, setting, ac, requestedSeconds);
        if (error != PowerControlNativeAdapter.ErrorSuccess)
            return Outcome(context, TimeoutOperation, PowerGuardedExecutionOutcome.Uncertain, Win32Code(error));

        // The value is persisted but not yet applied. Windows requires
        // PowerSetActiveScheme; never re-activate a different or changed plan.
        // If any guard fails now, the saved value is a partial outcome.
        if (native.ReadValueIndex(scheme, group, setting, ac, out raw) != PowerControlNativeAdapter.ErrorSuccess)
            return Outcome(context, TimeoutOperation, PowerGuardedExecutionOutcome.Uncertain, "control_readback_failed");
        var readback = PowerTimeout.FromRawSeconds(raw);
        if (raw != requestedSeconds)
            return Outcome(context, TimeoutOperation, PowerGuardedExecutionOutcome.Partial, "control_readback_mismatch", null, readback);
        if (!TryActive(native, out active))
            return Outcome(context, TimeoutOperation, PowerGuardedExecutionOutcome.Uncertain, "control_activation_state_unknown", null, readback);
        if (active != scheme)
            return Outcome(context, TimeoutOperation, PowerGuardedExecutionOutcome.Partial, "control_plan_changed", active, readback);
        context.BeforeNativeMutationCheck();
        problem = Check(context, TimeoutOperation);
        if (problem is not null)
            return Outcome(context, TimeoutOperation, PowerGuardedExecutionOutcome.Partial,
                problem.ErrorCode ?? "control_activation_blocked", active, readback);

        error = native.SetActiveScheme(scheme);
        if (error != PowerControlNativeAdapter.ErrorSuccess)
            return Outcome(context, TimeoutOperation, PowerGuardedExecutionOutcome.Partial, "control_activation_failed", null, readback);

        if (native.ReadValueIndex(scheme, group, setting, ac, out raw) != PowerControlNativeAdapter.ErrorSuccess ||
            !TryActive(native, out active))
            return Outcome(context, TimeoutOperation, PowerGuardedExecutionOutcome.Uncertain, "control_readback_failed");
        readback = PowerTimeout.FromRawSeconds(raw);
        if (raw != requestedSeconds || active != scheme)
            return Outcome(context, TimeoutOperation, PowerGuardedExecutionOutcome.Partial, "control_readback_mismatch", active, readback);
        return PowerGuardedExecutionResult.SucceededResult(TimeoutOperation, active, readback, context.CompletedAtUtc());
    }

    private static PowerGuardedExecutionResult? ReadCatalog(
        IPowerControlNativeApi native, PowerGuardedExecutionContext context, string operation,
        PowerControlEvidence evidence, Guid? selectedScheme, string? selectedName)
    {
        if (!TryActive(native, out var active) || active != evidence.ActiveSchemeGuid)
            return Denied(operation, PowerGuardedExecutionDenialReason.EvidenceChanged, "control_plan_changed", active);
        var seen = new HashSet<Guid>();
        var hasActive = false;
        var hasSelected = selectedScheme is null;
        for (uint index = 0; index <= MaximumPlanCount; index++)
        {
            var problem = Check(context, operation);
            if (problem is not null) return problem;
            var error = native.EnumerateSchemes(index, out var guid);
            if (error == PowerControlNativeAdapter.ErrorNoMoreItems)
                return hasActive && hasSelected ? null : Denied(operation, PowerGuardedExecutionDenialReason.EvidenceChanged, "control_catalog_unusable");
            if (index == MaximumPlanCount || error != PowerControlNativeAdapter.ErrorSuccess ||
                guid == Guid.Empty || !seen.Add(guid) ||
                native.ReadFriendlyName(guid, out var name) != PowerControlNativeAdapter.ErrorSuccess ||
                string.IsNullOrWhiteSpace(name) || name.Length > 256)
                return Denied(operation, PowerGuardedExecutionDenialReason.EvidenceChanged, "control_catalog_unusable");
            if (guid == active)
            {
                if (!string.Equals(name, evidence.ActivePlanName, StringComparison.Ordinal))
                    return Denied(operation, PowerGuardedExecutionDenialReason.EvidenceChanged, "control_plan_changed", active);
                hasActive = true;
            }
            if (guid == selectedScheme)
            {
                if (!string.Equals(name, selectedName, StringComparison.Ordinal))
                    return Denied(operation, PowerGuardedExecutionDenialReason.EvidenceChanged, "control_plan_changed", active);
                hasSelected = true;
            }
        }
        return Denied(operation, PowerGuardedExecutionDenialReason.EvidenceChanged, "control_catalog_unusable");
    }

    private static bool TryActive(IPowerControlNativeApi native, out Guid? active)
    {
        if (native.GetActiveScheme(out active) == PowerControlNativeAdapter.ErrorSuccess &&
            active is { } value && value != Guid.Empty) return true;
        active = null;
        return false;
    }

    private static PowerGuardedExecutionResult? Check(PowerGuardedExecutionContext context, string operation)
    {
        var reason = context.CheckBeforeMutation();
        return reason switch
        {
            PowerGuardedExecutionDenialReason.None => null,
            PowerGuardedExecutionDenialReason.Canceled => PowerGuardedExecutionResult.CanceledResult(),
            PowerGuardedExecutionDenialReason.Expired => Denied(operation, reason, "control_confirmation_expired"),
            PowerGuardedExecutionDenialReason.ClockInvalid => Denied(operation, reason, "control_clock_invalid"),
            _ => Denied(operation, reason, "control_invalid_confirmation")
        };
    }

    private static bool TryToSeconds(PowerTimeout timeout, out uint seconds)
    {
        seconds = 0;
        if (timeout.Kind == PowerTimeoutKind.Never)
            return timeout.Duration == TimeSpan.Zero;
        if (timeout.Kind != PowerTimeoutKind.Timed || timeout.Duration is not { } duration ||
            duration <= TimeSpan.Zero || duration.TotalMinutes > PowerControlOptions.MaxTimeoutMinutes ||
            duration.Ticks % TimeSpan.TicksPerSecond != 0) return false;
        seconds = checked((uint)duration.TotalSeconds);
        return true;
    }

    private static (Guid Group, Guid Setting, bool IsAc) TargetCoordinates(PowerSettingTarget target) =>
        target switch
        {
            PowerSettingTarget.AcSleep => (PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, true),
            PowerSettingTarget.DcSleep => (PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, false),
            PowerSettingTarget.AcDisplay => (PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, true),
            PowerSettingTarget.DcDisplay => (PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, false),
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };

    private static string Win32Code(uint error) =>
        "control_win32_" + error.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static PowerGuardedExecutionResult Denied(string operation, PowerGuardedExecutionDenialReason reason,
        string code, Guid? active = null, PowerTimeout? readback = null) =>
        PowerGuardedExecutionResult.Denied(reason, operation, code, active, readback);

    private static PowerGuardedExecutionResult Outcome(PowerGuardedExecutionContext context, string operation,
        PowerGuardedExecutionOutcome outcome, string code, Guid? active = null, PowerTimeout? readback = null) =>
        PowerGuardedExecutionResult.FailedResult(outcome, operation, code, null, active, readback, context.CompletedAtUtc());
}
