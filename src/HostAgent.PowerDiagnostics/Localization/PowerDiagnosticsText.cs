using System.Globalization;
using HostAgent.PowerDiagnostics.Models;

namespace HostAgent.PowerDiagnostics.Localization;

public sealed record PowerLanguage(string Code, string NativeName);

public static class PowerDiagnosticsText
{
    public static readonly IReadOnlyList<PowerLanguage> Languages =
    [
        new("cs-CZ", "Čeština"),
        new("en", "English"),
        new("de", "Deutsch")
    ];

    public static string ResolveLanguage(CultureInfo culture) =>
        culture.TwoLetterISOLanguageName switch
        {
            "cs" => "cs-CZ",
            "de" => "de",
            _ => "en"
        };

    public static string Get(string languageCode, string key, params object?[] arguments)
    {
        var culture = CultureInfo.GetCultureInfo(languageCode);
        var text = Catalog(languageCode).TryGetValue(key, out var value)
            ? value
            : Catalog("en").TryGetValue(key, out var fallback) ? fallback : key;
        return arguments.Length == 0 ? text : string.Format(culture, text, arguments);
    }

    public static string FormatDataAvailability(DataAvailability value, string languageCode) =>
        Get(languageCode, value switch
        {
            DataAvailability.Available => "AvailabilityAvailable",
            DataAvailability.Partial => "AvailabilityPartial",
            _ => "AvailabilityUnavailable"
        });

    public static string FormatPowerSource(PowerSourceKind value, string languageCode) =>
        Get(languageCode, value switch
        {
            PowerSourceKind.Ac => "SourceAc",
            PowerSourceKind.Battery => "SourceBattery",
            _ => "SourceUnknown"
        });

    public static string FormatChargingState(BatteryChargingState value, string languageCode) =>
        Get(languageCode, value switch
        {
            BatteryChargingState.NoBattery => "ChargingNoBattery",
            BatteryChargingState.Charging => "ChargingCharging",
            BatteryChargingState.Discharging => "ChargingDischarging",
            BatteryChargingState.NotCharging => "ChargingNotCharging",
            _ => "ChargingUnknown"
        });

    public static string FormatChargeLevel(BatteryChargeLevel value, string languageCode) =>
        Get(languageCode, value switch
        {
            BatteryChargeLevel.Normal => "LevelNormal",
            BatteryChargeLevel.High => "LevelHigh",
            BatteryChargeLevel.Low => "LevelLow",
            BatteryChargeLevel.Critical => "LevelCritical",
            _ => "LevelUnknown"
        });

    public static string FormatRunState(DiagnosticsRunState value, string languageCode) =>
        Get(languageCode, value switch
        {
            DiagnosticsRunState.Succeeded => "RunSucceeded",
            DiagnosticsRunState.Canceled => "RunCanceled",
            _ => "RunError"
        });

    public static string FormatHibernateAvailability(HibernateAvailability value, string languageCode) =>
        Get(languageCode, value switch
        {
            HibernateAvailability.Available => "HibernateStateAvailable",
            HibernateAvailability.Disabled => "HibernateStateDisabled",
            HibernateAvailability.Unsupported => "HibernateStateUnsupported",
            _ => "HibernateStateUnknown"
        });

    public static string FormatTimeout(PowerTimeout timeout, string languageCode) =>
        timeout.Kind switch
        {
            PowerTimeoutKind.Never => Get(languageCode, "Never"),
            PowerTimeoutKind.Unknown => Get(languageCode, "Unknown"),
            PowerTimeoutKind.Unavailable => Get(languageCode, "NotAvailable"),
            PowerTimeoutKind.Timed when timeout.Duration is not null => FormatDuration(timeout.Duration.Value, languageCode),
            _ => Get(languageCode, "Unknown")
        };

    public static string FormatDuration(TimeSpan duration, string languageCode)
    {
        var culture = CultureInfo.GetCultureInfo(languageCode);
        var hours = (int)Math.Floor(duration.TotalHours);
        var minutes = duration.Minutes;
        if (hours > 0)
        {
            var hourText = string.Format(culture, "{0} {1}", hours, Get(languageCode, "UnitHour"));
            return minutes > 0
                ? hourText + " " + string.Format(culture, "{0} {1}", minutes, Get(languageCode, "UnitMinute"))
                : hourText;
        }

        if (minutes > 0)
            return string.Format(culture, "{0} {1}", minutes, Get(languageCode, "UnitMinute"));
        return string.Format(culture, "{0} {1}", duration.Seconds, Get(languageCode, "UnitSecond"));
    }

    public static string FormatBatteryReason(string? reason, string languageCode) =>
        reason switch
        {
            null => Get(languageCode, "None"),
            "no_battery" => Get(languageCode, "ReasonNoBattery"),
            "multiple_or_unverified_batteries" => Get(languageCode, "ReasonMultiple"),
            "capacity_unverified" => Get(languageCode, "ReasonCapacityUnverified"),
            "capacity_inconsistent" => Get(languageCode, "ReasonCapacityInconsistent"),
            "api_unavailable" => Get(languageCode, "ReasonApiUnavailable"),
            "battery_enumeration_mismatch" => Get(languageCode, "ReasonBatteryEnumerationMismatch"),
            "unavailable" => Get(languageCode, "ReasonApiUnavailable"),
            _ => FormatFailure(reason, languageCode)
        };

    public static string FormatVerificationStatus(PowerCfgVerificationStatus status, string languageCode) =>
        Get(languageCode, status switch
        {
            PowerCfgVerificationStatus.Match => "VerificationMatch",
            PowerCfgVerificationStatus.Mismatch => "VerificationMismatch",
            PowerCfgVerificationStatus.Partial => "VerificationPartial",
            PowerCfgVerificationStatus.Unavailable => "VerificationUnavailable",
            _ => "VerificationNotRun"
        });

    public static string FormatVerificationDifferences(IReadOnlyList<string> differences, string languageCode)
    {
        if (differences.Count == 0)
            return Get(languageCode, "None");
        var parts = differences.Select(code => code switch
        {
            "active_scheme_mismatch" => Get(languageCode, "VerificationDiffActiveScheme"),
            "active_scheme_missing" => Get(languageCode, "VerificationDiffActiveScheme"),
            "sleep_ac_mismatch" => Get(languageCode, "VerificationDiffSleepAc"),
            "sleep_dc_mismatch" => Get(languageCode, "VerificationDiffSleepDc"),
            "display_ac_mismatch" => Get(languageCode, "VerificationDiffDisplayAc"),
            "display_dc_mismatch" => Get(languageCode, "VerificationDiffDisplayDc"),
            "standby_s1_mismatch" => Get(languageCode, "VerificationDiffStandbyS1"),
            "standby_s2_mismatch" => Get(languageCode, "VerificationDiffStandbyS2"),
            "standby_s3_mismatch" => Get(languageCode, "VerificationDiffStandbyS3"),
            "hibernate_mismatch" => Get(languageCode, "VerificationDiffHibernate"),
            "modern_standby_mismatch" => Get(languageCode, "VerificationDiffModernStandby"),
            _ => Get(languageCode, "VerificationDiffOther", code)
        });
        return string.Join("; ", parts);
    }

