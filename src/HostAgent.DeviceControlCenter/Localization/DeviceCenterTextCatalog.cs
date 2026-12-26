using System.Collections.Frozen;

namespace HostAgent.DeviceControlCenter.Localization;

internal static partial class DeviceCenterTextCatalog
{
    private static readonly FrozenDictionary<string, LocalizedText> Entries = Build();

    private static FrozenDictionary<string, LocalizedText> Build()
    {
        var map = new Dictionary<string, LocalizedText>(StringComparer.Ordinal);
        AddChrome(map);
        AddAudio(map);
        AddBluetooth(map);
        AddPrinters(map);
        AddMonitors(map);
        AddPeripherals(map);
        AddOperationsAndIssues(map);
        AddUiExtras(map);
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static void Put(Dictionary<string, LocalizedText> map, string key, string english, string czech, string german) =>
        map[key] = new LocalizedText(english, czech, german);

    public static LocalizedText Get(string key) =>
        Entries.TryGetValue(key, out var entry)
            ? entry
            : throw new ArgumentException("unknown_ui_text: " + key, nameof(key));

    public static bool Contains(string key) => Entries.ContainsKey(key);

    public static IEnumerable<string> AllKeys => Entries.Keys;

    public static IReadOnlyDictionary<string, LocalizedText> AllEntries => Entries;
}
