using System;
using System.Collections.Generic;
using System.Linq;
using HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

// Read-only evidence presentation only. This never approves a review or action.
// The individual evaluator still validates its own complete, fresh source.
internal static class LocalAutomationTelemetryScope
{
    private static readonly HashSet<string> Required = new(StringComparer.Ordinal)
    { "administration", "diagnostics", "publication", "collectors", "system", "cpu-memory", "disk", "process-services", "network", "event-log" };
    private static readonly Dictionary<string, HashSet<string>> KnownPartial = new(StringComparer.Ordinal)
    {
        ["collectors"] = new(StringComparer.Ordinal) { "collectors_partial" },
        ["cpu-memory"] = new(StringComparer.Ordinal) { "some_process_metrics_access_denied", "process_cpu_time_access_denied", "some_process_start_times_unavailable", "process_start_time_access_denied" },
        ["process-services"] = new(StringComparer.Ordinal) { "some_process_metrics_access_denied", "process_identity_access_denied", "some_executable_paths_unavailable" },
        ["network"] = new(StringComparer.Ordinal) { "network_adapter_list_truncated" },
    };

    // Preserve the original stronger gate for review eligibility.
    internal static bool IsGloballyHealthy(DashboardSnapshot snapshot) =>
        !snapshot.Degraded && snapshot.Health is { Count: <=16 } && snapshot.Health.All(item=>item is not null && !item.Degraded);

    internal static bool CanShowReadOnlyEvidence(DashboardSnapshot snapshot)
    {
        if (IsGloballyHealthy(snapshot)) return true;
        if (!snapshot.Degraded || snapshot.AutomationReadOnlyEvidenceReady != true || snapshot.Health is not { Count: >0 and <=16 } health) return false;
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var aggregatePartial=false;
        var scopePartial=false;
        foreach(var item in health)
        {
            if(item is null || item.Component is null || !seen.Add(item.Component) ||
                (!Required.Contains(item.Component) && item.Component!="collection_worker") ||
                item.Reasons is not { Count: <=8 } reasons || reasons.Distinct(StringComparer.Ordinal).Count()!=reasons.Count)
                return false;
            if (item.Degraded)
            {
                var expectedCode=item.Component=="collectors"?"collectors_partial":"collector_partial";
                if (item.Code!=expectedCode || reasons.Count==0 || !KnownPartial.TryGetValue(item.Component,out var allowed) ||
                    reasons.Any(reason=>!allowed.Contains(reason))) return false;
                if(item.Component=="collectors") aggregatePartial=true; else scopePartial=true;
            }
            else if(item.Component is "administration" or "diagnostics" or "publication" or "collection_worker" or "collectors")
            {
                if(item.Code!="healthy" || reasons.Count!=0) return false;
            }
            else if(item.Component=="disk" && item.Code=="optional_smart_unavailable")
            {
                if(reasons.Count!=1 || reasons[0]!="smart_health_unavailable") return false;
            }
            else if(item.Component=="process-services" && item.Code=="optional_process_paths_unavailable")
            {
                if(reasons.Count!=1 || reasons[0]!="some_executable_paths_unavailable") return false;
            }
            else if(item.Code!="collector_healthy" || reasons.Count!=0) return false;
        }
        return aggregatePartial && scopePartial && Required.IsSubsetOf(seen);
    }
}
