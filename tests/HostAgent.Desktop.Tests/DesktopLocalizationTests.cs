using System.Text;
using System.Globalization;
using System.IO;
using System.Resources;
using System.Text.Json;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class DesktopLocalizationTests
{
    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void Local_timestamp_formats_real_date_time_and_offset(string cultureName)
    {
        var timestamp = new DateTimeOffset(2026, 12, 29, 23, 45, 37, TimeSpan.Zero);
        var culture = CultureInfo.GetCultureInfo(cultureName);
        var local = timestamp.ToLocalTime();
        var text = DesktopLocalization.FormatLocalTimestamp(timestamp, culture);
        Assert.Equal(string.Format(culture, "{0:G} {0:zzz}", local), text);
        Assert.DoesNotContain("G ", text, StringComparison.Ordinal);
        Assert.Contains("2026", text, StringComparison.Ordinal);
        Assert.EndsWith(local.ToString("zzz", culture), text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cs-CZ","cs-CZ")]
    [InlineData("cs","cs-CZ")]
    [InlineData("en-GB","en")]
    [InlineData("de-AT","de")]
    [InlineData("fr-FR","en")]
    [InlineData("ja-JP","en")]
    public void First_run_uses_supported_Windows_family_or_English(string windows,string expected)
    {
        using var fixture=new PreferencesFixture();
        var language=new DesktopLocalization(fixture.Preferences,CultureInfo.GetCultureInfo(windows));
        Assert.Equal(expected,language.LanguageCode);
        Assert.False(File.Exists(fixture.Path));
    }

    [Fact]
    public void Selection_survives_restart_and_only_updates_the_user_language_field()
    {
        using var fixture=new PreferencesFixture();
        File.WriteAllText(fixture.Path,"{\"futurePreference\":{\"keep\":true},\"uiLanguage\":\"cs-CZ\"}");
        var language=new DesktopLocalization(fixture.Preferences,CultureInfo.GetCultureInfo("en-US"));
        Assert.Equal("cs-CZ",language.LanguageCode);
        var changed=0;language.Changed+=(_,_)=>changed++;
        language.SelectLanguage("de");
        Assert.Equal(1,changed);
        var restarted=new DesktopLocalization(new DesktopPreferences(fixture.Path),CultureInfo.GetCultureInfo("cs-CZ"));
        Assert.Equal("de",restarted.LanguageCode);
        using var json=JsonDocument.Parse(File.ReadAllText(fixture.Path));
        Assert.True(json.RootElement.GetProperty("futurePreference").GetProperty("keep").GetBoolean());
        Assert.Equal(2,json.RootElement.EnumerateObject().Count());
        Assert.Single(Directory.GetFiles(fixture.Directory));
        Assert.Throws<ArgumentException>(()=>language.SelectLanguage("fr"));
        Assert.Equal("de",restarted.LanguageCode);
    }

    [Fact]
    public void Desktop_mode_is_user_scoped_persists_and_defaults_to_standard()
    {
        using var fixture=new PreferencesFixture();
        var first=fixture.Preferences;
        Assert.Equal(DesktopMode.Standard,first.ReadDesktopMode());
        first.SaveLanguage("de");
        first.SaveDesktopMode(DesktopMode.Developer);
        var restarted=new DesktopPreferences(fixture.Path);
        Assert.Equal(DesktopMode.Developer,restarted.ReadDesktopMode());
        Assert.Equal("de",restarted.ReadLanguage());
        restarted.SaveDesktopMode(DesktopMode.Standard);
        Assert.Equal(DesktopMode.Standard,new DesktopPreferences(fixture.Path).ReadDesktopMode());
        Assert.Throws<ArgumentOutOfRangeException>(()=>restarted.SaveDesktopMode((DesktopMode)99));
    }

    [Fact]
    public void Unknown_or_malformed_desktop_mode_fails_closed_to_standard()
    {
        using var fixture=new PreferencesFixture();
        File.WriteAllText(fixture.Path,"{\"desktopMode\":\"Unrestricted\"}");
        Assert.Equal(DesktopMode.Standard,fixture.Preferences.ReadDesktopMode());
        File.WriteAllText(fixture.Path,"{broken");
        Assert.ThrowsAny<JsonException>(()=>fixture.Preferences.ReadDesktopMode());
    }

    [Fact]
    public void Failed_save_does_not_switch_or_notify_and_damaged_settings_are_preserved()
    {
        var language=new DesktopLocalization(new UnwritablePreferences(),CultureInfo.GetCultureInfo("cs-CZ"));
        var changed=0;language.Changed+=(_,_)=>changed++;
        Assert.Throws<IOException>(()=>language.SelectLanguage("de"));
        Assert.Equal("cs-CZ",language.LanguageCode);Assert.Equal(0,changed);
        using var fixture=new PreferencesFixture();
        File.WriteAllText(fixture.Path,"{broken");
        var damaged=new DesktopLocalization(fixture.Preferences,CultureInfo.GetCultureInfo("en"));
        Assert.True(damaged.PreferenceReadFailed);Assert.Equal("en",damaged.LanguageCode);
        Assert.ThrowsAny<JsonException>(()=>damaged.SelectLanguage("de"));
        Assert.Equal("{broken",File.ReadAllText(fixture.Path));Assert.Equal("en",damaged.LanguageCode);
    }

    [Fact]
    public void Unsupported_stored_language_uses_English()
    {
        using var fixture=new PreferencesFixture();File.WriteAllText(fixture.Path,"{\"uiLanguage\":\"fr\"}");
        Assert.Equal("en",new DesktopLocalization(fixture.Preferences,CultureInfo.GetCultureInfo("cs-CZ")).LanguageCode);
    }

    [Theory]
    [InlineData("{\"uiLanguage\":\"en\",\"uiLanguage\":\"de\"}")]
    [InlineData("{\"future\":1,\"future\":2,\"uiLanguage\":\"de\"}")]
    public void Duplicate_settings_fall_back_without_crashing_or_overwriting(string json)
    {
        using var fixture=new PreferencesFixture();File.WriteAllText(fixture.Path,json);
        var language=new DesktopLocalization(fixture.Preferences,CultureInfo.GetCultureInfo("en"));
        Assert.True(language.PreferenceReadFailed);Assert.Equal("en",language.LanguageCode);
        Assert.Throws<ArgumentException>(()=>language.SelectLanguage("de"));
        Assert.Equal(json,File.ReadAllText(fixture.Path));
    }

    [Theory]
    [InlineData("cs-CZ","WindowsApplicationsReadOnly","Pouze pro čtení")]
    [InlineData("cs-CZ","WindowsStartupReadOnly","Pouze pro čtení")]
    [InlineData("en","WindowsApplicationsReadOnly","Read-only")]
    [InlineData("en","WindowsStartupReadOnly","Read-only")]
    [InlineData("de","WindowsApplicationsReadOnly","Schreibgeschützt")]
    [InlineData("de","WindowsStartupReadOnly","Schreibgeschützt")]
    public void Inventory_row_state_keys_are_localized(string culture,string key,string expected)
        => Assert.Equal(expected,DesktopLocalization.Text(CultureInfo.GetCultureInfo(culture),key));

    [Theory]
    [InlineData("en","unavailable")]
    [InlineData("cs-CZ","nebyly dostupné")]
    [InlineData("de","nicht verfügbar")]
    public void Partial_gpu_engine_copy_includes_non_cap_collection_failure(string culture,string expectedFailureCopy)
    {
        var text=DesktopLocalization.Text(CultureInfo.GetCultureInfo(culture),"OrbitGpuEngineScope");
        Assert.Contains(expectedFailureCopy,text,StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void All_catalogs_have_complete_matching_format_contracts()
    {
        var neutral=DesktopLocalization.Catalog.GetResourceSet(CultureInfo.InvariantCulture,true,false)!;
        foreach(var culture in new[]{"cs-CZ","en","de"})
        {
            var set=DesktopLocalization.Catalog.GetResourceSet(culture=="en"?CultureInfo.InvariantCulture:CultureInfo.GetCultureInfo(culture),true,false)!;
            Assert.NotNull(set);
            foreach(System.Collections.DictionaryEntry entry in neutral)
            {
                var translated=Assert.IsType<string>(set.GetString((string)entry.Key));
                Assert.False(string.IsNullOrWhiteSpace(translated));
                Assert.Equal(CompositeFormat.Parse((string)entry.Value!).MinimumArgumentCount,CompositeFormat.Parse(translated).MinimumArgumentCount);
            }
        }
    }

    [Theory]
    [InlineData("en","1.5 GiB")]
    [InlineData("de","1,5 GiB")]
    public void Display_values_follow_the_selected_culture(string culture,string expected)
        => Assert.Equal(expected,new ByteSizeConverter().Convert(1610612736L,typeof(string),null!,CultureInfo.GetCultureInfo(culture)));

    [Fact]
    public void All_recommendations_translate_from_semantic_values_and_preserve_the_action_contract()
    {
        var language=TestLocalization.Czech();var now=DateTimeOffset.UtcNow;
        var samples=Enumerable.Range(0,5).Select(i=>new HostAgent.Core.Dashboard.ViewMetric(now.AddMinutes(-4+i),95)).ToArray();
        var incident=new HostAgent.Core.Dashboard.ViewIncident(Guid.NewGuid().ToString("N"),"Active","windows_bugcheck",80,"High",now,1);
        var snapshot=new HostAgent.Core.Dashboard.DashboardSnapshot(now,"Shadow",true,false,null,null,null,[new("C:",1500,100000,now)],[],[],1,[incident],[],samples,samples);
        var cards=new HostAgent.Core.Dashboard.RecommendationEngine().Evaluate(snapshot,now);Assert.Equal(4,cards.Count);
        foreach(var culture in new[]{"en","de"})
        {
            language.SelectLanguage(culture);
            foreach(var card in cards)
            {
                var text=RecommendationText.Localize(card,snapshot,language);
                Assert.NotEqual(card.Title,text.Title);Assert.NotEqual(card.Benefit,text.Benefit);
                Assert.Equal(card.Code,text.Code);Assert.Equal(card.Action,text.Action);Assert.Equal(card.IncidentId,text.IncidentId);
                if(card.Code.StartsWith("disk_space:",StringComparison.Ordinal))Assert.Contains(culture=="en"?"1.5":"1,5",text.Evidence);
            }
            foreach(var source in TechnicalText.Sources)Assert.False(string.IsNullOrWhiteSpace(language.Text(source)));
        }
    }

    private sealed class UnwritablePreferences:IDesktopPreferences
    {
        public string? ReadLanguage()=>null;
        public void SaveLanguage(string language)=>throw new IOException("synthetic_readonly_fixture");
        public DesktopMode ReadDesktopMode()=>DesktopMode.Standard;
        public void SaveDesktopMode(DesktopMode mode)=>throw new IOException("synthetic_readonly_fixture");
    }
    internal sealed class PreferencesFixture:IDisposable
    {
        public string Directory{get;}=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"HostAgent-Language-"+Guid.NewGuid().ToString("N"));
        public string Path=>System.IO.Path.Combine(Directory,"desktop.json");
        public DesktopPreferences Preferences=>new(Path);
        public PreferencesFixture()=>System.IO.Directory.CreateDirectory(Directory);
        public void Dispose()=>System.IO.Directory.Delete(Directory,true);
    }
}

internal static class TestLocalization
{
    internal static DesktopLocalization Czech()=>new(new MemoryPreferences(DesktopMode.Developer),CultureInfo.GetCultureInfo("cs-CZ"));
    internal static DesktopLocalization CzechStandard()=>new(new MemoryPreferences(DesktopMode.Standard),CultureInfo.GetCultureInfo("cs-CZ"));
    private sealed class MemoryPreferences(DesktopMode initialMode):IDesktopPreferences
    {
        public DesktopMode Mode {get;private set;}=initialMode;
        public string? ReadLanguage()=>null;
        public void SaveLanguage(string language){}
        public DesktopMode ReadDesktopMode()=>Mode;
        public void SaveDesktopMode(DesktopMode mode)=>Mode=mode;
    }
}
