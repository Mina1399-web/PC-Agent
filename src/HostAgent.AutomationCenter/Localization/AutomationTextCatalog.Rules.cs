namespace HostAgent.AutomationCenter;

internal static partial class AutomationTextCatalog
{
    private static void AddRuleAndScenarioEntries(Dictionary<string, (string Cs, string En, string De)> entries)
    {
        AddRule(entries, RuleId.LowFreeSpaceMaintenancePreview,
            "Nízké volné místo – náhled údržby", "Low free space – maintenance preview", "Wenig freier Speicher – Wartungsvorschau",
            "Syntetická evidence ukazuje nízké volné místo a existující dočasné soubory.", "Synthetic evidence shows low free space and existing temporary files.", "Synthetische Nachweise zeigen wenig freien Speicher und vorhandene temporäre Dateien.",
            "Možná příčina: dočasné soubory mohou přispívat k nízkému volnému místu; korelace neprokazuje příčinu.", "Possible cause: temporary files may contribute to low free space; correlation does not prove causation.", "Mögliche Ursache: temporäre Dateien können zu wenig freiem Speicher beitragen; Korrelation beweist keine Ursache.",
            "Náhled údržby je doporučen pouze jako opatrný krok k posouzení možností; nejde o schválení mazání.", "Maintenance preview is recommended only as a cautious step to assess options; it is not approval to delete.", "Die Wartungsvorschau wird nur als vorsichtiger Schritt zur Bewertung empfohlen; keine Freigabe zum Löschen.",
            "Uživatel uvidí simulovaný náhled karantény; skutečné uvolnění místa se netvrdí.", "The user sees a simulated quarantine preview; real disk space freeing is not claimed.", "Der Benutzer sieht eine simulierte Quarantänevorschau; echte Speicherfreigabe wird nicht behauptet.",
            "Nízké riziko: pouze simulace, žádné mazání, žádné systémové volání. Karanténa neuvolňuje skutečné místo na disku.", "Low risk: simulation only, no deletion, no system calls. Quarantine does not free real disk space.", "Geringes Risiko: nur Simulation, kein Löschen, keine Systemaufrufe. Quarantäne gibt keinen echten Speicher frei.",
            "Pravidlo zapnuto, čerstvá kompletní evidence, žádné bezpečnostní/firmwarové/privilegované/destruktivní/neznámé riziko, potvrzení konkrétního náhledu.", "Rule enabled, fresh complete evidence, no security/firmware/privilege/destructive/unknown risk, confirmation of the specific preview.", "Regel aktiviert, frische vollständige Nachweise, kein Sicherheits-/Firmware-/Berechtigungs-/destruktives/unbekanntes Risiko, Bestätigung der konkreten Vorschau.",
            "Simulovaný readback ověří stav karantény a potvrzení vratného stavu; bez readbacku se netvrdí obnovení ani uvolnění místa.", "Simulated readback verifies quarantine state and reversible state confirmation; without readback, neither recovery nor disk freeing is claimed.", "Simuliertes Readback prüft Quarantänezustand und umkehrbaren Zustand; ohne Readback werden weder Wiederherstellung noch Speicherfreigabe behauptet.",
            "Prahová hodnota volného místa (%)", "Free space threshold (%)", "Schwellenwert freier Speicher (%)",
            "Ochranný limit teploty (°C)", "Temperature guard limit (°C)", "Temperaturschutzlimit (°C)");
        AddRule(entries, RuleId.SustainedCpuLoadGuidance,
            "Trvalé zatížení CPU – diagnostické doporučení", "Sustained CPU load – diagnostic guidance", "Anhaltende CPU-Last – Diagnoseempfehlung",
            "Syntetická evidence ukazuje vysoké zatížení CPU po dostatečně dlouhou dobu.", "Synthetic evidence shows high CPU load for a sustained period.", "Synthetische Nachweise zeigen hohe CPU-Last über einen ausreichend langen Zeitraum.",
            "Možná příčina: některý proces může spotřebovávat CPU; z korelace nelze prokázat konkrétní příčinu.", "Possible cause: some process may consume CPU; correlation cannot prove a specific cause.", "Mögliche Ursache: Ein Prozess könnte CPU verbrauchen; Korrelation kann keine konkrete Ursache beweisen.",
            "Informační diagnostické doporučení je vhodné k lidskému posouzení; žádná automatická akce není nutná ani povolená.", "Informational diagnostic guidance is appropriate for human review; no automatic action is needed or permitted.", "Informative Diagnoseempfehlung eignet sich für menschliche Prüfung; keine automatische Aktion ist nötig oder erlaubt.",
            "Zobrazí se doporučení pro ruční diagnostiku; žádný proces nebude ukončen.", "Manual diagnostic guidance is displayed; no process will be terminated.", "Hinweise zur manuellen Diagnose werden angezeigt; kein Prozess wird beendet.",
            "Žádný zásah do systému; pouze čtení a lidské posouzení.", "No system intervention; read-only and human review only.", "Kein Systemeingriff; nur Lesen und menschliche Prüfung.",
            "Pravidlo zapnuto, čerstvá kompletní evidence, žádné rizikové příznaky.", "Rule enabled, fresh complete evidence, no risk flags.", "Regel aktiviert, frische vollständige Nachweise, keine Risikomarker.",
            "Člověk ověří aktuální stav nástroji Windows; modul sám nic nemění.", "A human verifies the current state with Windows tools; the module changes nothing itself.", "Ein Mensch prüft den aktuellen Zustand mit Windows-Werkzeugen; das Modul ändert selbst nichts.",
            "Prahová hodnota zatížení CPU (%)", "CPU load threshold (%)", "CPU-Auslastungsschwelle (%)",
            "Minimální trvání zatížení (s)", "Minimum sustained duration (s)", "Minimale anhaltende Dauer (s)");
        AddRule(entries, RuleId.ReversibleSyntheticCacheReset,
            "Vratné obnovení syntetické mezipaměti", "Reversible synthetic cache reset", "Umkehrbarer synthetischer Cache-Reset",
            "Syntetická evidence ukazuje starou a velkou mezipaměť na mock cíli.", "Synthetic evidence shows an old and large cache on a mock target.", "Synthetische Nachweise zeigen einen alten und großen Cache auf einem Mock-Ziel.",
            "Možná příčina: nahromaděná mezipaměť může být zastaralá; korelace neprokazuje příčinu.", "Possible cause: accumulated cache may be stale; correlation does not prove causation.", "Mögliche Ursache: Angesammelter Cache kann veraltet sein; Korrelation beweist keine Ursache.",
            "Vratné obnovení je doporučeno pouze pro mock cíl a pouze po výslovném zapnutí pravidla a potvrzení náhledu.", "Reversible reset is recommended only for a mock target and only after explicit rule opt-in and preview confirmation.", "Umkehrbarer Reset wird nur für ein Mock-Ziel und nur nach ausdrücklicher Regelaktivierung und Vorschaubestätigung empfohlen.",
            "Simulovaný readback ověří obnovený stav mezipaměti a vratný marker.", "Simulated readback verifies the reset cache state and reversible marker.", "Simuliertes Readback prüft den zurückgesetzten Cache-Zustand und den umkehrbaren Marker.",
            "Nízké riziko: pouze simulace nad mock cílem; žádný reálný zásah.", "Low risk: simulation on a mock target only; no real intervention.", "Geringes Risiko: nur Simulation auf einem Mock-Ziel; kein echter Eingriff.",
            "Pravidlo zapnuto, cílový typ SyntheticMockTarget, čerstvá kompletní evidence, potvrzená vratná schopnost, žádné rizikové příznaky, potvrzení náhledu.", "Rule enabled, SyntheticMockTarget target kind, fresh complete evidence, confirmed reversible capability, no risk flags, preview confirmation.", "Regel aktiviert, Zieltyp SyntheticMockTarget, frische vollständige Nachweise, bestätigte umkehrbare Fähigkeit, keine Risikomarker, Vorschaubestätigung.",
            "Simulovaný readback musí potvrdit obnovený stav i vratný marker; jinak se výsledek nehlásí jako úspěch.", "Simulated readback must confirm both reset state and reversible marker; otherwise the result is not reported as success.", "Simuliertes Readback muss sowohl zurückgesetzten Zustand als auch umkehrbaren Marker bestätigen; sonst gilt das Ergebnis nicht als Erfolg.",
            "Prahová hodnota stáří mezipaměti (min)", "Cache staleness threshold (min)", "Cache-Altersschwelle (Min)",
            "Prahová hodnota velikosti mezipaměti (MB)", "Cache size threshold (MB)", "Cache-Größenschwelle (MB)");
        Add(entries, AutomationTextKeys.ActionName(ActionId.PreviewQuarantineCurrentUserTemp), "Náhled karantény dočasných souborů aktuálního uživatele (simulace)", "Preview quarantine of current-user temporary files (simulation)", "Vorschau der Quarantäne temporärer Dateien des aktuellen Benutzers (Simulation)");
        Add(entries, AutomationTextKeys.ActionDescription(ActionId.PreviewQuarantineCurrentUserTemp), "Pouze simulovaný náhled. Nejde o mazání. Karanténa neuvolňuje skutečné místo na disku; výsledek se ověřuje simulovaným readbackem.", "Simulated preview only. Not deletion. Quarantine does not free real disk space; the result is verified by simulated readback.", "Nur simulierte Vorschau. Kein Löschen. Quarantäne gibt keinen echten Speicher frei; das Ergebnis wird per simuliertem Readback geprüft.");
        Add(entries, AutomationTextKeys.ActionName(ActionId.ShowCpuDiagnosticGuidance), "Zobrazit diagnostické doporučení k zatížení CPU (pouze informace)", "Show CPU load diagnostic guidance (information only)", "Diagnoseempfehlung zur CPU-Last anzeigen (nur Information)");
        Add(entries, AutomationTextKeys.ActionDescription(ActionId.ShowCpuDiagnosticGuidance), "Pouze informační doporučení. Žádné automatické ukončování procesů.", "Informational guidance only. No automatic process termination.", "Nur informative Empfehlung. Keine automatische Prozessbeendigung.");
        Add(entries, AutomationTextKeys.ActionName(ActionId.SimulateResetSyntheticCache), "Simulovat vratné obnovení syntetické mezipaměti", "Simulate reversible synthetic cache reset", "Umkehrbaren synthetischen Cache-Reset simulieren");
        Add(entries, AutomationTextKeys.ActionDescription(ActionId.SimulateResetSyntheticCache), "Pouze simulovaná vratná operace nad mock cílem. Bez reálného zásahu do systému.", "Simulated reversible operation on a mock target only. No real system intervention.", "Nur simulierte umkehrbare Operation auf einem Mock-Ziel. Kein echter Systemeingriff.");

        AddScenario(entries, SyntheticScenarioKind.Healthy, "Zdravý stav", "Healthy state", "Normaler Zustand", "Všechny prahové podmínky jsou v normě; žádná akce není potřebná.", "All threshold conditions are healthy; no action is needed.", "Alle Schwellenbedingungen sind normal; keine Aktion nötig.");
        AddScenario(entries, SyntheticScenarioKind.LowFreeSpaceNeed, "Nízké volné místo", "Low free space", "Wenig freier Speicher", "Syntetická pracovní stanice s 7 % volného místa a dočasnými soubory; pravidlo je výchozí vypnuté.", "Synthetic workstation with 7% free space and temporary files; the rule is off by default.", "Synthetische Arbeitsstation mit 7 % freiem Speicher und temporären Dateien; die Regel ist standardmäßig aus.");
        AddScenario(entries, SyntheticScenarioKind.SustainedCpuLoad, "Trvalé zatížení CPU", "Sustained CPU load", "Anhaltende CPU-Last", "94 % CPU po 300 s; pouze informační doporučení, žádné ukončení procesů.", "94% CPU for 300 s; informational guidance only, no process termination.", "94 % CPU für 300 s; nur informative Empfehlung, keine Prozessbeendigung.");
        AddScenario(entries, SyntheticScenarioKind.ReversibleCacheReset, "Vratná syntetická mezipaměť", "Reversible synthetic cache", "Umkehrbarer synthetischer Cache", "Mock cíl se starou velkou mezipamětí a potvrzenou vratnou schopností.", "Mock target with an old large cache and confirmed reversible capability.", "Mock-Ziel mit altem großem Cache und bestätigter umkehrbarer Fähigkeit.");
        AddScenario(entries, SyntheticScenarioKind.MissingEvidence, "Chybějící evidence", "Missing evidence", "Fehlende Nachweise", "Chybí velikost dočasných souborů; pravidlo nesmí doporučit akci.", "Temporary footprint evidence is missing; the rule must not recommend action.", "Temporäre Dateigröße fehlt; die Regel darf keine Aktion empfehlen.");
        AddScenario(entries, SyntheticScenarioKind.StaleEvidence, "Zastaralá evidence", "Stale evidence", "Veraltete Nachweise", "Měření je starší než limit čerstvosti.", "Measurement is older than the freshness limit.", "Messung ist älter als das Frischelimit.");
        AddScenario(entries, SyntheticScenarioKind.PartialEvidence, "Částečná evidence", "Partial evidence", "Teilweise Nachweise", "Volné místo je označeno jako částečné; akce je blokována.", "Free space is marked partial; action is blocked.", "Freier Speicher ist teilweise markiert; Aktion ist blockiert.");
        AddScenario(entries, SyntheticScenarioKind.BlockedSecurity, "Blokováno bezpečnostním rizikem", "Blocked by security risk", "Durch Sicherheitsrisiko blockiert", "Bezpečnostní riziko je true; žádná akce není povolena.", "Security risk is true; no action is permitted.", "Sicherheitsrisiko ist true; keine Aktion erlaubt.");
        AddScenario(entries, SyntheticScenarioKind.BlockedDestructive, "Blokováno destruktivním záměrem", "Blocked by destructive intent", "Durch destruktive Absicht blockiert", "Destruktivní záměr je true; žádná akce není povolena.", "Destructive intent is true; no action is permitted.", "Destruktive Absicht ist true; keine Aktion erlaubt.");
        AddScenario(entries, SyntheticScenarioKind.BlockedFirmware, "Blokováno firmwarovým rizikem", "Blocked by firmware risk", "Durch Firmware-Risiko blockiert", "Firmwarové riziko je true; žádná akce není povolena.", "Firmware risk is true; no action is permitted.", "Firmware-Risiko ist true; keine Aktion erlaubt.");
        AddScenario(entries, SyntheticScenarioKind.BlockedPrivilege, "Blokováno privilegovaným rizikem", "Blocked by privilege risk", "Durch Berechtigungsrisiko blockiert", "Privilegované riziko je true; žádná akce není povolena.", "Privilege risk is true; no action is permitted.", "Berechtigungsrisiko ist true; keine Aktion erlaubt.");
        AddScenario(entries, SyntheticScenarioKind.BlockedUnknown, "Blokováno neznámým rizikem", "Blocked by unknown risk", "Durch unbekanntes Risiko blockiert", "Neznámé riziko je true; žádná akce není povolena.", "Unknown risk is true; no action is permitted.", "Unbekanntes Risiko ist true; keine Aktion erlaubt.");
        AddScenario(entries, SyntheticScenarioKind.BlockedInvalidTarget, "Neplatná identita cíle", "Invalid target identity", "Ungültige Zielidentität", "Cíl nemá syntetický prefix; modul selže bezpečně.", "Target lacks the synthetic prefix; the module fails closed.", "Ziel hat kein synthetisches Präfix; das Modul blockiert sicher.");
        AddScenario(entries, SyntheticScenarioKind.ConflictingEvidence, "Konfliktní evidence", "Conflicting evidence", "Widersprüchliche Nachweise", "Dvě různé hodnoty volného místa pro stejný typ evidence.", "Two different free-space values for the same evidence type.", "Zwei verschiedene Werte für freien Speicher beim selben Nachweistyp.");
        AddScenario(entries, SyntheticScenarioKind.RetryLimited, "Dosažen limit pokusů", "Retry limit reached", "Versuchslimit erreicht", "Ledger obsahuje tři syntetické pokusy v okně; po zapnutí pravidla je akce v cooldownu.", "The ledger contains three synthetic attempts in the window; after enabling the rule, the action is in cooldown.", "Das Ledger enthält drei synthetische Versuche im Fenster; nach Aktivierung ist die Aktion im Cooldown.");
        AddScenario(entries, SyntheticScenarioKind.Cancellation, "Zrušení simulace", "Simulation cancellation", "Simulationsabbruch", "Simulovaná akce má zpoždění a lze ji zrušit tlačítkem; výsledek nesmí být úspěch.", "The simulated action is delayed and can be cancelled with the button; the result must not be success.", "Die simulierte Aktion ist verzögert und kann per Schaltfläche abgebrochen werden; das Ergebnis darf kein Erfolg sein.");
        AddScenario(entries, SyntheticScenarioKind.UncertainOutcome, "Nejistý výsledek", "Uncertain outcome", "Unsicheres Ergebnis", "Adaptér vrátí nejistý výsledek; vyžaduje lidskou eskalaci a zastaví opakování.", "The adapter returns an uncertain outcome; requires human escalation and stops retries.", "Der Adapter liefert ein unsicheres Ergebnis; erfordert menschliche Eskalation und stoppt Wiederholungen.");
        AddScenario(entries, SyntheticScenarioKind.FailedOutcome, "Selhaný výsledek", "Failed outcome", "Fehlgeschlagenes Ergebnis", "Adaptér vrátí selhání; vyžaduje lidskou eskalaci a zastaví opakování.", "The adapter returns a failure; requires human escalation and stops retries.", "Der Adapter liefert einen Fehler; erfordert menschliche Eskalation und stoppt Wiederholungen.");
        AddScenario(entries, SyntheticScenarioKind.ReadbackMismatch, "Readback nesouhlasí", "Readback mismatch", "Readback-Abweichung", "Akce hlásí úspěch, ale nezávislý readback nesouhlasí; výsledek není úspěch.", "The action reports success, but independent readback mismatches; the result is not success.", "Die Aktion meldet Erfolg, aber unabhängiges Readback weicht ab; das Ergebnis ist kein Erfolg.");
    }