    public static string FormatFailure(string code, string languageCode)
    {
        if (string.IsNullOrWhiteSpace(code))
            return Get(languageCode, "FailureUnknown", code ?? string.Empty);

        if (TryFormatControlCode(code, languageCode, out var controlText))
            return controlText;

        var key = code switch
        {
            "GetSystemPowerStatus_failed" => "FailureGetSystemPowerStatus",
            "PowerGetActiveScheme_no_active_scheme" => "FailureNoActiveScheme",
            _ when code.StartsWith("PowerGetActiveScheme_failed", StringComparison.Ordinal) => "FailureActiveScheme",
            _ when code.StartsWith("PowerReadFriendlyName_failed", StringComparison.Ordinal) => "FailureReadFriendlyName",
            "plan_name_unavailable" => "FailurePlanNameUnavailable",
            _ when code.StartsWith("PowerReadValueIndex_failed_sleep_ac", StringComparison.Ordinal) => "FailureReadSleepAc",
            _ when code.StartsWith("PowerReadValueIndex_failed_sleep_dc", StringComparison.Ordinal) => "FailureReadSleepDc",
            _ when code.StartsWith("PowerReadValueIndex_failed_display_ac", StringComparison.Ordinal) => "FailureReadDisplayAc",
            _ when code.StartsWith("PowerReadValueIndex_failed_display_dc", StringComparison.Ordinal) => "FailureReadDisplayDc",
            "timeout_sleep_ac_unknown" => "FailureTimeoutSleepAcUnknown",
            "timeout_sleep_dc_unknown" => "FailureTimeoutSleepDcUnknown",
            "timeout_display_ac_unknown" => "FailureTimeoutDisplayAcUnknown",
            "timeout_display_dc_unknown" => "FailureTimeoutDisplayDcUnknown",
            "plan_timeouts_unavailable" => "FailurePlanTimeoutUnavailable",
            "GetPwrCapabilities_failed" => "FailurePwrCapabilities",
            "BatteryHealth_skipped_missing_prerequisites" => "FailureBatteryPrerequisites",
            _ when code.StartsWith("BatteryInformation_", StringComparison.Ordinal) => "FailureBatteryInformation",
            "ac_line_unknown" => "FailureAcLineUnknown",
            "battery_percent_unknown" => "FailureBatteryPercentUnknown",
            "charging_state_unknown" => "FailureChargingStateUnknown",
            "battery_presence_unknown" => "FailureBatteryPresenceUnknown",
            "PowerCfg_not_found" => "FailurePowerCfgNotFound",
            "PowerCfg_timeout" => "FailurePowerCfgTimeout",
            _ when code.StartsWith("PowerCfg_", StringComparison.Ordinal) => "FailurePowerCfgGeneric",
            "all_apis_unavailable" => "FailureAllApis",
            "provider_error" => "ErrorCodeProviderError",
            "empty_provider_result" => "ErrorCodeEmptyProvider",
            "canceled" => "ErrorCodeCanceled",
            _ => "FailureUnknown"
        };

        var message = Get(languageCode, key, code);
        var errorNumber = ExtractTrailingErrorNumber(code);
        return errorNumber is not null && key != "FailureUnknown"
            ? Get(languageCode, "FailureWithCode", message, errorNumber)
            : message;
    }

    private static string? ExtractTrailingErrorNumber(string code)
    {
        var separator = code.LastIndexOf('_');
        if (separator < 0 || separator == code.Length - 1)
            return null;
        var suffix = code[(separator + 1)..];
        return suffix.All(char.IsAsciiDigit) ? suffix : null;
    }

    private static bool TryFormatControlCode(string code, string languageCode, out string text)
    {
        text = string.Empty;
        if (code.StartsWith("control_win32_", StringComparison.Ordinal))
        {
            var number = code["control_win32_".Length..];
            if (number.All(char.IsAsciiDigit))
            {
                text = Get(languageCode, "ControlWin32Error", number);
                return true;
            }
        }

        var key = code switch
        {
            "control_plan_not_found" => "ControlPlanNotFound",
            "control_no_active_plan" => "ControlNoActivePlan",
            "control_invalid_timeout" => "ControlInvalidTimeout",
            "control_invalid_target" => "ControlInvalidTarget",
            "control_plan_changed" => "ControlPlanChanged",
            "control_activation_failed" => "ControlActivationFailed",
            "control_readback_mismatch" => "ControlReadbackMismatch",
            "control_readback_failed" => "ControlReadbackFailed",
            "control_api_unavailable" => "ControlApiUnavailable",
            "access_denied_simulated" => "ControlAccessDeniedSimulated",
            "control_exception" => "ControlProviderError",
            _ when code.StartsWith("provider_error", StringComparison.Ordinal) => "ControlProviderError",
            _ => null
        };
        if (key is null)
            return false;
        text = Get(languageCode, key);
        return true;
    }

    public static string FormatPlanKind(PowerPlanKind kind, string languageCode) =>
        Get(languageCode, kind switch
        {
            PowerPlanKind.Balanced => "ControlPlanBalanced",
            PowerPlanKind.HighPerformance => "ControlPlanHighPerformance",
            PowerPlanKind.PowerSaver => "ControlPlanPowerSaver",
            _ => "ControlPlanOther"
        });

    public static string FormatControlOutcome(PowerControlOutcome outcome, string languageCode) =>
        Get(languageCode, outcome switch
        {
            PowerControlOutcome.Succeeded => "ControlSuccess",
            PowerControlOutcome.Unsupported => "ControlUnsupported",
            PowerControlOutcome.Unauthorized => "ControlUnauthorized",
            PowerControlOutcome.InvalidRequest => "ControlInvalid",
            PowerControlOutcome.Canceled => "ControlCanceled",
            _ => "ControlError"
        });

    public static string FormatTimeoutOption(PowerTimeoutOption option, string languageCode) =>
        Get(languageCode, option.LabelKey);

