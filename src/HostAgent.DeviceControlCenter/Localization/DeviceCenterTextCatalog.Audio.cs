namespace HostAgent.DeviceControlCenter.Localization;

internal static partial class DeviceCenterTextCatalog
{
    private static void AddAudio(Dictionary<string, LocalizedText> map)
    {
        Put(map, "AudioPlayback", "Playback", "Přehrávání", "Wiedergabe");
        Put(map, "AudioCapture", "Recording", "Nahrávání", "Aufnahme");
        Put(map, "AudioDefault", "Default", "Výchozí", "Standard");
        Put(map, "AudioDefaultOutput", "Default output", "Výchozí výstup", "Standardausgabe");
        Put(map, "AudioDefaultInput", "Default input", "Výchozí vstup", "Standardeingabe");
        Put(map, "AudioDefaultRoles", "Default roles", "Výchozí role", "Standardrollen");
        Put(map, "AudioRoleConsole", "Console", "Konzole", "Konsole");
        Put(map, "AudioRoleMultimedia", "Multimedia", "Multimédia", "Multimedia");
        Put(map, "AudioRoleCommunications", "Communications", "Komunikace", "Kommunikation");
        Put(map, "AudioVolume", "Volume", "Hlasitost", "Lautstärke");
        Put(map, "AudioVolumePercent", "{0}%", "{0} %", "{0} %");
        Put(map, "AudioMuted", "Muted", "Ztlumeno", "Stummgeschaltet");
        Put(map, "AudioMute", "Mute", "Ztlumit", "Stummschalten");
        Put(map, "AudioUnmute", "Unmute", "Zrušit ztlumení", "Stummschaltung aufheben");
        Put(map, "AudioConfirmMuteTarget", "Mute this output?\n\n{0}\nTarget: {1}", "Ztlumit tento výstup?\n\n{0}\nCíl: {1}", "Diese Ausgabe stummschalten?\n\n{0}\nZiel: {1}");
        Put(map, "AudioConfirmUnmuteTarget", "Unmute this output?\n\n{0}\nTarget: {1}", "Zrušit ztlumení tohoto výstupu?\n\n{0}\nCíl: {1}", "Stummschaltung dieser Ausgabe aufheben?\n\n{0}\nZiel: {1}");
        Put(map, "AudioConfirmVolumeTarget", "Set this output to {0}%?\n\n{1}\nTarget: {2}", "Nastavit tento výstup na {0} %?\n\n{1}\nCíl: {2}", "Diese Ausgabe auf {0} % setzen?\n\n{1}\nZiel: {2}");
        Put(map, "AudioConfirmMuteFriendly", "Mute this output?\n\n{0}", "Ztlumit tento výstup?\n\n{0}", "Diese Ausgabe stummschalten?\n\n{0}");
        Put(map, "AudioConfirmUnmuteFriendly", "Unmute this output?\n\n{0}", "Zrušit ztlumení tohoto výstupu?\n\n{0}", "Stummschaltung dieser Ausgabe aufheben?\n\n{0}");
        Put(map, "AudioConfirmVolumeFriendly", "Set this output to {0}%?\n\n{1}", "Nastavit tento výstup na {0} %?\n\n{1}", "Diese Ausgabe auf {0} % setzen?\n\n{1}");
        Put(map, "AudioTechnicalTarget", "{0}\nDevice ID: {1}", "{0}\nID zařízení: {1}", "{0}\nGeräte-ID: {1}");
        Put(map, "AudioNotMuted", "Not muted", "Neztlumeno", "Nicht stummgeschaltet");
        Put(map, "AudioChangeInProgress", "Applying audio change and checking the result…", "Provádění změny zvuku a ověřování výsledku…", "Audioänderung wird angewendet und das Ergebnis geprüft…");
        Put(map, "AudioSessions", "Active sessions", "Aktivní relace", "Aktive Sitzungen");
        Put(map, "AudioNoSessions", "No active application sessions.", "Žádné aktivní relace aplikací.", "Keine aktiven Anwendungssitzungen.");
        Put(map, "AudioServiceStatus", "Audio service", "Zvuková služba", "Audiodienst");
        Put(map, "AudioServiceRunning", "Running", "Spuštěna", "Wird ausgeführt");
        Put(map, "AudioServiceStopped", "Stopped", "Zastavena", "Beendet");
        Put(map, "AudioServiceUnknown", "Unknown", "Neznámý", "Unbekannt");
        Put(map, "AudioServiceAccessDenied", "Access denied", "Přístup odepřen", "Zugriff verweigert");
        Put(map, "AudioSetDefault", "Set as default", "Nastavit jako výchozí", "Als Standard festlegen");
        Put(map, "AudioSetDefaultUnsupported", "Default device change is not available for this endpoint.", "Změna výchozího zařízení není pro tento koncový bod dostupná.", "Die Änderung des Standardgeräts ist für diesen Endpunkt nicht verfügbar.");
        Put(map, "AudioRefreshBeforeAction", "Audio data is no longer current. Select Refresh, choose the output again, and retry the change.", "Údaje o zvuku již nejsou aktuální. Zvolte Obnovit, znovu vyberte výstup a opakujte změnu.", "Audiodaten sind nicht mehr aktuell. Wählen Sie Aktualisieren, wählen Sie die Ausgabe erneut und wiederholen Sie die Änderung.");
        Put(map, "AudioApplyVolume", "Apply volume", "Použít hlasitost", "Lautstärke übernehmen");
        Put(map, "AudioApplyMute", "Apply mute", "Použít ztlumení", "Stummschaltung übernehmen");
        Put(map, "AudioSessionApp", "Application", "Aplikace", "Anwendung");
        Put(map, "AudioSessionProcess", "Process", "Proces", "Prozess");
        Put(map, "AudioSessionExpired", "Session ended", "Relace skončila", "Sitzung beendet");
        Put(map, "AudioSessionShared", "Shared session", "Sdílená relace", "Gemeinsame Sitzung");
        Put(map, "AudioSessionSystem", "System sounds", "Systémové zvuky", "Systemtöne");
        Put(map, "AudioSessionVolume", "Session volume", "Hlasitost relace", "Sitzungslautstärke");
        Put(map, "AudioNoDevices", "No audio devices were found.", "Nebyla nalezena žádná zvuková zařízení.", "Keine Audiogeräte gefunden.");
        Put(map, "AudioNoDefaultOutput", "No default output device is set.", "Není nastaveno výchozí výstupní zařízení.", "Kein Standardausgabegerät festgelegt.");
        Put(map, "AudioEndpointActive", "Active", "Aktivní", "Aktiv");
        Put(map, "AudioEndpointDisabled", "Disabled", "Zakázáno", "Deaktiviert");
        Put(map, "AudioEndpointNotPresent", "Not present", "Nepřítomno", "Nicht vorhanden");
        Put(map, "AudioEndpointUnplugged", "Unplugged", "Odpojeno", "Nicht angeschlossen");
        Put(map, "AudioEndpointUnknown", "Unknown", "Neznámé", "Unbekannt");
        Put(map, "AudioEndpointType", "Endpoint type", "Typ koncového bodu", "Endpunkttyp");
        Put(map, "AudioInterface", "Interface", "Rozhraní", "Schnittstelle");
    }
}
