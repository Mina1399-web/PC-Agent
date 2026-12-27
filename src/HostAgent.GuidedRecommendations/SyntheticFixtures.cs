using System.Globalization;

namespace HostAgent.GuidedRecommendations;

public sealed record SyntheticScenario(
    string Id,
    LocalizedText Title,
    LocalizedText Description,
    IReadOnlyList<GuidedRecommendation> Recommendations,
    IReadOnlyList<RouteCapability> Capabilities);

public static class SyntheticFixtures
{
    public static DriveLetter LowSpaceDrive { get; } = DriveLetter.Create('Q');

    public static DriveLetter OtherDrive { get; } = DriveLetter.Create('T');

    public static IncidentId CrashIncident { get; } =
        IncidentId.Create(Guid.Parse("11111111-2222-4333-8444-555555555555", CultureInfo.InvariantCulture));

    public static IReadOnlyList<SyntheticScenario> CreateScenarios() =>
    [
        new(
            "full",
            GuidedTextCatalog.Get("scenario.full.title"),
            GuidedTextCatalog.Get("scenario.full.description"),
            [
                SustainedCpu(EvidenceState.Current, RecommendationSeverity.Warning, GuidedAction.Startup, StartupRouteTarget.Instance),
                SustainedMemory(EvidenceState.Current, RecommendationSeverity.Warning, GuidedAction.Apps, AppsRouteTarget.Instance),
                DiskSpace(LowSpaceDrive, EvidenceState.Current, RecommendationSeverity.Critical, GuidedAction.Storage, new StorageRouteTarget(LowSpaceDrive)),
                AnalyzeCrash(EvidenceState.Current, RecommendationSeverity.Warning, GuidedAction.Investigate, new InvestigateRouteTarget(CrashIncident))
            ],
            [
                new(GuidedRoute.Startup(), RouteAvailability.Present),
                new(GuidedRoute.Apps(), RouteAvailability.Present),
                new(GuidedRoute.Storage(LowSpaceDrive), RouteAvailability.Present),
                new(GuidedRoute.Investigate(CrashIncident), RouteAvailability.Present)
            ]),
        new(
            "empty",
            GuidedTextCatalog.Get("scenario.empty.title"),
            GuidedTextCatalog.Get("scenario.empty.description"),
            [],
            []),
        new(
            "partial",
            GuidedTextCatalog.Get("scenario.partial.title"),
            GuidedTextCatalog.Get("scenario.partial.description"),
            [
                SustainedCpu(EvidenceState.Partial, RecommendationSeverity.Warning, GuidedAction.Startup, StartupRouteTarget.Instance),
                DiskSpace(LowSpaceDrive, EvidenceState.Current, RecommendationSeverity.Critical, GuidedAction.Storage, null)
            ],
            [
                new(GuidedRoute.Startup(), RouteAvailability.Present),
                new(GuidedRoute.Storage(LowSpaceDrive), RouteAvailability.Present)
            ]),
        new(
            "unknown",
            GuidedTextCatalog.Get("scenario.unknown.title"),
            GuidedTextCatalog.Get("scenario.unknown.description"),
            [SustainedMemory(EvidenceState.Current, RecommendationSeverity.Warning, GuidedAction.Apps, AppsRouteTarget.Instance)],
            [new(GuidedRoute.Apps(), RouteAvailability.Unknown)]),
        new(
            "unavailable",
            GuidedTextCatalog.Get("scenario.unavailable.title"),
            GuidedTextCatalog.Get("scenario.unavailable.description"),
            [DiskSpace(LowSpaceDrive, EvidenceState.Current, RecommendationSeverity.Critical, GuidedAction.Storage, new StorageRouteTarget(LowSpaceDrive))],
            [new(GuidedRoute.Storage(LowSpaceDrive), RouteAvailability.Unavailable)]),
        new(
            "mismatch",
            GuidedTextCatalog.Get("scenario.mismatch.title"),
            GuidedTextCatalog.Get("scenario.mismatch.description"),
            [DiskSpace(LowSpaceDrive, EvidenceState.Current, RecommendationSeverity.Critical, GuidedAction.Storage, new StorageRouteTarget(OtherDrive))],
            [
                new(GuidedRoute.Storage(LowSpaceDrive), RouteAvailability.Present),
                new(GuidedRoute.Storage(OtherDrive), RouteAvailability.Present)
            ]),
        new(
            "unsupported",
            GuidedTextCatalog.Get("scenario.unsupported.title"),
            GuidedTextCatalog.Get("scenario.unsupported.description"),
            [Unsupported()],
            []),
        new(
            "stale",
            GuidedTextCatalog.Get("scenario.stale.title"),
            GuidedTextCatalog.Get("scenario.stale.description"),
            [SustainedMemory(EvidenceState.Stale, RecommendationSeverity.Warning, GuidedAction.Apps, AppsRouteTarget.Instance)],
            [new(GuidedRoute.Apps(), RouteAvailability.Present)]),
        new(
            "denied",
            GuidedTextCatalog.Get("scenario.denied.title"),
            GuidedTextCatalog.Get("scenario.denied.description"),
            [AnalyzeCrash(EvidenceState.Denied, RecommendationSeverity.Warning, GuidedAction.Investigate, new InvestigateRouteTarget(CrashIncident))],
            [new(GuidedRoute.Investigate(CrashIncident), RouteAvailability.Present)])
    ];

