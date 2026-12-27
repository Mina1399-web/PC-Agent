namespace HostAgent.GuidedRecommendations;

public enum GuidedAction
{
    None,
    Storage,
    Apps,
    Startup,
    Investigate
}

public enum GuidedRouteKind
{
    Startup,
    Apps,
    Storage,
    Investigate
}

public enum GuidedNavigationIntent
{
    InspectOnly
}

public enum RouteAvailability
{
    Present,
    Unavailable,
    Unknown
}

public abstract record GuidedRouteTarget
{
    protected GuidedRouteTarget() { }

    public abstract GuidedRouteKind Kind { get; }

    public abstract string StableId { get; }
}

public sealed record StartupRouteTarget : GuidedRouteTarget
{
    private StartupRouteTarget() { }

    public static StartupRouteTarget Instance { get; } = new();

    public override GuidedRouteKind Kind => GuidedRouteKind.Startup;

    public override string StableId => "startup";

    public override string ToString() => StableId;
}

public sealed record AppsRouteTarget : GuidedRouteTarget
{
    private AppsRouteTarget() { }

    public static AppsRouteTarget Instance { get; } = new();

    public override GuidedRouteKind Kind => GuidedRouteKind.Apps;

    public override string StableId => "apps";

    public override string ToString() => StableId;
}

public sealed record StorageRouteTarget : GuidedRouteTarget
{
    public StorageRouteTarget(DriveLetter drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        Drive = drive;
    }

    public DriveLetter Drive { get; }

    public override GuidedRouteKind Kind => GuidedRouteKind.Storage;

    public override string StableId => "storage:" + Drive.StableId;

    public override string ToString() => StableId;
}

public sealed record InvestigateRouteTarget : GuidedRouteTarget
{
    public InvestigateRouteTarget(IncidentId incident)
    {
        ArgumentNullException.ThrowIfNull(incident);
        Incident = incident;
    }

    public IncidentId Incident { get; }

    public override GuidedRouteKind Kind => GuidedRouteKind.Investigate;

    public override string StableId => "investigate:" + Incident.StableId;

    public override string ToString() => StableId;
}

public sealed record GuidedRoute
{
    private GuidedRoute(GuidedRouteKind kind, GuidedRouteTarget target)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        ArgumentNullException.ThrowIfNull(target);
        if (kind != target.Kind)
            throw new ArgumentException("Route kind must match its target.", nameof(target));
        Kind = kind;
        Target = target;
    }

    public GuidedRouteKind Kind { get; }

    public GuidedRouteTarget Target { get; }

    public string StableId => Target.StableId;

    public static GuidedRoute Startup() => new(GuidedRouteKind.Startup, StartupRouteTarget.Instance);

    public static GuidedRoute Apps() => new(GuidedRouteKind.Apps, AppsRouteTarget.Instance);

    public static GuidedRoute Storage(DriveLetter drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        return new GuidedRoute(GuidedRouteKind.Storage, new StorageRouteTarget(drive));
    }

    public static GuidedRoute Investigate(IncidentId incident)
    {
        ArgumentNullException.ThrowIfNull(incident);
        return new GuidedRoute(GuidedRouteKind.Investigate, new InvestigateRouteTarget(incident));
    }

    public override string ToString() => StableId;
}

public sealed record RouteCapability
{
    public RouteCapability(GuidedRoute route, RouteAvailability availability)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (!Enum.IsDefined(availability))
            throw new ArgumentOutOfRangeException(nameof(availability));
        Route = route;
        Availability = availability;
    }

    public GuidedRoute Route { get; }

    public RouteAvailability Availability { get; }
}

public interface IGuidedRouteCapabilityProvider
{
    RouteCapability GetCapability(GuidedRoute route);
}

public sealed class FakeGuidedRouteCapabilityProvider : IGuidedRouteCapabilityProvider
{
    private readonly IReadOnlyDictionary<string, RouteAvailability> _availability;

    public FakeGuidedRouteCapabilityProvider(IEnumerable<RouteCapability> capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var availability = new Dictionary<string, RouteAvailability>(StringComparer.Ordinal);
        foreach (var capability in capabilities)
        {
            ArgumentNullException.ThrowIfNull(capability);
            if (!availability.TryAdd(capability.Route.StableId, capability.Availability))
                throw new ArgumentException("Duplicate route capability.", nameof(capabilities));
        }
        _availability = availability;
    }

    public RouteCapability GetCapability(GuidedRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        var value = _availability.TryGetValue(route.StableId, out var availability)
            ? availability
            : RouteAvailability.Unknown;
        return new RouteCapability(route, value);
    }
}
