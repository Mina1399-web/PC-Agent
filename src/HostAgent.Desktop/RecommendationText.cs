using System.Linq;
using HostAgent.Core.Dashboard;
using Guided = HostAgent.GuidedRecommendations;

namespace HostAgent.Desktop;

internal static class RecommendationText
{
    internal static Recommendation Localize(Recommendation card,DashboardSnapshot view,DesktopLocalization language)
    {
        string T(string source,params object?[] args)=>language.Text(source,args);
        return card.Code switch
        {
            "sustained_cpu"=>card with
            {
                Title=T("InvestigateSustainedCPUUtilization"),Evidence=T("CPUAtLeast90ForAtLeast4MinutesWithinTheLast6Minutes"),
                Benefit=T("InAppStartupListCanHelpIdentifyPossibleCausesButIsReadOnly"),
                Impact=T("DisablingAutomaticStartupMayDelaySynchronizationOrOtherAppFeatures"),Rollback=T("YouCanEnableTheItemAgainInStartupSettings")
            },
            "sustained_memory"=>card with
            {
                Title=T("InvestigateMemoryPressure"),Evidence=T("RAMAtLeast90ForAtLeast4MinutesWithinTheLast6Minutes"),
                Benefit=T("InAppAppListCanHelpReviewMemoryUseButIsReadOnly"),
                Impact=T("UninstallingIsNotRequiredFirstReviewAppUsageOnTheDashboard"),Rollback=T("YouCanReopenAClosedAppUnsavedDataMayNotBeRecoverable")
            },
            "analyze_crash"=>card with
            {
                Title=T("InvestigateTheCauseOfAWindowsCrash"),
                Evidence=T("CodeConfidenceRefersToTheStopCodeClassificationNotTheIdentificationO",view.Incidents.First(x=>x.Id==card.IncidentId).Code,view.Incidents.First(x=>x.Id==card.IncidentId).Confidence),
                Benefit=T("ComparingWEREventsWithTheDumpMayHelpNarrowDownTheCauseOfTheCrash"),Impact=T("AutomaticDriverChangesAreUnavailableThisEvidenceDoesNotIdentifyASpec"),
                Rollback=T("ThisDiagnosticCheckIsReadOnlyAndDoesNotChangeWindows")
            },
            "inspect_service_failure"=>ServiceFailure(card,language),
            var code when code.StartsWith("disk_space:",System.StringComparison.Ordinal)=>Disk(card,view,language),
            _=>card with{Title=T("Recommendations"),Evidence=T("DetailsForThisRecommendationAreUnavailable"),Benefit="—",Impact="—",Rollback="—"}
        };
    }

    internal static string EmptyStatusKey(DashboardSnapshot view, System.DateTimeOffset now)
    {
        if (ViewFreshness.IsFresh(view.GeneratedAtUtc, now)
            && view.Incidents.Any(incident => incident.AtUtc <= now && incident.ResolvedAtUtc is null
                && incident.State is ("Detected" or "Active" or "Acknowledged" or "RemediationProposed"
                    or "RemediationPendingApproval" or "Remediating" or "Escalated")))
            return "OrbitRecommendationsSummaryOpenIncidentsNoRepair";
        return OrbitRecommendationEvidenceAvailability.HasCurrentEvidence(view, now)
            ? "OrbitRecommendationsSummaryEmpty" : "OrbitRecommendationsSummaryEvidenceUnavailable";
    }

    private static Recommendation ServiceFailure(Recommendation card, DesktopLocalization language)
    {
        var guidedLanguage = language.Culture.TwoLetterISOLanguageName switch
        {
            "cs" => Guided.GuidedLanguage.Czech,
            "de" => Guided.GuidedLanguage.German,
            _ => Guided.GuidedLanguage.English
        };
        var code = Guided.RecommendationCode.InspectServiceFailure;
        return card with
        {
            Title = Guided.GuidedRecommendationLocalizer.NarrativeTitle(code, guidedLanguage),
            Evidence = Guided.GuidedRecommendationLocalizer.ObservedFacts(code, guidedLanguage),
            Benefit = Guided.GuidedRecommendationLocalizer.PossibleBenefit(code, guidedLanguage),
            Impact = Guided.GuidedRecommendationLocalizer.Impact(code, guidedLanguage),
            Rollback = Guided.GuidedRecommendationLocalizer.Risk(code, guidedLanguage)
        };
    }

    private static Recommendation Disk(Recommendation card,DashboardSnapshot view,DesktopLocalization language)
    {
        var disk=view.Disks.First(x=>"disk_space:"+x.Drive==card.Code);
        string T(string source,params object?[] args)=>language.Text(source,args);
        return card with{Title=T("CheckSpaceOnDisk",disk.Drive),Evidence=T("FreeSpaceB",100d*disk.FreeBytes/disk.CapacityBytes,disk.FreeBytes),
            Benefit=T("FreeingUpSpaceMayHelpAppsAndUpdatesAnEstimateOfTheSpeedImprovementIs"),
            Impact=T("DiskMaintenanceImpact"),Rollback=T("DiskMaintenanceRestore")};
    }
}