    private static IReadOnlyDictionary<string, string> Catalog(string languageCode)
    {
        if (languageCode.StartsWith("cs", StringComparison.OrdinalIgnoreCase))
            return Czech;
        if (languageCode.StartsWith("de", StringComparison.OrdinalIgnoreCase))
            return German;
        return English;
    }

    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>
    {
        ["WindowTitle"] = "HostAgent Power Diagnostics",
        ["Subtitle"] = "Power, battery and sleep diagnostics (read-only)",
        ["Refresh"] = "Refresh",
        ["Refreshing"] = "Reading data...",
        ["Verifying"] = "Verifying against Windows...",
        ["Language"] = "Language",
        ["Scenario"] = "Scenario",
        ["ScenarioLive"] = "Live Windows data",
        ["ScenarioLaptop"] = "Simulation: laptop on battery",
        ["ScenarioDesktop"] = "Simulation: desktop without battery",
        ["ScenarioUnknown"] = "Simulation: unknown values",
        ["ScenarioUnavailable"] = "Simulation: APIs unavailable",
        ["MeasuredAt"] = "Measured at",
        ["DataSource"] = "Data source",
        ["RunState"] = "Run state",
        ["DataStatus"] = "Data status",
        ["RunLoading"] = "Loading",
        ["RunSucceeded"] = "Completed",
        ["RunCanceled"] = "Canceled",
        ["RunError"] = "Error",
        ["AvailabilityAvailable"] = "Available",
        ["AvailabilityPartial"] = "Partial data",
        ["AvailabilityUnavailable"] = "Unavailable",
        ["LoadingBanner"] = "LOADING DATA...",
        ["LiveBanner"] = "LIVE SYSTEM DATA - read-only",
        ["SimulationBanner"] = "SIMULATED DATA - not real system state",
        ["ErrorBanner"] = "DATA LOAD FAILED",
        ["CanceledBanner"] = "DATA LOAD CANCELED",
        ["PowerSupplyCard"] = "Power supply",
        ["PowerPlanCard"] = "Active power plan",
        ["SleepCard"] = "Sleep and hibernate",
        ["BatteryCard"] = "Battery capacity and wear",
        ["PowerSource"] = "Power source",
        ["ChargingState"] = "Charging state",
        ["ChargeLevel"] = "Charge level",
        ["BatteryPercent"] = "Battery charge",
        ["RemainingTime"] = "Remaining time",
        ["EnergySaver"] = "Energy saver",
        ["SourceAc"] = "AC power",
        ["SourceBattery"] = "Battery",
        ["SourceUnknown"] = "Unknown",
        ["ChargingNoBattery"] = "No battery",
        ["ChargingCharging"] = "Charging",
        ["ChargingDischarging"] = "Discharging",
        ["ChargingNotCharging"] = "Connected, not charging",
        ["ChargingUnknown"] = "Unknown",
        ["LevelNormal"] = "Normal",
        ["LevelHigh"] = "High",
        ["LevelLow"] = "Low",
        ["LevelCritical"] = "Critical",
        ["LevelUnknown"] = "Unknown",
        ["PlanName"] = "Plan name",
        ["PlanGuid"] = "Scheme GUID",
        ["AcSleep"] = "Sleep on AC",
        ["DcSleep"] = "Sleep on battery",
        ["AcDisplay"] = "Display off on AC",
        ["DcDisplay"] = "Display off on battery",
        ["Never"] = "Never",
        ["NotAvailable"] = "Unavailable",
        ["StandbyS1"] = "Standby S1",
        ["StandbyS2"] = "Standby S2",
        ["StandbyS3"] = "Standby S3",
        ["SleepS3"] = "Sleep (S3)",
        ["Hibernate"] = "Hibernate",
        ["HibernateSupported"] = "Hibernate supported (firmware S4)",
        ["HibernateEnabled"] = "Hibernate enabled (hibernation file)",
        ["HibernateAvailable"] = "Hibernate available in Windows",
        ["HibernateStateAvailable"] = "Available",
        ["HibernateStateDisabled"] = "Supported, but disabled",
        ["HibernateStateUnsupported"] = "Not supported",
        ["HibernateStateUnknown"] = "Unknown",
        ["ModernStandby"] = "Modern Standby (S0)",
        ["ModernStandbySupported"] = "Modern Standby supported (AoAc)",
        ["ModernStandbyAvailable"] = "Modern Standby available",
        ["HybridSleep"] = "Hybrid sleep support (FastSystemS4)",
        ["Hiberboot"] = "Fast Startup support (Hiberboot)",
        ["LidPresent"] = "Lid present",
        ["PowerButton"] = "Power button",
        ["SleepButton"] = "Sleep button",
        ["Yes"] = "Yes",
        ["No"] = "No",
        ["Unknown"] = "Unknown",
        ["BatteryDevice"] = "Battery device",
        ["DesignCapacity"] = "Design capacity",
        ["FullChargedCapacity"] = "Full charged capacity",
        ["Health"] = "Health",
        ["Wear"] = "Wear",
        ["CycleCount"] = "Cycle count",
        ["UnavailableReason"] = "Reason",
        ["NoBatteryTitle"] = "This device has no battery",
        ["NoBatteryDescription"] = "This computer has no system battery. Capacity and wear cannot be measured.",
        ["BatteryVerification"] = "Battery verification",
        ["BatteryVerified"] = "Verified from the same battery device",
        ["BatteryNotVerifiedNoBattery"] = "Not verified - device has no battery",
        ["BatteryNotVerifiedUnavailable"] = "Not verified - data is not reliably available",
        ["ReasonNoBattery"] = "No system battery",
        ["ReasonMultiple"] = "Multiple or unverified batteries",
        ["ReasonCapacityUnverified"] = "Capacity data not reliably verified",
        ["ReasonCapacityInconsistent"] = "Capacity values are inconsistent",
        ["ReasonApiUnavailable"] = "API unavailable",
        ["ReasonBatteryEnumerationMismatch"] = "Windows reports a battery, but battery enumeration returned no device",
        ["PartialReason"] = "Partial data reason",
        ["TechnicalDetails"] = "Technical details",
        ["TechnicalDetailsHint"] = "GUID, API sources, verification and diagnostic codes",
        ["VerificationTitle"] = "Verification against Windows (powercfg)",
        ["VerificationNotRun"] = "Not run",
        ["VerificationMatch"] = "Matches Windows",
        ["VerificationMismatch"] = "Differs from Windows",
        ["VerificationPartial"] = "Partial verification",
        ["VerificationUnavailable"] = "Unavailable",
        ["VerificationSimulated"] = "Not run - simulated data",
        ["VerificationDifferences"] = "Differences",
        ["SectionFailures"] = "Partial API failures",
        ["None"] = "None",
        ["ErrorTitle"] = "Data could not be loaded",
        ["ErrorDetail"] = "Error detail",
        ["ErrorCodeCanceled"] = "Data loading was canceled.",
        ["ErrorCodeEmptyProvider"] = "The data provider returned no data.",
        ["ErrorCodeProviderError"] = "The data provider failed unexpectedly.",
        ["ErrorCodeUnknown"] = "Unknown data loading error.",
        ["FailureGetSystemPowerStatus"] = "Power status could not be read (GetSystemPowerStatus).",
        ["FailureNoActiveScheme"] = "Windows reported no active power plan.",
        ["FailureActiveScheme"] = "The active power plan could not be read.",
        ["FailureReadFriendlyName"] = "The active power plan name could not be read.",
        ["FailureReadSleepAc"] = "Sleep timeout on AC could not be read.",
        ["FailureReadSleepDc"] = "Sleep timeout on battery could not be read.",
        ["FailureReadDisplayAc"] = "Display-off timeout on AC could not be read.",
        ["FailureReadDisplayDc"] = "Display-off timeout on battery could not be read.",
        ["FailureTimeoutSleepAcUnknown"] = "Sleep timeout on AC returned an unknown value.",
        ["FailureTimeoutSleepDcUnknown"] = "Sleep timeout on battery returned an unknown value.",
        ["FailureTimeoutDisplayAcUnknown"] = "Display-off timeout on AC returned an unknown value.",
        ["FailureTimeoutDisplayDcUnknown"] = "Display-off timeout on battery returned an unknown value.",
        ["FailurePlanTimeoutUnavailable"] = "Active power plan timeouts could not be read.",
        ["FailurePlanNameUnavailable"] = "Active power plan name is unavailable.",
        ["FailurePwrCapabilities"] = "Sleep capabilities could not be read (GetPwrCapabilities).",
        ["FailureBatteryPrerequisites"] = "Battery data cannot be verified because prerequisites are missing.",
        ["FailureBatteryInformation"] = "Battery data could not be read (IOCTL_BATTERY_QUERY_INFORMATION).",
        ["FailureAcLineUnknown"] = "Windows did not report whether AC or battery is in use.",
        ["FailureBatteryPercentUnknown"] = "Battery charge percentage is unavailable.",
        ["FailureChargingStateUnknown"] = "Battery charging state is unavailable.",
        ["FailureBatteryPresenceUnknown"] = "Battery presence is unknown.",
        ["FailurePowerCfgNotFound"] = "The powercfg tool was not found.",
        ["FailurePowerCfgTimeout"] = "Reading powercfg timed out.",
        ["FailurePowerCfgGeneric"] = "powercfg verification failed.",
        ["FailureAllApis"] = "None of the power APIs are available.",
        ["FailureUnknown"] = "Unknown error: {0}",
        ["FailureWithCode"] = "{0} (code {1})",
        ["VerificationDiffActiveScheme"] = "Active plan GUID does not match",
        ["VerificationDiffSleepAc"] = "Sleep timeout on AC does not match",
        ["VerificationDiffSleepDc"] = "Sleep timeout on battery does not match",
        ["VerificationDiffDisplayAc"] = "Display-off timeout on AC does not match",
        ["VerificationDiffDisplayDc"] = "Display-off timeout on battery does not match",
        ["VerificationDiffStandbyS1"] = "Standby S1 does not match",
        ["VerificationDiffStandbyS2"] = "Standby S2 does not match",
        ["VerificationDiffStandbyS3"] = "Standby S3 does not match",
        ["VerificationDiffHibernate"] = "Hibernate availability does not match",
        ["VerificationDiffModernStandby"] = "Modern Standby does not match",
        ["VerificationDiffOther"] = "Difference: {0}",
        ["UnitHour"] = "h",
        ["UnitMinute"] = "min",
        ["UnitSecond"] = "s",
        ["RawError"] = "Raw error",
        ["ChipLive"] = "LIVE",
        ["ChipSimulated"] = "SIMULATION",
        ["ChipLoading"] = "LOADING",
        ["SimulatedDataLabel"] = "Simulated data",
        ["ControlCard"] = "Power controls",
        ["ControlHint"] = "Changes are applied immediately to Windows. Every change is read back and verified.",
        ["PlanSelect"] = "Power plan",
        ["ApplyPlan"] = "Switch plan",
        ["PlanApplied"] = "Power plan switched",
        ["PlanUnchanged"] = "Power plan is already active",
        ["PlanCatalogUnavailable"] = "Power plans could not be loaded",
        ["ControlPlanBalanced"] = "Balanced",
        ["ControlPlanHighPerformance"] = "High performance",
        ["ControlPlanPowerSaver"] = "Power saver",
        ["ControlPlanOther"] = "Custom plan",
        ["AcSleepSetting"] = "Sleep on AC",
        ["DcSleepSetting"] = "Sleep on battery",
        ["AcDisplaySetting"] = "Display off on AC",
        ["DcDisplaySetting"] = "Display off on battery",
        ["ApplyTimeout"] = "Apply",
        ["TimeoutApplied"] = "Setting saved and verified",
        ["TimeoutSaved"] = "Configuration saved",
        ["TimeoutActivated"] = "Plan activated",
        ["ActivePlan"] = "Active plan",
        ["ReadBackValue"] = "Read-back value",
        ["ReadBackVerification"] = "Read-back verification",
        ["TimeoutNever"] = "Never",
        ["TimeoutOneMinute"] = "1 minute",
        ["TimeoutTwoMinutes"] = "2 minutes",
        ["TimeoutFiveMinutes"] = "5 minutes",
        ["TimeoutTenMinutes"] = "10 minutes",
        ["TimeoutFifteenMinutes"] = "15 minutes",
        ["TimeoutTwentyMinutes"] = "20 minutes",
        ["TimeoutThirtyMinutes"] = "30 minutes",
        ["TimeoutFortyFiveMinutes"] = "45 minutes",
        ["TimeoutOneHour"] = "1 hour",
        ["TimeoutNinetyMinutes"] = "1.5 hours",
        ["TimeoutTwoHours"] = "2 hours",
        ["TimeoutThreeHours"] = "3 hours",
        ["TimeoutFourHours"] = "4 hours",
        ["ControlWorking"] = "Applying change...",
        ["ControlSuccess"] = "Change applied and verified against Windows",
        ["ControlError"] = "Change failed",
        ["ControlUnsupported"] = "Change is not supported on this system",
        ["ControlUnauthorized"] = "Access denied - administrator rights are required",
        ["ControlInvalid"] = "Invalid value",
        ["ControlCanceled"] = "Change was canceled",
        ["ControlPlanNotFound"] = "The selected power plan no longer exists",
        ["ControlNoActivePlan"] = "No active power plan could be read",
        ["ControlInvalidTimeout"] = "The timeout value is out of range",
        ["ControlReadbackMismatch"] = "Windows read back a different value than requested",
        ["ControlReadbackFailed"] = "The value could not be read back for verification",
        ["ControlApiUnavailable"] = "Power control API is unavailable",
        ["ControlWin32Error"] = "Windows API error {0}",
        ["ControlAccessDeniedSimulated"] = "Simulated access denied (test scenario)",
        ["ControlProviderError"] = "The provider failed unexpectedly",
        ["ControlInvalidTarget"] = "The requested setting is not supported",
        ["ControlPlanChanged"] = "The active power plan changed; refresh and try again",
        ["ControlActivationFailed"] = "The setting was saved, but the power plan could not be activated"
    };

