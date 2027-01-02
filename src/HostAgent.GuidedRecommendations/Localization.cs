using System.Globalization;

namespace HostAgent.GuidedRecommendations;

public static class GuidedTextCatalog
{
    private static readonly IReadOnlyDictionary<string, LocalizedText> Entries =
        new Dictionary<string, LocalizedText>(StringComparer.Ordinal)
        {
            ["app.title"] = Text(
                "Centrum doporučených postupů",
                "Guided Recommendations Center",
                "Zentrum für geführte Empfehlungen"),
            ["app.subtitle"] = Text(
                "Samostatný náhled připravenosti tras pro již vydaná doporučení. Pouze prohlížení, syntetická data.",
                "Standalone route-readiness preview for already-emitted recommendations. Inspection only, synthetic data.",
                "Eigenständige Routenbereitschaftsvorschau für bereits ausgegebene Empfehlungen. Nur Ansicht, synthetische Daten."),
            ["language.label"] = Text("Jazyk", "Language", "Sprache"),
            ["language.cs"] = Text("Čeština", "Čeština", "Čeština"),
            ["language.en"] = Text("English", "English", "English"),
            ["language.de"] = Text("Deutsch", "Deutsch", "Deutsch"),
            ["scenarios.heading"] = Text("Ukázkové scénáře", "Example scenarios", "Beispielszenarien"),
            ["recommendations.heading"] = Text("Doporučení", "Recommendations", "Empfehlungen"),
            ["details.heading"] = Text("Náhled navigace", "Navigation preview", "Navigationsvorschau"),
            ["empty.heading"] = Text("Žádná doporučení", "No recommendations", "Keine Empfehlungen"),
            ["empty.body"] = Text(
                "Tento syntetický scénář neobsahuje žádná doporučení. Prázdný stav není důkazem zdravého systému.",
                "This synthetic scenario contains no recommendations. An empty state is not proof of a healthy system.",
                "Dieses synthetische Szenario enthält keine Empfehlungen. Ein leerer Zustand ist kein Nachweis für ein gesundes System."),
            ["noSelection"] = Text(
                "Vyberte doporučení pro zobrazení náhledu.",
                "Select a recommendation to preview it.",
                "Wählen Sie eine Empfehlung aus, um eine Vorschau anzuzeigen."),
            ["status.Ready"] = Text(
                "Navigační náhled je svázán s cílem {0}. Jde pouze o prohlížení; žádná změna se neprovádí.",
                "Navigation preview is bound to target {0}. This is inspection only; no change is made.",
                "Die Navigationsvorschau ist an das Ziel {0} gebunden. Es handelt sich nur um eine Ansicht; es wird nichts geändert."),
            ["status.UnsupportedCode"] = Text(
                "Tento kód doporučení není v seznamu povolených tras. Navigace se odmítá.",
                "This recommendation code is not in the route allowlist. Navigation is refused.",
                "Dieser Empfehlungscode steht nicht auf der Routen-Zulassungsliste. Die Navigation wird abgelehnt."),
            ["status.RouteMissing"] = Text(
                "Pro toto doporučení není svázán žádný typovaný cíl. Navigace se odmítá.",
                "No typed destination is bound for this recommendation. Navigation is refused.",
                "Für diese Empfehlung ist kein typisiertes Ziel gebunden. Die Navigation wird abgelehnt."),
            ["status.RouteUnavailable"] = Text(
                "Cíl není v aktuálním stavu produktu dostupný. Navigace se odmítá.",
                "The destination is unavailable in the current product state. Navigation is refused.",
                "Das Ziel ist im aktuellen Produktzustand nicht verfügbar. Die Navigation wird abgelehnt."),
            ["status.RouteUnknown"] = Text(
                "Dostupnost cíle není známá. Navigace se odmítá.",
                "Destination readiness is unknown. Navigation is refused.",
                "Die Zielbereitschaft ist unbekannt. Die Navigation wird abgelehnt."),
            ["status.TargetMismatch"] = Text(
                "Cíl neodpovídá typovanému kódu doporučení. Navigace se odmítá.",
                "The destination does not match the recommendation's typed code. Navigation is refused.",
                "Das Ziel passt nicht zum typisierten Empfehlungscode. Die Navigation wird abgelehnt."),
            ["status.EvidenceStale"] = Text(
                "Důkazy jsou zastaralé. Před navigací obnovte měření. Navigace se odmítá.",
                "The evidence is stale. Refresh measurements before navigating. Navigation is refused.",
                "Die Nachweise sind veraltet. Aktualisieren Sie die Messungen vor der Navigation. Die Navigation wird abgelehnt."),
            ["status.EvidencePartial"] = Text(
                "Důkazy jsou neúplné. Před navigací doplňte požadované důkazy. Navigace se odmítá.",
                "The evidence is partial. Complete the required evidence before navigating. Navigation is refused.",
                "Die Nachweise sind unvollständig. Vervollständigen Sie die erforderlichen Nachweise vor der Navigation. Die Navigation wird abgelehnt."),
            ["status.EvidenceDenied"] = Text(
                "Přístup k požadovaným důkazům byl odepřen. Navigace se odmítá.",
                "Access to the required evidence was denied. Navigation is refused.",
                "Der Zugriff auf die erforderlichen Nachweise wurde verweigert. Die Navigation wird abgelehnt."),
            ["label.title"] = Text("Název", "Title", "Titel"),
            ["label.code"] = Text("Kód", "Code", "Code"),
            ["label.declaredAction"] = Text("Deklarovaná akce", "Declared action", "Deklarierte Aktion"),
            ["label.target"] = Text("Typovaný cíl", "Typed target", "Typisiertes Ziel"),
            ["label.boundRoute"] = Text("Svázaná trasa", "Bound route", "Gebundene Route"),
            ["label.status"] = Text("Stav", "Status", "Status"),
            ["label.severity"] = Text("Závažnost", "Severity", "Schweregrad"),
            ["label.evidence"] = Text("Stav důkazů", "Evidence state", "Nachweisstatus"),
            ["label.intent"] = Text("Záměr", "Intent", "Absicht"),
            ["label.gate"] = Text("Změny vyžadují", "Changes require", "Änderungen erfordern"),
            ["label.routeAvailability"] = Text("Dostupnost trasy", "Route availability", "Routenverfügbarkeit"),
            ["label.observedFacts"] = Text("Zjištěná fakta", "Observed facts", "Beobachtete Fakten"),
            ["label.inferredCause"] = Text("Odvozená příčina (neověřená)", "Inferred cause (unconfirmed)", "Abgeleitete Ursache (unbestätigt)"),
            ["label.possibleBenefit"] = Text("Možný přínos", "Possible benefit", "Möglicher Nutzen"),
            ["label.impact"] = Text("Dopad", "Impact", "Auswirkung"),
            ["label.risk"] = Text("Riziko", "Risk", "Risiko"),
            ["label.nextStep"] = Text("Další krok", "Next step", "Nächster Schritt"),
            ["label.simulatedAt"] = Text("Simulovaný čas", "Simulated time", "Simulierte Zeit"),
            ["label.repairPerformed"] = Text("Provedena oprava", "Repair performed", "Reparatur durchgeführt"),
            ["label.productActionExecuted"] = Text("Provedena produktová akce", "Product action executed", "Produktaktion ausgeführt"),
            ["value.notBound"] = Text("Není svázáno", "Not bound", "Nicht gebunden"),
            ["value.none"] = Text("Žádné", "None", "Keine"),
            ["value.no"] = Text("Ne", "No", "Nein"),
            ["value.yes"] = Text("Ano", "Yes", "Ja"),
            ["intent.inspectOnly"] = Text("Pouze prohlížení", "Inspection only", "Nur Ansicht"),
            ["gate.existingRequired"] = Text(
                "Stávající produktové brány a potvrzení",
                "Existing product gates and confirmation",
                "Bestehende Produktprüfungen und Bestätigung"),
            ["button.simulate"] = Text("_Simulovat navigaci", "_Simulate navigation", "Navigation _simulieren"),
            ["button.reset"] = Text("_Vymazat potvrzení", "_Clear receipt", "Beleg _löschen"),
            ["hint.simulateReady"] = Text(
                "Tlačítko pouze simuluje navigaci v tomto demu. Nespustí nastavení Windows, aplikace ani příkazy.",
                "The button only simulates navigation in this demo. It does not launch Windows settings, apps or commands.",
                "Die Schaltfläche simuliert nur die Navigation in dieser Demo. Sie startet weder Windows-Einstellungen noch Apps oder Befehle."),
            ["hint.simulateRefused"] = Text(
                "Akce je odmítnuta. Důvod je uveden ve stavu výše.",
                "The action is refused. The reason is shown in the status above.",
                "Die Aktion wird abgelehnt. Der Grund steht im Status oben."),
            ["receipt.heading"] = Text("Potvrzení simulované navigace", "Simulated navigation receipt", "Beleg der simulierten Navigation"),
            ["receipt.target"] = Text("Cíl: {0}", "Target: {0}", "Ziel: {0}"),
            ["receipt.status"] = Text("Stav: {0}", "Status: {0}", "Status: {0}"),
            ["receipt.time"] = Text("Simulováno: {0}", "Simulated: {0}", "Simuliert: {0}"),
            ["receipt.repair"] = Text("Provedena oprava: {0}", "Repair performed: {0}", "Reparatur durchgeführt: {0}"),
            ["receipt.productAction"] = Text("Provedena produktová akce: {0}", "Product action executed: {0}", "Produktaktion ausgeführt: {0}"),
            ["receipt.safety"] = Text(
                "Pouze prohlížení. Nebyla provedena oprava ani produktová akce; nebylo spuštěno nastavení Windows, aplikace, příkaz, skript ani síťová nebo souborová operace.",
                "Inspection only. No repair or product action was performed; no Windows settings, app, command, script, network or file operation was launched.",
                "Nur Ansicht. Es wurde keine Reparatur und keine Produktaktion durchgeführt; es wurden weder Windows-Einstellungen noch Apps, Befehle, Skripte oder Netzwerk- bzw. Dateioperationen gestartet."),
            ["severity.Info"] = Text("Informace", "Info", "Information"),
            ["severity.Warning"] = Text("Varování", "Warning", "Warnung"),
            ["severity.Critical"] = Text("Kritická", "Critical", "Kritisch"),
            ["evidence.Current"] = Text("Aktuální", "Current", "Aktuell"),
            ["evidence.Stale"] = Text("Zastaralé", "Stale", "Veraltet"),
            ["evidence.Partial"] = Text("Neúplné", "Partial", "Unvollständig"),
            ["evidence.Denied"] = Text("Odepřené", "Denied", "Verweigert"),
            ["route.Present"] = Text("Dostupná", "Present", "Verfügbar"),
            ["route.Unavailable"] = Text("Nedostupná", "Unavailable", "Nicht verfügbar"),
            ["route.Unknown"] = Text("Neznámá", "Unknown", "Unbekannt"),
            ["routeKind.Startup"] = Text("Po spuštění", "Startup", "Autostart"),
            ["routeKind.Apps"] = Text("Aplikace", "Apps", "Apps"),
            ["routeKind.Storage"] = Text("Úložiště", "Storage", "Speicher"),
            ["routeKind.Investigate"] = Text("Vyšetřit", "Investigate", "Untersuchen"),
            ["action.None"] = Text("Žádná", "None", "Keine"),
            ["action.Storage"] = Text("Úložiště", "Storage", "Speicher"),
            ["action.Apps"] = Text("Aplikace", "Apps", "Apps"),
            ["action.Startup"] = Text("Po spuštění", "Startup", "Autostart"),
            ["action.Investigate"] = Text("Vyšetřit", "Investigate", "Untersuchen"),
            ["footer.simulation"] = Text(
                "Demo pouze simuluje navigaci v procesu. Nespouští nastavení Windows, aplikace, příkazy, skripty, opravy, síťové ani souborové akce.",
                "Demo only: simulates in-process navigation. It does not launch Windows settings, apps, commands, scripts, repairs, network or file actions.",
                "Nur Demo: simuliert Navigation im Prozess. Es startet keine Windows-Einstellungen, Apps, Befehle, Skripte, Reparaturen, Netzwerk- oder Dateiaktionen."),
            ["narrative.sustained_cpu.title"] = Text(
                "Prověřit dlouhodobé vytížení CPU",
                "Investigate sustained CPU utilization",
                "Anhaltende CPU-Auslastung untersuchen"),
            ["narrative.sustained_cpu.observed"] = Text(
                "Syntetická měření ukazují CPU alespoň 90 % po dobu nejméně 4 minut v posledních 6 minutách.",
                "Synthetic measurements show CPU at least 90 % for at least 4 minutes within the last 6 minutes.",
                "Synthetische Messungen zeigen mindestens 90 % CPU für mindestens 4 Minuten in den letzten 6 Minuten."),
            ["narrative.sustained_cpu.cause"] = Text(
                "Příčina není určena. Položky po spuštění mohou být oblastí k prohlédnutí, ale důkaz neoznačuje konkrétního viníka.",
                "The cause is not determined. Startup items may be an area to inspect, but the evidence does not identify a culprit.",
                "Die Ursache ist nicht bestimmt. Autostarteinträge können ein Prüfbereich sein, die Nachweise benennen aber keinen Verursacher."),
            ["narrative.sustained_cpu.benefit"] = Text(
                "Prohlédnutí položek po spuštění může pomoci najít možné přispěvatele; přínos není zaručen a musí se měřit.",
                "Reviewing startup items may help identify possible contributors; the benefit is not guaranteed and must be measured.",
                "Die Prüfung von Autostarteinträgen kann mögliche Mitverursacher zeigen; der Nutzen ist nicht garantiert und muss gemessen werden."),
            ["narrative.sustained_cpu.impact"] = Text(
                "Změna konfigurace po spuštění může oddálit synchronizaci nebo jiné funkce aplikací.",
                "Changing startup configuration may delay synchronization or other app features.",
                "Eine Änderung der Autostartkonfiguration kann die Synchronisierung oder andere App-Funktionen verzögern."),
            ["narrative.sustained_cpu.risk"] = Text(
                "Prohlížení je pouze pro čtení; každá pozdější změna vyžaduje stávající produktové brány, potvrzení a možnost vrácení.",
                "Inspection is read-only; any later change requires existing product gates, confirmation and rollback.",
                "Die Ansicht ist schreibgeschützt; jede spätere Änderung erfordert bestehende Produktprüfungen, Bestätigung und Rücknahme."),
            ["narrative.sustained_cpu.next"] = Text(
                "Otevřete pohled Po spuštění pouze pro prohlédnutí položek; tato navigace nic nemění.",
                "Open the read-only Startup view to inspect entries; this navigation changes nothing.",
                "Öffnen Sie die schreibgeschützte Autostartansicht zur Prüfung; diese Navigation ändert nichts."),
            ["narrative.sustained_memory.title"] = Text(
                "Prověřit tlak na paměť",
                "Investigate memory pressure",
                "Speicherdruck untersuchen"),
            ["narrative.sustained_memory.observed"] = Text(
                "Syntetická měření ukazují RAM alespoň 90 % po dobu nejméně 4 minut v posledních 6 minutách.",
                "Synthetic measurements show RAM at least 90 % for at least 4 minutes within the last 6 minutes.",
                "Synthetische Messungen zeigen mindestens 90 % RAM für mindestens 4 Minuten in den letzten 6 Minuten."),
            ["narrative.sustained_memory.cause"] = Text(
                "Příčina není určena. Seznam aplikací může pomoci prohlédnout spotřebu paměti, ale neidentifikuje viníka.",
                "The cause is not determined. The app list may help review memory use, but it does not identify a culprit.",
                "Die Ursache ist nicht bestimmt. Die App-Liste kann die Speichernutzung prüfen, benennt aber keinen Verursacher."),
            ["narrative.sustained_memory.benefit"] = Text(
                "Prohlédnutí aplikací může pomoci rozhodnout o dalším kroku; uvolnění paměti není zaručeno.",
                "Reviewing apps may help decide the next step; freeing memory is not guaranteed.",
                "Die Prüfung der Apps kann den nächsten Schritt erleichtern; freier Speicher ist nicht garantiert."),
            ["narrative.sustained_memory.impact"] = Text(
                "Odinstalace není nutná jako první krok; nejprve prohlédněte využití aplikací.",
                "Uninstalling is not required first; review app usage on the dashboard first.",
                "Eine Deinstallation ist nicht der erste Schritt; prüfen Sie zuerst die App-Nutzung."),
            ["narrative.sustained_memory.risk"] = Text(
                "Zavření aplikace může ztratit neuloženou práci; pozdější změny vyžadují stávající produktové brány.",
                "Closing an app may lose unsaved work; later changes require existing product gates.",
                "Das Schließen einer App kann ungespeicherte Arbeit verlieren; spätere Änderungen erfordern bestehende Produktprüfungen."),
            ["narrative.sustained_memory.next"] = Text(
                "Otevřete pohled Aplikace pouze pro prohlédnutí využití; tato navigace aplikace nezavírá.",
                "Open the Apps view to inspect usage only; this navigation does not close apps.",
                "Öffnen Sie die Apps-Ansicht nur zur Prüfung; diese Navigation schließt keine Apps."),
            ["narrative.disk_space.title"] = Text(
                "Prověřit místo na disku {0}",
                "Check space on disk {0}",
                "Speicherplatz auf Datenträger {0} prüfen"),
            ["narrative.disk_space.observed"] = Text(
                "Syntetický svazek {0} hlásí nízké volné místo. Nejde o skutečná data tohoto počítače.",
                "Synthetic volume {0} reports low free space. This is not real data from this computer.",
                "Synthetisches Volume {0} meldet wenig freien Speicher. Dies sind keine echten Daten dieses Computers."),
            ["narrative.disk_space.cause"] = Text(
                "Příčina nízkého volného místa není určena a žádné soubory nejsou označeny jako bezpečné ke smazání.",
                "The cause of low free space is not determined and no files are identified as safe to delete.",
                "Die Ursache des geringen freien Speichers ist nicht bestimmt und keine Dateien sind als sicher löschbar markiert."),
            ["narrative.disk_space.benefit"] = Text(
                "Prohlédnutí kandidátů může pomoci uvolnit místo; odhad zrychlení není k dispozici.",
                "Reviewing candidates may help free space; no speed improvement estimate is available.",
                "Die Prüfung von Kandidaten kann Speicher freigeben; eine Schätzung der Beschleunigung ist nicht verfügbar."),
            ["narrative.disk_space.impact"] = Text(
                "Odstranění souborů může být nevratné; osobní soubory nejsou automaticky mazány.",
                "Deleting files may be irreversible; personal files are not deleted automatically.",
                "Das Löschen von Dateien kann unwiderruflich sein; persönliche Dateien werden nicht automatisch gelöscht."),
            ["narrative.disk_space.risk"] = Text(
                "Každý výběr ke smazání vyžaduje kontrolu a potvrzení; prohlížení je pouze pro čtení.",
                "Every deletion selection requires review and confirmation; inspection is read-only.",
                "Jede Löschauswahl erfordert Prüfung und Bestätigung; die Ansicht ist schreibgeschützt."),
            ["narrative.disk_space.next"] = Text(
                "Otevřete Úložiště pro svazek {0} pouze pro prohlédnutí kandidátů; tato navigace nic nemaže.",
                "Open Storage for volume {0} to inspect candidates only; this navigation deletes nothing.",
                "Öffnen Sie Speicher für Volume {0} nur zur Prüfung; diese Navigation löscht nichts."),
            ["narrative.analyze_crash.title"] = Text(
                "Prověřit příčinu pádu Windows",
                "Investigate the cause of a Windows crash",
                "Ursache eines Windows-Absturzes untersuchen"),
            ["narrative.analyze_crash.observed"] = Text(
                "Syntetický incident pádu obsahuje kód zastavení. Skóre klasifikace není určením vadného ovladače.",
                "A synthetic crash incident contains a stop code. The classification score is not a faulty-driver identification.",
                "Ein synthetischer Absturzvorfall enthält einen Stoppcode. Die Klassifizierungspunktzahl benennt keinen fehlerhaften Treiber."),
            ["narrative.analyze_crash.cause"] = Text(
                "Kořenová příčina není určena. Klasifikace kódu zastavení neoznačuje konkrétní ovladač.",
                "The root cause is not determined. The stop-code classification does not identify a specific driver.",
                "Die Ursache ist nicht bestimmt. Die Stoppcode-Klassifizierung benennt keinen bestimmten Treiber."),
            ["narrative.analyze_crash.benefit"] = Text(
                "Porovnání událostí WER s uloženým výpisem může pomoci zúžit příčinu pádu.",
                "Comparing WER events with the saved dump may help narrow down the cause of the crash.",
                "Der Vergleich von WER-Ereignissen mit dem gespeicherten Speicherabbild kann die Ursache eingrenzen."),
            ["narrative.analyze_crash.impact"] = Text(
                "Změna ovladače není nabízena ani prováděna.",
                "No driver change is offered or performed.",
                "Es wird keine Treiberänderung angeboten oder durchgeführt."),
            ["narrative.analyze_crash.risk"] = Text(
                "Vyšetření je pouze pro čtení a nemění Windows.",
                "Investigation is read-only and does not change Windows.",
                "Die Untersuchung ist schreibgeschützt und ändert Windows nicht."),
            ["narrative.analyze_crash.next"] = Text(
                "Otevřete Vyšetřit pro svázaný incident; tato navigace neprovádí opravu ani změnu ovladače.",
                "Open Investigate for the bound incident; this navigation performs no repair or driver change.",
                "Öffnen Sie Untersuchen für den gebundenen Vorfall; diese Navigation führt keine Reparatur oder Treiberänderung aus."),
            ["narrative.inspect_service_failure.title"] = Text(
                "Prověřit zaznamenanou událost služby",
                "Investigate recorded service event",
                "Aufgezeichnetes Dienstereignis untersuchen"),
            ["narrative.inspect_service_failure.observed"] = Text(
                "Záznam popisuje zastavení nebo neočekávané ukončení služby. Její aktuální stav z něj nelze určit.",
                "The record describes a stopped service or unexpected service termination. Its current state is not established by this record.",
                "Der Eintrag beschreibt einen gestoppten Dienst oder ein unerwartetes Dienstende. Sein aktueller Zustand ist daraus nicht ableitbar."),
            ["narrative.inspect_service_failure.cause"] = Text(
                "Příčina není určena.",
                "The cause is not established.",
                "Die Ursache ist nicht festgestellt."),
            ["narrative.inspect_service_failure.benefit"] = Text(
                "Kontrola uložených důkazů může pomoci objasnit událost.",
                "Reviewing saved evidence may help clarify the event.",
                "Die Prüfung gespeicherter Nachweise kann das Ereignis klären."),
            ["narrative.inspect_service_failure.impact"] = Text(
                "Toto doporučení nenabízí spuštění služby ani změnu nastavení.",
                "This recommendation does not offer a service start or settings change.",
                "Diese Empfehlung bietet weder einen Dienststart noch eine Einstellungsänderung an."),
            ["narrative.inspect_service_failure.risk"] = Text(
                "Prohlížení důkazů je pouze pro čtení a nemění Windows.",
                "Reviewing evidence is read-only and does not change Windows.",
                "Die Prüfung der Nachweise ist schreibgeschützt und ändert Windows nicht."),
            ["narrative.inspect_service_failure.next"] = Text(
                "Prohlédněte uložené důkazy tohoto incidentu. Tím se neprovádí oprava.",
                "Review the saved evidence for this incident. This performs no repair.",
                "Prüfen Sie die gespeicherten Nachweise dieses Vorfalls. Es wird keine Reparatur durchgeführt."),
            ["narrative.unsupported.title"] = Text(
                "Nepodporované doporučení",
                "Unsupported recommendation",
                "Nicht unterstützte Empfehlung"),
            ["narrative.unsupported.observed"] = Text(
                "Byl předán kód doporučení, který není v seznamu povolených kódů.",
                "A recommendation code outside the allowlist was supplied.",
                "Es wurde ein Empfehlungscode außerhalb der Zulassungsliste übergeben."),
            ["narrative.unsupported.cause"] = Text(
                "Příčina není odvozena. Neznámý kód se nepřekládá na odhadovanou trasu.",
                "No cause is inferred. An unknown code is not mapped to a guessed route.",
                "Es wird keine Ursache abgeleitet. Ein unbekannter Code wird keiner geratenen Route zugeordnet."),
            ["narrative.unsupported.benefit"] = Text(
                "Žádný přínos není slibován, protože navigace je odmítnuta.",
                "No benefit is promised because navigation is refused.",
                "Es wird kein Nutzen versprochen, da die Navigation abgelehnt wird."),
            ["narrative.unsupported.impact"] = Text(
                "Žádná změna ani navigace se neprovádí.",
                "No change or navigation is performed.",
                "Es wird keine Änderung und keine Navigation durchgeführt."),
            ["narrative.unsupported.risk"] = Text(
                "Odmítnutí je bezpečné výchozí chování; žádná akce se nespouští.",
                "Refusal is the safe default; no action is started.",
                "Die Ablehnung ist das sichere Standardverhalten; es wird keine Aktion gestartet."),
            ["narrative.unsupported.next"] = Text(
                "Doplňte mapování kódu a typovaný cíl v budoucím adaptéru; tento návrh zůstává pouze pro čtení.",
                "Add the code mapping and typed target in a future adapter; this preview remains read-only.",
                "Ergänzen Sie Codezuordnung und typisiertes Ziel in einem künftigen Adapter; diese Vorschau bleibt schreibgeschützt."),
            ["scenario.full.title"] = Text("Úplný příklad", "Full example", "Vollständiges Beispiel"),
            ["scenario.full.description"] = Text(
                "Všechny známé kódy, aktuální důkazy a dostupné trasy.",
                "All known codes, current evidence and available routes.",
                "Alle bekannten Codes, aktuelle Nachweise und verfügbare Routen."),
            ["scenario.empty.title"] = Text("Prázdný seznam", "Empty list", "Leere Liste"),
            ["scenario.empty.description"] = Text(
                "Žádná doporučení; prázdný stav není důkazem zdraví.",
                "No recommendations; an empty state is not proof of health.",
                "Keine Empfehlungen; ein leerer Zustand ist kein Gesundheitsnachweis."),
            ["scenario.partial.title"] = Text("Neúplné důkazy a chybějící trasa", "Partial evidence and missing route", "Unvollständige Nachweise und fehlende Route"),
            ["scenario.partial.description"] = Text(
                "Neúplné důkazy a doporučení bez typovaného cíle.",
                "Partial evidence and a recommendation without a typed target.",
                "Unvollständige Nachweise und eine Empfehlung ohne typisiertes Ziel."),
            ["scenario.unknown.title"] = Text("Neznámá dostupnost trasy", "Unknown route readiness", "Unbekannte Routenbereitschaft"),
            ["scenario.unknown.description"] = Text(
                "Poskytovatel označuje trasu jako neznámou.",
                "The provider marks the route as unknown.",
                "Der Anbieter markiert die Route als unbekannt."),
            ["scenario.unavailable.title"] = Text("Nedostupná trasa", "Unavailable route", "Nicht verfügbare Route"),
            ["scenario.unavailable.description"] = Text(
                "Cíl je v aktuálním stavu produktu nedostupný.",
                "The destination is unavailable in the current product state.",
                "Das Ziel ist im aktuellen Produktzustand nicht verfügbar."),
            ["scenario.mismatch.title"] = Text("Nesoulad cíle", "Target mismatch", "Zielkonflikt"),
            ["scenario.mismatch.description"] = Text(
                "Kód svazku Q: je svázán s cílem svazku T:.",
                "The Q: volume code is bound to the T: volume target.",
                "Der Volume-Code Q: ist an das Volume-Ziel T: gebunden."),
            ["scenario.unsupported.title"] = Text("Nepodporovaný kód", "Unsupported code", "Nicht unterstützter Code"),
            ["scenario.unsupported.description"] = Text(
                "Kód mimo seznam povolených kódů se odmítá.",
                "A code outside the allowlist is refused.",
                "Ein Code außerhalb der Zulassungsliste wird abgelehnt."),
            ["scenario.stale.title"] = Text("Zastaralé důkazy", "Stale evidence", "Veraltete Nachweise"),
            ["scenario.stale.description"] = Text(
                "Doporučení existuje, ale důkazy vyžadují obnovení.",
                "The recommendation exists, but its evidence requires refresh.",
                "Die Empfehlung existiert, aber ihre Nachweise müssen aktualisiert werden."),
            ["scenario.denied.title"] = Text("Odepřené důkazy", "Denied evidence", "Verweigerte Nachweise"),
            ["scenario.denied.description"] = Text(
                "Přístup k požadovaným důkazům byl odepřen.",
                "Access to the required evidence was denied.",
                "Der Zugriff auf die erforderlichen Nachweise wurde verweigert."),
            ["live.subtitle"] = Text(
                "Doporučení pouze pro čtení z uloženého snímku přehledu. Pouze zobrazení; neprovádí se navigace ani žádná změna.",
                "Read-only recommendations from the cached dashboard snapshot. Display only; no navigation or change is performed.",
                "Nur-Lese-Empfehlungen aus dem zwischengespeicherten Dashboard-Snapshot. Nur Anzeige; es wird weder navigiert noch etwas geändert."),
            ["live.details.heading"] = Text(
                "Podrobnosti doporučení",
                "Recommendation details",
                "Empfehlungsdetails"),
            ["live.footer"] = Text(
                "Pouze pro čtení z uloženého snímku přehledu. Nespouští navigaci, nastavení Windows, aplikace, příkazy, skripty, opravy, síťové ani souborové akce.",
                "Read-only view of the cached dashboard snapshot. It does not launch navigation, Windows settings, apps, commands, scripts, repairs, network or file actions.",
                "Nur-Lese-Ansicht des zwischengespeicherten Dashboard-Snapshots. Es werden weder Navigation noch Windows-Einstellungen, Apps, Befehle, Skripte, Reparaturen, Netzwerk- oder Dateiaktionen gestartet."),
            ["live.displayOnly"] = Text(
                "Pouze zobrazení. Dostupnost trasy je neznámá; neprovádí se navigace ani žádná změna.",
                "Display only. Route availability is unknown; no navigation or change is performed.",
                "Nur Anzeige. Die Routenverfügbarkeit ist unbekannt; es wird weder navigiert noch etwas geändert."),
            ["live.snapshotSummary"] = Text(
                "Snímek {0} · Vyhodnoceno {1} · Aktuálnost: {2}",
                "Snapshot {0} · Evaluated {1} · Freshness: {2}",
                "Aufnahme {0} · Ausgewertet {1} · Aktualität: {2}"),
            ["live.freshness.current"] = Text("Aktuální", "Current", "Aktuell"),
            ["live.freshness.stale"] = Text("Zastaralé", "Stale", "Veraltet"),
            ["live.freshness.degraded"] = Text("Snížená kvalita", "Degraded", "Beeinträchtigt"),
            ["live.freshness.unavailable"] = Text("Nedostupné", "Unavailable", "Nicht verfügbar"),
            ["live.state.missing"] = Text(
                "Uložený snímek přehledu není k dispozici. Nezobrazují se žádná doporučení.",
                "No cached dashboard snapshot is available. No recommendations are shown.",
                "Kein zwischengespeicherter Dashboard-Snapshot verfügbar. Es werden keine Empfehlungen angezeigt."),
            ["live.state.stale"] = Text(
                "Uložený snímek přehledu je zastaralý. Nezobrazují se žádná doporučení; obnovte přehled.",
                "The cached dashboard snapshot is stale. No recommendations are shown; refresh the dashboard.",
                "Der zwischengespeicherte Dashboard-Snapshot ist veraltet. Es werden keine Empfehlungen angezeigt; aktualisieren Sie das Dashboard."),
            ["live.state.degraded"] = Text(
                "Uložený snímek přehledu je ve snížené kvalitě. Nezobrazují se žádná doporučení.",
                "The cached dashboard snapshot is degraded. No recommendations are shown.",
                "Der zwischengespeicherte Dashboard-Snapshot ist beeinträchtigt. Es werden keine Empfehlungen angezeigt."),
            ["live.state.rejected"] = Text(
                "Důkazy doporučení se nepodařilo ověřit proti uloženému snímku. Nezobrazují se žádná doporučení.",
                "Recommendation evidence could not be verified against the cached snapshot. No recommendations are shown.",
                "Die Empfehlungsnachweise konnten nicht gegen den zwischengespeicherten Snapshot verifiziert werden. Es werden keine Empfehlungen angezeigt."),
            ["live.state.empty"] = Text(
                "Dostupné důkazy a podporovaná pravidla neodůvodňují doporučení. To nedokládá zdravý systém.",
                "The available evidence and supported rules do not justify a recommendation. This does not establish a healthy system.",
                "Die verfügbaren Nachweise und unterstützten Regeln rechtfertigen keine Empfehlung. Das belegt kein gesundes System.")
        };

