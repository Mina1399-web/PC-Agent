using HostAgent.PowerDiagnostics.Models;

namespace HostAgent.PowerDiagnostics;

public static class PowerDiagnosticsEvaluator
{
    private const byte AcOffline = 0;
    private const byte AcOnline = 1;

    private const byte BatteryHigh = 1;
    private const byte BatteryLow = 2;
    private const byte BatteryCritical = 4;
    private const byte BatteryCharging = 8;
    private const byte BatteryNoSystemBattery = 128;
    private const byte BatteryUnknown = 255;

    public static PowerDiagnosticsSnapshot Evaluate(
        PowerRawData raw,
        DateTimeOffset measuredAtUtc,
        string dataSource,
        bool isSimulated = false)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var failures = raw.SectionFailures.ToArray();
        var batteryPresent = DetermineBatteryPresent(raw.SystemPowerStatus, raw.BatteryHealth);
        var supply = EvaluatePowerSupply(raw.SystemPowerStatus, batteryPresent, failures);
        var plan = EvaluatePowerPlan(raw.ActiveScheme, raw.IdleTimeouts, failures);
        var sleep = EvaluateSleepCapabilities(raw.SleepCapabilities);
        var battery = EvaluateBatteryHealth(raw.BatteryHealth, raw.SystemPowerStatus, batteryPresent);
        var verification = EvaluatePowerCfgVerification(raw.PowerCfg, plan, sleep);
        return new PowerDiagnosticsSnapshot(
            measuredAtUtc,
            DiagnosticsRunState.Succeeded,
            null,
            null,
            supply,
            plan,
            sleep,
            battery,
            verification,
            failures,
            dataSource,
            isSimulated);
    }

    public static PowerDiagnosticsSnapshot Failed(
        DateTimeOffset measuredAtUtc,
        DiagnosticsRunState state,
        string errorCode,
        string errorMessage,
        string dataSource,
        bool isSimulated = false)
    {
        var emptySupply = new PowerSupplySnapshot(
            DataAvailability.Unavailable,
            PowerSourceKind.Unknown,
            BatteryChargingState.Unknown,
            BatteryChargeLevel.Unknown,
            null,
            null,
            null,
            null,
            errorCode,
            dataSource);
        var emptyPlan = new PowerPlanSnapshot(
            DataAvailability.Unavailable,
            null,
            null,
            PowerTimeout.Unavailable,
            PowerTimeout.Unavailable,
            PowerTimeout.Unavailable,
            PowerTimeout.Unavailable,
            errorCode,
            [errorCode],
            dataSource);
        var emptySleep = new SleepCapabilitiesSnapshot(
            DataAvailability.Unavailable,
            null,
            null,
            null,
            null,
            null,
            HibernateAvailability.Unknown,
            null,
            null,
            null,
            null,
            null,
            null,
            dataSource);
        var emptyBattery = new BatteryHealthSnapshot(
            DataAvailability.Unavailable,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            "unavailable",
            false,
            dataSource);
        return new PowerDiagnosticsSnapshot(
            measuredAtUtc,
            state,
            errorCode,
            errorMessage,
            emptySupply,
            emptyPlan,
            emptySleep,
            emptyBattery,
            PowerCfgVerificationSnapshot.NotRun(errorCode),
            [],
            dataSource,
            isSimulated);
    }

    private static bool? DetermineBatteryPresent(SystemPowerStatusRaw? status, BatteryHealthRaw? health)
    {
        if (status is { Succeeded: true })
        {
            if (status.BatteryFlag == BatteryNoSystemBattery)
                return false;
            if (status.BatteryFlag != BatteryUnknown)
                return true;
        }

        if (health is { Succeeded: true })
        {
            if (health.BatteryDeviceCount == 0)
                return false;
            if (health.BatteryDeviceCount > 0)
                return true;
        }

        return null;
    }

    private static PowerSupplySnapshot EvaluatePowerSupply(
        SystemPowerStatusRaw? status,
        bool? batteryPresent,
        IReadOnlyList<string> failures)
    {
        if (status is null || !status.Succeeded)
        {
            var failure = FindFailure(failures, "GetSystemPowerStatus") ?? "GetSystemPowerStatus_failed";
            return new PowerSupplySnapshot(
                DataAvailability.Unavailable,
                PowerSourceKind.Unknown,
                BatteryChargingState.Unknown,
                BatteryChargeLevel.Unknown,
                batteryPresent,
                null,
                null,
                null,
                failure,
                "GetSystemPowerStatus");
        }

        var issues = new List<string>();
        var source = status.AcLineStatus switch
        {
            AcOffline => PowerSourceKind.Battery,
            AcOnline => PowerSourceKind.Ac,
            _ => PowerSourceKind.Unknown
        };
        if (source == PowerSourceKind.Unknown)
            issues.Add("ac_line_unknown");

        var chargingState = DetermineChargingState(status, batteryPresent, source);
        var chargeLevel = DetermineChargeLevel(status, batteryPresent);

        int? percent = batteryPresent == false
            ? null
            : status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : null;
        if (batteryPresent == true && percent is null)
            issues.Add("battery_percent_unknown");
        if (batteryPresent == true && chargingState == BatteryChargingState.Unknown)
            issues.Add("charging_state_unknown");
        if (batteryPresent is null)
            issues.Add("battery_presence_unknown");

        TimeSpan? remaining = batteryPresent != false
            && status.BatteryLifeTimeSeconds is > 0 and not uint.MaxValue
            ? TimeSpan.FromSeconds(status.BatteryLifeTimeSeconds)
            : null;

        var energySaver = status.SystemStatusFlag switch
        {
            1 => (bool?)true,
            0 => (bool?)false,
            _ => null
        };

        var availability = issues.Count == 0 ? DataAvailability.Available : DataAvailability.Partial;
        return new PowerSupplySnapshot(
            availability,
            source,
            chargingState,
            chargeLevel,
            batteryPresent,
            percent,
            remaining,
            energySaver,
            issues.FirstOrDefault(),
            "GetSystemPowerStatus");
    }

    private static BatteryChargingState DetermineChargingState(
        SystemPowerStatusRaw status,
        bool? batteryPresent,
        PowerSourceKind source)
    {
        if (status.BatteryFlag == BatteryUnknown)
            return BatteryChargingState.Unknown;
        if (batteryPresent == false)
            return BatteryChargingState.NoBattery;
        if ((status.BatteryFlag & BatteryCharging) != 0)
            return BatteryChargingState.Charging;
        if (source == PowerSourceKind.Battery)
            return BatteryChargingState.Discharging;
        if (source == PowerSourceKind.Ac)
            return BatteryChargingState.NotCharging;
        return BatteryChargingState.Unknown;
    }

    private static BatteryChargeLevel DetermineChargeLevel(SystemPowerStatusRaw status, bool? batteryPresent)
    {
        if (batteryPresent == false || status.BatteryFlag == BatteryUnknown)
            return BatteryChargeLevel.Unknown;
        if ((status.BatteryFlag & BatteryCritical) != 0)
            return BatteryChargeLevel.Critical;
        if ((status.BatteryFlag & BatteryLow) != 0)
            return BatteryChargeLevel.Low;
        if ((status.BatteryFlag & BatteryHigh) != 0)
            return BatteryChargeLevel.High;
        return batteryPresent == true ? BatteryChargeLevel.Normal : BatteryChargeLevel.Unknown;
    }

    private static PowerPlanSnapshot EvaluatePowerPlan(
        ActiveSchemeRaw? scheme,
        IdleTimeoutsRaw? timeouts,
        IReadOnlyList<string> failures)
    {
        var issues = new List<string>();
        var schemeAvailable = scheme is { Succeeded: true, SchemeGuid: not null };
        var timeoutsRead = timeouts is { SchemeReadSucceeded: true };

        if (!schemeAvailable)
        {
            issues.Add(FindFailure(failures, "PowerGetActiveScheme")
                ?? (scheme is { Succeeded: true } ? "PowerGetActiveScheme_no_active_scheme" : "PowerGetActiveScheme_failed"));
        }
        else if (string.IsNullOrWhiteSpace(scheme!.FriendlyName))
        {
            issues.Add(FindFailure(failures, "PowerReadFriendlyName") ?? "plan_name_unavailable");
        }

        PowerTimeout acSleep;
        PowerTimeout dcSleep;
        PowerTimeout acDisplay;
        PowerTimeout dcDisplay;
        if (!schemeAvailable || !timeoutsRead)
        {
            acSleep = PowerTimeout.Unavailable;
            dcSleep = PowerTimeout.Unavailable;
            acDisplay = PowerTimeout.Unavailable;
            dcDisplay = PowerTimeout.Unavailable;
            if (schemeAvailable)
                issues.Add("plan_timeouts_unavailable");
        }
        else
        {
            acSleep = EvaluateTimeout(timeouts!.AcSleepSeconds, "sleep_ac", failures, issues);
            dcSleep = EvaluateTimeout(timeouts.DcSleepSeconds, "sleep_dc", failures, issues);
            acDisplay = EvaluateTimeout(timeouts.AcDisplaySeconds, "display_ac", failures, issues);
            dcDisplay = EvaluateTimeout(timeouts.DcDisplaySeconds, "display_dc", failures, issues);
        }

        var availability = issues.Count == 0
            ? DataAvailability.Available
            : schemeAvailable || timeoutsRead
                ? DataAvailability.Partial
                : DataAvailability.Unavailable;

        return new PowerPlanSnapshot(
            availability,
            scheme?.SchemeGuid,
            scheme?.FriendlyName,
            acSleep,
            dcSleep,
            acDisplay,
            dcDisplay,
            issues.FirstOrDefault(),
            issues,
            "PowerGetActiveScheme / PowerReadFriendlyName / PowerReadACValueIndex / PowerReadDCValueIndex");
    }

    private static PowerTimeout EvaluateTimeout(
        uint? rawSeconds,
        string label,
        IReadOnlyList<string> failures,
        List<string> issues)
    {
        if (rawSeconds == 0)
            return PowerTimeout.Never;
        if (rawSeconds is null or uint.MaxValue)
        {
            var failure = failures.FirstOrDefault(x => x.Contains("_" + label, StringComparison.Ordinal));
            issues.Add(failure ?? "timeout_" + label + "_unknown");
            return rawSeconds is null ? PowerTimeout.Unavailable : PowerTimeout.Unknown;
        }

        return PowerTimeout.Timed(TimeSpan.FromSeconds(rawSeconds.Value));
    }

    private static SleepCapabilitiesSnapshot EvaluateSleepCapabilities(SleepCapabilitiesRaw? caps)
    {
        if (caps is null || !caps.Succeeded)
        {
            return new SleepCapabilitiesSnapshot(
                DataAvailability.Unavailable,
                null,
                null,
                null,
                null,
                null,
                HibernateAvailability.Unknown,
                null,
                null,
                null,
                null,
                null,
                null,
                "GetPwrCapabilities");
        }

        var hibernateAvailability = !caps.SystemS4
            ? HibernateAvailability.Unsupported
            : caps.HiberFilePresent
                ? HibernateAvailability.Available
                : HibernateAvailability.Disabled;

        return new SleepCapabilitiesSnapshot(
            DataAvailability.Available,
            caps.SystemS1,
            caps.SystemS2,
            caps.SystemS3,
            caps.SystemS4,
            caps.HiberFilePresent,
            hibernateAvailability,
            caps.AoAc,
            caps.HybridSleepSupported,
            caps.Hiberboot,
            caps.LidPresent,
            caps.PowerButtonPresent,
            caps.SleepButtonPresent,
            "GetPwrCapabilities");
    }

    private static BatteryHealthSnapshot EvaluateBatteryHealth(
        BatteryHealthRaw? health,
        SystemPowerStatusRaw? status,
        bool? batteryPresent)
    {
        if (health is null || !health.Succeeded)
        {
            return new BatteryHealthSnapshot(
                DataAvailability.Unavailable,
                batteryPresent,
                null,
                null,
                null,
                null,
                null,
                null,
                "api_unavailable",
                false,
                "IOCTL_BATTERY_QUERY_INFORMATION");
        }

        if (status?.BatteryFlag == BatteryNoSystemBattery || batteryPresent == false)
        {
            return new BatteryHealthSnapshot(
                DataAvailability.Unavailable,
                false,
                health.DeviceName,
                null,
                null,
                null,
                null,
                null,
                "no_battery",
                false,
                "IOCTL_BATTERY_QUERY_INFORMATION");
        }

        if (health.BatteryDeviceCount == 0)
        {
            return new BatteryHealthSnapshot(
                DataAvailability.Partial,
                true,
                null,
                null,
                null,
                null,
                null,
                null,
                "battery_enumeration_mismatch",
                false,
                "GetSystemPowerStatus / IOCTL_BATTERY_QUERY_INFORMATION");
        }

        if (health.BatteryDeviceCount > 1 || !health.SameBatteryVerified)
        {
            return new BatteryHealthSnapshot(
                DataAvailability.Unavailable,
                true,
                health.DeviceName,
                null,
                null,
                null,
                null,
                null,
                "multiple_or_unverified_batteries",
                false,
                "IOCTL_BATTERY_QUERY_INFORMATION");
        }

        if (health.CapacityIsRelative
            || health.DesignCapacityMilliwattHours is null
            || health.FullChargedCapacityMilliwattHours is null
            || health.DesignCapacityMilliwattHours == 0
            || health.FullChargedCapacityMilliwattHours == 0)
        {
            return new BatteryHealthSnapshot(
                DataAvailability.Unavailable,
                true,
                health.DeviceName,
                null,
                null,
                null,
                null,
                ToCycleCount(health.CycleCount),
                "capacity_unverified",
                false,
                "IOCTL_BATTERY_QUERY_INFORMATION");
        }

        var design = health.DesignCapacityMilliwattHours.Value;
        var full = health.FullChargedCapacityMilliwattHours.Value;
        if (full > design * 2 || design > full * 2)
        {
            return new BatteryHealthSnapshot(
                DataAvailability.Unavailable,
                true,
                health.DeviceName,
                null,
                null,
                null,
                null,
                ToCycleCount(health.CycleCount),
                "capacity_inconsistent",
                false,
                "IOCTL_BATTERY_QUERY_INFORMATION");
        }

        var designWh = Math.Round(design / 1000.0, 2);
        var fullWh = Math.Round(full / 1000.0, 2);
        var healthPercent = Math.Round(full * 100.0 / design, 1);
        var wearPercent = Math.Round(Math.Max(0, 100.0 - healthPercent), 1);
        return new BatteryHealthSnapshot(
            DataAvailability.Available,
            true,
            health.DeviceName,
            designWh,
            fullWh,
            healthPercent,
            wearPercent,
            ToCycleCount(health.CycleCount),
            null,
            true,
            "IOCTL_BATTERY_QUERY_INFORMATION");
    }

    private static PowerCfgVerificationSnapshot EvaluatePowerCfgVerification(
        PowerCfgRaw? powerCfg,
        PowerPlanSnapshot plan,
        SleepCapabilitiesSnapshot sleep)
    {
        if (powerCfg is null)
            return PowerCfgVerificationSnapshot.NotRun();

        var differences = new List<string>();
        var compared = 0;

        if (powerCfg.GetActiveSchemeSucceeded && powerCfg.ActiveSchemeGuid is not null && plan.SchemeGuid is not null)
        {
            compared++;
            if (powerCfg.ActiveSchemeGuid.Value != plan.SchemeGuid.Value)
                differences.Add("active_scheme_mismatch");
        }

        if (powerCfg.QuerySucceeded)
        {
            CompareTimeout("sleep_ac", plan.AcSleepTimeout, powerCfg.AcSleepSeconds, differences, ref compared);
            CompareTimeout("sleep_dc", plan.DcSleepTimeout, powerCfg.DcSleepSeconds, differences, ref compared);
            CompareTimeout("display_ac", plan.AcDisplayTimeout, powerCfg.AcDisplaySeconds, differences, ref compared);
            CompareTimeout("display_dc", plan.DcDisplayTimeout, powerCfg.DcDisplaySeconds, differences, ref compared);
        }

        if (powerCfg.AvailabilitySucceeded)
        {
            var available = new HashSet<string>(powerCfg.AvailableSleepStates, StringComparer.OrdinalIgnoreCase);
            CompareFlag("standby_s1", sleep.StandbyS1, available.Contains("S1"), differences, ref compared);
            CompareFlag("standby_s2", sleep.StandbyS2, available.Contains("S2"), differences, ref compared);
            CompareFlag("standby_s3", sleep.StandbyS3, available.Contains("S3"), differences, ref compared);
            var apiHibernateAvailable = sleep.HibernateAvailability switch
            {
                HibernateAvailability.Available => (bool?)true,
                HibernateAvailability.Disabled or HibernateAvailability.Unsupported => (bool?)false,
                _ => null
            };
            CompareFlag("hibernate", apiHibernateAvailable, available.Contains("Hibernate"), differences, ref compared);
            CompareFlag("modern_standby", sleep.ModernStandbySupported, available.Contains("S0"), differences, ref compared);
        }

        var status = differences.Count > 0
            ? PowerCfgVerificationStatus.Mismatch
            : compared == 0
                ? PowerCfgVerificationStatus.Unavailable
                : powerCfg.Failures.Count > 0
                    || !powerCfg.GetActiveSchemeSucceeded
                    || !powerCfg.QuerySucceeded
                    || !powerCfg.AvailabilitySucceeded
                    ? PowerCfgVerificationStatus.Partial
                    : PowerCfgVerificationStatus.Match;
        var detail = powerCfg.Failures.Count > 0 ? string.Join("; ", powerCfg.Failures) : null;
        return new PowerCfgVerificationSnapshot(status, differences, detail);
    }

    private static void CompareTimeout(
        string label,
        PowerTimeout apiTimeout,
        uint? windowsSeconds,
        List<string> differences,
        ref int compared)
    {
        if (windowsSeconds is null || apiTimeout.Kind is PowerTimeoutKind.Unknown or PowerTimeoutKind.Unavailable)
            return;

        uint? apiSeconds = apiTimeout.Kind switch
        {
            PowerTimeoutKind.Never => 0,
            PowerTimeoutKind.Timed when apiTimeout.Duration is not null => (uint)Math.Round(apiTimeout.Duration.Value.TotalSeconds),
            _ => null
        };
        if (apiSeconds is null)
            return;

        compared++;
        if (apiSeconds.Value != windowsSeconds.Value)
            differences.Add(label + "_mismatch");
    }

    private static void CompareFlag(
        string label,
        bool? apiValue,
        bool windowsValue,
        List<string> differences,
        ref int compared)
    {
        if (apiValue is null)
            return;

        compared++;
        if (apiValue.Value != windowsValue)
            differences.Add(label + "_mismatch");
    }

    private static string? FindFailure(IReadOnlyList<string> failures, string prefix) =>
        failures.FirstOrDefault(x => x.StartsWith(prefix, StringComparison.Ordinal));

    private static int? ToCycleCount(uint? cycles) =>
        cycles is > 0 and <= int.MaxValue ? (int)cycles.Value : null;
}
