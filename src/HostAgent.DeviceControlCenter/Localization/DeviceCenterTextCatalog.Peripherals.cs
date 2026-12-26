namespace HostAgent.DeviceControlCenter.Localization;

internal static partial class DeviceCenterTextCatalog
{
    private static void AddPeripherals(Dictionary<string, LocalizedText> map)
    {
        Put(map, "PeripheralsCategoryUsb", "USB device", "USB zařízení", "USB-Gerät");
        Put(map, "PeripheralsCategoryKeyboard", "Keyboard", "Klávesnice", "Tastatur");
        Put(map, "PeripheralsCategoryMouse", "Mouse", "Myš", "Maus");
        Put(map, "PeripheralsCategoryGamepad", "Game controller", "Herní ovladač", "Gamecontroller");
        Put(map, "PeripheralsCategoryWebcam", "Webcam", "Webkamera", "Webcam");
        Put(map, "PeripheralsCategoryDock", "Docking station", "Dokovací stanice", "Dockingstation");
        Put(map, "PeripheralsCategoryOther", "Other", "Ostatní", "Sonstige");
        Put(map, "PeripheralsCategoryUnknown", "Unknown", "Neznámé", "Unbekannt");
        Put(map, "PeripheralsPresent", "Present", "Přítomno", "Vorhanden");
        Put(map, "PeripheralsHistorical", "Historical record", "Historický záznam", "Historischer Eintrag");
        Put(map, "PeripheralsDriverOnly", "Installed driver only", "Pouze nainstalovaný ovladač", "Nur installierter Treiber");
        Put(map, "PeripheralsPresenceUnknown", "Unknown", "Neznámé", "Unbekannt");
        Put(map, "PeripheralsOpenSettings", "Open Windows device settings", "Otevřít nastavení zařízení Windows", "Windows-Geräteeinstellungen öffnen");
        Put(map, "PeripheralsConnection", "Connection type", "Typ připojení", "Verbindungstyp");
        Put(map, "PeripheralsDriver", "Driver", "Ovladač", "Treiber");
        Put(map, "PeripheralsDriverProvider", "Driver provider", "Poskytovatel ovladače", "Treiberanbieter");
        Put(map, "PeripheralsDriverVersion", "Driver version", "Verze ovladače", "Treiberversion");
        Put(map, "PeripheralsDriverDate", "Driver date", "Datum ovladače", "Treiberdatum");
        Put(map, "PeripheralsProblemCode", "Problem code", "Kód problému", "Problemcode");
        Put(map, "PeripheralsInstanceId", "Instance ID", "ID instance", "Instanz-ID");
        Put(map, "PeripheralsManufacturer", "Manufacturer", "Výrobce", "Hersteller");
        Put(map, "PeripheralsClass", "Device class", "Třída zařízení", "Geräteklasse");
        Put(map, "PeripheralsEnumerator", "Enumerator", "Enumerátor", "Enumerator");
        Put(map, "PeripheralsNoDevices", "No matching peripherals were found.", "Nebyla nalezena žádná odpovídající periferie.", "Keine passenden Peripheriegeräte gefunden.");
        Put(map, "PeripheralsPresence", "Presence", "Přítomnost", "Vorhandensein");
        Put(map, "PeripheralsCategory", "Category", "Kategorie", "Kategorie");
    }
}