    public static IReadOnlyDictionary<string, LocalizedText> All => Entries;

    public static LocalizedText Get(string key)
        => Entries.TryGetValue(key, out var value)
            ? value
            : throw new KeyNotFoundException("Unknown guided recommendation text key.");

    public static string Text(GuidedLanguage language, string key) => Get(key).For(language);

    public static string Format(GuidedLanguage language, string key, params object?[] arguments)
        => string.Format(CultureFor(language), Text(language, key), arguments);

    public static CultureInfo CultureFor(GuidedLanguage language) => language switch
    {
        GuidedLanguage.Czech => CultureInfo.GetCultureInfo("cs-CZ"),
        GuidedLanguage.English => CultureInfo.GetCultureInfo("en"),
        GuidedLanguage.German => CultureInfo.GetCultureInfo("de"),
        _ => throw new ArgumentOutOfRangeException(nameof(language))
    };

    private static LocalizedText Text(string czech, string english, string german)
        => new(czech, english, german);
}

public static class GuidedRecommendationLocalizer
{
    public static string StatusLabel(NavigationStatus status, GuidedLanguage language)
        => status switch
        {
            NavigationStatus.Ready => GuidedTextCatalog.Text(language, "status.Ready"),
            NavigationStatus.UnsupportedCode => GuidedTextCatalog.Text(language, "status.UnsupportedCode"),
            NavigationStatus.RouteMissing => GuidedTextCatalog.Text(language, "status.RouteMissing"),
            NavigationStatus.RouteUnavailable => GuidedTextCatalog.Text(language, "status.RouteUnavailable"),
            NavigationStatus.RouteUnknown => GuidedTextCatalog.Text(language, "status.RouteUnknown"),
            NavigationStatus.TargetMismatch => GuidedTextCatalog.Text(language, "status.TargetMismatch"),
            NavigationStatus.EvidenceStale => GuidedTextCatalog.Text(language, "status.EvidenceStale"),
            NavigationStatus.EvidencePartial => GuidedTextCatalog.Text(language, "status.EvidencePartial"),
            NavigationStatus.EvidenceDenied => GuidedTextCatalog.Text(language, "status.EvidenceDenied"),
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };

