namespace HostAgent.NotificationCenter.Localization;

public static partial class LocalizationCatalog
{
    private static void AddCzech4(Dictionary<string, string> d)
    {
        d[UiText.MockHistoryEntryFormat] = "{0} \u00B7 {1} \u00B7 {2} \u00B7 rev {3} \u00B7 {4} \u00B7 {5}";
        d[UiText.HistoryLimitNote] = "Fale\u0161n\u00E1 historie pouze pro simulaci; maximum 50 polo\u017Eek, odd\u011Blen\u00E1 od outboxu produktu.";
        d[UiText.TestRunStatusFormat] = "Simula\u010Dn\u00ED test dokon\u010Den: {0} ({1}). Potvrzen\u00ED {2}.";
        d[UiText.CategorySystemHealth] = "Zdrav\u00ED syst\u00E9mu";
        d[UiText.CategoryStorage] = "\u00DAlo\u017Ei\u0161t\u011B";
        d[UiText.CategoryThermalPower] = "Teplota / nap\u00E1jen\u00ED";
        d[UiText.CategoryNetwork] = "S\u00ED\u0165";
        d[UiText.CategorySecurity] = "Zabezpe\u010Den\u00ED";
        d[UiText.CategoryMaintenance] = "\u00DAdr\u017Eba";
        d[UiText.SeverityInformation] = "Informace";
        d[UiText.SeverityWarning] = "Varov\u00E1n\u00ED";
        d[UiText.SeverityHigh] = "Vysok\u00E1";
        d[UiText.SeverityCritical] = "Kritick\u00E1";
        d[UiText.PolicyUnknown] = "Stav politiky nezn\u00E1m\u00FD";
        d[UiText.PolicyKillSwitch] = "Aktivn\u00ED kill switch";
        d[UiText.PolicyLocalAllowed] = "M\u00EDstn\u00ED ozn\u00E1men\u00ED povoleno politikou";
        d[UiText.PolicyPushoverAllowed] = "Pushover povolen politikou";
        d[UiText.PolicyPushoverDisabled] = "Pushover zak\u00E1z\u00E1n politikou";
        d[UiText.PolicyHeartbeatAllowed] = "Heartbeat povolen politikou";
        d[UiText.PolicyHeartbeatDisabled] = "Heartbeat zak\u00E1z\u00E1n politikou";
        d[UiText.ReasonUserDisabled] = "Kan\u00E1l je vypnut\u00FD v simulovan\u00FDch p\u0159edvolb\u00E1ch";
        d[UiText.ReasonReadbackMissing] = "Simulovan\u00E9 na\u010Dten\u00ED chyb\u00ED";
        d[UiText.ReasonReadbackCorrupt] = "Simulovan\u00E9 na\u010Dten\u00ED je po\u0161kozen\u00E9";
        d[UiText.ReasonReadbackUncertain] = "Simulovan\u00E9 na\u010Dten\u00ED je nejist\u00E9";
        d[UiText.ReasonCredentialsAbsent] = "Po\u017Eadovan\u00E9 p\u0159ihla\u0161ovac\u00ED \u00FAdaje jsou ozna\u010Deny jako chyb\u011Bj\u00EDc\u00ED";
        d[UiText.ReasonCredentialsUnknown] = "Po\u017Eadovan\u00E9 p\u0159ihla\u0161ovac\u00ED \u00FAdaje jsou ozna\u010Deny jako nezn\u00E1m\u00E9";
        d[UiText.ReasonEligibleLocal] = "Bylo by zp\u016Fsobil\u00E9 pro m\u00EDstn\u00ED ozn\u00E1men\u00ED";
        d[UiText.ReasonEligiblePushover] = "Bylo by zp\u016Fsobil\u00E9 pro odchoz\u00ED doru\u010Den\u00ED Pushover";
        d[UiText.ReasonEligibleHeartbeat] = "Bylo by zp\u016Fsobil\u00E9 pro odchoz\u00ED heartbeat";
        d[UiText.ReasonFilteredOut] = "Ud\u00E1lost je odfiltrov\u00E1na kategori\u00ED/z\u00E1va\u017Enost\u00ED";
        d[UiText.ReasonHeartbeatHealthOnly] = "Heartbeat p\u0159ij\u00EDm\u00E1 pouze stav zdrav\u00ED, ne ud\u00E1losti ozn\u00E1men\u00ED";
        d[UiText.ReasonLocalOnlyInformation] = "Z\u00E1va\u017Enost Information z\u016Fst\u00E1v\u00E1 pouze m\u00EDstn\u011B";
        d[UiText.OperationConfigurationMissing] = "konfigurace chyb\u00ED";
        d[UiText.OperationConfigurationCorrupt] = "konfigurace je po\u0161kozen\u00E1";
        d[UiText.OperationConfigurationUncertain] = "konfigurace je nejist\u00E1";
        d[UiText.OperationPreferencesInvalid] = "p\u0159edvolby jsou neplatn\u00E9";
        d[UiText.OperationConfirmationRequired] = "vy\u017Eadov\u00E1no potvrzen\u00ED";
        d[UiText.OperationTargetMismatch] = "nesoulad c\u00EDle";
        d[UiText.OperationRevisionConflict] = "konflikt revize";
        d[UiText.OperationSimulationSuccess] = "simulovan\u00FD \u00FAsp\u011Bch";
        d[UiText.OperationSimulationDenied] = "simulovan\u00E9 odm\u00EDtnut\u00ED";
        d[UiText.OperationSimulationRetryableFailed] = "simulovan\u00E9 opakovateln\u00E9 selh\u00E1n\u00ED";
        d[UiText.OperationSimulationUncertain] = "simulovan\u00FD nejist\u00FD v\u00FDsledek";
        d[UiText.OperationSimulationCooldown] = "simulovan\u00FD cooldown";
        d[UiText.OperationRetrySuppressed] = "opakov\u00E1n\u00ED potla\u010Deno";
        d[UiText.OperationCooldownCapacityExceeded] = "simulovan\u00FD stav cooldownu je pln\u00FD; po\u017Eadavek byl odm\u00EDtnut bez za\u0159azen\u00ED do fronty";
        d[UiText.OperationInvalidChannel] = "neplatn\u00FD kan\u00E1l";
        d[UiText.OperationInvalidScenario] = "neplatn\u00FD sc\u00E9n\u00E1\u0159";
        d[UiText.HealthHealthy] = "zdrav\u00FD";
        d[UiText.HealthDegraded] = "zhor\u0161en\u00FD";
        d[UiText.RetryAfterLabel] = "Opakovat po";
        d[UiText.ValidationPreferencesMissing] = "p\u0159edvolby chyb\u00ED";
        d[UiText.ValidationCategoriesInvalid] = "filtr kategori\u00ED obsahuje nepodporovan\u00E9 hodnoty";
        d[UiText.ValidationCategoriesEmpty] = "pokud je kan\u00E1l zapnut\u00FD, mus\u00ED b\u00FDt vybr\u00E1na alespo\u0148 jedna kategorie";
        d[UiText.ValidationSeveritiesInvalid] = "filtr z\u00E1va\u017Enosti obsahuje nepodporovan\u00E9 hodnoty";
        d[UiText.ValidationSeveritiesEmpty] = "pokud je kan\u00E1l zapnut\u00FD, mus\u00ED b\u00FDt vybr\u00E1na alespo\u0148 jedna z\u00E1va\u017Enost";
        d[UiText.ValidationPushoverSeverityUnsupported] = "Pushover nepodporuje z\u00E1va\u017Enost Information";
    }
}
