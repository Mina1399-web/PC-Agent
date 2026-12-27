using HostAgent.GuidedRecommendations;
using Xunit;

namespace HostAgent.GuidedRecommendations.Tests;

public sealed class GuidedRecommendationCenterTests
{
    private static readonly DateTimeOffset SimulatedAt = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void KnownCodesBindToExactAllowlistedTargets()
    {
        var recommendations = FullScenarioRecommendations().ToDictionary(x => x.Code.StableId);
        var center = new GuidedRecommendationCenter(FullProvider());

        AssertReady(center, recommendations["sustained_cpu"], GuidedRoute.Startup(), "startup");
        AssertReady(center, recommendations["sustained_memory"], GuidedRoute.Apps(), "apps");
        AssertReady(center, recommendations["disk_space:Q:"], GuidedRoute.Storage(SyntheticFixtures.LowSpaceDrive), "storage:Q:");
        AssertReady(
            center,
            recommendations["analyze_crash"],
            GuidedRoute.Investigate(SyntheticFixtures.CrashIncident),
            "investigate:" + SyntheticFixtures.CrashIncident.StableId);
    }

    [Fact]
    public void UnsupportedCodeRefusesNavigation()
    {
        var recommendation = ScenarioRecommendation("unsupported");
        var preview = new GuidedRecommendationCenter(FullProvider()).Preview(recommendation);

        Assert.Equal(NavigationStatus.UnsupportedCode, preview.Status);
        Assert.Null(preview.BoundRoute);
        Assert.False(preview.CanNavigate);
    }

    [Fact]
    public void MissingTypedTargetRefusesNavigation()
    {
        var recommendation = Recreate(ScenarioRecommendation("disk_space:Q:"), clearTarget: true);
        var preview = new GuidedRecommendationCenter(FullProvider()).Preview(recommendation);

        Assert.Equal(NavigationStatus.RouteMissing, preview.Status);
        Assert.Null(preview.BoundRoute);
    }

    [Fact]
    public void ExactTargetMismatchRefusesNavigation()
    {
        var recommendation = Recreate(
            ScenarioRecommendation("disk_space:Q:"),
            target: new StorageRouteTarget(SyntheticFixtures.OtherDrive));
        var preview = new GuidedRecommendationCenter(FullProvider()).Preview(recommendation);

        Assert.Equal(NavigationStatus.TargetMismatch, preview.Status);
        Assert.Null(preview.BoundRoute);
    }

    [Fact]
    public void IncompatibleDeclaredActionRefusesNavigation()
    {
        var recommendation = Recreate(
            ScenarioRecommendation("sustained_cpu"),
            action: GuidedAction.Apps,
            target: AppsRouteTarget.Instance);
        var preview = new GuidedRecommendationCenter(FullProvider()).Preview(recommendation);

        Assert.Equal(NavigationStatus.TargetMismatch, preview.Status);
    }

    [Theory]
    [InlineData(EvidenceState.Stale, NavigationStatus.EvidenceStale)]
    [InlineData(EvidenceState.Partial, NavigationStatus.EvidencePartial)]
    [InlineData(EvidenceState.Denied, NavigationStatus.EvidenceDenied)]
    public void NonCurrentEvidenceRefusesNavigation(EvidenceState state, NavigationStatus expected)
    {
        var recommendation = Recreate(ScenarioRecommendation("sustained_cpu"), evidence: state);
        var preview = new GuidedRecommendationCenter(FullProvider()).Preview(recommendation);

        Assert.Equal(expected, preview.Status);
        Assert.Null(preview.BoundRoute);
        Assert.Equal(RouteAvailability.Present, preview.ObservedRouteAvailability);
    }

    [Theory]
    [InlineData(RouteAvailability.Unavailable, NavigationStatus.RouteUnavailable)]
    [InlineData(RouteAvailability.Unknown, NavigationStatus.RouteUnknown)]
    public void RouteReadinessRefusesNavigation(RouteAvailability availability, NavigationStatus expected)
    {
        var recommendation = ScenarioRecommendation("sustained_cpu");
        var provider = new FakeGuidedRouteCapabilityProvider([new(GuidedRoute.Startup(), availability)]);
        var preview = new GuidedRecommendationCenter(provider).Preview(recommendation);

        Assert.Equal(expected, preview.Status);
        Assert.Equal(availability, preview.ObservedRouteAvailability);
    }

    [Fact]
    public void ProviderRouteMismatchRefusesNavigation()
    {
        var recommendation = ScenarioRecommendation("sustained_cpu");
        var preview = new GuidedRecommendationCenter(new MismatchedProvider()).Preview(recommendation);

        Assert.Equal(NavigationStatus.TargetMismatch, preview.Status);
        Assert.Equal(RouteAvailability.Present, preview.ObservedRouteAvailability);
    }

    [Fact]
    public void SimulatedNavigationCreatesReadonlyReceiptWithoutMutation()
    {
        var recommendation = ScenarioRecommendation("sustained_cpu");
        var center = new GuidedRecommendationCenter(FullProvider());
        var receipt = center.SimulateNavigation(recommendation, SimulatedAt);

        Assert.True(receipt.Accepted);
        Assert.Equal(GuidedRoute.Startup(), receipt.Target);
        Assert.Equal(SimulatedAt, receipt.SimulatedAtUtc);
        Assert.Equal(GuidedNavigationIntent.InspectOnly, receipt.Intent);
        Assert.False(receipt.RepairPerformed);
        Assert.False(receipt.ProductActionExecuted);
        Assert.Same(recommendation, receipt.Recommendation);
        Assert.Equal("sustained_cpu", recommendation.Code.StableId);
        Assert.Equal(GuidedAction.Startup, recommendation.DeclaredAction);
        Assert.Equal(StartupRouteTarget.Instance, recommendation.Target);
    }

