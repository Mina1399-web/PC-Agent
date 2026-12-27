namespace HostAgent.NotificationCenter.Localization;

public static partial class LocalizationCatalog
{
    private static void AddGerman2(Dictionary<string, string> d)
    {
        d[UiText.OverviewHeading] = "Kanal\u00FCbersicht";
        d[UiText.OverviewIntro] = "Lokale In-App-Benachrichtigungen, Pushover-Push und Heartbeat sind getrennte Kan\u00E4le. Alle Werte auf dieser Oberfl\u00E4che sind simuliert.";
        d[UiText.LocalInAppName] = "Lokale In-App-Benachrichtigungen";
        d[UiText.LocalInAppSummary] = "Absicht f\u00FCr In-App-Benachrichtigung; verl\u00E4sst das Ger\u00E4t nicht.";
        d[UiText.LocalInAppDisclosure] = "Bei sp\u00E4terer Integration bleiben Daten auf diesem Ger\u00E4t. Diese Simulation schreibt oder zeigt nichts an.";
        d[UiText.PushoverName] = "Pushover-Push";
        d[UiText.PushoverSummary] = "Bestehender Vertrag des ausgehenden Pushover-Adapters (hier nur simuliert).";
        d[UiText.PushoverDisclosure] = "Bei sp\u00E4terem Live-Betrieb w\u00FCrden ein minimaler synthetischer Ereigniscode, Schweregrad, Priorit\u00E4t und UTC-Minute das Ger\u00E4t zu Pushover verlassen. Anmeldedaten werden nur als fehlt/vorhanden/unbekannt dargestellt.";
        d[UiText.HeartbeatName] = "Heartbeat";
        d[UiText.HeartbeatSummary] = "Bestehender Vertrag des ausgehenden Heartbeats (hier nur simuliert).";
        d[UiText.HeartbeatDisclosure] = "Bei sp\u00E4terem Live-Betrieb w\u00FCrden nur Zustand gesund/degradiert und UTC-Minute das Ger\u00E4t zum konfigurierten Endpunkt verlassen. Empf\u00E4nger und URL sind hier nicht bearbeitbar.";
        d[UiText.SupportedSimulatedBadge] = "Unterst\u00FCtzter Vertrag \u00B7 simuliert";
        d[UiText.LocalOnlyBadge] = "Nur lokal";
        d[UiText.OutboundBadge] = "Ausgehend wenn live";
        d[UiText.UserPreferenceLabel] = "Benutzerpr\u00E4ferenz";
        d[UiText.PolicyAllowedLabel] = "Richtlinie erlaubt";
        d[UiText.ReadbackLabel] = "Autoritativer R\u00FCcklesewert";
        d[UiText.EligibilityLabel] = "Zul\u00E4ssigkeit";
        d[UiText.CredentialsLabel] = "Anmeldedaten";
        d[UiText.ChannelReadbackFormat] = "{0}: {1} \u00B7 Revision {2} \u00B7 Richtlinie {3} \u00B7 Daten {4} \u00B7 Zul\u00E4ssigkeit {5} ({6})";
        d[UiText.FutureHeading] = "K\u00FCnftige Integrationskandidaten (nicht live)";
        d[UiText.FutureIntro] = "Diese Steuerelemente dokumentieren nur den k\u00FCnftigen Adapterumfang. Sie sind deaktiviert und wirkungslos.";
        d[UiText.QuietHoursCandidateLabel] = "Ruhezeiten";
        d[UiText.CooldownCandidateLabel] = "Zeitsteuerung und Abklingzeit";
        d[UiText.FutureUnavailableText] = "In dieser eigenst\u00E4ndigen Simulation nicht verf\u00FCgbar";
        d[UiText.QuietHoursSampleInside] = "Innerhalb der Ruhezeiten";
        d[UiText.QuietHoursSampleOutside] = "Au\u00DFerhalb der Ruhezeiten";
        d[UiText.QuietHoursSampleFormat] = "Synthetische Bewertung um {0:HH:mm} {1}: {2} ({3})";
        d[UiText.FutureExampleLabel] = "Nur synthetisches Beispiel";
        d[UiText.MockHistoryIsolationNote] = "Die fiktiven Belege unten werden von diesem Simulator erzeugt und sind getrennt von der bestehenden Produkt-Outbox/Historie.";
        d[UiText.PreferencesHeading] = "Benachrichtigungspr\u00E4ferenzen";
        d[UiText.PreferencesIntro] = "Vorgeschlagene Pr\u00E4ferenzen bearbeiten. Nichts wird gespeichert, bis Sie eine simulierte \u00C4nderung pr\u00FCfen und best\u00E4tigen.";
        d[UiText.EnableChannelFormat] = "{0} aktivieren";
        d[UiText.CategoriesLabel] = "Kategorien";
        d[UiText.SeveritiesLabel] = "Schweregrade";
        d[UiText.PushoverInfoUnavailableNote] = "Pushover unterst\u00FCtzt den Schweregrad Information nicht; Information bleibt nur lokal.";
        d[UiText.HeartbeatFilterNote] = "Heartbeat nutzt den bestehenden Gesundheitszustandsvertrag und hat keine Kategorie-/Schweregradfilter.";
        d[UiText.CredentialsReadOnlyNote] = "Anmeldedaten sind synthetische schreibgesch\u00FCtzte Kennzeichen. Echte Tokens, Empf\u00E4nger oder URLs k\u00F6nnen hier nicht eingegeben, angezeigt oder gespeichert werden.";
        d[UiText.FutureControlsDisabledNote] = "K\u00FCnftige Integrationskandidaten sind deaktiviert und nicht verf\u00FCgbar.";
        d[UiText.QuietHoursFutureControl] = "Ruhezeiten (k\u00FCnftiger Integrationskandidat)";
        d[UiText.CooldownFutureControl] = "Zeitsteuerung und Abklingzeit (k\u00FCnftiger Integrationskandidat)";
        d[UiText.ReviewButton] = "Simulierte \u00C4nderung pr\u00FCfen";
        d[UiText.ValidationInvalidFormat] = "Vorgeschlagene Pr\u00E4ferenzen sind ung\u00FCltig: {0}";
        d[UiText.ReviewReadyStatus] = "Pr\u00FCfung bereit f\u00FCr Zielrevision {0}. Vor simuliertem Speichern best\u00E4tigen.";
        d[UiText.ConfirmHeading] = "Simulierte \u00C4nderung best\u00E4tigen";
    }
}
