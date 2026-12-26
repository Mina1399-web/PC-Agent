using System.Globalization;
using System.ComponentModel;

namespace HostAgent.DeviceControlCenter.Localization;

public sealed class DeviceCenterLocalization : INotifyPropertyChanged
{
    public const string CzechCode = "cs-CZ";
    public const string EnglishCode = "en";
    public const string GermanCode = "de";

    private static readonly IReadOnlyList<InterfaceLanguage> SupportedLanguages =
    [
        new(CzechCode, "Čeština"),
        new(EnglishCode, "English"),
        new(GermanCode, "Deutsch"),
    ];

    private string _languageCode;

    public DeviceCenterLocalization(string? languageCode = null)
    {
        _languageCode = NormalizeLanguage(languageCode) ?? EnglishCode;
    }

    public static IReadOnlyList<InterfaceLanguage> Languages => SupportedLanguages;

    public event EventHandler? Changed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string LanguageCode
    {
        get => _languageCode;
        set => SelectLanguage(value);
    }

    public CultureInfo Culture => CultureInfo.GetCultureInfo(_languageCode);

    public string this[string key] => Text(key);

    public static DeviceCenterLocalization ForCurrentUser() =>
        new(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);

    public static string ResolveWindowsLanguage(CultureInfo culture) =>
        culture.TwoLetterISOLanguageName switch
        {
            "cs" => CzechCode,
            "de" => GermanCode,
            _ => EnglishCode,
        };

    public static string? NormalizeLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var twoLetter = code.Length >= 2 ? code[..2].ToLowerInvariant() : code.ToLowerInvariant();
        return twoLetter switch
        {
            "cs" => CzechCode,
            "de" => GermanCode,
            "en" => EnglishCode,
            _ => null,
        };
    }

    public bool SelectLanguage(string code)
    {
        var normalized = NormalizeLanguage(code)
            ?? throw new ArgumentException("unsupported_ui_language", nameof(code));
        if (string.Equals(normalized, _languageCode, StringComparison.Ordinal))
        {
            return false;
        }

        _languageCode = normalized;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LanguageCode)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public string Text(string key, params object?[] arguments) =>
        Text(Culture, key, arguments);

    public static string Text(CultureInfo culture, string key, params object?[] arguments)
    {
        var entry = DeviceCenterTextCatalog.Get(key);
        var template = culture.TwoLetterISOLanguageName switch
        {
            "cs" => entry.Czech,
            "de" => entry.German,
            _ => entry.English,
        };
        return arguments.Length == 0 ? template : string.Format(culture, template, arguments);
    }

    public static bool HasKey(string key) => DeviceCenterTextCatalog.Contains(key);
}
