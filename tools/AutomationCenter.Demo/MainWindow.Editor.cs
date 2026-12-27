using System.Globalization;
using System.Windows;

namespace HostAgent.AutomationCenter.Demo;

public partial class MainWindow
{
    private void ApplyEditor()
    {
        if (!TryParseDouble(EditorPrimaryTextBox.Text, out var primary) ||
            !TryParseDouble(EditorSecondaryTextBox.Text, out var secondary) ||
            !TryParseDouble(EditorMaxEvidenceAgeTextBox.Text, out var maxEvidenceAgeMinutes) ||
            !TryParseDouble(EditorCooldownTextBox.Text, out var cooldownMinutes) ||
            !TryParseDouble(EditorRateWindowTextBox.Text, out var rateWindowMinutes) ||
            !TryParseDouble(EditorPreviewLifetimeTextBox.Text, out var previewLifetimeMinutes) ||
            !int.TryParse(EditorMaxAttemptsTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxAttempts) ||
            !int.TryParse(EditorMaxExecutionsTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxExecutions))
        {
            SetStatus(_localization.Text(AutomationTextKeys.EditorInvalidNumber), isError: true);
            return;
        }

        if (!TryMinutesToTimeSpan(maxEvidenceAgeMinutes, out var maxEvidenceAge) ||
            !TryMinutesToTimeSpan(cooldownMinutes, out var cooldown) ||
            !TryMinutesToTimeSpan(rateWindowMinutes, out var rateWindow) ||
            !TryMinutesToTimeSpan(previewLifetimeMinutes, out var previewLifetime))
        {
            SetStatus(_localization.Text(AutomationTextKeys.EditorInvalid), isError: true);
            return;
        }

        var current = _configurations.Get(_selectedRuleId);
        var updated = current with
        {
            Enabled = EditorEnabledCheckBox.IsChecked == true,
            PrimaryThreshold = primary,
            SecondaryThreshold = secondary,
            MaxEvidenceAge = maxEvidenceAge,
            Cooldown = cooldown,
            MaxAttemptsPerWindow = maxAttempts,
            MaxExecutionsPerWindow = maxExecutions,
            RateWindow = rateWindow,
            PreviewLifetime = previewLifetime
        };
        if (!updated.IsValid(out var errorKey))
        {
            SetStatus(_localization.Text(errorKey), isError: true);
            return;
        }

        _configurations = _configurations.With(updated);
        DiscardPreviewInternal();
        EvaluateCurrentScenario();
        RefreshAll(reloadEditor: true);
        SetStatus(_localization.Text(AutomationTextKeys.EditorApplied), isError: false);
    }

    private void ResetEditor()
    {
        _configurations = _configurations.With(RuleConfiguration.Default(_selectedRuleId));
        DiscardPreviewInternal();
        EvaluateCurrentScenario();
        RefreshAll(reloadEditor: true);
        SetStatus(_localization.Text(AutomationTextKeys.EditorApplied), isError: false);
    }

    private string FormatNumber(double value) => value.ToString("0.##", _localization.Culture);

    private bool TryParseDouble(string text, out double value)
    {
        if (double.TryParse(text, NumberStyles.Float, _localization.Culture, out value) && double.IsFinite(value))
        {
            return true;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryMinutesToTimeSpan(double minutes, out TimeSpan duration)
    {
        if (!double.IsFinite(minutes) || minutes < 0 || minutes > 1_000_000)
        {
            duration = default;
            return false;
        }

        duration = TimeSpan.FromMinutes(minutes);
        return true;
    }
}
