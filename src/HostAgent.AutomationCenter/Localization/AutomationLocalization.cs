using System.Globalization;

namespace HostAgent.AutomationCenter;

public sealed record AutomationLanguage(string Code, string NativeName);

public sealed class AutomationLocalization
{
    public static IReadOnlyList<AutomationLanguage> Languages { get; } = new[]
    {
        new AutomationLanguage("cs-CZ", "Čeština"),
        new AutomationLanguage("en", "English"),
        new AutomationLanguage("de", "Deutsch")
    };

    public AutomationLocalization(CultureInfo? windowsCulture = null)
    {
        LanguageCode = ResolveLanguage(windowsCulture ?? CultureInfo.CurrentUICulture);
    }

    public string LanguageCode { get; private set; }

    public CultureInfo Culture => CultureInfo.GetCultureInfo(LanguageCode);

    public event EventHandler? Changed;

    public static string ResolveLanguage(CultureInfo culture) => culture.TwoLetterISOLanguageName switch
    {
        "cs" => "cs-CZ",
        "de" => "de",
        _ => "en"
    };

    public void SelectLanguage(string code)
    {
        if (!Languages.Any(language => string.Equals(language.Code, code, StringComparison.Ordinal)))
        {
            throw new ArgumentException(AutomationTextKeys.ValidationInvalidLanguage, nameof(code));
        }

        if (string.Equals(LanguageCode, code, StringComparison.Ordinal))
        {
            return;
        }

        LanguageCode = code;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public string Text(string key, params object?[] arguments)
    {
        var text = AutomationTextCatalog.Get(LanguageCode, key);
        return arguments.Length == 0 ? text : string.Format(Culture, text, arguments);
    }

    public string Describe(EvidenceStatus value) => Text(AutomationTextKeys.EvidenceStatus(value));
    public string Describe(EvidenceSource value) => Text(AutomationTextKeys.EvidenceSource(value));
    public string Describe(EvidenceType value) => Text(AutomationTextKeys.EvidenceType(value));
    public string Describe(EvidenceCode value) => Text(AutomationTextKeys.EvidenceCode(value));
    public string Describe(FreshnessState value) => Text(AutomationTextKeys.Freshness(value));
    public string Describe(TargetKind value) => Text(AutomationTextKeys.TargetKind(value));
    public string Describe(RuleId value) => Text(AutomationTextKeys.RuleName(value));
    public string Describe(ActionId value) => Text(AutomationTextKeys.ActionName(value));
    public string Describe(CandidateStatus value) => Text(AutomationTextKeys.CandidateStatus(value));
    public string Describe(BlockReason value) => Text(AutomationTextKeys.BlockReason(value));
    public string Describe(InsufficientReason value) => Text(AutomationTextKeys.InsufficientReason(value));
    public string Describe(CooldownReason value) => Text(AutomationTextKeys.CooldownReason(value));
    public string Describe(Severity value) => Text(AutomationTextKeys.Severity(value));
    public string Describe(Urgency value) => Text(AutomationTextKeys.Urgency(value));
    public string Describe(CauseCertainty value) => Text(AutomationTextKeys.CauseCertainty(value));
    public string Describe(PreviewMismatchReason value) => Text(AutomationTextKeys.PreviewMismatchReason(value));
    public string Describe(SimulationActionOutcome value) => Text(AutomationTextKeys.SimulationActionOutcome(value));
    public string Describe(SimulationResultCode value) => Text(AutomationTextKeys.SimulationResultCode(value));
    public string Describe(ReadbackOutcome value) => Text(AutomationTextKeys.ReadbackOutcome(value));
    public string Describe(ReadbackResultCode value) => Text(AutomationTextKeys.ReadbackResultCode(value));
    public string Describe(SimulationReceiptOutcome value) => Text(AutomationTextKeys.SimulationReceiptOutcome(value));
    public string Describe(SimulationConfirmationSource value) => Text(AutomationTextKeys.SimulationConfirmationSource(value));
    public string Describe(ActionParameterProfile value) => Text(AutomationTextKeys.ActionParameterProfile(value));
    public string Describe(SyntheticScenarioKind value) => Text(AutomationTextKeys.ScenarioName(value));

    public string FormatEvidenceValue(EvidenceSummaryItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var value = item.BooleanValue is { } flag
            ? Text(flag ? AutomationTextKeys.EvidenceBooleanTrue : AutomationTextKeys.EvidenceBooleanFalse)
            : item.NumericValue is { } number
                ? number.ToString("0.##", Culture)
                : Text(AutomationTextKeys.NotAvailable);
        if (item.Code != EvidenceCode.None)
        {
            value = string.Create(Culture, $"{value} ({Describe(item.Code)})");
        }

        return value;
    }

    public string FormatEvidenceSummary(EvidenceSummaryItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Text(
            AutomationTextKeys.EvidenceSummaryFormat,
            Describe(item.Type),
            FormatEvidenceValue(item),
            Describe(item.Status),
            Describe(item.Freshness),
            item.MeasuredAtUtc.UtcDateTime);
    }

    public string FormatDateTime(DateTimeOffset value) =>
        string.Create(Culture, $"{value.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC");
}
