using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Simulation;

public sealed record PreferencesValidationResult(bool IsValid, IReadOnlyList<string> Issues)
{
    public static PreferencesValidationResult Valid { get; } =
        new(true, Array.Empty<string>());

    public static PreferencesValidationResult Invalid(IEnumerable<string> issues) =>
        new(false, Array.AsReadOnly(issues.Distinct(StringComparer.Ordinal).ToArray()));
}

public static class NotificationPreferencesValidator
{
    public static PreferencesValidationResult Validate(NotificationPreferences? preferences)
    {
        if (preferences is null)
        {
            return PreferencesValidationResult.Invalid([SimulationCodes.PreferencesMissing]);
        }

        var issues = new List<string>();
        ValidateEvidenceChannel(preferences.LocalInApp, pushover: false, issues);
        ValidateEvidenceChannel(preferences.PushoverPush, pushover: true, issues);
        if (preferences.Heartbeat is null)
        {
            issues.Add(SimulationCodes.PreferencesMissing);
        }

        return issues.Count == 0
            ? PreferencesValidationResult.Valid
            : PreferencesValidationResult.Invalid(issues);
    }

    private static void ValidateEvidenceChannel(
        ChannelPreference? preference,
        bool pushover,
        List<string> issues)
    {
        if (preference is null || preference.Filter is null)
        {
            issues.Add(SimulationCodes.PreferencesMissing);
            return;
        }

        var categories = preference.Filter.Categories;
        if (!NotificationMaskCatalog.IsKnown(categories))
        {
            issues.Add(SimulationCodes.CategoriesInvalid);
        }
        else if (preference.Enabled && categories == NotificationCategoryFilter.None)
        {
            issues.Add(SimulationCodes.CategoriesEmpty);
        }

        var severities = preference.Filter.Severities;
        if (!NotificationMaskCatalog.IsKnown(severities))
        {
            issues.Add(SimulationCodes.SeveritiesInvalid);
        }

        if (pushover && (severities & NotificationSeverityFilter.Information) != 0)
        {
            issues.Add(SimulationCodes.PushoverSeverityUnsupported);
        }

        if (preference.Enabled && (severities & NotificationSeverityFilter.All) == 0)
        {
            issues.Add(SimulationCodes.SeveritiesEmpty);
        }
    }
}
