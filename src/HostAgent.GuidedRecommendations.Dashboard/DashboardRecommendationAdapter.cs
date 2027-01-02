using CoreDashboard = global::HostAgent.Core.Dashboard;

namespace HostAgent.GuidedRecommendations.Dashboard;

public sealed record DashboardRecommendationSource(
    CoreDashboard.DashboardSnapshot Snapshot,
    CoreDashboard.Recommendation EngineRecommendation,
    DateTimeOffset NowUtc);

public sealed record DashboardRecommendationRequest(
    CoreDashboard.DashboardSnapshot Snapshot,
    IReadOnlyList<CoreDashboard.Recommendation> EngineRecommendations,
    DateTimeOffset NowUtc,
    IGuidedRouteCapabilityProvider? RouteCapabilities = null);

public sealed record DashboardGuidedRecommendation(
    GuidedRecommendation Recommendation,
    GuidedRoute Route,
    RouteAvailability RouteAvailability);

public sealed class DashboardRecommendationAdapter
    : IGuidedRecommendationAdapter<DashboardRecommendationSource>
{
    public GuidedRecommendation? TryAdapt(DashboardRecommendationSource source)
        => TryAdaptCore(source)?.Recommendation;

    public GuidedRecommendation Adapt(DashboardRecommendationSource source)
        => TryAdapt(source) ?? FailClosed();

    public IReadOnlyList<DashboardGuidedRecommendation> Adapt(DashboardRecommendationRequest request)
    {
        if (request is null || request.Snapshot is null || request.EngineRecommendations is null)
            return [];
        if (!IsCoreInputBounded(request.Snapshot, request.NowUtc)) return [];

        // The dashboard is an adapter for Core's decisions, not a second
        // recommendation engine. Reject identities Core did not emit (for
        // example a ninth disk or a later incident) and adapt Core's canonical
        // records so callers cannot substitute a different target.
        var coreRecommendations = new CoreDashboard.RecommendationEngine()
            .Evaluate(request.Snapshot, request.NowUtc);
        if (request.EngineRecommendations.Count > coreRecommendations.Count) return [];

        var requested = new HashSet<RecommendationIdentity>();
        foreach (var recommendation in request.EngineRecommendations)
        {
            if (recommendation is null)
                return [];
            var identity = Identity(recommendation);
            if (!requested.Add(identity)
                || !coreRecommendations.Any(core => Identity(core) == identity))
                return [];
        }

        return coreRecommendations
            .Where(core => requested.Contains(Identity(core)))
            .Select(core => TryAdaptCanonical(new DashboardRecommendationSource(
                request.Snapshot, core, request.NowUtc)))
            .Where(candidate => candidate is not null)
            .Select(candidate => new DashboardGuidedRecommendation(
                candidate!.Recommendation,
                candidate.Route,
                ResolveAvailability(candidate.Route, request.RouteCapabilities)))
            .ToArray();
    }

    private static RecommendationIdentity Identity(CoreDashboard.Recommendation recommendation)
        => new(recommendation.Code, recommendation.Action, recommendation.IncidentId);

    private readonly record struct RecommendationIdentity(
        string Code,
        CoreDashboard.GuidedAction Action,
        string? IncidentId);

    private static AdaptedCandidate? TryAdaptCore(DashboardRecommendationSource? source)
    {
        var snapshot = source?.Snapshot;
        var recommendation = source?.EngineRecommendation;
        if (source is null || snapshot is null || recommendation is null
            || !IsCoreInputBounded(snapshot, source.NowUtc))
            return null;

        var identity = Identity(recommendation);
        var canonical = new CoreDashboard.RecommendationEngine()
            .Evaluate(snapshot, source.NowUtc)
            .FirstOrDefault(core => Identity(core) == identity);
        return canonical is null
            ? null
            : TryAdaptCanonical(source with { EngineRecommendation = canonical });
    }

    private static bool IsCoreInputBounded(CoreDashboard.DashboardSnapshot snapshot, DateTimeOffset now)
        => !snapshot.Degraded
            && CoreDashboard.ViewFreshness.IsFresh(snapshot.GeneratedAtUtc, now)
            && snapshot.RecentCpu is { Count: <= 512 }
            && snapshot.RecentCpu.All(sample => sample is not null)
            && snapshot.RecentMemory is { Count: <= 512 }
            && snapshot.RecentMemory.All(sample => sample is not null)
            && snapshot.Disks is { Count: <= 128 }
            && snapshot.Disks.All(disk => disk is not null)
            && snapshot.Incidents is { Count: <= 128 }
            && snapshot.Incidents.All(incident => incident is not null && incident.Code is not null);

    private static AdaptedCandidate? TryAdaptCanonical(DashboardRecommendationSource source)
    {
        var snapshot = source.Snapshot;
        var recommendation = source.EngineRecommendation;
        var now = source.NowUtc;
        if (snapshot.Degraded || !CoreDashboard.ViewFreshness.IsFresh(snapshot.GeneratedAtUtc, now))
            return null;
        if (!RecommendationCode.TryParse(recommendation.Code, out var code)
            || code.Kind == RecommendationCodeKind.Unsupported)
            return null;

        switch (code.Kind)
        {
            case RecommendationCodeKind.SustainedCpu:
                if (recommendation.Action != CoreDashboard.GuidedAction.Startup
                    || recommendation.IncidentId is not null
                    || !IsCompleteFresh(snapshot.DataState?.Cpu, now)
                    || !Sustained(snapshot.RecentCpu, now))
                    return null;
                return Build(code, GuidedAction.Startup, StartupRouteTarget.Instance, GuidedRoute.Startup());

            case RecommendationCodeKind.SustainedMemory:
                if (recommendation.Action != CoreDashboard.GuidedAction.Apps
                    || recommendation.IncidentId is not null
                    || !IsCompleteFresh(snapshot.DataState?.Memory, now)
                    || !Sustained(snapshot.RecentMemory, now))
                    return null;
                return Build(code, GuidedAction.Apps, AppsRouteTarget.Instance, GuidedRoute.Apps());

            case RecommendationCodeKind.DiskSpace:
                if (recommendation.Action != CoreDashboard.GuidedAction.Storage
                    || recommendation.IncidentId is not null
                    || code.Drive is not { } drive
                    || !IsCompleteFresh(snapshot.DataState?.Disks, now)
                    || !HasSingleLowSpaceDisk(snapshot, drive, now))
                    return null;
                return Build(code, GuidedAction.Storage, new StorageRouteTarget(drive), GuidedRoute.Storage(drive));

            case RecommendationCodeKind.AnalyzeCrash:
                if (recommendation.Action != CoreDashboard.GuidedAction.Investigate
                    || FindCrashIncident(snapshot, recommendation.IncidentId, now) is not { } incidentId)
                    return null;
                return Build(
                    code,
                    GuidedAction.Investigate,
                    new InvestigateRouteTarget(incidentId),
                    GuidedRoute.Investigate(incidentId),
                    incidentId);

            case RecommendationCodeKind.InspectServiceFailure:
                if (recommendation.Action != CoreDashboard.GuidedAction.Investigate
                    || !IncidentId.TryParse(recommendation.IncidentId, out var serviceIncidentId)
                    || !snapshot.Incidents.Any(incident => incident.Id == serviceIncidentId.StableId
                        && CoreDashboard.RecommendationEngine.IsOpenServiceIncident(incident, now)))
                    return null;
                return Build(code, GuidedAction.Investigate, new InvestigateRouteTarget(serviceIncidentId),
                    GuidedRoute.Investigate(serviceIncidentId), serviceIncidentId);

            default:
                return null;
        }
    }

    private static bool IsCompleteFresh(CoreDashboard.ViewDataState? state, DateTimeOffset now)
        => state is { Status: "available", Reason: null, AtUtc: { } at }
            && CoreDashboard.ViewFreshness.IsFresh(at, now);

    private static bool Sustained(IReadOnlyList<CoreDashboard.ViewMetric>? source, DateTimeOffset now)
    {
        if (source is null || source.Count > 512 || source.Any(sample => sample is null || sample.AtUtc > now))
            return false;

        var samples = source
            .Where(sample => sample is not null
                && sample.AtUtc <= now
                && now - sample.AtUtc <= TimeSpan.FromMinutes(6))
            .OrderBy(sample => sample.AtUtc)
            .ToArray();
        if (samples.Length < 5
            || !CoreDashboard.ViewFreshness.IsFresh(samples[^1].AtUtc, now)
            || samples[^1].AtUtc - samples[0].AtUtc < TimeSpan.FromMinutes(4))
            return false;

        return samples.All(sample => double.IsFinite(sample.Value) && sample.Value is >= 90 and <= 100)
            && samples.Zip(samples.Skip(1), (first, second) => second.AtUtc - first.AtUtc)
                .All(gap => gap > TimeSpan.Zero && gap <= TimeSpan.FromSeconds(90));
    }

    private static bool HasSingleLowSpaceDisk(
        CoreDashboard.DashboardSnapshot snapshot,
        DriveLetter expected,
        DateTimeOffset now)
    {
        if (snapshot.Disks is null || snapshot.Disks.Count > 128) return false;
        CoreDashboard.ViewDisk? matched = null;
        var matches = 0;
        foreach (var disk in snapshot.Disks ?? Array.Empty<CoreDashboard.ViewDisk>())
        {
            if (disk is null || !DriveLetter.TryParse(disk.Drive, out var drive) || drive != expected)
                continue;
            matches++;
            matched = disk;
        }

        if (matches != 1 || matched is null)
            return false;
        return matched.CapacityBytes > 0
            && matched.FreeBytes >= 0
            && matched.FreeBytes <= matched.CapacityBytes
            && CoreDashboard.ViewFreshness.IsFresh(matched.AtUtc, now)
            && matched.LowSpaceStatus == true;
    }

    private static IncidentId? FindCrashIncident(
        CoreDashboard.DashboardSnapshot snapshot,
        string? incidentText,
        DateTimeOffset now)
    {
        if (!IncidentId.TryParse(incidentText, out var incidentId))
            return null;

        if (snapshot.Incidents is null || snapshot.Incidents.Count > 128) return null;
        CoreDashboard.ViewIncident? matched = null;
        var matches = 0;
        foreach (var incident in snapshot.Incidents ?? Array.Empty<CoreDashboard.ViewIncident>())
        {
            if (incident is null
                || !IncidentId.TryParse(incident.Id, out var candidateId)
                || candidateId != incidentId)
                continue;
            matches++;
            matched = incident;
        }

        if (matches != 1 || matched is null)
            return null;
        if (matched.State is not ("Detected" or "Active" or "Acknowledged" or "RemediationProposed" or "RemediationPendingApproval" or "Remediating" or "Escalated") || matched.ResolvedAtUtc is not null)
            return null;
        if (matched.AtUtc > now || now - matched.AtUtc > TimeSpan.FromHours(24))
            return null;
        if (matched.Code is null
            || (!string.Equals(matched.Code, "windows_bugcheck", StringComparison.Ordinal)
                && !string.Equals(matched.Code, "bugcheck_irql_not_less_or_equal", StringComparison.Ordinal)))
            return null;
        return incidentId;
    }

    private static RouteAvailability ResolveAvailability(
        GuidedRoute route,
        IGuidedRouteCapabilityProvider? provider)
    {
        if (provider is null)
            return RouteAvailability.Unknown;
        RouteCapability? capability;
        try { capability = provider.GetCapability(route); }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        { return RouteAvailability.Unknown; }
        if (capability is null || capability.Route != route)
            return RouteAvailability.Unknown;
        return capability.Availability switch
        {
            RouteAvailability.Present => RouteAvailability.Present,
            RouteAvailability.Unavailable => RouteAvailability.Unavailable,
            RouteAvailability.Unknown => RouteAvailability.Unknown,
            _ => RouteAvailability.Unknown
        };
    }

    private static AdaptedCandidate Build(
        RecommendationCode code,
        GuidedAction action,
        GuidedRouteTarget target,
        GuidedRoute route,
        IncidentId? incidentId = null)
        => new(
            new GuidedRecommendation(
                code,
                action,
                target,
                EvidenceState.Current,
                RecommendationSeverity.Warning,
                CreateNarrative(code),
                incidentId),
            route);

    private static GuidedRecommendation FailClosed()
        => new(
            RecommendationCode.Unsupported,
            GuidedAction.None,
            null,
            EvidenceState.Partial,
            RecommendationSeverity.Info,
            CreateNarrative(RecommendationCode.Unsupported));

    private static RecommendationNarrative CreateNarrative(RecommendationCode code)
    {
        var drive = code.Drive?.StableId;
        return new RecommendationNarrative(
            Localize(language => GuidedRecommendationLocalizer.NarrativeTitle(code, language)),
            Localize(language => GuidedRecommendationLocalizer.ObservedFacts(code, language, drive)),
            Localize(language => GuidedRecommendationLocalizer.InferredCause(code, language)),
            Localize(language => GuidedRecommendationLocalizer.PossibleBenefit(code, language)),
            Localize(language => GuidedRecommendationLocalizer.Impact(code, language)),
            Localize(language => GuidedRecommendationLocalizer.Risk(code, language)),
            Localize(language => GuidedRecommendationLocalizer.NextStep(code, language, drive)));
    }

    private static LocalizedText Localize(Func<GuidedLanguage, string> text)
        => new(
            text(GuidedLanguage.Czech),
            text(GuidedLanguage.English),
            text(GuidedLanguage.German));

    private sealed record AdaptedCandidate(
        GuidedRecommendation Recommendation,
        GuidedRoute Route);
}
