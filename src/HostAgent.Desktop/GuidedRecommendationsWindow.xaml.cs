using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using HostAgent.GuidedRecommendations;
using HostAgent.GuidedRecommendations.Dashboard;
using CoreDashboard = global::HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

internal sealed record GuidedDashboardSnapshot(CoreDashboard.DashboardSnapshot? Snapshot, string State);

public partial class GuidedRecommendationsWindow
{
    private static readonly DateTimeOffset SimulatedAt = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    private readonly IReadOnlyList<SyntheticScenario> _scenarios;
    private readonly bool _live;
    private readonly Func<GuidedDashboardSnapshot>? _snapshotProvider;
    private readonly Func<DateTimeOffset> _utcNow;
    private System.Windows.Threading.DispatcherTimer? _liveTimer;
    private IReadOnlyList<DashboardGuidedRecommendation> _liveRecommendations = [];
    private LiveViewState _liveState = LiveViewState.Missing;
    private DateTimeOffset? _liveSnapshotAtUtc;
    private DateTimeOffset? _liveEvaluatedAtUtc;
    private GuidedRecommendationCenter? _center;
    private GuidedRecommendation? _selectedRecommendation;
    private DashboardGuidedRecommendation? _selectedLive;
    private NavigationPreview? _preview;
    private SimulatedNavigationReceipt? _receipt;

    public GuidedRecommendationsWindow(GuidedLanguage initialLanguage = GuidedLanguage.English)
    {
        _live = false;
        _utcNow = static () => DateTimeOffset.UtcNow;
        _scenarios = SyntheticFixtures.CreateScenarios();
        InitializeComponent();
        LanguageSelector.ItemsSource = LanguageChoices();
        LanguageSelector.SelectedIndex = (int)initialLanguage;
        ScenarioList.ItemsSource = _scenarios.Select(x => new ScenarioDisplay(x.Title.For(SelectedLanguage), x)).ToArray();
        ScenarioList.SelectedIndex = 0;
    }

    internal GuidedRecommendationsWindow(
        GuidedLanguage initialLanguage,
        Func<GuidedDashboardSnapshot> snapshotProvider,
        Func<DateTimeOffset>? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(snapshotProvider);
        _live = true;
        _snapshotProvider = snapshotProvider;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _scenarios = [];
        InitializeComponent();
        ColumnsGrid.ColumnDefinitions[0].Width = new GridLength(0);
        ScenarioPanel.Visibility = Visibility.Collapsed;
        SimulateButton.Visibility = Visibility.Collapsed;
        ClearButton.Visibility = Visibility.Collapsed;
        ReceiptPanel.Visibility = Visibility.Collapsed;
        LanguageSelector.ItemsSource = LanguageChoices();
        LanguageSelector.SelectedIndex = (int)initialLanguage;
        _liveTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _liveTimer.Tick += (_, _) => ReloadLiveSnapshot();
        Loaded += (_, _) => _liveTimer.Start();
        Closed += (_, _) => _liveTimer.Stop();
        Activated += (_, _) => ReloadLiveSnapshot();
        ReloadLiveSnapshot();
    }

    private static string[] LanguageChoices() => new[]
    {
        GuidedTextCatalog.Text(GuidedLanguage.Czech, "language.cs"),
        GuidedTextCatalog.Text(GuidedLanguage.English, "language.en"),
        GuidedTextCatalog.Text(GuidedLanguage.German, "language.de")
    };

    private GuidedLanguage SelectedLanguage => (GuidedLanguage)LanguageSelector.SelectedIndex;

    internal void ReloadLiveSnapshot()
    {
        if (!_live || _snapshotProvider is null)
            return;

        var preferred = _selectedRecommendation;
        var source = _snapshotProvider();
        var now = _utcNow();
        var evaluation = EvaluateLiveSnapshot(source, now);
        _liveSnapshotAtUtc = source.Snapshot?.GeneratedAtUtc;
        _liveEvaluatedAtUtc = now;
        _liveState = evaluation.State;
        _liveRecommendations = evaluation.Recommendations;
        _receipt = null;
        RefreshRecommendationItems(preferred);
        UpdateDetails();
    }

    private static LiveEvaluation EvaluateLiveSnapshot(GuidedDashboardSnapshot source, DateTimeOffset now)
    {
        var snapshot = source.Snapshot;
        if (source.State == "stale")
            return new(LiveViewState.Stale, []);
        if (source.State != "connected" || snapshot is null)
            return new(LiveViewState.Missing, []);
        if (snapshot.Degraded)
            return new(LiveViewState.Degraded, []);
        if (!CoreDashboard.ViewFreshness.IsFresh(snapshot.GeneratedAtUtc, now))
            return new(LiveViewState.Stale, []);
        if (snapshot.Disks is null || snapshot.Incidents is null
            || snapshot.RecentCpu is null || snapshot.RecentMemory is null)
            return new(LiveViewState.Rejected, []);

        IReadOnlyList<CoreDashboard.Recommendation> engine;
        IReadOnlyList<DashboardGuidedRecommendation> adapted;
        try
        {
            engine = new CoreDashboard.RecommendationEngine().Evaluate(snapshot, now);
            adapted = new DashboardRecommendationAdapter().Adapt(new DashboardRecommendationRequest(
                snapshot, engine, now, RouteCapabilities: null));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            return new(LiveViewState.Rejected, []);
        }

        if (adapted.Count > 0)
            return new(LiveViewState.Recommendations, adapted);
        return new(engine.Count > 0 ? LiveViewState.Rejected : LiveViewState.Empty, []);
    }

