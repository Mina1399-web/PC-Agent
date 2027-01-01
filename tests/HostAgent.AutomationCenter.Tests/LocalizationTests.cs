using System.Globalization;
using Xunit;

namespace HostAgent.AutomationCenter.Tests;

public sealed class LocalizationTests
{
    public static IEnumerable<object[]> Languages => AutomationLocalization.Languages.Select(language => new object[] { language.Code });

    [Theory]
    [MemberData(nameof(Languages))]
    public void EveryUiRuleActionEnumAndScenarioText_IsTranslatedAndReadable(string languageCode)
    {
        var localization = new AutomationLocalization(new CultureInfo("cs-CZ"));
        localization.SelectLanguage(languageCode);

        foreach (var key in CollectAllKeys())
        {
            var text = localization.Text(key);
            Assert.False(string.IsNullOrWhiteSpace(text), $"prázdný text pro {key} ({languageCode})");
            Assert.NotEqual(key, text);
            Assert.DoesNotContain("Automation.", text, StringComparison.Ordinal);
            Assert.DoesNotContain('\uFFFD', text);
        }

        foreach (var (key, enumName) in CollectEnumKeys())
        {
            if (!HasInternalCompoundName(enumName))
            {
                continue;
            }

            Assert.NotEqual(enumName, localization.Text(key));
        }
    }

    [Theory]
    [InlineData("cs-CZ", "Scénáře jsou syntetické", "pouze pro čtení", "náhled a potvrzení")]
    [InlineData("en", "Scenarios are synthetic", "read-only", "preview and confirmation")]
    [InlineData("de", "Szenarien sind synthetisch", "schreibgeschützt", "Vorschau und Bestätigung")]
    public void MixedSurfaceBanner_DistinguishesSyntheticScenariosLiveReadOnlyAndMaintenance(string language, string synthetic, string live, string confirmation)
    {
        var localization = new AutomationLocalization(CultureInfo.GetCultureInfo(language));
        var banner = localization.Text(AutomationTextKeys.AppSimulationBanner);
        Assert.Contains(synthetic, banner, StringComparison.Ordinal);
        Assert.Contains(live, banner, StringComparison.Ordinal);
        Assert.Contains(confirmation, banner, StringComparison.Ordinal);
    }
    [Fact]
    public void SwitchingLanguage_ChangesTextsAndRaisesChangedOnlyOnRealChange()
    {
        var localization = new AutomationLocalization(new CultureInfo("cs-CZ"));
        var changes = 0;
        localization.Changed += (_, _) => changes++;

        var czech = localization.Text(AutomationTextKeys.AppSimulationBadge);
        localization.SelectLanguage("cs-CZ");
        Assert.Equal(0, changes);

        localization.SelectLanguage("en");
        var english = localization.Text(AutomationTextKeys.AppSimulationBadge);
        localization.SelectLanguage("de");
        var german = localization.Text(AutomationTextKeys.AppSimulationBadge);

        Assert.Equal(2, changes);
        Assert.NotEqual(czech, english);
        Assert.NotEqual(english, german);
        Assert.Equal("de", localization.Culture.TwoLetterISOLanguageName);
    }

    [Fact]
    public void CultureResolution_FallsBackToEnglishAndRejectsUnknownLanguage()
    {
        Assert.Equal("cs-CZ", AutomationLocalization.ResolveLanguage(CultureInfo.GetCultureInfo("cs-CZ")));
        Assert.Equal("de", AutomationLocalization.ResolveLanguage(CultureInfo.GetCultureInfo("de-DE")));
        Assert.Equal("en", AutomationLocalization.ResolveLanguage(CultureInfo.GetCultureInfo("fr-FR")));

        var localization = new AutomationLocalization(CultureInfo.InvariantCulture);
        Assert.Equal("en", localization.LanguageCode);
        Assert.Throws<ArgumentException>(() => localization.SelectLanguage("xx"));
    }

