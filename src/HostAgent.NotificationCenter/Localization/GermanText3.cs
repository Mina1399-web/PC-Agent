namespace HostAgent.NotificationCenter.Localization;

public static partial class LocalizationCatalog
{
    private static void AddGerman3(Dictionary<string, string> d)
    {
        d[UiText.ConfirmIntro] = "Dies aktualisiert nur einen synthetischen Speicher-R\u00FCcklesewert. Es \u00E4ndert keine HostAgent-Einstellungen und sendet keine Benachrichtigungen.";
        d[UiText.ConfirmCheckbox] = "Ich verstehe, dass dies eine simulierte \u00C4nderung ist und keine Live-Richtlinie, Anmeldedaten oder Zustellung geschrieben werden.";
        d[UiText.TestConfirmCheckbox] = "Ich verstehe, dass dies ein simulierter Test ist; keine echte Nachricht, kein Konto, keine Anmeldedaten und kein Transport werden verwendet.";
        d[UiText.ProposedChangesLabel] = "Vorgeschlagene \u00C4nderungen";
        d[UiText.NoPreferenceChanges] = "Keine Pr\u00E4ferenzwerte unterscheiden sich vom aktuellen simulierten R\u00FCcklesewert.";
        d[UiText.ExpectedRevisionFormat] = "Erwartetes Ziel: {0}, Revision {1}";
        d[UiText.ConfirmButton] = "Simuliertes Speichern best\u00E4tigen";
        d[UiText.CancelButton] = "Abbrechen";
        d[UiText.PendingReviewStatus] = "Wartet auf Best\u00E4tigung.";
        d[UiText.SimulationSavedFormat] = "Simulierter R\u00FCcklesewert in Revision {0} gespeichert. Keine Live-Einstellungen wurden geschrieben.";
        d[UiText.RevisionConflictMessage] = "Die Revision des simulierten Ziels hat sich ge\u00E4ndert. Erneut lesen und pr\u00FCfen.";
        d[UiText.ConfigurationUnavailableFormat] = "Simulierter R\u00FCcklesewert ist {0} ({1}); \u00C4nderungen und Tests schlagen geschlossen fehl.";
        d[UiText.TargetMismatchMessage] = "Das Zielprofil stimmt nicht mit dem autoritativen simulierten R\u00FCcklesewert \u00FCberein.";
        d[UiText.PreferencesInvalidFormat] = "Pr\u00E4ferenzen wurden abgelehnt: {0}";
        d[UiText.ChangeEnabledFormat] = "{0}: {1} \u2192 {2}";
        d[UiText.ChangeDisabledFormat] = "{0}: {1} \u2192 {2}";
        d[UiText.ChangeFilterFormat] = "{0}-Filter: {1} \u2192 {2}";
        d[UiText.ChangeHeartbeatFormat] = "Heartbeat: {0} \u2192 {1}";
        d[UiText.ChangeNone] = "Keine \u00C4nderungen";
        d[UiText.TestHeading] = "Simulierte Testzustellung";
        d[UiText.TestIntro] = "Synthetischen Test gegen den simulierten R\u00FCcklesewert ausf\u00FChren. Kein Nachrichteninhalt wird angenommen und kein Transport aufgerufen.";
        d[UiText.TestChannelLabel] = "Testkanal";
        d[UiText.TestScenarioLabel] = "Simuliertes Szenario";
        d[UiText.ScenarioSuccess] = "Erfolg";
        d[UiText.ScenarioDenied] = "Abgelehnt";
        d[UiText.ScenarioRetryableFailed] = "Wiederholbarer Fehler";
        d[UiText.ScenarioUncertain] = "Ungewiss";
        d[UiText.ScenarioCooldown] = "Abklingzeit";
        d[UiText.RunTestButton] = "Simulationstest pr\u00FCfen";
        d[UiText.RunConfirmedTestButton] = "Simulierten Test ausf\u00FChren";
        d[UiText.TestResultHeading] = "Letztes simuliertes Testergebnis";
        d[UiText.TestNoResult] = "Es wurde noch kein Simulationstest ausgef\u00FChrt.";
        d[UiText.SimulationReceiptBanner] = "SIMULATIONSBELEG \u00B7 KEINE ECHTE ZUSTELLHISTORIE";
        d[UiText.OutcomeSuccess] = "Erfolg (simuliert)";
        d[UiText.OutcomeDenied] = "Abgelehnt (simuliert)";
        d[UiText.OutcomeRetryableFailed] = "Wiederholbarer Fehler (simuliert)";
        d[UiText.OutcomeUncertain] = "Ungewiss (simuliert)";
        d[UiText.OutcomeCooldown] = "Abklingzeit (simuliert)";
        d[UiText.RetryAfterFormat] = "Wiederholen nach: {0:O}";
        d[UiText.RetrySuppressedFormat] = "Wiederholung unterdr\u00FCckt bis {0:O} (simulierte Abklingzeit).";
        d[UiText.TestRequiresEligibilityNote] = "Tests erfordern ein g\u00FCltiges best\u00E4tigtes Ziel, einen zul\u00E4ssigen Kanal und eine aktive simulierte Pr\u00E4ferenz.";
        d[UiText.PayloadPreviewHeading] = "Minimale Nutzlastvorschau";
        d[UiText.PayloadPreviewIntro] = "Nur synthetische Kennungen, Schweregrad, Priorit\u00E4t und UTC-Minute werden angezeigt. Keine Freitextnachricht und keine Anmeldedaten.";
        d[UiText.SampleEventLabel] = "Synthetisches Beispielereignis";
        d[UiText.PayloadBuildUnavailableFormat] = "Vorschau nicht verf\u00FCgbar: {0}";
        d[UiText.MockHistoryHeading] = "Fiktive Simulationsbelege";
        d[UiText.MockHistoryEmpty] = "Noch keine simulierten Belege.";
    }
}