    [Fact]
    public void RefusedSimulationNeverClaimsATargetOrRepair()
    {
        var recommendation = ScenarioRecommendation("unsupported");
        var receipt = new GuidedRecommendationCenter(FullProvider()).SimulateNavigation(recommendation, SimulatedAt);

        Assert.False(receipt.Accepted);
        Assert.Null(receipt.Target);
        Assert.Equal(NavigationStatus.UnsupportedCode, receipt.Status);
        Assert.False(receipt.RepairPerformed);
        Assert.False(receipt.ProductActionExecuted);
    }

    [Fact]
    public void LocalizedCatalogHasCompleteThreeLanguageParity()
    {
        Assert.NotEmpty(GuidedTextCatalog.All);
        foreach (var entry in GuidedTextCatalog.All)
        {
            Assert.NotEmpty(entry.Value.Czech);
            Assert.NotEmpty(entry.Value.English);
            Assert.NotEmpty(entry.Value.German);
            Assert.InRange(entry.Value.Czech.Length, 1, LocalizedText.MaxLength);
            Assert.InRange(entry.Value.English.Length, 1, LocalizedText.MaxLength);
            Assert.InRange(entry.Value.German.Length, 1, LocalizedText.MaxLength);
        }

        foreach (var status in Enum.GetValues<NavigationStatus>())
            Assert.Contains("status." + status, GuidedTextCatalog.All.Keys);
        foreach (var severity in Enum.GetValues<RecommendationSeverity>())
            Assert.Contains("severity." + severity, GuidedTextCatalog.All.Keys);
        foreach (var evidence in Enum.GetValues<EvidenceState>())
            Assert.Contains("evidence." + evidence, GuidedTextCatalog.All.Keys);
        foreach (var availability in Enum.GetValues<RouteAvailability>())
            Assert.Contains("route." + availability, GuidedTextCatalog.All.Keys);
    }

    [Theory]
    [InlineData("disk_space:Q:")]
    [InlineData("disk_space:q:\\")]
    public void DriveRecommendationParsesToExactCanonicalIdentity(string code)
    {
        Assert.True(RecommendationCode.TryParse(code, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal("disk_space:Q:", parsed.StableId);
        Assert.Equal(SyntheticFixtures.LowSpaceDrive, parsed.Drive);
        Assert.Equal("storage:Q:", GuidedRoute.Storage(parsed.Drive!).StableId);
    }

    [Theory]
    [InlineData("disk_space:Q")]
    [InlineData("disk_space:Q:\\Users")]
    [InlineData("disk_space:1:")]
    [InlineData("unsupported")]
    public void MalformedOrUnsupportedCodeCannotParse(string code)
    {
        Assert.False(RecommendationCode.TryParse(code, out var parsed));
        Assert.Null(parsed);
    }
    private static void AssertReady(
        GuidedRecommendationCenter center,
        GuidedRecommendation recommendation,
        GuidedRoute expectedRoute,
        string expectedTargetId)
    {
        var preview = center.Preview(recommendation);

        Assert.Equal(NavigationStatus.Ready, preview.Status);
        Assert.Equal(expectedRoute, preview.BoundRoute);
        Assert.Equal(expectedTargetId, preview.BoundRoute!.Target.StableId);
        Assert.True(preview.CanNavigate);
        Assert.Equal(RouteAvailability.Present, preview.ObservedRouteAvailability);
    }

    private static IReadOnlyList<GuidedRecommendation> FullScenarioRecommendations()
        => SyntheticFixtures.CreateScenarios().Single(x => x.Id == "full").Recommendations;

    private static GuidedRecommendation ScenarioRecommendation(string stableId)
        => stableId == "unsupported" ? SyntheticFixtures.CreateScenarios().Single(x => x.Id == "unsupported").Recommendations.Single() : FullScenarioRecommendations().Single(x => x.Code.StableId == stableId);

    private static GuidedRecommendation Recreate(
        GuidedRecommendation source,
        GuidedAction? action = null,
        GuidedRouteTarget? target = null,
        bool clearTarget = false,
        EvidenceState? evidence = null)
        => new(
            source.Code,
            action ?? source.DeclaredAction,
            clearTarget ? null : target ?? source.Target,
            evidence ?? source.EvidenceState,
            source.Severity,
            source.Narrative,
            source.IncidentId);

    private static FakeGuidedRouteCapabilityProvider FullProvider() => new(
    [
        new(GuidedRoute.Startup(), RouteAvailability.Present),
        new(GuidedRoute.Apps(), RouteAvailability.Present),
        new(GuidedRoute.Storage(SyntheticFixtures.LowSpaceDrive), RouteAvailability.Present),
        new(GuidedRoute.Investigate(SyntheticFixtures.CrashIncident), RouteAvailability.Present)
    ]);

    private sealed class MismatchedProvider : IGuidedRouteCapabilityProvider
    {
        public RouteCapability GetCapability(GuidedRoute route)
            => new(GuidedRoute.Apps(), RouteAvailability.Present);
    }
}
