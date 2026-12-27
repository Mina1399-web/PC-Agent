namespace HostAgent.NotificationCenter.Localization;

public static partial class LocalizationCatalog
{
    private static void AddEnglish4(Dictionary<string, string> d)
    {
        d[UiText.MockHistoryEntryFormat] = "{0} \u00b7 {1} \u00b7 {2} \u00b7 rev {3} \u00b7 {4} \u00b7 {5}";
        d[UiText.HistoryLimitNote] = "Simulation-only mock history; maximum 50 entries, separate from product outbox history.";
        d[UiText.TestRunStatusFormat] = "Simulated test finished: {0} ({1}). Receipt {2}.";
        d[UiText.CategorySystemHealth] = "System health";
        d[UiText.CategoryStorage] = "Storage";
        d[UiText.CategoryThermalPower] = "Thermal / power";
        d[UiText.CategoryNetwork] = "Network";
        d[UiText.CategorySecurity] = "Security";
        d[UiText.CategoryMaintenance] = "Maintenance";
        d[UiText.SeverityInformation] = "Information";
        d[UiText.SeverityWarning] = "Warning";
        d[UiText.SeverityHigh] = "High";
        d[UiText.SeverityCritical] = "Critical";
        d[UiText.PolicyUnknown] = "Policy state unknown";
        d[UiText.PolicyKillSwitch] = "Kill switch active";
        d[UiText.PolicyLocalAllowed] = "Local in-app allowed by policy";
        d[UiText.PolicyPushoverAllowed] = "Pushover allowed by policy";
        d[UiText.PolicyPushoverDisabled] = "Pushover disabled by policy";
        d[UiText.PolicyHeartbeatAllowed] = "Heartbeat allowed by policy";
        d[UiText.PolicyHeartbeatDisabled] = "Heartbeat disabled by policy";
        d[UiText.ReasonUserDisabled] = "Channel is disabled in simulated preferences";
        d[UiText.ReasonReadbackMissing] = "Simulated readback is missing";
        d[UiText.ReasonReadbackCorrupt] = "Simulated readback is corrupt";
        d[UiText.ReasonReadbackUncertain] = "Simulated readback is uncertain";
        d[UiText.ReasonCredentialsAbsent] = "Required credentials are marked absent";
        d[UiText.ReasonCredentialsUnknown] = "Required credentials are marked unknown";
        d[UiText.ReasonEligibleLocal] = "Would be eligible for local-only notification";
        d[UiText.ReasonEligiblePushover] = "Would be eligible for outbound Pushover delivery";
        d[UiText.ReasonEligibleHeartbeat] = "Would be eligible for outbound heartbeat";
        d[UiText.ReasonFilteredOut] = "Event is filtered out by category/severity";
        d[UiText.ReasonHeartbeatHealthOnly] = "Heartbeat accepts only health state, not notification events";
        d[UiText.ReasonLocalOnlyInformation] = "Information severity stays local-only";
        d[UiText.OperationConfigurationMissing] = "configuration missing";
        d[UiText.OperationConfigurationCorrupt] = "configuration corrupt";
        d[UiText.OperationConfigurationUncertain] = "configuration uncertain";
        d[UiText.OperationPreferencesInvalid] = "preferences invalid";
        d[UiText.OperationConfirmationRequired] = "confirmation required";
        d[UiText.OperationTargetMismatch] = "target mismatch";
        d[UiText.OperationRevisionConflict] = "revision conflict";
        d[UiText.OperationSimulationSuccess] = "simulated success";
        d[UiText.OperationSimulationDenied] = "simulated denial";
        d[UiText.OperationSimulationRetryableFailed] = "simulated retryable failure";
        d[UiText.OperationSimulationUncertain] = "simulated uncertain result";
        d[UiText.OperationSimulationCooldown] = "simulated cooldown";
        d[UiText.OperationRetrySuppressed] = "retry suppressed";
        d[UiText.OperationCooldownCapacityExceeded] = "simulated cooldown state at capacity; request denied without queuing";
        d[UiText.OperationInvalidChannel] = "invalid channel";
        d[UiText.OperationInvalidScenario] = "invalid scenario";
        d[UiText.HealthHealthy] = "healthy";
        d[UiText.HealthDegraded] = "degraded";
        d[UiText.RetryAfterLabel] = "Retry after";
        d[UiText.ValidationPreferencesMissing] = "preferences are missing";
        d[UiText.ValidationCategoriesInvalid] = "category filter contains unsupported values";
        d[UiText.ValidationCategoriesEmpty] = "at least one category must be selected when the channel is enabled";
        d[UiText.ValidationSeveritiesInvalid] = "severity filter contains unsupported values";
        d[UiText.ValidationSeveritiesEmpty] = "at least one severity must be selected when the channel is enabled";
        d[UiText.ValidationPushoverSeverityUnsupported] = "Pushover does not support Information severity";
    }
}
