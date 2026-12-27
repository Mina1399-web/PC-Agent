namespace HostAgent.NotificationCenter.Localization;

public static partial class LocalizationCatalog
{
    private static void AddGerman4(Dictionary<string, string> d)
    {
        d[UiText.MockHistoryEntryFormat] = "{0} \u00B7 {1} \u00B7 {2} \u00B7 Rev {3} \u00B7 {4} \u00B7 {5}";
        d[UiText.HistoryLimitNote] = "Fiktive Historie nur zur Simulation; maximal 50 Eintr\u00E4ge, getrennt von der Produkt-Outbox-Historie.";
        d[UiText.TestRunStatusFormat] = "Simulationstest beendet: {0} ({1}). Beleg {2}.";
        d[UiText.CategorySystemHealth] = "Systemzustand";
        d[UiText.CategoryStorage] = "Speicher";
        d[UiText.CategoryThermalPower] = "Temperatur / Energie";
        d[UiText.CategoryNetwork] = "Netzwerk";
        d[UiText.CategorySecurity] = "Sicherheit";
        d[UiText.CategoryMaintenance] = "Wartung";
        d[UiText.SeverityInformation] = "Information";
        d[UiText.SeverityWarning] = "Warnung";
        d[UiText.SeverityHigh] = "Hoch";
        d[UiText.SeverityCritical] = "Kritisch";
        d[UiText.PolicyUnknown] = "Richtlinienstatus unbekannt";
        d[UiText.PolicyKillSwitch] = "Kill-Switch aktiv";
        d[UiText.PolicyLocalAllowed] = "Lokale In-App-Benachrichtigung durch Richtlinie erlaubt";
        d[UiText.PolicyPushoverAllowed] = "Pushover durch Richtlinie erlaubt";
        d[UiText.PolicyPushoverDisabled] = "Pushover durch Richtlinie deaktiviert";
        d[UiText.PolicyHeartbeatAllowed] = "Heartbeat durch Richtlinie erlaubt";
        d[UiText.PolicyHeartbeatDisabled] = "Heartbeat durch Richtlinie deaktiviert";
        d[UiText.ReasonUserDisabled] = "Kanal ist in simulierten Pr\u00E4ferenzen deaktiviert";
        d[UiText.ReasonReadbackMissing] = "Simulierter R\u00FCcklesewert fehlt";
        d[UiText.ReasonReadbackCorrupt] = "Simulierter R\u00FCcklesewert ist besch\u00E4digt";
        d[UiText.ReasonReadbackUncertain] = "Simulierter R\u00FCcklesewert ist ungewiss";
        d[UiText.ReasonCredentialsAbsent] = "Erforderliche Anmeldedaten sind als fehlend markiert";
        d[UiText.ReasonCredentialsUnknown] = "Erforderliche Anmeldedaten sind als unbekannt markiert";
        d[UiText.ReasonEligibleLocal] = "W\u00E4re f\u00FCr lokale Benachrichtigung zul\u00E4ssig";
        d[UiText.ReasonEligiblePushover] = "W\u00E4re f\u00FCr ausgehende Pushover-Zustellung zul\u00E4ssig";
        d[UiText.ReasonEligibleHeartbeat] = "W\u00E4re f\u00FCr ausgehenden Heartbeat zul\u00E4ssig";
        d[UiText.ReasonFilteredOut] = "Ereignis durch Kategorie/Schweregrad herausgefiltert";
        d[UiText.ReasonHeartbeatHealthOnly] = "Heartbeat akzeptiert nur Gesundheitszustand, keine Benachrichtigungsereignisse";
        d[UiText.ReasonLocalOnlyInformation] = "Schweregrad Information bleibt nur lokal";
        d[UiText.OperationConfigurationMissing] = "Konfiguration fehlt";
        d[UiText.OperationConfigurationCorrupt] = "Konfiguration besch\u00E4digt";
        d[UiText.OperationConfigurationUncertain] = "Konfiguration ungewiss";
        d[UiText.OperationPreferencesInvalid] = "Pr\u00E4ferenzen ung\u00FCltig";
        d[UiText.OperationConfirmationRequired] = "Best\u00E4tigung erforderlich";
        d[UiText.OperationTargetMismatch] = "Zielkonflikt";
        d[UiText.OperationRevisionConflict] = "Revisionskonflikt";
        d[UiText.OperationSimulationSuccess] = "simulierter Erfolg";
        d[UiText.OperationSimulationDenied] = "simulierte Ablehnung";
        d[UiText.OperationSimulationRetryableFailed] = "simulierter wiederholbarer Fehler";
        d[UiText.OperationSimulationUncertain] = "simuliertes ungewisses Ergebnis";
        d[UiText.OperationSimulationCooldown] = "simulierte Abklingzeit";
        d[UiText.OperationRetrySuppressed] = "Wiederholung unterdr\u00FCckt";
        d[UiText.OperationCooldownCapacityExceeded] = "simulierter Abklingzeitstatus ist voll; Anfrage ohne Warteschlange abgelehnt";
        d[UiText.OperationInvalidChannel] = "ung\u00FCltiger Kanal";
        d[UiText.OperationInvalidScenario] = "ung\u00FCltiges Szenario";
        d[UiText.HealthHealthy] = "gesund";
        d[UiText.HealthDegraded] = "beeintr\u00E4chtigt";
        d[UiText.RetryAfterLabel] = "Wiederholen nach";
        d[UiText.ValidationPreferencesMissing] = "Pr\u00E4ferenzen fehlen";
        d[UiText.ValidationCategoriesInvalid] = "Kategoriefilter enth\u00E4lt nicht unterst\u00FCtzte Werte";
        d[UiText.ValidationCategoriesEmpty] = "Bei aktiviertem Kanal muss mindestens eine Kategorie ausgew\u00E4hlt sein";
        d[UiText.ValidationSeveritiesInvalid] = "Schweregradfilter enth\u00E4lt nicht unterst\u00FCtzte Werte";
        d[UiText.ValidationSeveritiesEmpty] = "Bei aktiviertem Kanal muss mindestens ein Schweregrad ausgew\u00E4hlt sein";
        d[UiText.ValidationPushoverSeverityUnsupported] = "Pushover unterst\u00FCtzt den Schweregrad Information nicht";
    }
}