    private void LanguageSelector_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ScenarioList is null)
            return;

        if (_live)
        {
            var selected = _selectedRecommendation;
            ApplyInterfaceText();
            RefreshRecommendationItems(selected);
            UpdateDetails();
            return;
        }

        var selectedScenario = SelectedScenario();
        var selectedCode = _selectedRecommendation?.Code.StableId;
        ApplyInterfaceText();
        RefreshScenarioItems();
        if (selectedScenario is not null)
            ScenarioList.SelectedItem = _scenarios.Select(x => new ScenarioDisplay(x.Title.For(SelectedLanguage), x))
                .Single(x => x.Scenario.Id == selectedScenario.Id);
        RefreshRecommendationItems();
        if (selectedCode is not null)
            RecommendationList.SelectedItem = RecommendationList.Items.OfType<RecommendationDisplay>()
                .SingleOrDefault(x => x.Recommendation.Code.StableId == selectedCode);
        UpdateDetails();
    }

    private void ScenarioList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_live || ScenarioList is null)
            return;

        var scenario = SelectedScenario();
        _center = scenario is null
            ? null
            : new GuidedRecommendationCenter(new FakeGuidedRouteCapabilityProvider(scenario.Capabilities));
        _selectedRecommendation = null;
        _selectedLive = null;
        _preview = null;
        _receipt = null;
        RefreshRecommendationItems();
        UpdateDetails();
    }

    private void RecommendationList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        var display = RecommendationList?.SelectedItem as RecommendationDisplay;
        _selectedRecommendation = display?.Recommendation;
        _selectedLive = display?.Live;
        _preview = !_live && _center is not null && _selectedRecommendation is not null
            ? _center.Preview(_selectedRecommendation)
            : null;
        _receipt = null;
        UpdateDetails();
    }

    private void SimulateButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_live || _center is null || _selectedRecommendation is null)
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
        SubtitleText.Text = GuidedTextCatalog.Text(language, _live ? "live.subtitle" : "app.subtitle");
        LanguageLabel.Text = GuidedTextCatalog.Text(language, "language.label");
        ScenariosHeading.Text = GuidedTextCatalog.Text(language, "scenarios.heading");
        RecommendationsHeading.Text = GuidedTextCatalog.Text(language, "recommendations.heading");
        DetailsHeading.Text = GuidedTextCatalog.Text(language, _live ? "live.details.heading" : "details.heading");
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
        FooterText.Text = GuidedTextCatalog.Text(language, _live ? "live.footer" : "footer.simulation");
    }

    private void RefreshScenarioItems()
    {
        ScenarioList.ItemsSource = _scenarios.Select(x => new ScenarioDisplay(x.Title.For(SelectedLanguage), x)).ToArray();
    }

    private void RefreshRecommendationItems(GuidedRecommendation? preferred = null)
    {
        if (_live)
        {
            RefreshLiveRecommendationItems(preferred);
            return;
        }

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
            _selectedLive = null;
            _preview = null;
        }
    }

    private void RefreshLiveRecommendationItems(GuidedRecommendation? preferred)
    {
        RecommendationList.ItemsSource = _liveRecommendations
            .Select(x => new RecommendationDisplay(
                x.Recommendation.Narrative.Title.For(SelectedLanguage),
                x.Recommendation,
                x))
            .ToArray();
        var target = preferred is null
            ? null
            : RecommendationList.Items.OfType<RecommendationDisplay>()
                .FirstOrDefault(x => SameRecommendation(x.Recommendation, preferred));
        if (target is not null)
            RecommendationList.SelectedItem = target;
        else if (RecommendationList.Items.Count > 0)
            RecommendationList.SelectedIndex = 0;
        else
        {
            _selectedRecommendation = null;
            _selectedLive = null;
            _preview = null;
            _receipt = null;
        }
    }

    private static bool SameRecommendation(GuidedRecommendation left, GuidedRecommendation right)
        => left.Code.StableId == right.Code.StableId
            && left.DeclaredAction == right.DeclaredAction
            && left.IncidentId?.StableId == right.IncidentId?.StableId
            && left.Target?.StableId == right.Target?.StableId;

    private void UpdateDetails()
    {
        ApplyInterfaceText();
        var language = SelectedLanguage;
        if (_live)
        {
            UpdateLiveDetails(language);
            return;
        }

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

    private void UpdateLiveDetails(GuidedLanguage language)
    {
        ScenarioDescription.Text = DescribeLiveSnapshot(language);
        SimulateButton.IsEnabled = false;
        SimulateHint.Text = GuidedTextCatalog.Text(language, "live.displayOnly");

        if (_selectedRecommendation is null || _selectedLive is null)
        {
            SelectedTitle.Text = _liveRecommendations.Count == 0
                ? GuidedTextCatalog.Text(language, "empty.heading")
                : GuidedTextCatalog.Text(language, "noSelection");
            CodeValue.Text = string.Empty;
            ActionValue.Text = string.Empty;
            TargetValue.Text = string.Empty;
            BoundRouteValue.Text = GuidedTextCatalog.Text(language, "value.notBound");
            StatusText.Text = _liveRecommendations.Count == 0
                ? DescribeLiveState(_liveState, language)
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
        var live = _selectedLive;
        var narrative = recommendation.Narrative;
        SelectedTitle.Text = narrative.Title.For(language);
        CodeValue.Text = recommendation.Code.StableId;
        ActionValue.Text = GuidedRecommendationLocalizer.Action(recommendation.DeclaredAction, language);
        TargetValue.Text = recommendation.Target?.StableId ?? GuidedTextCatalog.Text(language, "value.notBound");
        BoundRouteValue.Text = live.Route.StableId;
        StatusText.Text = GuidedTextCatalog.Text(language, "live.displayOnly");
        SeverityValue.Text = GuidedRecommendationLocalizer.Severity(recommendation.Severity, language);
        EvidenceValue.Text = GuidedRecommendationLocalizer.Evidence(recommendation.EvidenceState, language);
        RouteAvailabilityValue.Text = GuidedRecommendationLocalizer.RouteAvailability(live.RouteAvailability, language);
        ObservedFactsValue.Text = narrative.ObservedFacts.For(language);
        InferredCauseValue.Text = narrative.InferredCause.For(language);
        PossibleBenefitValue.Text = narrative.PossibleBenefit.For(language);
        ImpactValue.Text = narrative.Impact.For(language);
        RiskValue.Text = narrative.Risk.For(language);
        NextStepValue.Text = narrative.NextStep.For(language);
        UpdateReceipt();
    }

    private string DescribeLiveSnapshot(GuidedLanguage language)
    {
        var unavailable = GuidedTextCatalog.Text(language, "live.freshness.unavailable");
        var snapshotTime = _liveSnapshotAtUtc is { } snapshotAt
            ? FormatUtc(snapshotAt, language)
            : unavailable;
        var evaluatedTime = _liveEvaluatedAtUtc is { } evaluatedAt
            ? FormatUtc(evaluatedAt, language)
            : unavailable;
        var freshness = _liveState switch
        {
            LiveViewState.Recommendations or LiveViewState.Empty or LiveViewState.Rejected
                => GuidedTextCatalog.Text(language, "live.freshness.current"),
            LiveViewState.Stale => GuidedTextCatalog.Text(language, "live.freshness.stale"),
            LiveViewState.Degraded => GuidedTextCatalog.Text(language, "live.freshness.degraded"),
            _ => unavailable
        };
        return string.Format(
            GuidedTextCatalog.CultureFor(language),
            GuidedTextCatalog.Text(language, "live.snapshotSummary"),
            snapshotTime,
            evaluatedTime,
            freshness);
    }

    private static string FormatUtc(DateTimeOffset value, GuidedLanguage language)
        => value.UtcDateTime.ToString("g", GuidedTextCatalog.CultureFor(language)) + " UTC";

    private static string DescribeLiveState(LiveViewState state, GuidedLanguage language)
        => state switch
        {
            LiveViewState.Missing => GuidedTextCatalog.Text(language, "live.state.missing"),
            LiveViewState.Stale => GuidedTextCatalog.Text(language, "live.state.stale"),
            LiveViewState.Degraded => GuidedTextCatalog.Text(language, "live.state.degraded"),
            LiveViewState.Rejected => GuidedTextCatalog.Text(language, "live.state.rejected"),
            LiveViewState.Empty => GuidedTextCatalog.Text(language, "live.state.empty"),
            _ => GuidedTextCatalog.Text(language, "live.displayOnly")
        };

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

    private int recommendationsCount()
        => _live ? _liveRecommendations.Count : SelectedScenario()?.Recommendations.Count ?? 0;

    private enum LiveViewState
    {
        Missing,
        Stale,
        Degraded,
        Rejected,
        Empty,
        Recommendations
    }

    private sealed record LiveEvaluation(
        LiveViewState State,
        IReadOnlyList<DashboardGuidedRecommendation> Recommendations);

    private sealed record ScenarioDisplay(string Label, SyntheticScenario Scenario);

    private sealed record RecommendationDisplay(
        string Label,
        GuidedRecommendation Recommendation,
        DashboardGuidedRecommendation? Live = null);
}
