namespace HostAgent.NotificationCenter.Localization;

public static partial class LocalizationCatalog
{
    private static void AddEnglish3(Dictionary<string, string> d)
    {
        d[UiText.ConfirmIntro] = "This only updates an in-memory synthetic readback. It does not change HostAgent settings or send notifications.";
        d[UiText.ConfirmCheckbox] = "I understand this is a simulated change and no live policy, credential or delivery will be written.";
        d[UiText.TestConfirmCheckbox] = "I understand this is a simulated test; no real message, account, credential or transport will be used.";
        d[UiText.ProposedChangesLabel] = "Proposed changes";
        d[UiText.NoPreferenceChanges] = "No preference values differ from the current simulated readback.";
        d[UiText.ExpectedRevisionFormat] = "Expected target: {0}, revision {1}";
        d[UiText.ConfirmButton] = "Confirm simulated save";
        d[UiText.CancelButton] = "Cancel";
        d[UiText.PendingReviewStatus] = "Awaiting confirmation.";
        d[UiText.SimulationSavedFormat] = "Simulated readback saved at revision {0}. No live settings were written.";
        d[UiText.RevisionConflictMessage] = "The simulated target revision changed. Re-read and review again.";
        d[UiText.ConfigurationUnavailableFormat] = "Simulated readback is {0} ({1}); changes and tests fail closed.";
        d[UiText.TargetMismatchMessage] = "The target profile does not match the authoritative simulated readback.";
        d[UiText.PreferencesInvalidFormat] = "Preferences were rejected: {0}";
        d[UiText.ChangeEnabledFormat] = "{0}: {1} \u2192 {2}";
        d[UiText.ChangeDisabledFormat] = "{0}: {1} \u2192 {2}";
        d[UiText.ChangeFilterFormat] = "{0} filters: {1} \u2192 {2}";
        d[UiText.ChangeHeartbeatFormat] = "Heartbeat: {0} \u2192 {1}";
        d[UiText.ChangeNone] = "No changes";
        d[UiText.TestHeading] = "Simulated test delivery";
        d[UiText.TestIntro] = "Run a synthetic test against the simulated readback. No message content is accepted and no transport is called.";
        d[UiText.TestChannelLabel] = "Test channel";
        d[UiText.TestScenarioLabel] = "Simulated scenario";
        d[UiText.ScenarioSuccess] = "Success";
        d[UiText.ScenarioDenied] = "Denied";
        d[UiText.ScenarioRetryableFailed] = "Retryable failed";
        d[UiText.ScenarioUncertain] = "Uncertain";
        d[UiText.ScenarioCooldown] = "Cooldown";
        d[UiText.RunTestButton] = "Review simulated test";
        d[UiText.RunConfirmedTestButton] = "Run simulated test";
        d[UiText.TestResultHeading] = "Latest simulated test result";
        d[UiText.TestNoResult] = "No simulated test has been run.";
        d[UiText.SimulationReceiptBanner] = "SIMULATION RECEIPT \u00b7 NOT REAL DELIVERY HISTORY";
        d[UiText.OutcomeSuccess] = "Success (simulated)";
        d[UiText.OutcomeDenied] = "Denied (simulated)";
        d[UiText.OutcomeRetryableFailed] = "Retryable failed (simulated)";
        d[UiText.OutcomeUncertain] = "Uncertain (simulated)";
        d[UiText.OutcomeCooldown] = "Cooldown (simulated)";
        d[UiText.RetryAfterFormat] = "Retry after: {0:O}";
        d[UiText.RetrySuppressedFormat] = "Retry suppressed until {0:O} (simulated cooldown).";
        d[UiText.TestRequiresEligibilityNote] = "Tests require a valid confirmed target, eligible channel and active simulated preference.";
        d[UiText.PayloadPreviewHeading] = "Minimal payload preview";
        d[UiText.PayloadPreviewIntro] = "Only synthetic identifiers, severity, priority and UTC minute are previewed. No free-form message or credential is included.";
        d[UiText.SampleEventLabel] = "Synthetic sample event";
        d[UiText.PayloadBuildUnavailableFormat] = "Preview unavailable: {0}";
        d[UiText.MockHistoryHeading] = "Mock simulation receipts";
        d[UiText.MockHistoryEmpty] = "No simulated receipts yet.";
    }
}
