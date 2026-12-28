using System.Globalization;
using System.Reflection;
using HostAgent.PowerDiagnostics.Localization;
using HostAgent.PowerDiagnostics.Models;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class LocalizationTests
{
    [Fact]
    public void All_languages_have_the_same_non_empty_keys()
    {
        var catalogs = GetCatalogs();
        var expectedKeys = catalogs["English"].Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        foreach (var (language, catalog) in catalogs)
        {
            Assert.Equal(expectedKeys, catalog.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray());
            foreach (var (key, value) in catalog)
                Assert.False(string.IsNullOrWhiteSpace(value), $"{language}:{key} is empty");
        }
    }

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void All_languages_resolve_core_and_failure_keys(string language)
    {
        foreach (var key in new[]
        {
            "WindowTitle", "Refresh", "PowerSupplyCard", "PowerPlanCard", "SleepCard", "BatteryCard",
            "AvailabilityAvailable", "AvailabilityPartial", "AvailabilityUnavailable",
            "SourceAc", "SourceBattery", "SourceUnknown",
            "ChargingCharging", "ChargingDischarging", "ChargingNoBattery", "ChargingUnknown",
            "ReasonNoBattery", "ReasonMultiple", "ReasonCapacityUnverified", "ReasonCapacityInconsistent",
            "ReasonBatteryEnumerationMismatch", "HybridSleep", "Hiberboot",
            "SimulationBanner", "LiveBanner", "NoBatteryTitle", "NoBatteryDescription",
            "Never", "NotAvailable", "Unknown", "TechnicalDetails", "VerificationTitle",
            "TimeoutSaved", "TimeoutActivated", "ActivePlan", "ReadBackValue", "ReadBackVerification",
            "ErrorTitle", "ErrorCodeProviderError", "FailureReadSleepDc", "VerificationDiffSleepAc"
        })
        {
            var text = PowerDiagnosticsText.Get(language, key);
            Assert.False(string.IsNullOrWhiteSpace(text));
        }
    }

    [Fact]
    public void Windows_culture_resolves_to_supported_languages()
    {
        Assert.Equal("cs-CZ", PowerDiagnosticsText.ResolveLanguage(CultureInfo.GetCultureInfo("cs-CZ")));
        Assert.Equal("de", PowerDiagnosticsText.ResolveLanguage(CultureInfo.GetCultureInfo("de-DE")));
        Assert.Equal("en", PowerDiagnosticsText.ResolveLanguage(CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("en", PowerDiagnosticsText.ResolveLanguage(CultureInfo.GetCultureInfo("fr-FR")));
    }

    [Fact]
    public void Languages_are_cs_en_de_in_order()
    {
        Assert.Equal(new[] { "cs-CZ", "en", "de" }, PowerDiagnosticsText.Languages.Select(x => x.Code).ToArray());
    }

    [Fact]
    public void Hybrid_sleep_and_hiberboot_labels_describe_separate_windows_capabilities()
    {
        foreach (var language in new[] { "cs-CZ", "en", "de" })
        {
            var hybridSleep = PowerDiagnosticsText.Get(language, "HybridSleep");
            var hiberboot = PowerDiagnosticsText.Get(language, "Hiberboot");

            Assert.Contains("FastSystemS4", hybridSleep);
            Assert.DoesNotContain("Hiberboot", hybridSleep);
            Assert.Contains("Hiberboot", hiberboot);
            Assert.DoesNotContain("FastSystemS4", hiberboot);
        }

        Assert.Contains("Hybrid sleep", PowerDiagnosticsText.Get("en", "HybridSleep"));
        Assert.DoesNotContain("Fast Startup", PowerDiagnosticsText.Get("en", "HybridSleep"));
        Assert.Contains("Fast Startup", PowerDiagnosticsText.Get("en", "Hiberboot"));
    }

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void Battery_enumeration_mismatch_reason_is_localized(string language)
    {
        Assert.Equal(
            PowerDiagnosticsText.Get(language, "ReasonBatteryEnumerationMismatch"),
            PowerDiagnosticsText.FormatBatteryReason("battery_enumeration_mismatch", language));
    }

    [Theory]
    [InlineData(DataAvailability.Available, "AvailabilityAvailable")]
    [InlineData(DataAvailability.Partial, "AvailabilityPartial")]
    [InlineData(DataAvailability.Unavailable, "AvailabilityUnavailable")]
    public void Availability_labels_map_to_keys(DataAvailability value, string key)
    {
        foreach (var language in new[] { "cs-CZ", "en", "de" })
            Assert.Equal(PowerDiagnosticsText.Get(language, key), PowerDiagnosticsText.FormatDataAvailability(value, language));
    }

    [Fact]
    public void Timeout_formatting_distinguishes_never_unknown_and_unavailable()
    {
        foreach (var language in new[] { "cs-CZ", "en", "de" })
        {
            Assert.Equal(PowerDiagnosticsText.Get(language, "Never"), PowerDiagnosticsText.FormatTimeout(PowerTimeout.Never, language));
            Assert.Equal(PowerDiagnosticsText.Get(language, "Unknown"), PowerDiagnosticsText.FormatTimeout(PowerTimeout.Unknown, language));
            Assert.Equal(PowerDiagnosticsText.Get(language, "NotAvailable"), PowerDiagnosticsText.FormatTimeout(PowerTimeout.Unavailable, language));
            Assert.Equal(PowerDiagnosticsText.FormatDuration(TimeSpan.FromMinutes(20), language),
                PowerDiagnosticsText.FormatTimeout(PowerTimeout.Timed(TimeSpan.FromMinutes(20)), language));
        }

        Assert.NotEqual(
            PowerDiagnosticsText.FormatTimeout(PowerTimeout.Never, "cs-CZ"),
            PowerDiagnosticsText.FormatTimeout(PowerTimeout.Unknown, "cs-CZ"));
    }

    [Fact]
    public void Duration_formatting_is_localized_without_negative_or_zero_anomalies()
    {
        Assert.Equal("20 min", PowerDiagnosticsText.FormatDuration(TimeSpan.FromMinutes(20), "en"));
        Assert.Equal("1 h 30 min", PowerDiagnosticsText.FormatDuration(TimeSpan.FromMinutes(90), "en"));
        Assert.Equal("2 h", PowerDiagnosticsText.FormatDuration(TimeSpan.FromHours(2), "en"));
        Assert.Equal("45 s", PowerDiagnosticsText.FormatDuration(TimeSpan.FromSeconds(45), "en"));
        Assert.Equal("30 Sek.", PowerDiagnosticsText.FormatDuration(TimeSpan.FromSeconds(30), "de"));
    }

    [Fact]
    public void Failure_formatting_includes_error_code_and_localized_message()
    {
        var czech = PowerDiagnosticsText.FormatFailure("PowerReadValueIndex_failed_sleep_dc_87", "cs-CZ");
        Assert.Contains("kód 87", czech);
        Assert.Contains("spánku na baterii", czech);

        var english = PowerDiagnosticsText.FormatFailure("PowerGetActiveScheme_no_active_scheme", "en");
        Assert.Contains("no active power plan", english, StringComparison.OrdinalIgnoreCase);

        var unknown = PowerDiagnosticsText.FormatFailure("Some_custom_code", "de");
        Assert.Contains("Some_custom_code", unknown);
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> GetCatalogs()
    {
        var type = typeof(PowerDiagnosticsText);
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        return new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["English"] = (IReadOnlyDictionary<string, string>)type.GetField("English", flags)!.GetValue(null)!,
            ["Czech"] = (IReadOnlyDictionary<string, string>)type.GetField("Czech", flags)!.GetValue(null)!,
            ["German"] = (IReadOnlyDictionary<string, string>)type.GetField("German", flags)!.GetValue(null)!
        };
    }
}
