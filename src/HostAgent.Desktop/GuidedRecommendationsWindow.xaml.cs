using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HostAgent.GuidedRecommendations;

namespace HostAgent.Desktop;

public partial class GuidedRecommendationsWindow
{
    private static readonly DateTimeOffset SimulatedAt = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    private readonly IReadOnlyList<SyntheticScenario> _scenarios = SyntheticFixtures.CreateScenarios();
    private GuidedRecommendationCenter? _center;
    private GuidedRecommendation? _selectedRecommendation;
    private NavigationPreview? _preview;
    private SimulatedNavigationReceipt? _receipt;

    public GuidedRecommendationsWindow(GuidedLanguage initialLanguage = GuidedLanguage.English)
    {
        InitializeComponent();
        LanguageSelector.ItemsSource = new[]
        {
            GuidedTextCatalog.Text(GuidedLanguage.Czech, "language.cs"),
            GuidedTextCatalog.Text(GuidedLanguage.English, "language.en"),
            GuidedTextCatalog.Text(GuidedLanguage.German, "language.de")
        };
        LanguageSelector.SelectedIndex = (int)initialLanguage;
        ScenarioList.ItemsSource = _scenarios.Select(x => new ScenarioDisplay(x.Title.For(SelectedLanguage), x)).ToArray();
        ScenarioList.SelectedIndex = 0;
    }

    private GuidedLanguage SelectedLanguage => (GuidedLanguage)LanguageSelector.SelectedIndex;

