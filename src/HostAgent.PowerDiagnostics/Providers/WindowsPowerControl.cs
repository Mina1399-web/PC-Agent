using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Native;

namespace HostAgent.PowerDiagnostics.Providers;

internal static class WindowsPowerControl
{
    private const uint ErrorAccessDenied = 5;

    internal static Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken) =>
        ReadPlanCatalogAsync(PowerControlNativeAdapter.Instance, cancellationToken);

    internal static Task<PowerPlanSwitchResult> SetActivePlanAsync(Guid schemeGuid, CancellationToken cancellationToken) =>
        SetActivePlanAsync(PowerControlNativeAdapter.Instance, schemeGuid, cancellationToken);

    internal static Task<PowerTimeoutUpdateResult> SetTimeoutAsync(
        Guid expectedActiveSchemeGuid,
        PowerSettingTarget target,
        PowerTimeout timeout,
        CancellationToken cancellationToken) =>
        SetTimeoutAsync(PowerControlNativeAdapter.Instance, expectedActiveSchemeGuid, target, timeout, cancellationToken);

    internal static Task<PowerPlanCatalog> ReadPlanCatalogAsync(
        IPowerControlNativeApi nativeApi,
        CancellationToken cancellationToken) =>
        Task.Run(() => ReadPlanCatalog(nativeApi, cancellationToken), cancellationToken);

    internal static Task<PowerPlanSwitchResult> SetActivePlanAsync(
        IPowerControlNativeApi nativeApi,
        Guid schemeGuid,
        CancellationToken cancellationToken) =>
        Task.Run(() => SetActivePlan(nativeApi, schemeGuid, cancellationToken), cancellationToken);

    internal static Task<PowerTimeoutUpdateResult> SetTimeoutAsync(
        IPowerControlNativeApi nativeApi,
        Guid expectedActiveSchemeGuid,
        PowerSettingTarget target,
        PowerTimeout timeout,
        CancellationToken cancellationToken) =>
        Task.Run(() => SetTimeout(nativeApi, expectedActiveSchemeGuid, target, timeout, cancellationToken), cancellationToken);

    internal static PowerPlanCatalog ReadPlanCatalog(IPowerControlNativeApi nativeApi, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nativeApi);
        cancellationToken.ThrowIfCancellationRequested();

        var activeResult = nativeApi.GetActiveScheme(out var activeGuid);
        var plans = new List<PowerPlanOption>();
        string? failure = null;
        for (uint index = 0; ; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = nativeApi.EnumerateSchemes(index, out var guid);
            if (result == PowerControlNativeAdapter.ErrorNoMoreItems)
                break;
            if (result != PowerControlNativeAdapter.ErrorSuccess)
            {
                failure = "PowerEnumerate_failed_" + result;
                break;
            }

            var nameResult = nativeApi.ReadFriendlyName(guid, out var name);
            if (nameResult != PowerControlNativeAdapter.ErrorSuccess)
                failure ??= "PowerReadFriendlyName_failed_" + nameResult;
            plans.Add(new PowerPlanOption(
                guid,
                string.IsNullOrWhiteSpace(name) ? guid.ToString() : name!,
                activeGuid == guid,
                PowerControlOptions.ClassifyPlan(guid)));
        }

        if (activeResult != PowerControlNativeAdapter.ErrorSuccess)
            failure ??= "PowerGetActiveScheme_failed_" + activeResult;

        var availability = plans.Count > 0
            ? failure is null ? DataAvailability.Available : DataAvailability.Partial
            : DataAvailability.Unavailable;
        return new PowerPlanCatalog(
            availability,
            plans.OrderBy(plan => plan.Kind).ThenBy(plan => plan.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            activeGuid,
            failure,
            "PowerEnumerate / PowerReadFriendlyName");
    }

    internal static PowerPlanSwitchResult SetActivePlan(
        IPowerControlNativeApi nativeApi,
        Guid schemeGuid,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nativeApi);
        cancellationToken.ThrowIfCancellationRequested();
        if (schemeGuid == Guid.Empty)
            return new PowerPlanSwitchResult(Invalid("set_active_plan", "control_plan_not_found"), null, null);

        var catalog = ReadPlanCatalog(nativeApi, cancellationToken);
        var previous = catalog.ActiveSchemeGuid;
        var exists = catalog.Plans.Any(plan => plan.Guid == schemeGuid);
        if (!exists)
            return new PowerPlanSwitchResult(Invalid("set_active_plan", "control_plan_not_found"), previous, null);

        var result = nativeApi.SetActiveScheme(schemeGuid);
        if (result != PowerControlNativeAdapter.ErrorSuccess)
            return new PowerPlanSwitchResult(Failure("set_active_plan", result), previous, null);

        var readBackResult = nativeApi.GetActiveScheme(out var readBack);
        if (readBackResult != PowerControlNativeAdapter.ErrorSuccess || readBack != schemeGuid)
        {
            return new PowerPlanSwitchResult(
                new PowerControlResult(
                    PowerControlOutcome.Failed,
                    "set_active_plan",
                    "control_readback_mismatch",
                    readBack?.ToString(),
                    DateTimeOffset.UtcNow),
                previous,
                readBack);
        }

        return new PowerPlanSwitchResult(Success("set_active_plan"), previous, schemeGuid);
    }

    internal static PowerTimeoutUpdateResult SetTimeout(
        IPowerControlNativeApi nativeApi,
        Guid expectedActiveSchemeGuid,
        PowerSettingTarget target,
        PowerTimeout timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nativeApi);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Enum.IsDefined(target))
            return new PowerTimeoutUpdateResult(Invalid("set_timeout", "control_invalid_target"), target, timeout, null);

        if (expectedActiveSchemeGuid == Guid.Empty)
            return new PowerTimeoutUpdateResult(Invalid("set_timeout", "control_plan_changed"), target, timeout, null);

        if (!TryToSeconds(timeout, out var seconds))
            return new PowerTimeoutUpdateResult(Invalid("set_timeout", "control_invalid_timeout"), target, timeout, null);

        if (seconds == uint.MaxValue)
            return new PowerTimeoutUpdateResult(Invalid("set_timeout", "control_invalid_timeout"), target, timeout, null);

        var activeResult = nativeApi.GetActiveScheme(out var activeGuid);
        if (activeResult != PowerControlNativeAdapter.ErrorSuccess || activeGuid is null)
            return new PowerTimeoutUpdateResult(Invalid("set_timeout", "control_no_active_plan"), target, timeout, null);

        if (activeGuid.Value != expectedActiveSchemeGuid)
        {
            return new PowerTimeoutUpdateResult(
                Invalid("set_timeout", "control_plan_changed"),
                target,
                timeout,
                null,
                activeGuid);
        }

        var scheme = expectedActiveSchemeGuid;
        var (group, setting, isAc) = target switch
        {
            PowerSettingTarget.AcSleep => (PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, true),
            PowerSettingTarget.DcSleep => (PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, false),
            PowerSettingTarget.AcDisplay => (PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, true),
            PowerSettingTarget.DcDisplay => (PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, false),
            _ => (Guid.Empty, Guid.Empty, false)
        };

        if (nativeApi.GetActiveScheme(out var activeBeforeWrite) != PowerControlNativeAdapter.ErrorSuccess || activeBeforeWrite != scheme)
        {
            return new PowerTimeoutUpdateResult(
                Invalid("set_timeout", "control_plan_changed"),
                target,
                timeout,
                null,
                scheme,
                ActualActiveSchemeGuid: activeBeforeWrite);
        }

        var writeResult = nativeApi.WriteValueIndex(scheme, group, setting, isAc, seconds);
        if (writeResult != PowerControlNativeAdapter.ErrorSuccess)
        {
            return new PowerTimeoutUpdateResult(
                Failure("set_timeout", writeResult),
                target,
                timeout,
                null,
                scheme,
                ActualActiveSchemeGuid: activeBeforeWrite);
        }

        var activeAfterWrite = nativeApi.GetActiveScheme(out var activeAfterWriteGuid);
        if (activeAfterWrite != PowerControlNativeAdapter.ErrorSuccess || activeAfterWriteGuid != scheme)
        {
            return RecoverActualState(
                nativeApi,
                Invalid("set_timeout", "control_plan_changed"),
                target,
                timeout,
                scheme,
                group,
                setting,
                isAc,
                configurationSaved: true,
                schemeActivated: false);
        }

        var activateResult = nativeApi.SetActiveScheme(scheme);
        if (activateResult != PowerControlNativeAdapter.ErrorSuccess)
        {
            return RecoverActualState(
                nativeApi,
                new PowerControlResult(
                    PowerControlOutcome.Failed,
                    "set_timeout",
                    "control_activation_failed",
                    activateResult.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    DateTimeOffset.UtcNow),
                target,
                timeout,
                scheme,
                group,
                setting,
                isAc,
                configurationSaved: true,
                schemeActivated: false);
        }

        var activeReadBackResult = nativeApi.GetActiveScheme(out var activeReadBack);
        if (activeReadBackResult != PowerControlNativeAdapter.ErrorSuccess || activeReadBack != scheme)
        {
            return RecoverActualState(
                nativeApi,
                new PowerControlResult(
                    PowerControlOutcome.Failed,
                    "set_timeout",
                    "control_activation_failed",
                    activeReadBack?.ToString(),
                    DateTimeOffset.UtcNow),
                target,
                timeout,
                scheme,
                group,
                setting,
                isAc,
                configurationSaved: true,
                schemeActivated: false);
        }

        var readBackResult = nativeApi.ReadValueIndex(scheme, group, setting, isAc, out var readBack);
        if (readBackResult != PowerControlNativeAdapter.ErrorSuccess)
        {
            return RecoverActualState(
                nativeApi,
                new PowerControlResult(
                    PowerControlOutcome.Failed,
                    "set_timeout",
                    "control_readback_failed",
                    null,
                    DateTimeOffset.UtcNow),
                target,
                timeout,
                scheme,
                group,
                setting,
                isAc,
                configurationSaved: true,
                schemeActivated: true);
        }

        var readBackTimeout = PowerTimeout.FromRawSeconds(readBack);
        var matches = readBack == seconds;
        if (!matches)
        {
            return RecoverActualState(
                nativeApi,
                new PowerControlResult(
                    PowerControlOutcome.Failed,
                    "set_timeout",
                    "control_readback_mismatch",
                    readBack.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    DateTimeOffset.UtcNow),
                target,
                timeout,
                scheme,
                group,
                setting,
                isAc,
                configurationSaved: true,
                schemeActivated: true);
        }

        return new PowerTimeoutUpdateResult(
            Success("set_timeout"),
            target,
            timeout,
            readBackTimeout,
            scheme,
            ConfigurationSaved: true,
            SchemeActivated: true,
            ReadBackVerified: true,
            ActualActiveSchemeGuid: scheme);
    }

    private static PowerTimeoutUpdateResult RecoverActualState(
        IPowerControlNativeApi nativeApi,
        PowerControlResult result,
        PowerSettingTarget target,
        PowerTimeout requestedTimeout,
        Guid writtenScheme,
        Guid group,
        Guid setting,
        bool isAc,
        bool configurationSaved,
        bool schemeActivated)
    {
        Guid? actualActiveScheme = nativeApi.GetActiveScheme(out var active) == PowerControlNativeAdapter.ErrorSuccess
            ? active
            : null;
        PowerTimeout? readBack = nativeApi.ReadValueIndex(writtenScheme, group, setting, isAc, out var raw) == PowerControlNativeAdapter.ErrorSuccess
            ? PowerTimeout.FromRawSeconds(raw)
            : null;
        return new PowerTimeoutUpdateResult(
            result,
            target,
            requestedTimeout,
            readBack,
            writtenScheme,
            configurationSaved,
            schemeActivated,
            ReadBackVerified: false,
            ActualActiveSchemeGuid: actualActiveScheme);
    }

    private static bool TryToSeconds(PowerTimeout timeout, out uint seconds)
    {
        seconds = 0;
        if (timeout.Kind == PowerTimeoutKind.Never)
            return true;
        if (timeout.Kind != PowerTimeoutKind.Timed || timeout.Duration is null)
            return false;
        var value = timeout.Duration.Value;
        if (value < TimeSpan.Zero || value.TotalMinutes > PowerControlOptions.MaxTimeoutMinutes)
            return false;
        seconds = (uint)Math.Round(value.TotalSeconds);
        return true;
    }

    private static PowerControlResult Success(string operation) =>
        new(PowerControlOutcome.Succeeded, operation, null, null, DateTimeOffset.UtcNow);

    private static PowerControlResult Invalid(string operation, string errorCode) =>
        new(PowerControlOutcome.InvalidRequest, operation, errorCode, null, DateTimeOffset.UtcNow);

    private static PowerControlResult Failure(string operation, uint error)
    {
        var code = "control_win32_" + error.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var outcome = error == ErrorAccessDenied ? PowerControlOutcome.Unauthorized : PowerControlOutcome.Failed;
        return new PowerControlResult(outcome, operation, code, null, DateTimeOffset.UtcNow);
    }
}