    private static readonly IReadOnlyDictionary<string, string> Czech = new Dictionary<string, string>
    {
        ["WindowTitle"] = "HostAgent Power Diagnostics",
        ["Subtitle"] = "Diagnostika napájení, baterie a spánku (pouze čtení)",
        ["Refresh"] = "Aktualizovat",
        ["Refreshing"] = "Načítání dat...",
        ["Verifying"] = "Ověřování proti Windows...",
        ["Language"] = "Jazyk",
        ["Scenario"] = "Scénář",
        ["ScenarioLive"] = "Živá data Windows",
        ["ScenarioLaptop"] = "Simulace: notebook na baterii",
        ["ScenarioDesktop"] = "Simulace: desktop bez baterie",
        ["ScenarioUnknown"] = "Simulace: neznámé hodnoty",
        ["ScenarioUnavailable"] = "Simulace: API nedostupná",
        ["MeasuredAt"] = "Čas měření",
        ["DataSource"] = "Zdroj dat",
        ["RunState"] = "Stav",
        ["DataStatus"] = "Stav dat",
        ["RunLoading"] = "Načítání",
        ["RunSucceeded"] = "Dokončeno",
        ["RunCanceled"] = "Zrušeno",
        ["RunError"] = "Chyba",
        ["AvailabilityAvailable"] = "Dostupné",
        ["AvailabilityPartial"] = "Částečná data",
        ["AvailabilityUnavailable"] = "Nedostupné",
        ["LoadingBanner"] = "NAČÍTÁNÍ DAT...",
        ["LiveBanner"] = "SKUTEČNÁ DATA SYSTÉMU - pouze čtení",
        ["SimulationBanner"] = "SIMULOVANÁ DATA - nejde o skutečný stav systému",
        ["ErrorBanner"] = "CHYBA NAČTENÍ DAT",
        ["CanceledBanner"] = "NAČÍTÁNÍ DAT ZRUŠENO",
        ["PowerSupplyCard"] = "Napájení",
        ["PowerPlanCard"] = "Aktivní plán napájení",
        ["SleepCard"] = "Spánek a hibernace",
        ["BatteryCard"] = "Kapacita a opotřebení baterie",
        ["PowerSource"] = "Zdroj napájení",
        ["ChargingState"] = "Stav nabíjení",
        ["ChargeLevel"] = "Úroveň nabití",
        ["BatteryPercent"] = "Nabití baterie",
        ["RemainingTime"] = "Zbývající čas",
        ["EnergySaver"] = "Úsporný režim",
        ["SourceAc"] = "Síťové napájení",
        ["SourceBattery"] = "Baterie",
        ["SourceUnknown"] = "Neznámé",
        ["ChargingNoBattery"] = "Bez baterie",
        ["ChargingCharging"] = "Nabíjí se",
        ["ChargingDischarging"] = "Vybíjí se",
        ["ChargingNotCharging"] = "Připojeno, nenabíjí se",
        ["ChargingUnknown"] = "Neznámé",
        ["LevelNormal"] = "Normální",
        ["LevelHigh"] = "Vysoká",
        ["LevelLow"] = "Nízká",
        ["LevelCritical"] = "Kritická",
        ["LevelUnknown"] = "Neznámá",
        ["PlanName"] = "Název plánu",
        ["PlanGuid"] = "GUID schématu",
        ["AcSleep"] = "Spánek na síti",
        ["DcSleep"] = "Spánek na baterii",
        ["AcDisplay"] = "Vypnutí displeje na síti",
        ["DcDisplay"] = "Vypnutí displeje na baterii",
        ["Never"] = "Nikdy",
        ["NotAvailable"] = "Nedostupné",
        ["StandbyS1"] = "Standby S1",
        ["StandbyS2"] = "Standby S2",
        ["StandbyS3"] = "Standby S3",
        ["SleepS3"] = "Spánek (S3)",
        ["Hibernate"] = "Hibernace",
        ["HibernateSupported"] = "Hibernace podporována firmwarem (S4)",
        ["HibernateEnabled"] = "Hibernace aktivována (soubor hibernace)",
        ["HibernateAvailable"] = "Hibernace dostupná ve Windows",
        ["HibernateStateAvailable"] = "Dostupná",
        ["HibernateStateDisabled"] = "Podporována, ale vypnuta (soubor hibernace není aktivní)",
        ["HibernateStateUnsupported"] = "Nepodporována",
        ["HibernateStateUnknown"] = "Neznámá",
        ["ModernStandby"] = "Modern Standby (S0)",
        ["ModernStandbySupported"] = "Modern Standby podporováno (AoAc)",
        ["ModernStandbyAvailable"] = "Modern Standby dostupné",
        ["HybridSleep"] = "Podpora hybridního spánku (FastSystemS4)",
        ["Hiberboot"] = "Podpora rychlého startu (Hiberboot)",
        ["LidPresent"] = "Víko přítomno",
        ["PowerButton"] = "Tlačítko napájení",
        ["SleepButton"] = "Tlačítko spánku",
        ["Yes"] = "Ano",
        ["No"] = "Ne",
        ["Unknown"] = "Neznámé",
        ["BatteryDevice"] = "Zařízení baterie",
        ["DesignCapacity"] = "Návrhová kapacita",
        ["FullChargedCapacity"] = "Plně nabitá kapacita",
        ["Health"] = "Zdraví",
        ["Wear"] = "Opotřebení",
        ["CycleCount"] = "Počet cyklů",
        ["UnavailableReason"] = "Důvod",
        ["NoBatteryTitle"] = "Zařízení nemá baterii",
        ["NoBatteryDescription"] = "Tento počítač nemá systémovou baterii. Kapacitu a opotřebení baterie nelze měřit.",
        ["BatteryVerification"] = "Ověření baterie",
        ["BatteryVerified"] = "Ověřeno ze stejného zařízení baterie",
        ["BatteryNotVerifiedNoBattery"] = "Neprovedeno - zařízení nemá baterii",
        ["BatteryNotVerifiedUnavailable"] = "Neprovedeno - data nejsou spolehlivě dostupná",
        ["ReasonNoBattery"] = "Systém nemá baterii",
        ["ReasonMultiple"] = "Více nebo neověřených baterií",
        ["ReasonCapacityUnverified"] = "Kapacita není spolehlivě ověřena",
        ["ReasonCapacityInconsistent"] = "Kapacitní údaje jsou nekonzistentní",
        ["ReasonApiUnavailable"] = "API není dostupné",
        ["ReasonBatteryEnumerationMismatch"] = "Windows hlásí baterii, ale enumerace bateriových zařízení nevrátila žádné zařízení",
        ["PartialReason"] = "Důvod částečných dat",
        ["TechnicalDetails"] = "Technické detaily",
        ["TechnicalDetailsHint"] = "GUID, zdroje API, ověření a diagnostické kódy",
        ["VerificationTitle"] = "Ověření proti Windows (powercfg)",
        ["VerificationNotRun"] = "Neprovedeno",
        ["VerificationMatch"] = "Souhlasí s Windows",
        ["VerificationMismatch"] = "Nesouhlasí s Windows",
        ["VerificationPartial"] = "Částečné ověření",
        ["VerificationUnavailable"] = "Nedostupné",
        ["VerificationSimulated"] = "Neprovedeno - simulovaná data",
        ["VerificationDifferences"] = "Rozdíly",
        ["SectionFailures"] = "Selhání dílčích API",
        ["None"] = "Žádné",
        ["ErrorTitle"] = "Data se nepodařilo načíst",
        ["ErrorDetail"] = "Detail chyby",
        ["ErrorCodeCanceled"] = "Načítání dat bylo zrušeno.",
        ["ErrorCodeEmptyProvider"] = "Poskytovatel dat nevrátil žádná data.",
        ["ErrorCodeProviderError"] = "Poskytovatel dat selhal neočekávanou chybou.",
        ["ErrorCodeUnknown"] = "Neznámá chyba načítání dat.",
        ["FailureGetSystemPowerStatus"] = "Stav napájení se nepodařilo přečíst (GetSystemPowerStatus).",
        ["FailureNoActiveScheme"] = "Windows nehlásí žádný aktivní plán napájení.",
        ["FailureActiveScheme"] = "Aktivní plán napájení se nepodařilo přečíst.",
        ["FailureReadFriendlyName"] = "Název aktivního plánu se nepodařilo přečíst.",
        ["FailureReadSleepAc"] = "Časovač spánku na síti se nepodařilo přečíst.",
        ["FailureReadSleepDc"] = "Časovač spánku na baterii se nepodařilo přečíst.",
        ["FailureReadDisplayAc"] = "Časovač vypnutí displeje na síti se nepodařilo přečíst.",
        ["FailureReadDisplayDc"] = "Časovač vypnutí displeje na baterii se nepodařilo přečíst.",
        ["FailureTimeoutSleepAcUnknown"] = "Časovač spánku na síti vrátil neznámou hodnotu.",
        ["FailureTimeoutSleepDcUnknown"] = "Časovač spánku na baterii vrátil neznámou hodnotu.",
        ["FailureTimeoutDisplayAcUnknown"] = "Časovač vypnutí displeje na síti vrátil neznámou hodnotu.",
        ["FailureTimeoutDisplayDcUnknown"] = "Časovač vypnutí displeje na baterii vrátil neznámou hodnotu.",
        ["FailurePlanTimeoutUnavailable"] = "Časovače aktivního plánu se nepodařilo přečíst.",
        ["FailurePlanNameUnavailable"] = "Název aktivního plánu není dostupný.",
        ["FailurePwrCapabilities"] = "Možnosti spánku se nepodařilo přečíst (GetPwrCapabilities).",
        ["FailureBatteryPrerequisites"] = "Data baterie nelze ověřit, protože chybí předpoklady.",
        ["FailureBatteryInformation"] = "Data baterie se nepodařilo přečíst (IOCTL_BATTERY_QUERY_INFORMATION).",
        ["FailureAcLineUnknown"] = "Windows nehlásí, zda je zařízení na síti nebo na baterii.",
        ["FailureBatteryPercentUnknown"] = "Procento nabití baterie není dostupné.",
        ["FailureChargingStateUnknown"] = "Stav nabíjení baterie není dostupný.",
        ["FailureBatteryPresenceUnknown"] = "Není jasné, zda je baterie přítomna.",
        ["FailurePowerCfgNotFound"] = "Nástroj powercfg nebyl nalezen.",
        ["FailurePowerCfgTimeout"] = "Čtení powercfg vypršelo.",
        ["FailurePowerCfgGeneric"] = "Ověření powercfg selhalo.",
        ["FailureAllApis"] = "Žádné z rozhraní API napájení není dostupné.",
        ["FailureUnknown"] = "Neznámá chyba: {0}",
        ["FailureWithCode"] = "{0} (kód {1})",
        ["VerificationDiffActiveScheme"] = "GUID aktivního plánu nesouhlasí",
        ["VerificationDiffSleepAc"] = "Časovač spánku na síti nesouhlasí",
        ["VerificationDiffSleepDc"] = "Časovač spánku na baterii nesouhlasí",
        ["VerificationDiffDisplayAc"] = "Časovač vypnutí displeje na síti nesouhlasí",
        ["VerificationDiffDisplayDc"] = "Časovač vypnutí displeje na baterii nesouhlasí",
        ["VerificationDiffStandbyS1"] = "Standby S1 nesouhlasí",
        ["VerificationDiffStandbyS2"] = "Standby S2 nesouhlasí",
        ["VerificationDiffStandbyS3"] = "Standby S3 nesouhlasí",
        ["VerificationDiffHibernate"] = "Dostupnost hibernace nesouhlasí",
        ["VerificationDiffModernStandby"] = "Modern Standby nesouhlasí",
        ["VerificationDiffOther"] = "Rozdíl: {0}",
        ["UnitHour"] = "h",
        ["UnitMinute"] = "min",
        ["UnitSecond"] = "s",
        ["RawError"] = "Původní chyba",
        ["ChipLive"] = "ŽIVĚ",
        ["ChipSimulated"] = "SIMULACE",
        ["ChipLoading"] = "NAČÍTÁNÍ",
        ["SimulatedDataLabel"] = "Simulovaná data",
        ["ControlCard"] = "Ovládání napájení",
        ["ControlHint"] = "Změny se ihned projeví ve Windows. Každá změna se ověří zpětným přečtením.",
        ["PlanSelect"] = "Plán napájení",
        ["ApplyPlan"] = "Přepnout plán",
        ["PlanApplied"] = "Plán napájení byl přepnut",
        ["PlanUnchanged"] = "Plán napájení je již aktivní",
        ["PlanCatalogUnavailable"] = "Plány napájení se nepodařilo načíst",
        ["ControlPlanBalanced"] = "Vyvážený",
        ["ControlPlanHighPerformance"] = "Vysoký výkon",
        ["ControlPlanPowerSaver"] = "Úsporný",
        ["ControlPlanOther"] = "Vlastní plán",
        ["AcSleepSetting"] = "Spánek na síti",
        ["DcSleepSetting"] = "Spánek na baterii",
        ["AcDisplaySetting"] = "Vypnutí displeje na síti",
        ["DcDisplaySetting"] = "Vypnutí displeje na baterii",
        ["ApplyTimeout"] = "Použít",
        ["TimeoutApplied"] = "Hodnota uložena a ověřena",
        ["TimeoutSaved"] = "Konfigurace uložena",
        ["TimeoutActivated"] = "Plán aktivován",
        ["ActivePlan"] = "Aktivní plán",
        ["ReadBackValue"] = "Přečtená hodnota",
        ["ReadBackVerification"] = "Ověření čtením",
        ["TimeoutNever"] = "Nikdy",
        ["TimeoutOneMinute"] = "1 minuta",
        ["TimeoutTwoMinutes"] = "2 minuty",
        ["TimeoutFiveMinutes"] = "5 minut",
        ["TimeoutTenMinutes"] = "10 minut",
        ["TimeoutFifteenMinutes"] = "15 minut",
        ["TimeoutTwentyMinutes"] = "20 minut",
        ["TimeoutThirtyMinutes"] = "30 minut",
        ["TimeoutFortyFiveMinutes"] = "45 minut",
        ["TimeoutOneHour"] = "1 hodina",
        ["TimeoutNinetyMinutes"] = "1,5 hodiny",
        ["TimeoutTwoHours"] = "2 hodiny",
        ["TimeoutThreeHours"] = "3 hodiny",
        ["TimeoutFourHours"] = "4 hodiny",
        ["ControlWorking"] = "Provádím změnu...",
        ["ControlSuccess"] = "Změna provedena a ověřena proti Windows",
        ["ControlError"] = "Změnu se nepodařilo provést",
        ["ControlUnsupported"] = "Změna není na tomto systému podporována",
        ["ControlUnauthorized"] = "Přístup odepřen - jsou potřeba práva správce",
        ["ControlInvalid"] = "Neplatná hodnota",
        ["ControlCanceled"] = "Změna byla zrušena",
        ["ControlPlanNotFound"] = "Vybraný plán napájení již neexistuje",
        ["ControlNoActivePlan"] = "Nepodařilo se přečíst aktivní plán napájení",
        ["ControlInvalidTimeout"] = "Hodnota timeoutu je mimo povolený rozsah",
        ["ControlReadbackMismatch"] = "Windows po zápisu vrátily jinou hodnotu, než byla požadována",
        ["ControlReadbackFailed"] = "Hodnotu se nepodařilo zpětně přečíst pro ověření",
        ["ControlApiUnavailable"] = "Rozhraní pro ovládání napájení není dostupné",
        ["ControlWin32Error"] = "Chyba Windows API {0}",
        ["ControlAccessDeniedSimulated"] = "Simulovaný přístup odepřen (testovací scénář)",
        ["ControlProviderError"] = "Poskytovatel dat selhal neočekávanou chybou",
        ["ControlInvalidTarget"] = "Požadované nastavení není podporováno",
        ["ControlPlanChanged"] = "Aktivní plán napájení se změnil; aktualizujte data a zkuste to znovu",
        ["ControlActivationFailed"] = "Nastavení bylo uloženo, ale plán napájení se nepodařilo aktivovat"
    };

