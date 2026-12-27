using System.Globalization;
using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Localization;

public static partial class LocalizationCatalog
{
    private static readonly IReadOnlyDictionary<string, string> English = BuildEnglish();
    private static readonly IReadOnlyDictionary<string, string> Czech = BuildCzech();
    private static readonly IReadOnlyDictionary<string, string> German = BuildGerman();

    private static Dictionary<string, string> BuildEnglish()
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        AddEnglish1(d);
        AddEnglish2(d);
        AddEnglish3(d);
        AddEnglish4(d);
        return d;
    }

    private static Dictionary<string, string> BuildCzech()
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        AddCzech1(d);
        AddCzech2(d);
        AddCzech3(d);
        AddCzech4(d);
        return d;
    }

    private static Dictionary<string, string> BuildGerman()
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        AddGerman1(d);
        AddGerman2(d);
        AddGerman3(d);
        AddGerman4(d);
        return d;
    }

    public static string Text(NotificationLanguage language, string key)
    {
        var catalog = language switch
        {
            NotificationLanguage.Czech => Czech,
            NotificationLanguage.German => German,
            _ => English
        };
        if (catalog.TryGetValue(key, out var value))
        {
            return value;
        }

        return English.TryGetValue(key, out var fallback) ? fallback : key;
    }

    public static string Format(NotificationLanguage language, string key, params object?[] args) =>
        string.Format(CultureInfo.InvariantCulture, Text(language, key), args);

    public static NotificationLanguage FromCulture(CultureInfo? culture)
    {
        var name = (culture ?? CultureInfo.CurrentUICulture).Name;
        if (name.StartsWith("cs", StringComparison.OrdinalIgnoreCase))
        {
            return NotificationLanguage.Czech;
        }

        if (name.StartsWith("de", StringComparison.OrdinalIgnoreCase))
        {
            return NotificationLanguage.German;
        }

        return NotificationLanguage.English;
    }
    public static string DisplayName(NotificationLanguage language, NotificationChannel channel) =>
        Text(language, NotificationChannelCatalog.For(channel).NameKey);

    public static string DisplayName(NotificationLanguage language, NotificationCategory category) =>
        Text(language, category switch
        {
            NotificationCategory.SystemHealth => UiText.CategorySystemHealth,
            NotificationCategory.Storage => UiText.CategoryStorage,
            NotificationCategory.ThermalPower => UiText.CategoryThermalPower,
            NotificationCategory.Network => UiText.CategoryNetwork,
            NotificationCategory.Security => UiText.CategorySecurity,
            NotificationCategory.Maintenance => UiText.CategoryMaintenance,
            _ => UiText.None
        });

    public static string DisplayName(NotificationLanguage language, NotificationSeverity severity) =>
        Text(language, severity switch
        {
            NotificationSeverity.Information => UiText.SeverityInformation,
            NotificationSeverity.Warning => UiText.SeverityWarning,
            NotificationSeverity.High => UiText.SeverityHigh,
            NotificationSeverity.Critical => UiText.SeverityCritical,
            _ => UiText.Unknown
        });

    public static string PolicyCodeText(NotificationLanguage language, string code) => code switch
    {
        SimulationCodes.PolicyUnknown => Text(language, UiText.PolicyUnknown),
        SimulationCodes.PolicyKillSwitch => Text(language, UiText.PolicyKillSwitch),
        SimulationCodes.PolicyLocalAllowed => Text(language, UiText.PolicyLocalAllowed),
        SimulationCodes.PolicyPushoverAllowed => Text(language, UiText.PolicyPushoverAllowed),
        SimulationCodes.PolicyPushoverDisabled => Text(language, UiText.PolicyPushoverDisabled),
        SimulationCodes.PolicyHeartbeatAllowed => Text(language, UiText.PolicyHeartbeatAllowed),
        SimulationCodes.PolicyHeartbeatDisabled => Text(language, UiText.PolicyHeartbeatDisabled),
        _ => code
    };
    public static string ReasonCodeText(NotificationLanguage language, string code) => code switch
    {
        SimulationCodes.UserDisabled => Text(language, UiText.ReasonUserDisabled),
        SimulationCodes.ReadbackMissing => Text(language, UiText.ReasonReadbackMissing),
        SimulationCodes.ReadbackCorrupt => Text(language, UiText.ReasonReadbackCorrupt),
        SimulationCodes.ReadbackUncertain => Text(language, UiText.ReasonReadbackUncertain),
        SimulationCodes.CredentialsAbsent => Text(language, UiText.ReasonCredentialsAbsent),
        SimulationCodes.CredentialsUnknown => Text(language, UiText.ReasonCredentialsUnknown),
        SimulationCodes.EligibleLocal => Text(language, UiText.ReasonEligibleLocal),
        SimulationCodes.EligiblePushover => Text(language, UiText.ReasonEligiblePushover),
        SimulationCodes.EligibleHeartbeat => Text(language, UiText.ReasonEligibleHeartbeat),
        SimulationCodes.FilteredOut => Text(language, UiText.ReasonFilteredOut),
        SimulationCodes.HeartbeatHealthOnly => Text(language, UiText.ReasonHeartbeatHealthOnly),
        SimulationCodes.LocalOnlyInformation => Text(language, UiText.ReasonLocalOnlyInformation),
        SimulationCodes.PolicyUnknown => Text(language, UiText.PolicyUnknown),
        SimulationCodes.PolicyKillSwitch => Text(language, UiText.PolicyKillSwitch),
        SimulationCodes.PolicyPushoverDisabled => Text(language, UiText.PolicyPushoverDisabled),
        SimulationCodes.PolicyHeartbeatDisabled => Text(language, UiText.PolicyHeartbeatDisabled),
        SimulationCodes.ConfigurationMissing => Text(language, UiText.OperationConfigurationMissing),
        SimulationCodes.ConfigurationCorrupt => Text(language, UiText.OperationConfigurationCorrupt),
        SimulationCodes.ConfigurationUncertain => Text(language, UiText.OperationConfigurationUncertain),
        SimulationCodes.PreferencesInvalid => Text(language, UiText.OperationPreferencesInvalid),
        SimulationCodes.ConfirmationRequired => Text(language, UiText.OperationConfirmationRequired),
        SimulationCodes.TargetMismatch => Text(language, UiText.OperationTargetMismatch),
        SimulationCodes.RevisionConflict => Text(language, UiText.OperationRevisionConflict),
        SimulationCodes.SimulationSuccess => Text(language, UiText.OperationSimulationSuccess),
        SimulationCodes.SimulationDenied => Text(language, UiText.OperationSimulationDenied),
        SimulationCodes.SimulationRetryableFailed => Text(language, UiText.OperationSimulationRetryableFailed),
        SimulationCodes.SimulationUncertain => Text(language, UiText.OperationSimulationUncertain),
        SimulationCodes.SimulationCooldown => Text(language, UiText.OperationSimulationCooldown),
        SimulationCodes.RetrySuppressed => Text(language, UiText.OperationRetrySuppressed),
        SimulationCodes.CooldownCapacityExceeded => Text(language, UiText.OperationCooldownCapacityExceeded),
        SimulationCodes.InvalidChannel => Text(language, UiText.OperationInvalidChannel),
        SimulationCodes.InvalidScenario => Text(language, UiText.OperationInvalidScenario),
        _ => code
    };
    public static string AvailabilityText(NotificationLanguage language, SimulationConfigAvailability availability) =>
        availability switch
        {
            SimulationConfigAvailability.Available => Text(language, UiText.Eligible),
            SimulationConfigAvailability.Missing => Text(language, UiText.OperationConfigurationMissing),
            SimulationConfigAvailability.Corrupt => Text(language, UiText.OperationConfigurationCorrupt),
            _ => Text(language, UiText.OperationConfigurationUncertain)
        };

    public static string OutcomeText(NotificationLanguage language, SimulationDeliveryOutcome outcome) =>
        Text(language, outcome switch
        {
            SimulationDeliveryOutcome.Success => UiText.OutcomeSuccess,
            SimulationDeliveryOutcome.Denied => UiText.OutcomeDenied,
            SimulationDeliveryOutcome.RetryableFailed => UiText.OutcomeRetryableFailed,
            SimulationDeliveryOutcome.Uncertain => UiText.OutcomeUncertain,
            SimulationDeliveryOutcome.Cooldown => UiText.OutcomeCooldown,
            _ => UiText.Unknown
        });
    public static string FilterText(NotificationLanguage language, NotificationCategoryFilter categories, NotificationSeverityFilter severities)
    {
        var categoryParts = new List<string>();
        foreach (var category in Enum.GetValues<NotificationCategory>())
        {
            if ((categories & NotificationMaskCatalog.ToMask(category)) != 0)
            {
                categoryParts.Add(DisplayName(language, category));
            }
        }

        var severityParts = new List<string>();
        foreach (var severity in Enum.GetValues<NotificationSeverity>())
        {
            if ((severities & NotificationMaskCatalog.ToMask(severity)) != 0)
            {
                severityParts.Add(DisplayName(language, severity));
            }
        }

        var categoryText = categoryParts.Count == 0
            ? Text(language, UiText.None)
            : string.Join((char)44, categoryParts);
        var severityText = severityParts.Count == 0
            ? Text(language, UiText.None)
            : string.Join((char)44, severityParts);
        return string.Concat(categoryText, ' ', '/', ' ', severityText);
    }
}
