namespace HostAgent.NotificationCenter.Localization;

public static partial class LocalizationCatalog
{
    private static void AddCzech3(Dictionary<string, string> d)
    {
        d[UiText.ConfirmIntro] = "Toto pouze aktualizuje pam\u011B\u0165ov\u00E9 syntetick\u00E9 na\u010Dten\u00ED. Nem\u011Bn\u00ED nastaven\u00ED HostAgent ani neodes\u00EDl\u00E1 ozn\u00E1men\u00ED.";
        d[UiText.ConfirmCheckbox] = "Rozum\u00EDm, \u017Ee jde o simula\u010Dn\u00ED zm\u011Bnu a \u017E\u00E1dn\u00E1 \u017Eiv\u00E1 politika, \u00FAdaj ani doru\u010Den\u00ED nebudou zaps\u00E1ny.";
        d[UiText.TestConfirmCheckbox] = "Rozum\u00EDm, \u017Ee jde o simula\u010Dn\u00ED test; \u017E\u00E1dn\u00E1 skute\u010Dn\u00E1 zpr\u00E1va, \u00FA\u010Det, \u00FAdaj ani p\u0159enos nebudou pou\u017Eity.";
        d[UiText.ProposedChangesLabel] = "Navrhovan\u00E9 zm\u011Bny";
        d[UiText.NoPreferenceChanges] = "\u017D\u00E1dn\u00E9 hodnoty p\u0159edvoleb se neli\u0161\u00ED od aktu\u00E1ln\u00EDho simulovan\u00E9ho na\u010Dten\u00ED.";
        d[UiText.ExpectedRevisionFormat] = "O\u010Dek\u00E1van\u00FD c\u00EDl: {0}, revize {1}";
        d[UiText.ConfirmButton] = "Potvrdit simula\u010Dn\u00ED ulo\u017Een\u00ED";
        d[UiText.CancelButton] = "Zru\u0161it";
        d[UiText.PendingReviewStatus] = "\u010Cek\u00E1 na potvrzen\u00ED.";
        d[UiText.SimulationSavedFormat] = "Simulovan\u00E9 na\u010Dten\u00ED ulo\u017Eeno v revizi {0}. \u017D\u00E1dn\u00E1 \u017Eiv\u00E1 nastaven\u00ED nebyla zaps\u00E1na.";
        d[UiText.RevisionConflictMessage] = "Revize simulovan\u00E9ho c\u00EDle se zm\u011Bnila. Na\u010Dt\u011Bte znovu a zkontrolujte.";
        d[UiText.ConfigurationUnavailableFormat] = "Simulovan\u00E9 na\u010Dten\u00ED je {0} ({1}); zm\u011Bny a testy sel\u017Eou uzav\u0159en\u011B.";
        d[UiText.TargetMismatchMessage] = "C\u00EDlov\u00FD profil neodpov\u00EDd\u00E1 autoritativn\u00EDmu simulovan\u00E9mu na\u010Dten\u00ED.";
        d[UiText.PreferencesInvalidFormat] = "P\u0159edvolby byly odm\u00EDtnuty: {0}";
        d[UiText.ChangeEnabledFormat] = "{0}: {1} \u2192 {2}";
        d[UiText.ChangeDisabledFormat] = "{0}: {1} \u2192 {2}";
        d[UiText.ChangeFilterFormat] = "Filtry {0}: {1} \u2192 {2}";
        d[UiText.ChangeHeartbeatFormat] = "Heartbeat: {0} \u2192 {1}";
        d[UiText.ChangeNone] = "\u017D\u00E1dn\u00E9 zm\u011Bny";
        d[UiText.TestHeading] = "Simulovan\u00E9 testovac\u00ED doru\u010Den\u00ED";
        d[UiText.TestIntro] = "Spus\u0165te syntetick\u00FD test proti simulovan\u00E9mu na\u010Dten\u00ED. Nezad\u00E1v\u00E1 se obsah zpr\u00E1vy a nevol\u00E1 se \u017E\u00E1dn\u00FD transport.";
        d[UiText.TestChannelLabel] = "Testovan\u00FD kan\u00E1l";
        d[UiText.TestScenarioLabel] = "Simulovan\u00FD sc\u00E9n\u00E1\u0159";
        d[UiText.ScenarioSuccess] = "\u00DAsp\u011Bch";
        d[UiText.ScenarioDenied] = "Odm\u00EDtnuto";
        d[UiText.ScenarioRetryableFailed] = "Opakovateln\u00E9 selh\u00E1n\u00ED";
        d[UiText.ScenarioUncertain] = "Nejist\u00E9";
        d[UiText.ScenarioCooldown] = "Cooldown";
        d[UiText.RunTestButton] = "Zkontrolovat simula\u010Dn\u00ED test";
        d[UiText.RunConfirmedTestButton] = "Spustit simulovan\u00FD test";
        d[UiText.TestResultHeading] = "Posledn\u00ED simula\u010Dn\u00ED v\u00FDsledek testu";
        d[UiText.TestNoResult] = "Zat\u00EDm nebyl spu\u0161t\u011Bn \u017E\u00E1dn\u00FD simula\u010Dn\u00ED test.";
        d[UiText.SimulationReceiptBanner] = "SIMULA\u010CN\u00CD POTVRZEN\u00CD \u00B7 NEN\u00CD SKUTE\u010CN\u00C1 HISTORIE DORU\u010CEN\u00CD";
        d[UiText.OutcomeSuccess] = "\u00DAsp\u011Bch (simulace)";
        d[UiText.OutcomeDenied] = "Odm\u00EDtnuto (simulace)";
        d[UiText.OutcomeRetryableFailed] = "Opakovateln\u00E9 selh\u00E1n\u00ED (simulace)";
        d[UiText.OutcomeUncertain] = "Nejist\u00E9 (simulace)";
        d[UiText.OutcomeCooldown] = "Cooldown (simulace)";
        d[UiText.RetryAfterFormat] = "Opakovat po: {0:O}";
        d[UiText.RetrySuppressedFormat] = "Opakov\u00E1n\u00ED potla\u010Deno do {0:O} (simulovan\u00FD cooldown).";
        d[UiText.TestRequiresEligibilityNote] = "Testy vy\u017Eaduj\u00ED platn\u00FD potvrzen\u00FD c\u00EDl, zp\u016Fsobil\u00FD kan\u00E1l a aktivn\u00ED simulovanou p\u0159edvolbu.";
        d[UiText.PayloadPreviewHeading] = "N\u00E1hled minim\u00E1ln\u00EDho obsahu";
        d[UiText.PayloadPreviewIntro] = "Zobrazuj\u00ED se pouze syntetick\u00E9 identifik\u00E1tory, z\u00E1va\u017Enost, priorita a UTC minuta. \u017D\u00E1dn\u00E1 voln\u00E1 zpr\u00E1va ani p\u0159ihla\u0161ovac\u00ED \u00FAdaj.";
        d[UiText.SampleEventLabel] = "Syntetick\u00E1 uk\u00E1zkov\u00E1 ud\u00E1lost";
        d[UiText.PayloadBuildUnavailableFormat] = "N\u00E1hled nen\u00ED dostupn\u00FD: {0}";
        d[UiText.MockHistoryHeading] = "Fale\u0161n\u00E1 simula\u010Dn\u00ED potvrzen\u00ED";
        d[UiText.MockHistoryEmpty] = "Zat\u00EDm \u017E\u00E1dn\u00E1 simulovan\u00E1 potvrzen\u00ED.";
    }
}