    private static readonly IReadOnlyDictionary<string, string> German = new Dictionary<string, string>
    {
        ["WindowTitle"] = "HostAgent Power Diagnostics",
        ["Subtitle"] = "Diagnose von Energieversorgung, Akku und Standby (nur Lesen)",
        ["Refresh"] = "Aktualisieren",
        ["Refreshing"] = "Daten werden gelesen...",
        ["Verifying"] = "Abgleich mit Windows...",
        ["Language"] = "Sprache",
        ["Scenario"] = "Szenario",
        ["ScenarioLive"] = "Live-Windows-Daten",
        ["ScenarioLaptop"] = "Simulation: Notebook im Akkubetrieb",
        ["ScenarioDesktop"] = "Simulation: Desktop ohne Akku",
        ["ScenarioUnknown"] = "Simulation: unbekannte Werte",
        ["ScenarioUnavailable"] = "Simulation: APIs nicht verfügbar",
        ["MeasuredAt"] = "Messzeitpunkt",
        ["DataSource"] = "Datenquelle",
        ["RunState"] = "Status",
        ["DataStatus"] = "Datenstatus",
        ["RunLoading"] = "Laden",
        ["RunSucceeded"] = "Abgeschlossen",
        ["RunCanceled"] = "Abgebrochen",
        ["RunError"] = "Fehler",
        ["AvailabilityAvailable"] = "Verfügbar",
        ["AvailabilityPartial"] = "Teilweise Daten",
        ["AvailabilityUnavailable"] = "Nicht verfügbar",
        ["LoadingBanner"] = "DATEN WERDEN GELADEN...",
        ["LiveBanner"] = "LIVE-SYSTEMDATEN - nur Lesen",
        ["SimulationBanner"] = "SIMULIERTE DATEN - kein realer Systemzustand",
        ["ErrorBanner"] = "DATENLADEN FEHLGESCHLAGEN",
        ["CanceledBanner"] = "DATENLADEN ABGEBROCHEN",
        ["PowerSupplyCard"] = "Energieversorgung",
        ["PowerPlanCard"] = "Aktiver Energieplan",
        ["SleepCard"] = "Standby und Ruhezustand",
        ["BatteryCard"] = "Akkukapazität und Verschleiß",
        ["PowerSource"] = "Energiequelle",
        ["ChargingState"] = "Ladezustand",
        ["ChargeLevel"] = "Ladestufe",
        ["BatteryPercent"] = "Akkuladung",
        ["RemainingTime"] = "Restzeit",
        ["EnergySaver"] = "Energiesparmodus",
        ["SourceAc"] = "Netzbetrieb",
        ["SourceBattery"] = "Akku",
        ["SourceUnknown"] = "Unbekannt",
        ["ChargingNoBattery"] = "Kein Akku",
        ["ChargingCharging"] = "Wird geladen",
        ["ChargingDischarging"] = "Wird entladen",
        ["ChargingNotCharging"] = "Verbunden, lädt nicht",
        ["ChargingUnknown"] = "Unbekannt",
        ["LevelNormal"] = "Normal",
        ["LevelHigh"] = "Hoch",
        ["LevelLow"] = "Niedrig",
        ["LevelCritical"] = "Kritisch",
        ["LevelUnknown"] = "Unbekannt",
        ["PlanName"] = "Planname",
        ["PlanGuid"] = "Schema-GUID",
        ["AcSleep"] = "Standby im Netzbetrieb",
        ["DcSleep"] = "Standby im Akkubetrieb",
        ["AcDisplay"] = "Display aus im Netzbetrieb",
        ["DcDisplay"] = "Display aus im Akkubetrieb",
        ["Never"] = "Nie",
        ["NotAvailable"] = "Nicht verfügbar",
        ["StandbyS1"] = "Standby S1",
        ["StandbyS2"] = "Standby S2",
        ["StandbyS3"] = "Standby S3",
        ["SleepS3"] = "Standby (S3)",
        ["Hibernate"] = "Ruhezustand",
        ["HibernateSupported"] = "Ruhezustand unterstützt (Firmware S4)",
        ["HibernateEnabled"] = "Ruhezustand aktiviert (Hiberfil-Datei)",
        ["HibernateAvailable"] = "Ruhezustand in Windows verfügbar",
        ["HibernateStateAvailable"] = "Verfügbar",
        ["HibernateStateDisabled"] = "Unterstützt, aber deaktiviert",
        ["HibernateStateUnsupported"] = "Nicht unterstützt",
        ["HibernateStateUnknown"] = "Unbekannt",
        ["ModernStandby"] = "Modern Standby (S0)",
        ["ModernStandbySupported"] = "Modern Standby unterstützt (AoAc)",
        ["ModernStandbyAvailable"] = "Modern Standby verfügbar",
        ["HybridSleep"] = "Hybridstandby-Unterstützung (FastSystemS4)",
        ["Hiberboot"] = "Schnellstart-Unterstützung (Hiberboot)",
        ["LidPresent"] = "Deckel vorhanden",
        ["PowerButton"] = "Ein/Aus-Taste",
        ["SleepButton"] = "Standby-Taste",
        ["Yes"] = "Ja",
        ["No"] = "Nein",
        ["Unknown"] = "Unbekannt",
        ["BatteryDevice"] = "Akkugerät",
        ["DesignCapacity"] = "Auslegungskapazität",
        ["FullChargedCapacity"] = "Voll geladene Kapazität",
        ["Health"] = "Zustand",
        ["Wear"] = "Verschleiß",
        ["CycleCount"] = "Ladezyklen",
        ["UnavailableReason"] = "Grund",
        ["NoBatteryTitle"] = "Dieses Gerät hat keinen Akku",
        ["NoBatteryDescription"] = "Dieser Computer hat keinen Systemakku. Kapazität und Verschleiß können nicht gemessen werden.",
        ["BatteryVerification"] = "Akkuprüfung",
        ["BatteryVerified"] = "Vom selben Akkugerät verifiziert",
        ["BatteryNotVerifiedNoBattery"] = "Nicht geprüft - Gerät hat keinen Akku",
        ["BatteryNotVerifiedUnavailable"] = "Nicht geprüft - Daten nicht zuverlässig verfügbar",
        ["ReasonNoBattery"] = "Kein Systemakku",
        ["ReasonMultiple"] = "Mehrere oder nicht verifizierte Akkus",
        ["ReasonCapacityUnverified"] = "Kapazität nicht zuverlässig verifiziert",
        ["ReasonCapacityInconsistent"] = "Kapazitätswerte sind inkonsistent",
        ["ReasonApiUnavailable"] = "API nicht verfügbar",
        ["ReasonBatteryEnumerationMismatch"] = "Windows meldet einen Akku, aber die Akku-Geräteaufzählung lieferte kein Gerät",
        ["PartialReason"] = "Grund für teilweise Daten",
        ["TechnicalDetails"] = "Technische Details",
        ["TechnicalDetailsHint"] = "GUID, API-Quellen, Prüfung und Diagnosecodes",
        ["VerificationTitle"] = "Abgleich mit Windows (powercfg)",
        ["VerificationNotRun"] = "Nicht ausgeführt",
        ["VerificationMatch"] = "Stimmt mit Windows überein",
        ["VerificationMismatch"] = "Weicht von Windows ab",
        ["VerificationPartial"] = "Teilweise Prüfung",
        ["VerificationUnavailable"] = "Nicht verfügbar",
        ["VerificationSimulated"] = "Nicht ausgeführt - simulierte Daten",
        ["VerificationDifferences"] = "Abweichungen",
        ["SectionFailures"] = "Teilweise API-Fehler",
        ["None"] = "Keine",
        ["ErrorTitle"] = "Daten konnten nicht geladen werden",
        ["ErrorDetail"] = "Fehlerdetail",
        ["ErrorCodeCanceled"] = "Das Laden der Daten wurde abgebrochen.",
        ["ErrorCodeEmptyProvider"] = "Der Datenanbieter hat keine Daten geliefert.",
        ["ErrorCodeProviderError"] = "Der Datenanbieter ist unerwartet fehlgeschlagen.",
        ["ErrorCodeUnknown"] = "Unbekannter Fehler beim Laden der Daten.",
        ["FailureGetSystemPowerStatus"] = "Energiestatus konnte nicht gelesen werden (GetSystemPowerStatus).",
        ["FailureNoActiveScheme"] = "Windows meldet keinen aktiven Energieplan.",
        ["FailureActiveScheme"] = "Der aktive Energieplan konnte nicht gelesen werden.",
        ["FailureReadFriendlyName"] = "Der Name des aktiven Energieplans konnte nicht gelesen werden.",
        ["FailureReadSleepAc"] = "Standby-Zeitlimit im Netzbetrieb konnte nicht gelesen werden.",
        ["FailureReadSleepDc"] = "Standby-Zeitlimit im Akkubetrieb konnte nicht gelesen werden.",
        ["FailureReadDisplayAc"] = "Display-Abschaltzeit im Netzbetrieb konnte nicht gelesen werden.",
        ["FailureReadDisplayDc"] = "Display-Abschaltzeit im Akkubetrieb konnte nicht gelesen werden.",
        ["FailureTimeoutSleepAcUnknown"] = "Standby-Zeitlimit im Netzbetrieb lieferte einen unbekannten Wert.",
        ["FailureTimeoutSleepDcUnknown"] = "Standby-Zeitlimit im Akkubetrieb lieferte einen unbekannten Wert.",
        ["FailureTimeoutDisplayAcUnknown"] = "Display-Abschaltzeit im Netzbetrieb lieferte einen unbekannten Wert.",
        ["FailureTimeoutDisplayDcUnknown"] = "Display-Abschaltzeit im Akkubetrieb lieferte einen unbekannten Wert.",
        ["FailurePlanTimeoutUnavailable"] = "Zeitlimits des aktiven Energieplans konnten nicht gelesen werden.",
        ["FailurePlanNameUnavailable"] = "Name des aktiven Energieplans ist nicht verfügbar.",
        ["FailurePwrCapabilities"] = "Standby-Funktionen konnten nicht gelesen werden (GetPwrCapabilities).",
        ["FailureBatteryPrerequisites"] = "Akkudaten können nicht geprüft werden, da Voraussetzungen fehlen.",
        ["FailureBatteryInformation"] = "Akkudaten konnten nicht gelesen werden (IOCTL_BATTERY_QUERY_INFORMATION).",
        ["FailureAcLineUnknown"] = "Windows hat nicht gemeldet, ob Netz- oder Akkubetrieb aktiv ist.",
        ["FailureBatteryPercentUnknown"] = "Akkuladeprozent ist nicht verfügbar.",
        ["FailureChargingStateUnknown"] = "Akkuladezustand ist nicht verfügbar.",
        ["FailureBatteryPresenceUnknown"] = "Vorhandensein eines Akkus ist unbekannt.",
        ["FailurePowerCfgNotFound"] = "Das Werkzeug powercfg wurde nicht gefunden.",
        ["FailurePowerCfgTimeout"] = "Das Lesen von powercfg hat das Zeitlimit überschritten.",
        ["FailurePowerCfgGeneric"] = "powercfg-Prüfung ist fehlgeschlagen.",
        ["FailureAllApis"] = "Keine der Energie-APIs ist verfügbar.",
        ["FailureUnknown"] = "Unbekannter Fehler: {0}",
        ["FailureWithCode"] = "{0} (Code {1})",
        ["VerificationDiffActiveScheme"] = "GUID des aktiven Plans stimmt nicht überein",
        ["VerificationDiffSleepAc"] = "Standby-Zeitlimit im Netzbetrieb stimmt nicht überein",
        ["VerificationDiffSleepDc"] = "Standby-Zeitlimit im Akkubetrieb stimmt nicht überein",
        ["VerificationDiffDisplayAc"] = "Display-Abschaltzeit im Netzbetrieb stimmt nicht überein",
        ["VerificationDiffDisplayDc"] = "Display-Abschaltzeit im Akkubetrieb stimmt nicht überein",
        ["VerificationDiffStandbyS1"] = "Standby S1 stimmt nicht überein",
        ["VerificationDiffStandbyS2"] = "Standby S2 stimmt nicht überein",
        ["VerificationDiffStandbyS3"] = "Standby S3 stimmt nicht überein",
        ["VerificationDiffHibernate"] = "Verfügbarkeit des Ruhezustands stimmt nicht überein",
        ["VerificationDiffModernStandby"] = "Modern Standby stimmt nicht überein",
        ["VerificationDiffOther"] = "Abweichung: {0}",
        ["UnitHour"] = "Std.",
        ["UnitMinute"] = "Min.",
        ["UnitSecond"] = "Sek.",
        ["RawError"] = "Roher Fehler",
        ["ChipLive"] = "LIVE",
        ["ChipSimulated"] = "SIMULATION",
        ["ChipLoading"] = "LADEN",
        ["SimulatedDataLabel"] = "Simulierte Daten",
        ["ControlCard"] = "Energieverwaltung",
        ["ControlHint"] = "Änderungen werden sofort in Windows angewendet. Jede Änderung wird zurückgelesen und geprüft.",
        ["PlanSelect"] = "Energieplan",
        ["ApplyPlan"] = "Plan wechseln",
        ["PlanApplied"] = "Energieplan gewechselt",
        ["PlanUnchanged"] = "Energieplan ist bereits aktiv",
        ["PlanCatalogUnavailable"] = "Energiepläne konnten nicht geladen werden",
        ["ControlPlanBalanced"] = "Ausbalanciert",
        ["ControlPlanHighPerformance"] = "Höchstleistung",
        ["ControlPlanPowerSaver"] = "Energiesparmodus",
        ["ControlPlanOther"] = "Benutzerdefinierter Plan",
        ["AcSleepSetting"] = "Standby bei Netzbetrieb",
        ["DcSleepSetting"] = "Standby bei Akkubetrieb",
        ["AcDisplaySetting"] = "Display aus bei Netzbetrieb",
        ["DcDisplaySetting"] = "Display aus bei Akkubetrieb",
        ["ApplyTimeout"] = "Anwenden",
        ["TimeoutApplied"] = "Wert gespeichert und geprüft",
        ["TimeoutSaved"] = "Konfiguration gespeichert",
        ["TimeoutActivated"] = "Plan aktiviert",
        ["ActivePlan"] = "Aktiver Plan",
        ["ReadBackValue"] = "Zurückgelesener Wert",
        ["ReadBackVerification"] = "Prüfung durch Zurücklesen",
        ["TimeoutNever"] = "Nie",
        ["TimeoutOneMinute"] = "1 Minute",
        ["TimeoutTwoMinutes"] = "2 Minuten",
        ["TimeoutFiveMinutes"] = "5 Minuten",
        ["TimeoutTenMinutes"] = "10 Minuten",
        ["TimeoutFifteenMinutes"] = "15 Minuten",
        ["TimeoutTwentyMinutes"] = "20 Minuten",
        ["TimeoutThirtyMinutes"] = "30 Minuten",
        ["TimeoutFortyFiveMinutes"] = "45 Minuten",
        ["TimeoutOneHour"] = "1 Stunde",
        ["TimeoutNinetyMinutes"] = "1,5 Stunden",
        ["TimeoutTwoHours"] = "2 Stunden",
        ["TimeoutThreeHours"] = "3 Stunden",
        ["TimeoutFourHours"] = "4 Stunden",
        ["ControlWorking"] = "Änderung wird angewendet...",
        ["ControlSuccess"] = "Änderung angewendet und gegen Windows geprüft",
        ["ControlError"] = "Änderung fehlgeschlagen",
        ["ControlUnsupported"] = "Änderung wird auf diesem System nicht unterstützt",
        ["ControlUnauthorized"] = "Zugriff verweigert - Administratorrechte erforderlich",
        ["ControlInvalid"] = "Ungültiger Wert",
        ["ControlCanceled"] = "Änderung wurde abgebrochen",
        ["ControlPlanNotFound"] = "Der ausgewählte Energieplan existiert nicht mehr",
        ["ControlNoActivePlan"] = "Der aktive Energieplan konnte nicht gelesen werden",
        ["ControlInvalidTimeout"] = "Der Timeout-Wert liegt außerhalb des zulässigen Bereichs",
        ["ControlReadbackMismatch"] = "Windows hat einen anderen Wert zurückgelesen als angefordert",
        ["ControlReadbackFailed"] = "Der Wert konnte zur Prüfung nicht zurückgelesen werden",
        ["ControlApiUnavailable"] = "Die Energieverwaltungs-API ist nicht verfügbar",
        ["ControlWin32Error"] = "Windows-API-Fehler {0}",
        ["ControlAccessDeniedSimulated"] = "Simulierter Zugriff verweigert (Testszenario)",
        ["ControlProviderError"] = "Der Datenanbieter ist unerwartet fehlgeschlagen",
        ["ControlInvalidTarget"] = "Die angeforderte Einstellung wird nicht unterstützt",
        ["ControlPlanChanged"] = "Der aktive Energieplan wurde geändert; bitte aktualisieren und erneut versuchen",
        ["ControlActivationFailed"] = "Die Einstellung wurde gespeichert, aber der Energieplan konnte nicht aktiviert werden"
    };
}
