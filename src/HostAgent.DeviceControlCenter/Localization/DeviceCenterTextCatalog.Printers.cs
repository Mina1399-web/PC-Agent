namespace HostAgent.DeviceControlCenter.Localization;

internal static partial class DeviceCenterTextCatalog
{
    private static void AddPrinters(Dictionary<string, LocalizedText> map)
    {
        Put(map, "PrintersPrinters", "Printers", "Tiskárny", "Drucker");
        Put(map, "PrintersScanners", "Scanners", "Skenery", "Scanner");
        Put(map, "PrintersDefault", "Default printer", "Výchozí tiskárna", "Standarddrucker");
        Put(map, "PrintersQueueOnly", "Installed queue only (not confirmed available)", "Pouze nainstalovaná fronta (dostupnost nepotvrzena)", "Nur installierte Warteschlange (Verfügbarkeit nicht bestätigt)");
        Put(map, "PrintersAvailable", "Available", "Dostupná", "Verfügbar");
        Put(map, "PrintersOffline", "Offline", "Offline", "Offline");
        Put(map, "PrintersError", "Error", "Chyba", "Fehler");
        Put(map, "PrintersUnknown", "Unknown", "Neznámý", "Unbekannt");
        Put(map, "PrintersJobs", "Jobs", "Úlohy", "Aufträge");
        Put(map, "PrintersJobCount", "Job count", "Počet úloh", "Anzahl Aufträge");
        Put(map, "PrintersSupplies", "Supplies", "Spotřební materiál", "Verbrauchsmaterial");
        Put(map, "PrintersSupplyLow", "Low", "Nízký stav", "Niedrig");
        Put(map, "PrintersSupplyEmpty", "Empty", "Prázdný", "Leer");
        Put(map, "PrintersSupplyUnknown", "Unknown", "Neznámý", "Unbekannt");
        Put(map, "PrintersOpenQueue", "Open print queue", "Otevřít tiskovou frontu", "Druckwarteschlange öffnen");
        Put(map, "PrintersOpenSettings", "Open printer settings", "Otevřít nastavení tiskáren", "Druckereinstellungen öffnen");
        Put(map, "PrintersSetDefault", "Set as default", "Nastavit jako výchozí", "Als Standard festlegen");
        Put(map, "PrintersConfirmSetDefault", "Set this printer as the default printer?", "Nastavit tuto tiskárnu jako výchozí?", "Diesen Drucker als Standarddrucker festlegen?");
        Put(map, "PrintersPauseJob", "Pause", "Pozastavit", "Anhalten");
        Put(map, "PrintersResumeJob", "Resume", "Pokračovat", "Fortsetzen");
        Put(map, "PrintersCancelJob", "Cancel job", "Zrušit úlohu", "Auftrag abbrechen");
        Put(map, "PrintersConfirmCancelJob", "Cancel this print job? This cannot be undone.", "Zrušit tuto tiskovou úlohu? Toto nelze vrátit zpět.", "Diesen Druckauftrag abbrechen? Dies kann nicht rückgängig gemacht werden.");
        Put(map, "PrintersJobOwned", "Own job", "Vlastní úloha", "Eigener Auftrag");
        Put(map, "PrintersJobNotOwned", "Other user", "Jiný uživatel", "Anderer Benutzer");
        Put(map, "PrintersJobPaused", "Paused", "Pozastavena", "Angehalten");
        Put(map, "PrintersJobNormal", "Queued", "Ve frontě", "In Warteschlange");
        Put(map, "PrintersJobError", "Error", "Chyba", "Fehler");
        Put(map, "PrintersJobPrinting", "Printing", "Tiskne se", "Wird gedruckt");
        Put(map, "PrintersJobSpooling", "Spooling", "Zpracování spoolerem", "Wird gespoolt");
        Put(map, "PrintersJobDeleting", "Deleting", "Mazání", "Wird gelöscht");
        Put(map, "PrintersJobCompleted", "Completed", "Dokončena", "Abgeschlossen");
        Put(map, "PrintersJobUnknown", "Unknown", "Neznámá", "Unbekannt");
        Put(map, "PrintersConnectionLocal", "Local", "Lokální", "Lokal");
        Put(map, "PrintersConnectionNetwork", "Network", "Síťové", "Netzwerk");
        Put(map, "PrintersConnectionVirtual", "Virtual", "Virtální", "Virtuell");
        Put(map, "PrintersConnectionUnknown", "Unknown", "Neznámé", "Unbekannt");
        Put(map, "PrintersSpoolerRunning", "Print spooler running", "Spooler tisku běží", "Druckspooler wird ausgeführt");
        Put(map, "PrintersSpoolerStopped", "Print spooler stopped", "Spooler tisku je zastaven", "Druckspooler beendet");
        Put(map, "PrintersNoPrinters", "No printers are installed.", "Nejsou nainstalovány žádné tiskárny.", "Keine Drucker installiert.");
        Put(map, "PrintersNoScanners", "No scanners were found.", "Nebyly nalezeny žádné skenery.", "Keine Scanner gefunden.");
        Put(map, "PrintersDriver", "Driver", "Ovladač", "Treiber");
        Put(map, "PrintersPort", "Port", "Port", "Anschluss");
        Put(map, "PrintersNoJobs", "No jobs in the queue.", "Ve frontě nejsou žádné úlohy.", "Keine Aufträge in der Warteschlange.");
        Put(map, "PrintersJobId", "Job ID", "ID úlohy", "Auftrags-ID");
        Put(map, "PrintersJobPages", "Pages", "Strany", "Seiten");
        Put(map, "PrintersJobSubmitted", "Submitted", "Odesláno", "Eingereicht");
        Put(map, "PrintersJobsIncomplete", "Queue enumeration is incomplete; listed jobs may be partial, and an empty list does not confirm an empty queue.", "Procházení fronty není úplné; uvedené úlohy mohou být jen částí fronty a prázdný seznam nepotvrzuje prázdnou frontu.", "Die Warteschlangenerfassung ist unvollständig; angezeigte Aufträge können nur einen Teil darstellen, und eine leere Liste bestätigt keine leere Warteschlange.");
        Put(map, "PrintersJobsStale", "Showing the last captured queue snapshot; it may be stale.", "Zobrazuje se poslední zaznamenaný stav fronty; může být zastaralý.", "Es wird der letzte erfasste Warteschlangenstand angezeigt; er kann veraltet sein.");
        Put(map, "PrintersJobsShowingFirst", "Showing {0} of {1} jobs.", "Zobrazeno {0} z {1} úloh.", "{0} von {1} Aufträgen werden angezeigt.");
        Put(map, "PrintersNoEntries", "No printer entries are present in this snapshot.", "V tomto snímku nejsou žádné položky tiskáren.", "In dieser Momentaufnahme sind keine Druckereinträge vorhanden.");
    }
}
