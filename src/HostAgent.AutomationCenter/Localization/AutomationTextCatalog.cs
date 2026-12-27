using System.Collections.Immutable;

namespace HostAgent.AutomationCenter;

internal static partial class AutomationTextCatalog
{
    private static readonly ImmutableDictionary<string, (string Cs, string En, string De)> Entries = BuildEntries();

    internal static IEnumerable<string> Keys => Entries.Keys;

    internal static string Get(string languageCode, string key)
    {
        if (!Entries.TryGetValue(key, out var entry))
        {
            throw new ArgumentException("unknown_ui_text:" + key, nameof(key));
        }

        return languageCode switch
        {
            "cs-CZ" => entry.Cs,
            "en" => entry.En,
            "de" => entry.De,
            _ => throw new ArgumentException("unsupported_ui_language", nameof(languageCode))
        };
    }

    internal static bool Contains(string key) => Entries.ContainsKey(key);

    private static ImmutableDictionary<string, (string Cs, string En, string De)> BuildEntries()
    {
        var entries = new Dictionary<string, (string Cs, string En, string De)>(StringComparer.Ordinal);
        AddUiEntries(entries);
        AddMessageEntries(entries);
        AddEnumEntries(entries);
        AddRuleAndScenarioEntries(entries);
        return entries.ToImmutableDictionary(StringComparer.Ordinal);
    }

    private static void Add(Dictionary<string, (string Cs, string En, string De)> entries, string key, string cs, string en, string de)
    {
        if (!entries.TryAdd(key, (cs, en, de)))
        {
            throw new InvalidOperationException("duplicate_text_key:" + key);
        }
    }
}