    private static void AddRule(
        Dictionary<string, (string Cs, string En, string De)> entries,
        RuleId ruleId,
        string nameCs, string nameEn, string nameDe,
        string symptomCs, string symptomEn, string symptomDe,
        string causeCs, string causeEn, string causeDe,
        string necessityCs, string necessityEn, string necessityDe,
        string expectedCs, string expectedEn, string expectedDe,
        string impactCs, string impactEn, string impactDe,
        string prereqCs, string prereqEn, string prereqDe,
        string verificationCs, string verificationEn, string verificationDe,
        string primaryCs, string primaryEn, string primaryDe,
        string secondaryCs, string secondaryEn, string secondaryDe)
    {
        Add(entries, AutomationTextKeys.RuleName(ruleId), nameCs, nameEn, nameDe);
        Add(entries, AutomationTextKeys.RuleSymptom(ruleId), symptomCs, symptomEn, symptomDe);
        Add(entries, AutomationTextKeys.RulePossibleCause(ruleId), causeCs, causeEn, causeDe);
        Add(entries, AutomationTextKeys.RuleNecessity(ruleId), necessityCs, necessityEn, necessityDe);
        Add(entries, AutomationTextKeys.RuleExpectedOutcome(ruleId), expectedCs, expectedEn, expectedDe);
        Add(entries, AutomationTextKeys.RuleImpactRisk(ruleId), impactCs, impactEn, impactDe);
        Add(entries, AutomationTextKeys.RulePrerequisites(ruleId), prereqCs, prereqEn, prereqDe);
        Add(entries, AutomationTextKeys.RuleVerificationPlan(ruleId), verificationCs, verificationEn, verificationDe);
        Add(entries, AutomationTextKeys.RulePrimaryThreshold(ruleId), primaryCs, primaryEn, primaryDe);
        Add(entries, AutomationTextKeys.RuleSecondaryThreshold(ruleId), secondaryCs, secondaryEn, secondaryDe);
    }

    private static void AddScenario(
        Dictionary<string, (string Cs, string En, string De)> entries,
        SyntheticScenarioKind kind,
        string nameCs, string nameEn, string nameDe,
        string descriptionCs, string descriptionEn, string descriptionDe)
    {
        Add(entries, AutomationTextKeys.ScenarioName(kind), nameCs, nameEn, nameDe);
        Add(entries, AutomationTextKeys.ScenarioDescription(kind), descriptionCs, descriptionEn, descriptionDe);
    }
}