    private static GuidedRecommendation SustainedCpu(
        EvidenceState evidence,
        RecommendationSeverity severity,
        GuidedAction action,
        GuidedRouteTarget? target)
        => new(
            RecommendationCode.SustainedCpu,
            action,
            target,
            evidence,
            severity,
            new RecommendationNarrative(
                GuidedTextCatalog.Get("narrative.sustained_cpu.title"),
                GuidedTextCatalog.Get("narrative.sustained_cpu.observed"),
                GuidedTextCatalog.Get("narrative.sustained_cpu.cause"),
                GuidedTextCatalog.Get("narrative.sustained_cpu.benefit"),
                GuidedTextCatalog.Get("narrative.sustained_cpu.impact"),
                GuidedTextCatalog.Get("narrative.sustained_cpu.risk"),
                GuidedTextCatalog.Get("narrative.sustained_cpu.next")));

    private static GuidedRecommendation SustainedMemory(
        EvidenceState evidence,
        RecommendationSeverity severity,
        GuidedAction action,
        GuidedRouteTarget? target)
        => new(
            RecommendationCode.SustainedMemory,
            action,
            target,
            evidence,
            severity,
            new RecommendationNarrative(
                GuidedTextCatalog.Get("narrative.sustained_memory.title"),
                GuidedTextCatalog.Get("narrative.sustained_memory.observed"),
                GuidedTextCatalog.Get("narrative.sustained_memory.cause"),
                GuidedTextCatalog.Get("narrative.sustained_memory.benefit"),
                GuidedTextCatalog.Get("narrative.sustained_memory.impact"),
                GuidedTextCatalog.Get("narrative.sustained_memory.risk"),
                GuidedTextCatalog.Get("narrative.sustained_memory.next")));

    private static GuidedRecommendation DiskSpace(
        DriveLetter drive,
        EvidenceState evidence,
        RecommendationSeverity severity,
        GuidedAction action,
        GuidedRouteTarget? target)
    {
        var code = RecommendationCode.DiskSpace(drive);
        return new(
            code,
            action,
            target,
            evidence,
            severity,
            new RecommendationNarrative(
                GuidedTextCatalog.Get("narrative.disk_space.title"),
                new LocalizedText(
                    GuidedTextCatalog.Format(GuidedLanguage.Czech, "narrative.disk_space.observed", drive.StableId),
                    GuidedTextCatalog.Format(GuidedLanguage.English, "narrative.disk_space.observed", drive.StableId),
                    GuidedTextCatalog.Format(GuidedLanguage.German, "narrative.disk_space.observed", drive.StableId)),
                GuidedTextCatalog.Get("narrative.disk_space.cause"),
                GuidedTextCatalog.Get("narrative.disk_space.benefit"),
                GuidedTextCatalog.Get("narrative.disk_space.impact"),
                GuidedTextCatalog.Get("narrative.disk_space.risk"),
                new LocalizedText(
                    GuidedTextCatalog.Format(GuidedLanguage.Czech, "narrative.disk_space.next", drive.StableId),
                    GuidedTextCatalog.Format(GuidedLanguage.English, "narrative.disk_space.next", drive.StableId),
                    GuidedTextCatalog.Format(GuidedLanguage.German, "narrative.disk_space.next", drive.StableId))));
    }

    private static GuidedRecommendation AnalyzeCrash(
        EvidenceState evidence,
        RecommendationSeverity severity,
        GuidedAction action,
        GuidedRouteTarget? target)
        => new(
            RecommendationCode.AnalyzeCrash,
            action,
            target,
            evidence,
            severity,
            new RecommendationNarrative(
                GuidedTextCatalog.Get("narrative.analyze_crash.title"),
                GuidedTextCatalog.Get("narrative.analyze_crash.observed"),
                GuidedTextCatalog.Get("narrative.analyze_crash.cause"),
                GuidedTextCatalog.Get("narrative.analyze_crash.benefit"),
                GuidedTextCatalog.Get("narrative.analyze_crash.impact"),
                GuidedTextCatalog.Get("narrative.analyze_crash.risk"),
                GuidedTextCatalog.Get("narrative.analyze_crash.next")),
            CrashIncident);

    private static GuidedRecommendation Unsupported()
        => new(
            RecommendationCode.Unsupported,
            GuidedAction.None,
            null,
            EvidenceState.Current,
            RecommendationSeverity.Info,
            new RecommendationNarrative(
                GuidedTextCatalog.Get("narrative.unsupported.title"),
                GuidedTextCatalog.Get("narrative.unsupported.observed"),
                GuidedTextCatalog.Get("narrative.unsupported.cause"),
                GuidedTextCatalog.Get("narrative.unsupported.benefit"),
                GuidedTextCatalog.Get("narrative.unsupported.impact"),
                GuidedTextCatalog.Get("narrative.unsupported.risk"),
                GuidedTextCatalog.Get("narrative.unsupported.next")));
}
