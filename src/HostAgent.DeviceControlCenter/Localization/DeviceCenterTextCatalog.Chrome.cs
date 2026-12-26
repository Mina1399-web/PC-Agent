namespace HostAgent.DeviceControlCenter.Localization;

internal static partial class DeviceCenterTextCatalog
{
    private static void AddChrome(Dictionary<string, LocalizedText> map)
    {
        Put(map, "AppTitle", "Device & Connectivity Center", "Centrum zařízení a konektivity", "Geräte- und Konnektivitätszentrum");
        Put(map, "ModeLive", "Live", "Živý režim", "Live");
        Put(map, "ModeSimulated", "Simulated (no system changes)", "Simulovaný režim (beze změn systému)", "Simuliert (keine Systemänderungen)");
        Put(map, "ModeBadgeLive", "LIVE", "ŽIVĚ", "LIVE");
        Put(map, "ModeBadgeSimulated", "SIMULATED", "SIMULOVÁNO", "SIMULIERT");
        Put(map, "ModeSimulationHint", "Simulation never changes the system.", "Simulace nikdy nemění systém.", "Die Simulation ändert niemals das System.");
        Put(map, "Refresh", "Refresh", "Aktualizovat", "Aktualisieren");
        Put(map, "Load", "Load", "Načíst", "Laden");
        Put(map, "Cancel", "Cancel", "Zrušit", "Abbrechen");
        Put(map, "RefreshInProgress", "Loading device data…", "Načítání dat zařízení…", "Gerätedaten werden geladen…");
        Put(map, "Loading", "Loading…", "Načítání…", "Wird geladen…");
        Put(map, "LastUpdated", "Last updated", "Poslední aktualizace", "Zuletzt aktualisiert");
        Put(map, "MeasuredAt", "Measured", "Měřeno", "Gemessen");
        Put(map, "Source", "Source", "Zdroj", "Quelle");
        Put(map, "TechnicalDetails", "Technical details", "Technické detaily", "Technische Details");
        Put(map, "ExpandDetails", "Show details", "Zobrazit detaily", "Details anzeigen");
        Put(map, "CollapseDetails", "Hide details", "Skrýt detaily", "Details ausblenden");
        Put(map, "SearchPlaceholder", "Search devices…", "Hledat zařízení…", "Geräte suchen…");
        Put(map, "FilterAll", "All", "Vše", "Alle");
        Put(map, "FilterProblems", "Problems", "Problémy", "Probleme");
        Put(map, "FilterAvailable", "Available", "Dostupné", "Verfügbar");
        Put(map, "FilterUnavailable", "Unavailable", "Nedostupné", "Nicht verfügbar");
        Put(map, "FilterNotSupported", "Not supported", "Nepodporováno", "Nicht unterstützt");
        Put(map, "FilterLabel", "Filter", "Filtr", "Filter");
        Put(map, "Language", "Language", "Jazyk", "Sprache");
        Put(map, "NoItems", "No matching devices.", "Žádná odpovídající zařízení.", "Keine passenden Geräte.");
        Put(map, "NoSelection", "Select a device to view details.", "Vyberte zařízení pro zobrazení detailů.", "Wählen Sie ein Gerät für Details.");
        Put(map, "EmptySection", "No devices found in this section.", "V této sekci nebyla nalezena žádná zařízení.", "In diesem Bereich wurden keine Geräte gefunden.");
        Put(map, "SectionOverview", "Overview", "Přehled", "Übersicht");
        Put(map, "SectionAudio", "Sound & Microphones", "Zvuk a mikrofony", "Ton & Mikrofone");
        Put(map, "SectionBluetooth", "Bluetooth", "Bluetooth", "Bluetooth");
        Put(map, "SectionPrinters", "Printers & Scanners", "Tiskárny a skenery", "Drucker & Scanner");
        Put(map, "SectionMonitors", "Monitors & Projection", "Monitory a projekce", "Monitore & Projektion");
        Put(map, "SectionPeripherals", "Other Peripherals", "Ostatní periferie", "Weitere Peripherie");
        Put(map, "OverviewStatus", "Overall status", "Celkový stav", "Gesamtstatus");
        Put(map, "OverviewIssues", "Detected issues", "Zjištěné problémy", "Erkannte Probleme");
        Put(map, "OverviewNoIssues", "No issues detected.", "Nebyly zjištěny žádné problémy.", "Keine Probleme erkannt.");
        Put(map, "OverviewDevices", "Devices", "Zařízení", "Geräte");
        Put(map, "OverviewProblems", "Problems", "Problémy", "Probleme");
        Put(map, "OverviewSections", "Sections", "Sekce", "Bereiche");
        Put(map, "OverviewTotal", "Total", "Celkem", "Gesamt");
        Put(map, "StatusAvailable", "Available", "Dostupné", "Verfügbar");
        Put(map, "StatusPartial", "Partial", "Částečné", "Teilweise");
        Put(map, "StatusNotSupported", "Not supported", "Nepodporováno", "Nicht unterstützt");
        Put(map, "StatusUnavailable", "Unavailable", "Nedostupné", "Nicht verfügbar");
        Put(map, "StatusEmpty", "Empty", "Bez nalezených zařízení", "Keine Geräte gefunden");
        Put(map, "StatusStale", "Stale", "Zastaralé", "Veraltet");
        Put(map, "StatusError", "Error", "Chyba", "Fehler");
        Put(map, "NoSnapshotYet", "No sample has been loaded.", "Zatím nebyl načten žádný vzorek.", "Es wurde noch keine Messung geladen.");
        Put(map, "SectionItemSummary", "{0} item(s), {1} issue(s)", "Položky: {0}, problémy: {1}", "Einträge: {0}, Probleme: {1}");
        Put(map, "EmptySourceResult", "The source returned no devices.", "Zdroj nevrátil žádná zařízení.", "Die Quelle hat keine Geräte zurückgegeben.");
        Put(map, "RefreshFailedPreviousIsStale", "Refresh failed; the previous sample is not current.", "Aktualizace selhala; předchozí vzorek již není aktuální.", "Aktualisierung fehlgeschlagen; die vorherige Messung ist nicht aktuell.");
        Put(map, "SeverityInfo", "Info", "Informace", "Info");
        Put(map, "SeverityWarning", "Warning", "Upozornění", "Warnung");
        Put(map, "SeverityError", "Error", "Chyba", "Fehler");
    }
}
