using System;
using System.Collections.Generic;
using System.Linq;
using HostAgent.AutomationCenter;

namespace HostAgent.Desktop;

internal static class AutomationMaintenanceHistoryText
{
    internal static string Format(AutomationMaintenanceSession session,AutomationLocalization language)
    {
        var cs=language.LanguageCode=="cs-CZ";var de=language.LanguageCode=="de";
        string T(string c,string e,string d)=>cs?c:de?d:e;
        string Status(AutomationMaintenanceStatus value)=>value switch
        {
            AutomationMaintenanceStatus.ReviewOpened=>T("Prohlídka otevřena","Review opened","Prüfung geöffnet"),
            AutomationMaintenanceStatus.PreviewReady=>T("Náhled připraven","Preview ready","Vorschau bereit"),
            AutomationMaintenanceStatus.PreviewUnavailable=>T("Náhled nedostupný","Preview unavailable","Vorschau nicht verfügbar"),
            AutomationMaintenanceStatus.ActionStarted=>T("Potvrzený přesun zahájen","Confirmed move started","Bestätigtes Verschieben gestartet"),
            AutomationMaintenanceStatus.Moved=>T("Přesun ověřen","Move verified","Verschieben bestätigt"),
            AutomationMaintenanceStatus.NoChange=>T("Nic nepřesunuto","Nothing moved","Nichts verschoben"),
            AutomationMaintenanceStatus.Blocked=>T("Akce odmítnuta","Action refused","Aktion verweigert"),
            AutomationMaintenanceStatus.NeedsReview=>T("Výsledek vyžaduje kontrolu","Outcome needs review","Ergebnis erfordert Prüfung"),
            _=>T("Prohlídka uzavřena bez akce","Review closed without action","Prüfung ohne Aktion geschlossen")
        };
        var lines=new List<string>
        {
            T("Historie údržby v této relaci (nejvýše 16 záznamů). Záznamy jednotlivých souborů zůstávají v karanténě.",
                "Maintenance history for this session (up to 16 records). Per-file receipts remain in quarantine.",
                "Wartungsverlauf dieser Sitzung (bis zu 16 Einträge). Einzeldateibelege bleiben in der Quarantäne."),
            T("Omezení: 3 prohlídky a 1 pokus o přesun za hodinu; prodleva 15 min po pokusu. Nic se neprovádí automaticky.",
                "Limits: 3 reviews and 1 move attempt per hour; 15-minute cooldown after an attempt. Nothing runs automatically.",
                "Grenzen: 3 Prüfungen und 1 Verschiebeversuch pro Stunde; 15 Minuten Wartezeit nach einem Versuch. Nichts läuft automatisch.")
        };
        if (session.NeedsReview)
            lines.Add(T("Další akce pravidla jsou zastaveny do konce relace. Zkontrolujte záznamy v samostatné údržbě.",
                "Further rule actions are stopped for this session. Review records in standalone maintenance.",
                "Weitere Regelaktionen sind für diese Sitzung gestoppt. Belege in der separaten Wartung prüfen."));
        foreach(var entry in session.History.Reverse())
        {
            var line=$"{entry.AtUtc.ToLocalTime().ToString("g",language.Culture)} · {entry.Volume} · {Status(entry.Status)}";
            if(entry.Status is AutomationMaintenanceStatus.Moved or AutomationMaintenanceStatus.NoChange or
                AutomationMaintenanceStatus.Blocked or AutomationMaintenanceStatus.NeedsReview)
            {
                line+=string.Format(language.Culture,T(" · přesunuto {0}, přeskočeno {1}, blokováno {2}, selhalo {3}, zrušeno {4}, neznámé {5}",
                    " · moved {0}, skipped {1}, blocked {2}, failed {3}, cancelled {4}, unknown {5}",
                    " · verschoben {0}, übersprungen {1}, blockiert {2}, fehlgeschlagen {3}, abgebrochen {4}, unbekannt {5}"),
                    entry.Moved,entry.Skipped,entry.Blocked,entry.Failed,entry.Cancelled,entry.Unknown);
                if(entry.ObservedFreeBytes is { } bytes&&entry.FreeSpaceMeasuredAtUtc is { } at)
                    line+=string.Format(language.Culture,T(" · pozorované volné místo {0:N0} B v {1:g} (nikoli uvolněné místo)",
                        " · observed free space {0:N0} B at {1:g} (not space freed)",
                        " · beobachteter freier Speicher {0:N0} B um {1:g} (nicht freigegebener Speicher)"),bytes,at.ToLocalTime());
            }
            lines.Add(line);
        }
        return string.Join(Environment.NewLine,lines);
    }
}
