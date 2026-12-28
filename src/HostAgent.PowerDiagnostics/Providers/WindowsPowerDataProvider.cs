using System.Runtime.InteropServices;
using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Native;

namespace HostAgent.PowerDiagnostics.Providers;

public sealed class WindowsPowerDataProvider : IPowerDataProvider, IPowerGuardedControlProvider
{
    private const int ErrorMoreData = 234;

    public string SourceDescription => "Windows API (live system data)";

    public bool IsSimulated => false;

    public async Task<PowerRawData> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var nativeTask = Task.Run(() => ReadNative(cancellationToken), cancellationToken);
        var powerCfgTask = PowerCfgProbe.ReadAsync(cancellationToken);
        await Task.WhenAll(nativeTask, powerCfgTask).ConfigureAwait(false);

        var native = await nativeTask.ConfigureAwait(false);
        var powerCfg = await powerCfgTask.ConfigureAwait(false);
        var failures = native.SectionFailures.Concat(powerCfg.Failures).ToArray();
        return native with { PowerCfg = powerCfg, SectionFailures = failures };
    }

    public Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken = default) =>
        WindowsPowerControl.ReadPlanCatalogAsync(cancellationToken);

    public Task<PowerPlanSwitchResult> SetActivePlanAsync(Guid schemeGuid, CancellationToken cancellationToken = default) =>
        WindowsPowerControl.SetActivePlanAsync(schemeGuid, cancellationToken);

    public Task<PowerTimeoutUpdateResult> SetTimeoutAsync(
        Guid expectedActiveSchemeGuid,
        PowerSettingTarget target,
        PowerTimeout timeout,
        CancellationToken cancellationToken = default) =>
        WindowsPowerControl.SetTimeoutAsync(expectedActiveSchemeGuid, target, timeout, cancellationToken);

    public Task<PowerGuardedExecutionResult> ExecuteGuardedPlanChangeAsync(
        PowerControlConfirmedPayload confirmedPayload,
        PowerGuardedExecutionContext context,
        CancellationToken cancellationToken) =>
        Task.Run(() => WindowsPowerGuardedControl.ExecutePlanChange(
            PowerControlNativeAdapter.Instance, this, confirmedPayload, context, cancellationToken));

    public Task<PowerGuardedExecutionResult> ExecuteGuardedTimeoutChangeAsync(
        PowerControlConfirmedPayload confirmedPayload,
        PowerGuardedExecutionContext context,
        CancellationToken cancellationToken) =>
        Task.Run(() => WindowsPowerGuardedControl.ExecuteTimeoutChange(
            PowerControlNativeAdapter.Instance, this, confirmedPayload, context, cancellationToken));

    private static PowerRawData ReadNative(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var failures = new List<string>();

        var status = ReadSystemPowerStatus(failures);
        var scheme = ReadActiveScheme(failures);
        var timeouts = ReadIdleTimeouts(scheme, failures);
        var capabilities = ReadCapabilities(failures);
        var health = ReadBatteryHealth(status, capabilities, failures);

        return new PowerRawData(
            status,
            scheme,
            timeouts,
            capabilities,
            health,
            null,
            failures.AsReadOnly());
    }

    private static SystemPowerStatusRaw? ReadSystemPowerStatus(List<string> failures)
    {
        if (!PowerNativeMethods.GetSystemPowerStatus(out var status))
        {
            failures.Add("GetSystemPowerStatus_failed");
            return null;
        }

        return new SystemPowerStatusRaw(
            true,
            status.AcLineStatus,
            status.BatteryFlag,
            status.BatteryLifePercent,
            status.SystemStatusFlag,
            status.BatteryLifeTime,
            status.BatteryFullLifeTime);
    }

    private static ActiveSchemeRaw? ReadActiveScheme(List<string> failures)
    {
        var result = PowerNativeMethods.PowerGetActiveScheme(IntPtr.Zero, out var guidPointer);
        if (result != PowerNativeMethods.ErrorSuccess || guidPointer == IntPtr.Zero)
        {
            failures.Add(result == PowerNativeMethods.NoActiveScheme
                ? "PowerGetActiveScheme_no_active_scheme"
                : "PowerGetActiveScheme_failed_" + result);
            if (guidPointer != IntPtr.Zero)
                PowerNativeMethods.LocalFree(guidPointer);
            return null;
        }

        try
        {
            var guid = Marshal.PtrToStructure<Guid>(guidPointer);
            var name = ReadFriendlyName(guid, failures);
            return new ActiveSchemeRaw(true, guid, name);
        }
        finally
        {
            PowerNativeMethods.LocalFree(guidPointer);
        }
    }

    private static string? ReadFriendlyName(Guid schemeGuid, List<string> failures)
    {
        uint size = 0;
        var result = PowerNativeMethods.PowerReadFriendlyName(
            IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
        if ((result != PowerNativeMethods.ErrorSuccess && result != ErrorMoreData) || size == 0 || size > 4096)
        {
            failures.Add("PowerReadFriendlyName_failed_" + result);
            return null;
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            result = PowerNativeMethods.PowerReadFriendlyName(
                IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, buffer, ref size);
            if (result != PowerNativeMethods.ErrorSuccess)
            {
                failures.Add("PowerReadFriendlyName_failed_" + result);
                return null;
            }

            var name = Marshal.PtrToStringUni(buffer);
            if (string.IsNullOrWhiteSpace(name))
            {
                failures.Add("PowerReadFriendlyName_failed_empty");
                return null;
            }

            return name;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static IdleTimeoutsRaw? ReadIdleTimeouts(ActiveSchemeRaw? scheme, List<string> failures)
    {
        if (scheme is not { Succeeded: true, SchemeGuid: not null })
            return new IdleTimeoutsRaw(false, null, null, null, null);

        var guid = scheme.SchemeGuid.Value;
        var sleepGroup = PowerNativeMethods.SubSleep;
        var videoGroup = PowerNativeMethods.SubVideo;
        var sleepSetting = PowerNativeMethods.SleepIdleTimeout;
        var displaySetting = PowerNativeMethods.DisplayIdleTimeout;

        var acSleep = ReadTimeout(ref guid, ref sleepGroup, ref sleepSetting, true, failures, "sleep_ac");
        var dcSleep = ReadTimeout(ref guid, ref sleepGroup, ref sleepSetting, false, failures, "sleep_dc");
        var acDisplay = ReadTimeout(ref guid, ref videoGroup, ref displaySetting, true, failures, "display_ac");
        var dcDisplay = ReadTimeout(ref guid, ref videoGroup, ref displaySetting, false, failures, "display_dc");
        return new IdleTimeoutsRaw(true, acSleep, dcSleep, acDisplay, dcDisplay);
    }

    private static uint? ReadTimeout(
        ref Guid scheme,
        ref Guid group,
        ref Guid setting,
        bool ac,
        List<string> failures,
        string label)
    {
        uint value;
        var result = ac
            ? PowerNativeMethods.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref group, ref setting, out value)
            : PowerNativeMethods.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref group, ref setting, out value);
        if (result != PowerNativeMethods.ErrorSuccess)
        {
            failures.Add("PowerReadValueIndex_failed_" + label + "_" + result);
            return null;
        }

        return value;
    }

    private static SleepCapabilitiesRaw? ReadCapabilities(List<string> failures)
    {
        if (!PowerNativeMethods.GetPwrCapabilities(out var caps))
        {
            failures.Add("GetPwrCapabilities_failed");
            return null;
        }

        return MapCapabilities(caps);
    }

    internal static SleepCapabilitiesRaw MapCapabilities(PowerNativeMethods.PowerCapabilities caps) =>
        new(
            true,
            caps.SystemS1 != 0,
            caps.SystemS2 != 0,
            caps.SystemS3 != 0,
            caps.SystemS4 != 0,
            caps.SystemS5 != 0,
            caps.HiberFilePresent != 0,
            caps.AoAc != 0,
            caps.LidPresent != 0,
            caps.PowerButtonPresent != 0,
            caps.SleepButtonPresent != 0,
            caps.SystemBatteriesPresent != 0,
            caps.FastSystemS4 != 0,
            caps.Hiberboot != 0);

    private static BatteryHealthRaw? ReadBatteryHealth(
        SystemPowerStatusRaw? status,
        SleepCapabilitiesRaw? capabilities,
        List<string> failures)
    {
        if (status is null || capabilities is null)
        {
            failures.Add("BatteryHealth_skipped_missing_prerequisites");
            return new BatteryHealthRaw(false, 0, false, null, null, null, null, null, false);
        }

        if (!capabilities.SystemBatteriesPresent || status.BatteryFlag == 128)
            return new BatteryHealthRaw(true, 0, false, null, null, null, null, null, false);

        try
        {
            return BatteryInformationReader.Read(BatteryNativeAdapter.Instance);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            failures.Add("BatteryInformation_" + error.GetType().Name);
            return new BatteryHealthRaw(false, 0, false, null, null, null, null, null, false);
        }
    }
}
