using Xunit;
using Adapter = HostAgent.GuidedRecommendations.Dashboard;
using CoreDashboard = global::HostAgent.Core.Dashboard;
using Guided = HostAgent.GuidedRecommendations;

namespace HostAgent.GuidedRecommendations.Dashboard.Tests;

public sealed class DashboardRecommendationAdapterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly string IncidentIdText = "11111111111111111111111111111111";
    private static readonly string OtherIncidentIdText = "22222222222222222222222222222222";

    [Fact]
    public void MapsAllFourEngineRecommendationsToExactTypedTargetsAndRoutes()
    {
        var snapshot = Snapshot(
            recentCpu: Samples(95),
            recentMemory: Samples(92),
            disks: new[] { Disk("C:", true) },
            incidents: new[] { Crash("Active", "bugcheck_irql_not_less_or_equal", Now.AddMinutes(-30), IncidentIdText) });
        var engine = new[]
        {
            EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Startup),
            EngineRecommendation("sustained_memory", CoreDashboard.GuidedAction.Apps),
            EngineRecommendation("disk_space:C:", CoreDashboard.GuidedAction.Storage),
            EngineRecommendation("analyze_crash", CoreDashboard.GuidedAction.Investigate, IncidentIdText)
        };
        var provider = new FixedCapabilityProvider(
            route => new Guided.RouteCapability(route, Guided.RouteAvailability.Present));

        var results = Adapt(snapshot, provider, engine);

        Assert.Equal(4, results.Count);
        var cpu = results.Single(x => x.Recommendation.Code.Kind == Guided.RecommendationCodeKind.SustainedCpu);
        Assert.Equal("sustained_cpu", cpu.Recommendation.Code.StableId);
        Assert.Equal(Guided.GuidedAction.Startup, cpu.Recommendation.DeclaredAction);
        Assert.Same(Guided.StartupRouteTarget.Instance, cpu.Recommendation.Target);
        Assert.Equal("startup", cpu.Route.StableId);
        Assert.Equal(Guided.RouteAvailability.Present, cpu.RouteAvailability);
        Assert.Equal(Guided.EvidenceState.Current, cpu.Recommendation.EvidenceState);
        Assert.Null(cpu.Recommendation.IncidentId);
        AssertFixedNarrative(cpu.Recommendation);

        var memory = results.Single(x => x.Recommendation.Code.Kind == Guided.RecommendationCodeKind.SustainedMemory);
        Assert.Equal("sustained_memory", memory.Recommendation.Code.StableId);
        Assert.Equal(Guided.GuidedAction.Apps, memory.Recommendation.DeclaredAction);
        Assert.Same(Guided.AppsRouteTarget.Instance, memory.Recommendation.Target);
        Assert.Equal("apps", memory.Route.StableId);
        AssertFixedNarrative(memory.Recommendation);

        var disk = results.Single(x => x.Recommendation.Code.Kind == Guided.RecommendationCodeKind.DiskSpace);
        Assert.Equal("disk_space:C:", disk.Recommendation.Code.StableId);
        Assert.Equal(Guided.GuidedAction.Storage, disk.Recommendation.DeclaredAction);
        var diskTarget = Assert.IsType<Guided.StorageRouteTarget>(disk.Recommendation.Target);
        Assert.Equal("C:", diskTarget.Drive.StableId);
        Assert.Equal("storage:C:", disk.Route.StableId);
        AssertFixedNarrative(disk.Recommendation);

        var crash = results.Single(x => x.Recommendation.Code.Kind == Guided.RecommendationCodeKind.AnalyzeCrash);
        Assert.Equal("analyze_crash", crash.Recommendation.Code.StableId);
        Assert.Equal(Guided.GuidedAction.Investigate, crash.Recommendation.DeclaredAction);
        var crashTarget = Assert.IsType<Guided.InvestigateRouteTarget>(crash.Recommendation.Target);
        Assert.Equal(IncidentIdText, crashTarget.Incident.StableId);
        Assert.Equal(IncidentIdText, crash.Recommendation.IncidentId?.StableId);
        Assert.Equal("investigate:" + IncidentIdText, crash.Route.StableId);
        AssertFixedNarrative(crash.Recommendation);
    }

    [Theory]
    [InlineData("service_stopped")]
    [InlineData("service_crash")]
    public void ServiceInspectionBindsExactIncidentWithoutClaimingAvailabilityOrRepair(string code)
    {
        var incident = Crash("Active", code, Now.AddMinutes(-10), IncidentIdText)
            with { AffectedService = "PRIVATE_SERVICE_SENTINEL" };
        var snapshot = Snapshot(incidents: [incident]);
        var engine = Assert.Single(new CoreDashboard.RecommendationEngine().Evaluate(snapshot, Now));
        var result = Assert.Single(Adapt(snapshot, null, engine));
        Assert.Equal(Guided.RecommendationCodeKind.InspectServiceFailure, result.Recommendation.Code.Kind);
        Assert.Equal(Guided.GuidedAction.Investigate, result.Recommendation.DeclaredAction);
        Assert.Equal("investigate:" + IncidentIdText, result.Route.StableId);
        Assert.Equal(Guided.RouteAvailability.Unknown, result.RouteAvailability);
        Assert.Contains("read-only", result.Recommendation.Narrative.Risk.English);
        Assert.DoesNotContain("PRIVATE_SERVICE_SENTINEL", result.Recommendation.Narrative.ObservedFacts.English);
        AssertFixedNarrative(result.Recommendation);
        Assert.Empty(Adapt(snapshot, null, engine with { IncidentId = OtherIncidentIdText }));
        Assert.Empty(Adapt(snapshot, null, engine with { Action = CoreDashboard.GuidedAction.Startup }));
        Assert.Empty(Adapt(snapshot with { Incidents = [incident with { State = "Resolved" }] }, null, engine));
    }

    [Fact]
    public void MissingCapabilityProviderReportsUnknownAvailability()
    {
        var result = Assert.Single(Adapt(
            Snapshot(recentCpu: Samples(95)),
            null,
            EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Startup)));

        Assert.Equal("startup", result.Route.StableId);
        Assert.Equal(Guided.RouteAvailability.Unknown, result.RouteAvailability);
    }

    [Fact]
    public void OnlyExactTrustedCapabilityIsAccepted()
    {
        var snapshot = Snapshot(recentCpu: Samples(95));
        var engine = new[] { EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Startup) };

        var unavailable = Assert.Single(Adapt(
            snapshot,
            new FixedCapabilityProvider(route =>
                new Guided.RouteCapability(route, Guided.RouteAvailability.Unavailable)),
            engine));
        Assert.Equal(Guided.RouteAvailability.Unavailable, unavailable.RouteAvailability);

        var mismatched = Assert.Single(Adapt(
            snapshot,
            new FixedCapabilityProvider(_ =>
                new Guided.RouteCapability(Guided.GuidedRoute.Apps(), Guided.RouteAvailability.Present)),
            engine));
        Assert.Equal(Guided.RouteAvailability.Unknown, mismatched.RouteAvailability);

        var missing = Assert.Single(Adapt(
            snapshot,
            new FixedCapabilityProvider(_ => null),
            engine));
        Assert.Equal(Guided.RouteAvailability.Unknown, missing.RouteAvailability);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("denied")]
    [InlineData("stale")]
    [InlineData("missing")]
    [InlineData("snapshot-stale")]
    [InlineData("samples-low")]
    [InlineData("samples-insufficient")]
    public void InvalidCpuEvidenceFailsClosed(string variant)
    {
        var recentCpu = variant == "samples-low"
            ? Samples(89)
            : variant == "samples-insufficient"
                ? Samples(95).Take(4).ToArray()
                : Samples(95);
        var cpuState = variant switch
        {
            "partial" => State("partial"),
            "denied" => State("denied", reason: "access_denied"),
            "stale" => State("available", Now.AddMinutes(-4)),
            _ => State("available")
        };
        var snapshot = Snapshot(
            recentCpu: recentCpu,
            cpuState: cpuState,
            generatedAt: variant == "snapshot-stale" ? Now.AddMinutes(-4) : Now,
            includeStates: variant != "missing");

        Assert.Empty(Adapt(
            snapshot,
            null,
            EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Startup)));
    }

    [Fact]
    public void InvalidMemoryEvidenceFailsClosed()
    {
        var snapshot = Snapshot(recentMemory: Samples(92), memoryState: State("partial"));

        Assert.Empty(Adapt(
            snapshot,
            null,
            EngineRecommendation("sustained_memory", CoreDashboard.GuidedAction.Apps)));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("partial")]
    [InlineData("duplicate")]
    [InlineData("not-low")]
    [InlineData("wrong-drive")]
    [InlineData("missing")]
    public void InvalidDiskEvidenceFailsClosed(string variant)
    {
        CoreDashboard.ViewDisk[] disks = variant switch
        {
            "duplicate" => [Disk("C:", true), Disk("C:\\", true)],
            "not-low" => [Disk("C:", false)],
            "wrong-drive" => [Disk("D:", true)],
            "stale" => [Disk("C:", true, Now.AddMinutes(-4))],
            "missing" => [],
            _ => [Disk("C:", true)]
        };
        var snapshot = Snapshot(
            disks: disks,
            disksState: variant == "partial" ? State("partial") : State("available"));
        var code = "disk_space:C:";

        Assert.Empty(Adapt(snapshot, null, EngineRecommendation(code, CoreDashboard.GuidedAction.Storage)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("mismatch")]
    [InlineData("resolved")]
    [InlineData("failed")]
    [InlineData("old")]
    [InlineData("duplicate")]
    [InlineData("unrelated-code")]
    public void InvalidCrashEvidenceFailsClosed(string variant)
    {
        CoreDashboard.ViewIncident[] incidents = variant switch
        {
            "missing" => [],
            "mismatch" => [Crash("Active", "windows_bugcheck", Now.AddMinutes(-30), OtherIncidentIdText)],
            "resolved" => [Crash("Resolved", "windows_bugcheck", Now.AddMinutes(-30), IncidentIdText)],
            "failed" => [Crash("Failed", "windows_bugcheck", Now.AddMinutes(-30), IncidentIdText)],
            "old" => [Crash("Active", "windows_bugcheck", Now.AddHours(-25), IncidentIdText)],
            "duplicate" =>
            [
                Crash("Active", "windows_bugcheck", Now.AddMinutes(-30), IncidentIdText),
                Crash("Active", "windows_bugcheck", Now.AddMinutes(-20), IncidentIdText)
            ],
            "unrelated-code" => [Crash("Active", "unrelated_event", Now.AddMinutes(-30), IncidentIdText)],
            _ => [Crash("Active", "windows_bugcheck", Now.AddMinutes(-30), IncidentIdText)]
        };
        var incidentId = variant == "malformed" ? "not-a-guid" : IncidentIdText;
        var snapshot = Snapshot(incidents: incidents);

        Assert.Empty(Adapt(
            snapshot,
            null,
            EngineRecommendation("analyze_crash", CoreDashboard.GuidedAction.Investigate, incidentId)));
    }

    [Theory]
    [InlineData("unsupported")]
    [InlineData("mystery")]
    [InlineData("sustained_cpu ")]
    [InlineData("disk_space:C")]
    [InlineData("disk_space:1:")]
    [InlineData("disk_space:C:\\Users")]
    public void UnknownOrMalformedCodesFailClosed(string code)
    {
        var snapshot = Snapshot(recentCpu: Samples(95), disks: new[] { Disk("C:", true) });

        Assert.Empty(Adapt(snapshot, null, EngineRecommendation(code, CoreDashboard.GuidedAction.Storage)));
    }

    [Fact]
    public void InvalidTargetsAndAmbiguousEngineOutputFailClosed()
    {
        var snapshot = Snapshot(
            recentCpu: Samples(95),
            recentMemory: Samples(92),
            disks: new[] { Disk("C:", true) },
            incidents: new[] { Crash("Active", "windows_bugcheck", Now.AddMinutes(-30), IncidentIdText) });

        Assert.Empty(Adapt(
            snapshot,
            null,
            EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Apps)));
        Assert.Empty(Adapt(
            snapshot,
            null,
            EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Startup, IncidentIdText)));
        Assert.Empty(Adapt(
            snapshot,
            null,
            EngineRecommendation("disk_space:C:", CoreDashboard.GuidedAction.Storage, IncidentIdText)));
        Assert.Empty(Adapt(
            snapshot,
            null,
            EngineRecommendation("analyze_crash", CoreDashboard.GuidedAction.Investigate)));
        Assert.Empty(Adapt(
            snapshot,
            null,
            EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Startup),
            EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Startup)));
    }

    [Fact]
    public void SingleItemAdaptationReturnsRouteLessUnsupportedOnFailure()
    {
        var adapter = new Adapter.DashboardRecommendationAdapter();
        var source = new Adapter.DashboardRecommendationSource(
            Snapshot(recentCpu: Samples(95)),
            EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Apps),
            Now);

        Assert.Null(adapter.TryAdapt(source));
        var fallback = adapter.Adapt(source);
        Assert.Equal(Guided.RecommendationCode.Unsupported, fallback.Code);
        Assert.Equal(Guided.GuidedAction.None, fallback.DeclaredAction);
        Assert.Null(fallback.Target);
        Assert.Equal(Guided.EvidenceState.Partial, fallback.EvidenceState);
    }

    [Fact]
    public void ActualEngineOutputMapsAndUntrustedConflictingDuplicateIsRejected()
    {
        var snapshot = Snapshot(recentCpu: Samples(95), recentMemory: Samples(92),
            disks: [Disk("C:", true)],
            incidents: [Crash("Active", "windows_bugcheck", Now.AddMinutes(-30), IncidentIdText)]);
        var real = new CoreDashboard.RecommendationEngine().Evaluate(snapshot, Now);
        Assert.Equal(4, Adapt(snapshot, null, real.ToArray()).Count);
        Assert.Empty(Adapt(snapshot, null,
            EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Startup),
            EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Apps)));
    }

    [Fact]
    public void RecommendationForNinthDiskIsRejectedWhenCoreOnlyEvaluatesFirstEight()
    {
        var disks = Enumerable.Range(0, 9)
            .Select(index => Disk($"{(char)('C' + index)}:", true))
            .ToArray();
        var snapshot = Snapshot(disks: disks);
        var unselected = EngineRecommendation("disk_space:K:", CoreDashboard.GuidedAction.Storage);

        Assert.Empty(Adapt(snapshot, null, unselected));
        var adapter = new Adapter.DashboardRecommendationAdapter();
        var source = new Adapter.DashboardRecommendationSource(snapshot, unselected, Now);
        Assert.Null(adapter.TryAdapt(source));
        Assert.Equal(Guided.RecommendationCode.Unsupported, adapter.Adapt(source).Code);
    }

    [Fact]
    public void RecommendationForLaterIncidentIsRejectedWhenCoreSelectedTheFirstIncident()
    {
        var snapshot = Snapshot(incidents:
        [
            Crash("Active", "windows_bugcheck", Now.AddMinutes(-30), IncidentIdText),
            Crash("Active", "windows_bugcheck", Now.AddMinutes(-20), OtherIncidentIdText)
        ]);
        var unselected = EngineRecommendation(
            "analyze_crash", CoreDashboard.GuidedAction.Investigate, OtherIncidentIdText);

        Assert.Empty(Adapt(snapshot, null, unselected));
        var adapter = new Adapter.DashboardRecommendationAdapter();
        var source = new Adapter.DashboardRecommendationSource(snapshot, unselected, Now);
        Assert.Null(adapter.TryAdapt(source));
        Assert.Equal(Guided.RecommendationCode.Unsupported, adapter.Adapt(source).Code);
    }

    [Fact]
    public void MalformedCoreInputFailsClosedBeforeEngineEvaluation()
    {
        var snapshot = Snapshot(recentCpu: [null!]);
        var recommendation = EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Startup);
        var adapter = new Adapter.DashboardRecommendationAdapter();
        var source = new Adapter.DashboardRecommendationSource(snapshot, recommendation, Now);

        Assert.Null(adapter.TryAdapt(source));
        Assert.Equal(Guided.RecommendationCode.Unsupported, adapter.Adapt(source).Code);
        Assert.Empty(Adapt(snapshot, null, recommendation));
    }

    [Fact]
    public void DegradedFutureAndOversizedInputFailClosed()
    {
        var engine = EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Startup);
        var snapshot = Snapshot(recentCpu: Samples(95));
        Assert.Empty(Adapt(snapshot with { Degraded = true }, null, engine));
        Assert.Empty(Adapt(snapshot with { GeneratedAtUtc = Now.AddSeconds(1) }, null, engine));
        Assert.Empty(Adapt(snapshot with { RecentCpu = Samples(95).Append(new CoreDashboard.ViewMetric(Now.AddSeconds(1), 95)).ToArray() }, null, engine));
        Assert.Empty(Adapt(snapshot, null, Enumerable.Repeat(engine, 11).ToArray()));
    }

    [Theory]
    [InlineData("Open", "windows_bugcheck")]
    [InlineData("Active", "bugcheck_unknown")]
    [InlineData("", "windows_bugcheck")]
    public void UnknownIncidentStateOrCodeFailsClosed(string state, string code)
    {
        var snapshot = Snapshot(incidents: [Crash(state, code, Now.AddMinutes(-30), IncidentIdText)]);
        Assert.Empty(Adapt(snapshot, null, EngineRecommendation("analyze_crash", CoreDashboard.GuidedAction.Investigate, IncidentIdText)));
    }

    [Fact]
    public void FailedCapabilityLookupDoesNotInventAvailability()
    {
        var snapshot = Snapshot(recentCpu: Samples(95));
        var result = Assert.Single(Adapt(snapshot,
            new FixedCapabilityProvider(_ => throw new InvalidOperationException("synthetic failure")),
            EngineRecommendation("sustained_cpu", CoreDashboard.GuidedAction.Startup)));
        Assert.Equal(Guided.RouteAvailability.Unknown, result.RouteAvailability);
    }

    private static IReadOnlyList<Adapter.DashboardGuidedRecommendation> Adapt(
        CoreDashboard.DashboardSnapshot snapshot,
        Guided.IGuidedRouteCapabilityProvider? provider,
        params CoreDashboard.Recommendation[] engineRecommendations)
        => new Adapter.DashboardRecommendationAdapter().Adapt(
            new Adapter.DashboardRecommendationRequest(snapshot, engineRecommendations, Now, provider));

    private static void AssertFixedNarrative(Guided.GuidedRecommendation recommendation)
    {
        var code = recommendation.Code;
        var drive = code.Drive?.StableId;
        var languages = new[]
        {
            Guided.GuidedLanguage.Czech,
            Guided.GuidedLanguage.English,
            Guided.GuidedLanguage.German
        };
        foreach (var language in languages)
        {
            Assert.Equal(
                Guided.GuidedRecommendationLocalizer.NarrativeTitle(code, language),
                recommendation.Narrative.Title.For(language));
            Assert.Equal(
                Guided.GuidedRecommendationLocalizer.ObservedFacts(code, language, drive),
                recommendation.Narrative.ObservedFacts.For(language));
            Assert.Equal(
                Guided.GuidedRecommendationLocalizer.InferredCause(code, language),
                recommendation.Narrative.InferredCause.For(language));
            Assert.Equal(
                Guided.GuidedRecommendationLocalizer.PossibleBenefit(code, language),
                recommendation.Narrative.PossibleBenefit.For(language));
            Assert.Equal(
                Guided.GuidedRecommendationLocalizer.Impact(code, language),
                recommendation.Narrative.Impact.For(language));
            Assert.Equal(
                Guided.GuidedRecommendationLocalizer.Risk(code, language),
                recommendation.Narrative.Risk.For(language));
            Assert.Equal(
                Guided.GuidedRecommendationLocalizer.NextStep(code, language, drive),
                recommendation.Narrative.NextStep.For(language));
        }

        Assert.NotEqual("untrusted title", recommendation.Narrative.Title.English);
        Assert.NotEqual("untrusted evidence", recommendation.Narrative.ObservedFacts.English);
    }

    private static CoreDashboard.DashboardSnapshot Snapshot(
        IReadOnlyList<CoreDashboard.ViewMetric>? recentCpu = null,
        IReadOnlyList<CoreDashboard.ViewMetric>? recentMemory = null,
        IReadOnlyList<CoreDashboard.ViewDisk>? disks = null,
        IReadOnlyList<CoreDashboard.ViewIncident>? incidents = null,
        CoreDashboard.ViewDataState? cpuState = null,
        CoreDashboard.ViewDataState? memoryState = null,
        CoreDashboard.ViewDataState? disksState = null,
        DateTimeOffset? generatedAt = null,
        bool includeStates = true)
    {
        var snapshot = new CoreDashboard.DashboardSnapshot(
            generatedAt ?? Now,
            "Synthetic",
            true,
            false,
            new CoreDashboard.ViewMetric(Now.AddSeconds(-10), 95),
            new CoreDashboard.ViewMetric(Now.AddSeconds(-10), 92),
            null,
            disks ?? Array.Empty<CoreDashboard.ViewDisk>(),
            Array.Empty<CoreDashboard.ViewProcess>(),
            Array.Empty<CoreDashboard.ViewService>(),
            null,
            incidents ?? Array.Empty<CoreDashboard.ViewIncident>(),
            Array.Empty<CoreDashboard.ViewHealth>(),
            recentCpu ?? Array.Empty<CoreDashboard.ViewMetric>(),
            recentMemory ?? Array.Empty<CoreDashboard.ViewMetric>());
        return includeStates
            ? snapshot with
            {
                DataState = new CoreDashboard.ViewOverviewData(
                    cpuState ?? State("available"),
                    memoryState ?? State("available"),
                    State("available"),
                    disksState ?? State("available"),
                    State("available"),
                    State("available"),
                    State("available"))
            }
            : snapshot;
    }

    private static CoreDashboard.ViewDataState State(string status, DateTimeOffset? at = null, string? reason = null)
        => new("synthetic", at ?? Now.AddSeconds(-10), status, reason);

    private static IReadOnlyList<CoreDashboard.ViewMetric> Samples(double value, DateTimeOffset? end = null)
    {
        var last = end ?? Now.AddMinutes(-1);
        return Enumerable.Range(0, 5)
            .Select(index => new CoreDashboard.ViewMetric(last.AddMinutes(index - 4), value))
            .ToArray();
    }

    private static CoreDashboard.ViewDisk Disk(string drive, bool lowSpace, DateTimeOffset? at = null)
        => new(drive, lowSpace ? 1_000_000_000L : 5_000_000_000L, 10_000_000_000L, at ?? Now.AddSeconds(-30))
        {
            IsLowSpace = lowSpace
        };

    private static CoreDashboard.ViewIncident Crash(
        string state,
        string code,
        DateTimeOffset at,
        string incidentId)
        => new(incidentId, state, code, 80, "Warning", at, 1);

    private static CoreDashboard.Recommendation EngineRecommendation(
        string code,
        CoreDashboard.GuidedAction action,
        string? incidentId = null)
        => new(
            code,
            "untrusted title",
            "untrusted evidence",
            "untrusted benefit",
            "untrusted impact",
            "untrusted rollback",
            action,
            incidentId);

    private sealed class FixedCapabilityProvider(
        Func<Guided.GuidedRoute, Guided.RouteCapability?> getCapability)
        : Guided.IGuidedRouteCapabilityProvider
    {
        public Guided.RouteCapability GetCapability(Guided.GuidedRoute route)
            => getCapability(route)!;
    }
}