    private void LanguageSelector_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ScenarioList is null)
            return;

        var selectedScenario = SelectedScenario();
        var selectedCode = _selectedRecommendation?.Code.StableId;
        ApplyInterfaceText();
        RefreshScenarioItems();
        if (selectedScenario is not null)
            ScenarioList.SelectedItem = _scenarios.Select(x => new ScenarioDisplay(x.Title.For(SelectedLanguage), x))
                .Single(x => x.Scenario.Id == selectedScenario.Id);
        RefreshRecommendationItems();
        if (selectedCode is not null)
            RecommendationList.SelectedItem = _scenarios.SelectMany(x => x.Recommendations)
                .Select(x => new RecommendationDisplay(x.Narrative.Title.For(SelectedLanguage), x))
                .SingleOrDefault(x => x.Recommendation.Code.StableId == selectedCode);
        UpdateDetails();
    }

    private void ScenarioList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ScenarioList is null)
            return;

        var scenario = SelectedScenario();
        _center = scenario is null
            ? null
            : new GuidedRecommendationCenter(new FakeGuidedRouteCapabilityProvider(scenario.Capabilities));
        _selectedRecommendation = null;
        _preview = null;
        _receipt = null;
        RefreshRecommendationItems();
        UpdateDetails();
    }

    private void RecommendationList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        _selectedRecommendation = SelectedRecommendation();
        _preview = _center is null || _selectedRecommendation is null
            ? null
            : _center.Preview(_selectedRecommendation);
        _receipt = null;
        UpdateDetails();
    }

    private void SimulateButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_center is null || _selectedRecommendation is null)
            return;

        _receipt = _center.SimulateNavigation(_selectedRecommendation, SimulatedAt);
        UpdateReceipt();
    }

    private void ClearButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        _receipt = null;
        UpdateReceipt();
    }

    private SyntheticScenario? SelectedScenario()
        => (ScenarioList?.SelectedItem as ScenarioDisplay)?.Scenario;

    private GuidedRecommendation? SelectedRecommendation()
        => (RecommendationList?.SelectedItem as RecommendationDisplay)?.Recommendation;

    private void ApplyInterfaceText()
    {
        var language = SelectedLanguage;
        Title = GuidedTextCatalog.Text(language, "app.title");
        TitleText.Text = Title;
        SubtitleText.Text = GuidedTextCatalog.Text(language, "app.subtitle");
        LanguageLabel.Text = GuidedTextCatalog.Text(language, "language.label");
        ScenariosHeading.Text = GuidedTextCatalog.Text(language, "scenarios.heading");
        RecommendationsHeading.Text = GuidedTextCatalog.Text(language, "recommendations.heading");
        DetailsHeading.Text = GuidedTextCatalog.Text(language, "details.heading");
        CodeLabel.Text = GuidedTextCatalog.Text(language, "label.code");
        ActionLabel.Text = GuidedTextCatalog.Text(language, "label.declaredAction");
        TargetLabel.Text = GuidedTextCatalog.Text(language, "label.target");
        BoundRouteLabel.Text = GuidedTextCatalog.Text(language, "label.boundRoute");
        SeverityLabel.Text = GuidedTextCatalog.Text(language, "label.severity");
        EvidenceLabel.Text = GuidedTextCatalog.Text(language, "label.evidence");
        RouteAvailabilityLabel.Text = GuidedTextCatalog.Text(language, "label.routeAvailability");
        ObservedFactsLabel.Text = GuidedTextCatalog.Text(language, "label.observedFacts");
        InferredCauseLabel.Text = GuidedTextCatalog.Text(language, "label.inferredCause");
        PossibleBenefitLabel.Text = GuidedTextCatalog.Text(language, "label.possibleBenefit");
        ImpactLabel.Text = GuidedTextCatalog.Text(language, "label.impact");
        RiskLabel.Text = GuidedTextCatalog.Text(language, "label.risk");
        NextStepLabel.Text = GuidedTextCatalog.Text(language, "label.nextStep");
        SimulateButton.Content = GuidedTextCatalog.Text(language, "button.simulate");
        ClearButton.Content = GuidedTextCatalog.Text(language, "button.reset");
        ReceiptHeading.Text = GuidedTextCatalog.Text(language, "receipt.heading");
        FooterText.Text = GuidedTextCatalog.Text(language, "footer.simulation");
    }

    private void RefreshScenarioItems()
    {
        ScenarioList.ItemsSource = _scenarios.Select(x => new ScenarioDisplay(x.Title.For(SelectedLanguage), x)).ToArray();
    }

    private void RefreshRecommendationItems()
    {
        var scenario = SelectedScenario();
        var recommendations = scenario?.Recommendations ?? [];
        RecommendationList.ItemsSource = recommendations
            .Select(x => new RecommendationDisplay(x.Narrative.Title.For(SelectedLanguage), x))
            .ToArray();
        if (RecommendationList.Items.Count > 0)
            RecommendationList.SelectedIndex = 0;
        else
        {
            _selectedRecommendation = null;
            _preview = null;
        }
    }

    private void UpdateDetails()
    {
        ApplyInterfaceText();
        var language = SelectedLanguage;
        ScenarioDescription.Text = SelectedScenario()?.Description.For(language) ?? string.Empty;
        SimulateButton.IsEnabled = _selectedRecommendation is not null;
        SimulateHint.Text = _preview is null
            ? GuidedTextCatalog.Text(language, "noSelection")
            : _preview.Status == NavigationStatus.Ready
                ? GuidedTextCatalog.Text(language, "hint.simulateReady")
                : GuidedTextCatalog.Text(language, "hint.simulateRefused");

        if (_selectedRecommendation is null)
        {
            SelectedTitle.Text = recommendationsCount() == 0
                ? GuidedTextCatalog.Text(language, "empty.heading")
                : GuidedTextCatalog.Text(language, "noSelection");
            CodeValue.Text = string.Empty;
            ActionValue.Text = string.Empty;
            TargetValue.Text = string.Empty;
            BoundRouteValue.Text = GuidedTextCatalog.Text(language, "value.notBound");
            StatusText.Text = recommendationsCount() == 0
                ? GuidedTextCatalog.Text(language, "empty.body")
                : GuidedTextCatalog.Text(language, "noSelection");
            SeverityValue.Text = string.Empty;
            EvidenceValue.Text = string.Empty;
            RouteAvailabilityValue.Text = GuidedTextCatalog.Text(language, "value.notBound");
            ObservedFactsValue.Text = string.Empty;
            InferredCauseValue.Text = string.Empty;
            PossibleBenefitValue.Text = string.Empty;
            ImpactValue.Text = string.Empty;
            RiskValue.Text = string.Empty;
            NextStepValue.Text = string.Empty;
            UpdateReceipt();
            return;
        }

        var recommendation = _selectedRecommendation;
        var narrative = recommendation.Narrative;
        var preview = _preview;
        SelectedTitle.Text = narrative.Title.For(language);
        CodeValue.Text = recommendation.Code.StableId;
        ActionValue.Text = GuidedRecommendationLocalizer.Action(recommendation.DeclaredAction, language);
        TargetValue.Text = recommendation.Target?.StableId ?? GuidedTextCatalog.Text(language, "value.notBound");
        BoundRouteValue.Text = preview?.BoundRoute?.StableId ?? GuidedTextCatalog.Text(language, "value.notBound");
        StatusText.Text = preview is null
            ? GuidedTextCatalog.Text(language, "noSelection")
            : GuidedRecommendationLocalizer.DescribeStatus(preview, language);
        SeverityValue.Text = GuidedRecommendationLocalizer.Severity(recommendation.Severity, language);
        EvidenceValue.Text = GuidedRecommendationLocalizer.Evidence(recommendation.EvidenceState, language);
        RouteAvailabilityValue.Text = preview?.ObservedRouteAvailability is { } availability
            ? GuidedRecommendationLocalizer.RouteAvailability(availability, language)
            : GuidedTextCatalog.Text(language, "value.notBound");
        ObservedFactsValue.Text = narrative.ObservedFacts.For(language);
        InferredCauseValue.Text = narrative.InferredCause.For(language);
        PossibleBenefitValue.Text = narrative.PossibleBenefit.For(language);
        ImpactValue.Text = narrative.Impact.For(language);
        RiskValue.Text = narrative.Risk.For(language);
        NextStepValue.Text = narrative.NextStep.For(language);
        UpdateReceipt();
    }

    private void UpdateReceipt()
    {
        var language = SelectedLanguage;
        ReceiptPanel.Visibility = _receipt is null
            ? System.Windows.Visibility.Collapsed
            : System.Windows.Visibility.Visible;
        if (_receipt is null)
            return;

        var yes = GuidedTextCatalog.Text(language, "value.yes");
        var no = GuidedTextCatalog.Text(language, "value.no");
        ReceiptTarget.Text = string.Format(
            CultureInfo.CurrentCulture,
            GuidedTextCatalog.Text(language, "receipt.target"),
            _receipt.Target?.StableId ?? GuidedTextCatalog.Text(language, "value.notBound"));
        ReceiptStatus.Text = string.Format(
            CultureInfo.CurrentCulture,
            GuidedTextCatalog.Text(language, "receipt.status"),
            GuidedRecommendationLocalizer.StatusLabel(_receipt.Status, language));
        ReceiptTime.Text = string.Format(
            CultureInfo.CurrentCulture,
            GuidedTextCatalog.Text(language, "receipt.time"),
            _receipt.SimulatedAtUtc.ToString("g", GuidedTextCatalog.CultureFor(language)));
        ReceiptRepair.Text = string.Format(
            CultureInfo.CurrentCulture,
            GuidedTextCatalog.Text(language, "receipt.repair"),
            _receipt.RepairPerformed ? yes : no);
        ReceiptProductAction.Text = string.Format(
            CultureInfo.CurrentCulture,
            GuidedTextCatalog.Text(language, "receipt.productAction"),
            _receipt.ProductActionExecuted ? yes : no);
        ReceiptSafety.Text = GuidedTextCatalog.Text(language, "receipt.safety");
    }

    private int recommendationsCount() => SelectedScenario()?.Recommendations.Count ?? 0;

    private sealed record ScenarioDisplay(string Label, SyntheticScenario Scenario);

    private sealed record RecommendationDisplay(string Label, GuidedRecommendation Recommendation);
}