    [Fact]
    public void Formatting_HandlesNumbersBooleansCodesAndUtcTimestamps()
    {
        var localization = new AutomationLocalization(new CultureInfo("cs-CZ"));
        var measuredAt = TestData.Now - TimeSpan.FromSeconds(30);
        var numeric = new EvidenceSummaryItem(
            "ev-1",
            EvidenceSource.SyntheticCollector,
            EvidenceType.FreeSpacePercent,
            EvidenceStatus.Complete,
            FreshnessState.Fresh,
            measuredAt,
            NumericValue: 7.255,
            BooleanValue: null,
            EvidenceCode.Low,
            AutomationTextKeys.EvidenceType(EvidenceType.FreeSpacePercent));
        var boolean = numeric with { NumericValue = null, BooleanValue = true, Code = EvidenceCode.None };

        var numericText = localization.FormatEvidenceValue(numeric);
        var booleanText = localization.FormatEvidenceValue(boolean);
        var summary = localization.FormatEvidenceSummary(numeric);

        Assert.Contains("7,26", numericText, StringComparison.Ordinal);
        Assert.Contains(localization.Describe(EvidenceCode.Low), numericText, StringComparison.Ordinal);
        Assert.Equal(localization.Text(AutomationTextKeys.EvidenceBooleanTrue), booleanText);
        Assert.Contains(localization.Describe(EvidenceType.FreeSpacePercent), summary, StringComparison.Ordinal);
        Assert.Contains("2026-01-15 11:59:30 UTC", summary, StringComparison.Ordinal);
        Assert.Equal("2026-01-15 12:00:00 UTC", localization.FormatDateTime(TestData.Now));
        Assert.Equal(localization.Text(AutomationTextKeys.RuleName(RuleId.LowFreeSpaceMaintenancePreview)), localization.Describe(RuleId.LowFreeSpaceMaintenancePreview));
        Assert.Equal(localization.Text(AutomationTextKeys.ActionName(ActionId.PreviewQuarantineCurrentUserTemp)), localization.Describe(ActionId.PreviewQuarantineCurrentUserTemp));
        Assert.Equal(localization.Text(AutomationTextKeys.ScenarioName(SyntheticScenarioKind.Healthy)), localization.Describe(SyntheticScenarioKind.Healthy));
    }

    private static IEnumerable<string> CollectAllKeys()
    {
        foreach (var key in AutomationTextKeys.All)
        {
            yield return key;
        }

        foreach (var (key, _) in CollectEnumKeys())
        {
            yield return key;
        }

        foreach (var rule in Enum.GetValues<RuleId>())
        {
            yield return AutomationTextKeys.RuleName(rule);
            yield return AutomationTextKeys.RuleSymptom(rule);
            yield return AutomationTextKeys.RulePossibleCause(rule);
            yield return AutomationTextKeys.RuleNecessity(rule);
            yield return AutomationTextKeys.RuleExpectedOutcome(rule);
            yield return AutomationTextKeys.RuleImpactRisk(rule);
            yield return AutomationTextKeys.RulePrerequisites(rule);
            yield return AutomationTextKeys.RuleVerificationPlan(rule);
            yield return AutomationTextKeys.RulePrimaryThreshold(rule);
            yield return AutomationTextKeys.RuleSecondaryThreshold(rule);
        }

        foreach (var action in Enum.GetValues<ActionId>())
        {
            yield return AutomationTextKeys.ActionName(action);
            yield return AutomationTextKeys.ActionDescription(action);
        }

        foreach (var scenario in Enum.GetValues<SyntheticScenarioKind>())
        {
            yield return AutomationTextKeys.ScenarioName(scenario);
            yield return AutomationTextKeys.ScenarioDescription(scenario);
        }
    }

    private static IEnumerable<(string Key, string EnumName)> CollectEnumKeys()
    {
        foreach (var value in Enum.GetValues<EvidenceType>())
        {
            yield return (AutomationTextKeys.EvidenceType(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<EvidenceSource>())
        {
            yield return (AutomationTextKeys.EvidenceSource(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<EvidenceStatus>())
        {
            yield return (AutomationTextKeys.EvidenceStatus(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<EvidenceCode>())
        {
            yield return (AutomationTextKeys.EvidenceCode(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<FreshnessState>())
        {
            yield return (AutomationTextKeys.Freshness(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<TargetKind>())
        {
            yield return (AutomationTextKeys.TargetKind(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<CandidateStatus>())
        {
            yield return (AutomationTextKeys.CandidateStatus(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<BlockReason>())
        {
            yield return (AutomationTextKeys.BlockReason(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<InsufficientReason>())
        {
            yield return (AutomationTextKeys.InsufficientReason(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<CooldownReason>())
        {
            yield return (AutomationTextKeys.CooldownReason(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<Severity>())
        {
            yield return (AutomationTextKeys.Severity(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<Urgency>())
        {
            yield return (AutomationTextKeys.Urgency(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<CauseCertainty>())
        {
            yield return (AutomationTextKeys.CauseCertainty(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<PreviewMismatchReason>())
        {
            yield return (AutomationTextKeys.PreviewMismatchReason(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<SimulationActionOutcome>())
        {
            yield return (AutomationTextKeys.SimulationActionOutcome(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<SimulationResultCode>())
        {
            yield return (AutomationTextKeys.SimulationResultCode(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<ReadbackOutcome>())
        {
            yield return (AutomationTextKeys.ReadbackOutcome(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<ReadbackResultCode>())
        {
            yield return (AutomationTextKeys.ReadbackResultCode(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<SimulationReceiptOutcome>())
        {
            yield return (AutomationTextKeys.SimulationReceiptOutcome(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<SimulationConfirmationSource>())
        {
            yield return (AutomationTextKeys.SimulationConfirmationSource(value), value.ToString());
        }

        foreach (var value in Enum.GetValues<ActionParameterProfile>())
        {
            yield return (AutomationTextKeys.ActionParameterProfile(value), value.ToString());
        }
    }

    private static bool HasInternalCompoundName(string enumName) =>
        enumName.Skip(1).Any(char.IsUpper);
}