    public static string DescribeStatus(NavigationPreview preview, GuidedLanguage language)
    {
        ArgumentNullException.ThrowIfNull(preview);
        return preview.Status == NavigationStatus.Ready
            ? GuidedTextCatalog.Format(language, "status.Ready", preview.BoundRoute!.StableId)
            : StatusLabel(preview.Status, language);
    }

    public static string DescribeStatus(SimulatedNavigationReceipt receipt, GuidedLanguage language)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return receipt.Status == NavigationStatus.Ready
            ? GuidedTextCatalog.Format(language, "status.Ready", receipt.Target!.StableId)
            : StatusLabel(receipt.Status, language);
    }

    public static string Severity(RecommendationSeverity severity, GuidedLanguage language)
        => severity switch
        {
            RecommendationSeverity.Info => GuidedTextCatalog.Text(language, "severity.Info"),
            RecommendationSeverity.Warning => GuidedTextCatalog.Text(language, "severity.Warning"),
            RecommendationSeverity.Critical => GuidedTextCatalog.Text(language, "severity.Critical"),
            _ => throw new ArgumentOutOfRangeException(nameof(severity))
        };

    public static string Evidence(EvidenceState state, GuidedLanguage language)
        => state switch
        {
            EvidenceState.Current => GuidedTextCatalog.Text(language, "evidence.Current"),
            EvidenceState.Stale => GuidedTextCatalog.Text(language, "evidence.Stale"),
            EvidenceState.Partial => GuidedTextCatalog.Text(language, "evidence.Partial"),
            EvidenceState.Denied => GuidedTextCatalog.Text(language, "evidence.Denied"),
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };

    public static string RouteAvailability(RouteAvailability availability, GuidedLanguage language)
        => availability switch
        {
            global::HostAgent.GuidedRecommendations.RouteAvailability.Present => GuidedTextCatalog.Text(language, "route.Present"),
            global::HostAgent.GuidedRecommendations.RouteAvailability.Unavailable => GuidedTextCatalog.Text(language, "route.Unavailable"),
            global::HostAgent.GuidedRecommendations.RouteAvailability.Unknown => GuidedTextCatalog.Text(language, "route.Unknown"),
            _ => throw new ArgumentOutOfRangeException(nameof(availability))
        };

    public static string RouteKind(GuidedRouteKind kind, GuidedLanguage language)
        => kind switch
        {
            GuidedRouteKind.Startup => GuidedTextCatalog.Text(language, "routeKind.Startup"),
            GuidedRouteKind.Apps => GuidedTextCatalog.Text(language, "routeKind.Apps"),
            GuidedRouteKind.Storage => GuidedTextCatalog.Text(language, "routeKind.Storage"),
            GuidedRouteKind.Investigate => GuidedTextCatalog.Text(language, "routeKind.Investigate"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    public static string Action(GuidedAction action, GuidedLanguage language)
        => action switch
        {
            GuidedAction.None => GuidedTextCatalog.Text(language, "action.None"),
            GuidedAction.Storage => GuidedTextCatalog.Text(language, "action.Storage"),
            GuidedAction.Apps => GuidedTextCatalog.Text(language, "action.Apps"),
            GuidedAction.Startup => GuidedTextCatalog.Text(language, "action.Startup"),
            GuidedAction.Investigate => GuidedTextCatalog.Text(language, "action.Investigate"),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

    public static string NarrativeTitle(RecommendationCode code, GuidedLanguage language)
        => GuidedTextCatalog.Text(language, NarrativeKey(code.Kind, "title"));

    public static string ObservedFacts(RecommendationCode code, GuidedLanguage language, string? drive = null)
        => FormatNarrative(code, language, "observed", drive);

    public static string InferredCause(RecommendationCode code, GuidedLanguage language)
        => GuidedTextCatalog.Text(language, NarrativeKey(code.Kind, "cause"));

    public static string PossibleBenefit(RecommendationCode code, GuidedLanguage language)
        => GuidedTextCatalog.Text(language, NarrativeKey(code.Kind, "benefit"));

    public static string Impact(RecommendationCode code, GuidedLanguage language)
        => GuidedTextCatalog.Text(language, NarrativeKey(code.Kind, "impact"));

    public static string Risk(RecommendationCode code, GuidedLanguage language)
        => GuidedTextCatalog.Text(language, NarrativeKey(code.Kind, "risk"));

    public static string NextStep(RecommendationCode code, GuidedLanguage language, string? drive = null)
        => FormatNarrative(code, language, "next", drive);

    private static string FormatNarrative(RecommendationCode code, GuidedLanguage language, string suffix, string? drive)
    {
        ArgumentNullException.ThrowIfNull(code);
        var key = NarrativeKey(code.Kind, suffix);
        if (code.Kind == RecommendationCodeKind.DiskSpace && drive is not null)
            return GuidedTextCatalog.Format(language, key, drive);
        return GuidedTextCatalog.Text(language, key);
    }

    private static string NarrativeKey(RecommendationCodeKind kind, string suffix)
        => kind switch
        {
            RecommendationCodeKind.SustainedCpu => "narrative.sustained_cpu." + suffix,
            RecommendationCodeKind.SustainedMemory => "narrative.sustained_memory." + suffix,
            RecommendationCodeKind.DiskSpace => "narrative.disk_space." + suffix,
            RecommendationCodeKind.AnalyzeCrash => "narrative.analyze_crash." + suffix,
            RecommendationCodeKind.InspectServiceFailure => "narrative.inspect_service_failure." + suffix,
            RecommendationCodeKind.Unsupported => "narrative.unsupported." + suffix,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
}
