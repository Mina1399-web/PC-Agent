namespace HostAgent.NotificationCenter.Localization;

public static partial class LocalizationCatalog
{
    private static void AddCzech2(Dictionary<string, string> d)
    {
        d[UiText.OverviewHeading] = "P\u0159ehled kan\u00E1l\u016F";
        d[UiText.OverviewIntro] = "M\u00EDstn\u00ED ozn\u00E1men\u00ED v aplikaci, Pushover push a heartbeat jsou samostatn\u00E9 kan\u00E1ly. V\u0161echny hodnoty na t\u00E9to obrazovce jsou simulovan\u00E9.";
        d[UiText.LocalInAppName] = "M\u00EDstn\u00ED ozn\u00E1men\u00ED v aplikaci";
        d[UiText.LocalInAppSummary] = "Z\u00E1m\u011Br ozn\u00E1men\u00ED v aplikaci; neopou\u0161t\u00ED za\u0159\u00EDzen\u00ED.";
        d[UiText.LocalInAppDisclosure] = "P\u0159i budouc\u00EDm zapojen\u00ED data z\u016Fstanou na tomto za\u0159\u00EDzen\u00ED. Tato simulace nic nezapisuje ani nezobrazuje.";
        d[UiText.PushoverName] = "Pushover push";
        d[UiText.PushoverSummary] = "St\u00E1vaj\u00EDc\u00ED kontrakt odchoz\u00EDho adapt\u00E9ru Pushover (zde pouze simulace).";
        d[UiText.PushoverDisclosure] = "P\u0159i budouc\u00EDm \u017Eiv\u00E9m provozu by za\u0159\u00EDzen\u00ED opustil minim\u00E1ln\u00ED syntetick\u00FD k\u00F3d ud\u00E1losti, z\u00E1va\u017Enost, priorita a UTC minuta sm\u011Brem k Pushover. P\u0159ihla\u0161ovac\u00ED \u00FAdaje jsou pouze p\u0159\u00EDznaky chyb\u00ED/p\u0159\u00EDtomno/nezn\u00E1m\u00E9.";
        d[UiText.HeartbeatName] = "Heartbeat";
        d[UiText.HeartbeatSummary] = "St\u00E1vaj\u00EDc\u00ED kontrakt odchoz\u00EDho heartbeatu (zde pouze simulace).";
        d[UiText.HeartbeatDisclosure] = "P\u0159i budouc\u00EDm \u017Eiv\u00E9m provozu by za\u0159\u00EDzen\u00ED opustil pouze stav zdrav\u00FD/degradovan\u00FD a UTC minuta sm\u011Brem ke konfigurovan\u00E9mu endpointu. Zde nelze upravovat p\u0159\u00EDjemce ani URL.";
        d[UiText.SupportedSimulatedBadge] = "Podporovan\u00FD kontrakt \u00B7 simulace";
        d[UiText.LocalOnlyBadge] = "Pouze m\u00EDstn\u011B";
        d[UiText.OutboundBadge] = "Odchoz\u00ED v \u017Eiv\u00E9m provozu";
        d[UiText.UserPreferenceLabel] = "P\u0159edvolba u\u017Eivatele";
        d[UiText.PolicyAllowedLabel] = "Povoleno politikou";
        d[UiText.ReadbackLabel] = "Autoritativn\u00ED na\u010Dten\u00ED";
        d[UiText.EligibilityLabel] = "Zp\u016Fsobilost";
        d[UiText.CredentialsLabel] = "P\u0159ihla\u0161ovac\u00ED \u00FAdaje";
        d[UiText.ChannelReadbackFormat] = "{0}: {1} \u00B7 revize {2} \u00B7 politika {3} \u00B7 \u00FAdaje {4} \u00B7 zp\u016Fsobilost {5} ({6})";
        d[UiText.FutureHeading] = "Kandid\u00E1ti budouc\u00ED integrace (nen\u00ED \u017Eiv\u00E9)";
        d[UiText.FutureIntro] = "Tyto ovl\u00E1dac\u00ED prvky jsou viditeln\u00E9 pouze pro dokumentaci budouc\u00EDho rozsahu adapt\u00E9ru. Jsou zak\u00E1zan\u00E9 a nemaj\u00ED \u017E\u00E1dn\u00FD \u00FA\u010Dinek.";
        d[UiText.QuietHoursCandidateLabel] = "Klidov\u00E9 hodiny";
        d[UiText.CooldownCandidateLabel] = "\u010Casov\u00E1n\u00ED a cooldown";
        d[UiText.FutureUnavailableText] = "V t\u00E9to samostatn\u00E9 simulaci nedostupn\u00E9";
        d[UiText.QuietHoursSampleInside] = "Uvnit\u0159 klidov\u00FDch hodin";
        d[UiText.QuietHoursSampleOutside] = "Mimo klidov\u00E9 hodiny";
        d[UiText.QuietHoursSampleFormat] = "Syntetick\u00E9 vyhodnocen\u00ED v {0:HH:mm} {1}: {2} ({3})";
        d[UiText.FutureExampleLabel] = "Pouze syntetick\u00FD p\u0159\u00EDklad";
        d[UiText.MockHistoryIsolationNote] = "Fale\u0161n\u00E1 potvrzen\u00ED n\u00ED\u017Ee generuje tento simul\u00E1tor a jsou odd\u011Blen\u00E1 od st\u00E1vaj\u00EDc\u00EDho outboxu/historie produktu.";
        d[UiText.PreferencesHeading] = "P\u0159edvolby ozn\u00E1men\u00ED";
        d[UiText.PreferencesIntro] = "Upravte navrhovan\u00E9 p\u0159edvolby. Nic se neulo\u017E\u00ED, dokud nezkontrolujete a nepotvrd\u00EDte simula\u010Dn\u00ED zm\u011Bnu.";
        d[UiText.EnableChannelFormat] = "Povolit {0}";
        d[UiText.CategoriesLabel] = "Kategorie";
        d[UiText.SeveritiesLabel] = "Z\u00E1va\u017Enosti";
        d[UiText.PushoverInfoUnavailableNote] = "Pushover nepodporuje z\u00E1va\u017Enost Information; informa\u010Dn\u00ED ud\u00E1losti z\u016Fst\u00E1vaj\u00ED pouze m\u00EDstn\u011B.";
        d[UiText.HeartbeatFilterNote] = "Heartbeat pou\u017E\u00EDv\u00E1 st\u00E1vaj\u00EDc\u00ED kontrakt stavu zdrav\u00ED a nem\u00E1 filtry kategori\u00ED/z\u00E1va\u017Enost\u00ED.";
        d[UiText.CredentialsReadOnlyNote] = "P\u0159ihla\u0161ovac\u00ED \u00FAdaje jsou syntetick\u00E9 p\u0159\u00EDznaky jen pro \u010Dten\u00ED. Skute\u010Dn\u00E9 tokeny, p\u0159\u00EDjemce ani URL zde nelze zadat, zobrazit ani ulo\u017Eit.";
        d[UiText.FutureControlsDisabledNote] = "Kandid\u00E1ti budouc\u00ED integrace jsou zak\u00E1zan\u00ED a nedostupn\u00ED.";
        d[UiText.QuietHoursFutureControl] = "Klidov\u00E9 hodiny (kandid\u00E1t budouc\u00ED integrace)";
        d[UiText.CooldownFutureControl] = "\u010Casov\u00E1n\u00ED a cooldown (kandid\u00E1t budouc\u00ED integrace)";
        d[UiText.ReviewButton] = "Zkontrolovat simula\u010Dn\u00ED zm\u011Bnu";
        d[UiText.ValidationInvalidFormat] = "Navrhovan\u00E9 p\u0159edvolby jsou neplatn\u00E9: {0}";
        d[UiText.ReviewReadyStatus] = "Kontrola p\u0159ipravena pro revizi c\u00EDle {0}. P\u0159ed simulovan\u00FDm ulo\u017Een\u00EDm potvr\u010Fte.";
        d[UiText.ConfirmHeading] = "Potvrdit simula\u010Dn\u00ED zm\u011Bnu";
    }
}
