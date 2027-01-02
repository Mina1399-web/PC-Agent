namespace HostAgent.GuidedRecommendations;

public enum NavigationStatus
{
    Ready,
    UnsupportedCode,
    RouteMissing,
    RouteUnavailable,
    RouteUnknown,
    TargetMismatch,
    EvidenceStale,
    EvidencePartial,
    EvidenceDenied
}

public sealed record NavigationPreview
{
    internal NavigationPreview(
        NavigationStatus status,
        GuidedRoute? boundRoute,
        GuidedRecommendation recommendation,
        RouteAvailability? observedRouteAvailability)
    {
        if (!Enum.IsDefined(status))
            throw new ArgumentOutOfRangeException(nameof(status));
        ArgumentNullException.ThrowIfNull(recommendation);
        if (status == NavigationStatus.Ready && boundRoute is null)
            throw new ArgumentException("Ready previews require a bound route.", nameof(boundRoute));
        if (status != NavigationStatus.Ready && boundRoute is not null)
            throw new ArgumentException("Refused previews must not bind a route.", nameof(boundRoute));
        Status = status;
        BoundRoute = boundRoute;
        Recommendation = recommendation;
        ObservedRouteAvailability = observedRouteAvailability;
    }

    public NavigationStatus Status { get; }

    public GuidedRoute? BoundRoute { get; }

    public GuidedRecommendation Recommendation { get; }

    public RouteAvailability? ObservedRouteAvailability { get; }

    public bool CanNavigate => Status == NavigationStatus.Ready && BoundRoute is not null;

    public GuidedNavigationIntent Intent => GuidedNavigationIntent.InspectOnly;

    public bool RequiresExistingProductGateForChanges => true;

    public RecommendationCode Code => Recommendation.Code;

    public RecommendationSeverity Severity => Recommendation.Severity;

    public EvidenceState EvidenceState => Recommendation.EvidenceState;
}

public sealed record SimulatedNavigationReceipt
{
    internal SimulatedNavigationReceipt(NavigationPreview preview, DateTimeOffset simulatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(preview);
        Status = preview.Status;
        Target = preview.BoundRoute;
        Recommendation = preview.Recommendation;
        SimulatedAtUtc = simulatedAtUtc;
    }

    public NavigationStatus Status { get; }

    public GuidedRoute? Target { get; }

    public GuidedRecommendation Recommendation { get; }

    public DateTimeOffset SimulatedAtUtc { get; }

    public bool Accepted => Status == NavigationStatus.Ready && Target is not null;

    public GuidedNavigationIntent Intent => GuidedNavigationIntent.InspectOnly;

    public bool RepairPerformed => false;

    public bool ProductActionExecuted => false;
}

public sealed class GuidedRecommendationCenter
{
    private readonly IGuidedRouteCapabilityProvider _provider;

    public GuidedRecommendationCenter(IGuidedRouteCapabilityProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
    }

    public NavigationPreview Preview(GuidedRecommendation recommendation)
    {
        ArgumentNullException.ThrowIfNull(recommendation);
        var (status, expectedRoute) = ValidateRecommendation(recommendation);
        if (status != NavigationStatus.Ready)
            return new NavigationPreview(status, null, recommendation, null);

        var capability = _provider.GetCapability(expectedRoute!);
        if (capability is null)
            return new NavigationPreview(NavigationStatus.RouteUnknown, null, recommendation, null);
        if (capability.Route != expectedRoute)
            return new NavigationPreview(NavigationStatus.TargetMismatch, null, recommendation, capability.Availability);

        var availability = capability.Availability;
        if (availability == RouteAvailability.Unavailable)
            return new NavigationPreview(NavigationStatus.RouteUnavailable, null, recommendation, availability);
        if (availability != RouteAvailability.Present)
            return new NavigationPreview(NavigationStatus.RouteUnknown, null, recommendation, availability);

        var evidenceStatus = recommendation.EvidenceState switch
        {
            EvidenceState.Current => NavigationStatus.Ready,
            EvidenceState.Stale => NavigationStatus.EvidenceStale,
            EvidenceState.Partial => NavigationStatus.EvidencePartial,
            EvidenceState.Denied => NavigationStatus.EvidenceDenied,
            _ => throw new InvalidOperationException("Unsupported evidence state.")
        };
        if (evidenceStatus != NavigationStatus.Ready)
            return new NavigationPreview(evidenceStatus, null, recommendation, availability);

        return new NavigationPreview(NavigationStatus.Ready, expectedRoute, recommendation, availability);
    }

    public SimulatedNavigationReceipt SimulateNavigation(GuidedRecommendation recommendation, DateTimeOffset simulatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(recommendation);
        var preview = Preview(recommendation);
        return new SimulatedNavigationReceipt(preview, simulatedAtUtc);
    }

    private static (NavigationStatus Status, GuidedRoute? Route) ValidateRecommendation(GuidedRecommendation recommendation)
    {
        var code = recommendation.Code;
        if (code.Kind == RecommendationCodeKind.Unsupported)
            return (NavigationStatus.UnsupportedCode, null);

        GuidedAction expectedAction;
        GuidedRouteTarget expectedTarget;
        GuidedRoute expectedRoute;
        switch (code.Kind)
        {
            case RecommendationCodeKind.SustainedCpu:
                expectedAction = GuidedAction.Startup;
                expectedTarget = StartupRouteTarget.Instance;
                expectedRoute = GuidedRoute.Startup();
                break;
            case RecommendationCodeKind.SustainedMemory:
                expectedAction = GuidedAction.Apps;
                expectedTarget = AppsRouteTarget.Instance;
                expectedRoute = GuidedRoute.Apps();
                break;
            case RecommendationCodeKind.DiskSpace:
                if (code.Drive is null)
                    return (NavigationStatus.RouteMissing, null);
                expectedAction = GuidedAction.Storage;
                expectedTarget = new StorageRouteTarget(code.Drive);
                expectedRoute = GuidedRoute.Storage(code.Drive);
                break;
            case RecommendationCodeKind.AnalyzeCrash:
            case RecommendationCodeKind.InspectServiceFailure:
                if (recommendation.IncidentId is null)
                    return (NavigationStatus.RouteMissing, null);
                expectedAction = GuidedAction.Investigate;
                expectedTarget = new InvestigateRouteTarget(recommendation.IncidentId);
                expectedRoute = GuidedRoute.Investigate(recommendation.IncidentId);
                break;
            default:
                return (NavigationStatus.UnsupportedCode, null);
        }

        if (recommendation.DeclaredAction == GuidedAction.None)
            return (NavigationStatus.RouteMissing, null);
        if (recommendation.DeclaredAction != expectedAction)
            return (NavigationStatus.TargetMismatch, null);
        if (recommendation.Target is null)
            return (NavigationStatus.RouteMissing, null);
        if (recommendation.Target != expectedTarget)
            return (NavigationStatus.TargetMismatch, null);
        if (code.Kind is not (RecommendationCodeKind.AnalyzeCrash or RecommendationCodeKind.InspectServiceFailure) && recommendation.IncidentId is not null)
            return (NavigationStatus.TargetMismatch, null);
        return (NavigationStatus.Ready, expectedRoute);
    }
}
