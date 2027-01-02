using System.Collections.Concurrent;
using HostAgent.Core.Orchestration;
using HostAgent.Infrastructure.Security;
namespace HostAgent.Service;
public sealed record ComponentHealth(string Component, string Code, bool Degraded, IReadOnlyList<string> Reasons);
public sealed class AgentRuntimeHealth
{
    private static readonly HashSet<string> AllowedWarnings = new(StringComparer.Ordinal)
    {
        "system_cpu_counter_invalid", "system_cpu_counter_access_denied", "physical_memory_invalid", "commit_memory_invalid", "global_memory_status_unavailable", "global_memory_status_access_denied",
        "volume_metrics_invalid", "volume_metrics_access_denied", "process_list_access_denied", "service_catalog_access_denied",
        "some_network_adapter_details_access_denied", "volume_not_ready", "volume_metrics_unavailable", "disk_io_counters_unavailable", "some_disk_io_counters_unavailable",
        "smart_health_unavailable", "system_cpu_counter_unavailable", "cpu_baseline_not_ready", "process_list_unavailable",
        "some_process_metrics_unavailable", "some_process_metrics_access_denied", "some_process_start_times_unavailable", "process_list_truncated",
        "process_identity_access_denied", "process_name_access_denied", "process_cpu_time_access_denied",
        "process_working_set_access_denied", "process_start_time_access_denied",
        "service_catalog_unavailable", "service_list_truncated", "some_service_states_unavailable", "some_executable_paths_unavailable",
        "some_service_start_modes_unavailable", "some_service_triggers_unavailable",
        "some_network_adapter_details_unavailable", "network_adapter_list_truncated", "network_adapter_addresses_truncated", "no_network_adapters_available", "windows_version_registry_unavailable",
        "event_log_system_access_denied", "event_log_application_access_denied", "event_log_system_unavailable", "event_log_application_unavailable",
        "event_log_system_checkpoint_invalid", "event_log_application_checkpoint_invalid", "event_log_system_bookmark_invalid", "event_log_application_bookmark_invalid",
        "event_log_system_reset_detected", "event_log_application_reset_detected", "event_log_system_truncated", "event_log_application_truncated",
        "unexpected_event_log_level", "malformed_event_log_record",
        "shutdown_history_unavailable"
    };
    internal static bool IsAllowedWarning(string code) => AllowedWarnings.Contains(code);
    private readonly ConcurrentDictionary<string, ComponentHealth> _components = new(StringComparer.Ordinal);
    // Printer readiness is based on the unredacted, complete latest collector cycle,
    // never on the display projection (which filters/truncates reasons).
    private readonly object _printerReadinessGate = new();
    private readonly TimeProvider _clock;
    private bool _printerCycleAllowed;
    private bool _printerCycleCompleted;
    private long? _printerCycleTimestamp;
    private static readonly TimeSpan PrinterCycleMaxAge = TimeSpan.FromMinutes(3);
    private static readonly HashSet<string> PrinterCollectorIds = new(StringComparer.Ordinal)
        { "system", "cpu-memory", "disk", "process-services", "network", "event-log" };
    private static readonly Dictionary<string, HashSet<string>> PrinterPartialWarnings = new(StringComparer.Ordinal)
    {
        ["cpu-memory"] = new(StringComparer.Ordinal) { "some_process_metrics_access_denied", "process_cpu_time_access_denied", "some_process_start_times_unavailable", "process_start_time_access_denied" },
        ["network"] = new(StringComparer.Ordinal) { "network_adapter_list_truncated" },
        ["process-services"] = new(StringComparer.Ordinal) { "some_process_metrics_access_denied", "process_identity_access_denied", "some_executable_paths_unavailable" },
        ["disk"] = new(StringComparer.Ordinal) { "smart_health_unavailable" },
    };
    public AgentRuntimeHealth() : this(TimeProvider.System) { }
    internal AgentRuntimeHealth(TimeProvider clock) => _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    public bool Degraded => _components.Values.Any(value => value.Degraded);
    public IReadOnlyList<ComponentHealth> Snapshot() => _components.Values.OrderBy(value => value.Component, StringComparer.Ordinal).ToArray();

    public void Set(string component, bool degraded)
    {
        // Never expose arbitrary caller text, exception messages or payloads.
        component = component is "collection_worker" or "collectors" or "diagnostics" or "publication" or "administration"
            ? component : "runtime";
        var code = degraded ? component + "_unavailable" : "healthy";
        lock (_printerReadinessGate)
        {
            _components[component] = new(component, code, degraded, degraded ? [code] : []);
            if (component == "collection_worker")
            {
                _printerCycleCompleted = false;
                if (degraded)
                {
                    _printerCycleAllowed = false;
                    _printerCycleTimestamp = null;
                }
            }
        }
    }

    public void SetCollectors(IReadOnlyList<CollectorCycleResult> results)
    {
        lock (_printerReadinessGate)
        {
            // Invalidate prior readiness before processing a new cycle, including on exception.
            _printerCycleAllowed = false;
            _printerCycleCompleted = false;
            _printerCycleTimestamp = null;
            UpdateCollectorHealth(results);
            _printerCycleAllowed = IsAllowedPrinterCycle(results);
            _printerCycleTimestamp = _clock.GetTimestamp();
        }
    }

    // The resilient worker calls this only after the whole bounded cycle completed,
    // including diagnostics. A missing success, timeout or stopped worker cannot
    // turn fresh raw collector samples into control readiness.
    internal void MarkCollectionCycleCompleted()
    {
        lock (_printerReadinessGate)
        {
            _components["collection_worker"] = new("collection_worker", "healthy", false, []);
            _printerCycleCompleted = _printerCycleAllowed && _printerCycleTimestamp is not null;
        }
    }

    internal void InvalidatePrinterCycle()
    {
        lock (_printerReadinessGate)
        {
            _printerCycleCompleted = false;
            _printerCycleAllowed = false;
            _printerCycleTimestamp = null;
        }
    }

    private void UpdateCollectorHealth(IReadOnlyList<CollectorCycleResult> results)
    {
        var anyDegraded = results.Count == 0;
        var anyTelemetryAvailable = false;
        foreach (var result in results)
        {
            var optionalSmartOnly = result.CollectorId == "disk" && result.Status == CollectorCycleStatus.Partial
                && result.WarningCodes.Count > 0 && result.WarningCodes.All(code => code == "smart_health_unavailable");
            // Executable paths are explicitly best-effort in the specification. Keep
            // the capability warning visible, without hiding other process/service faults.
            var optionalPathsOnly = result.CollectorId == "process-services" && result.Status == CollectorCycleStatus.Partial
                && result.WarningCodes.Count > 0 && result.WarningCodes.All(code => code == "some_executable_paths_unavailable");
            var degraded = result.Status != CollectorCycleStatus.Succeeded && !optionalSmartOnly && !optionalPathsOnly;
            anyDegraded |= degraded;
            anyTelemetryAvailable |= result.Status is CollectorCycleStatus.Succeeded or CollectorCycleStatus.Partial;
            var code = optionalSmartOnly ? "optional_smart_unavailable"
                : optionalPathsOnly ? "optional_process_paths_unavailable" : result.Status switch
            {
                CollectorCycleStatus.Succeeded => "collector_healthy",
                CollectorCycleStatus.Partial => "collector_partial",
                CollectorCycleStatus.Unavailable => "collector_unavailable",
                _ => result.FailureCode is "collector_timeout" or "collector_exception" or "backoff_active" or "collector_still_running"
                    ? result.FailureCode : "collector_failed"
            };
            if (result.CollectorId is "system" or "cpu-memory" or "disk" or "process-services" or "network" or "event-log")
            {
                var reasons = result.WarningCodes.Where(AllowedWarnings.Contains).Distinct(StringComparer.Ordinal).Take(8).ToArray();
                _components[result.CollectorId] = new(result.CollectorId, code, degraded, reasons);
            }
        }

        var aggregateCode = !anyDegraded
            ? "healthy"
            : anyTelemetryAvailable ? "collectors_partial" : "collectors_unavailable";
        _components["collectors"] = new("collectors", aggregateCode, anyDegraded,
            anyDegraded ? [aggregateCode] : []);
    }
    private static bool IsAllowedPrinterCycle(IReadOnlyList<CollectorCycleResult> results)
    {
        if (results.Count != PrinterCollectorIds.Count) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in results)
        {
            if (result is null || !PrinterCollectorIds.Contains(result.CollectorId) || !seen.Add(result.CollectorId) ||
                result.FailureCode is not null || result.ConsecutiveFailures != 0 || result.RetryAtUtc is not null ||
                result.WarningCodes is not { } warnings || warnings.Count > 8 ||
                warnings.Distinct(StringComparer.Ordinal).Count() != warnings.Count)
                return false;
            if (result.Status == CollectorCycleStatus.Succeeded)
            {
                if (warnings.Count != 0) return false;
            }
            else if (result.Status != CollectorCycleStatus.Partial || warnings.Count == 0 ||
                !PrinterPartialWarnings.TryGetValue(result.CollectorId, out var allowed) || warnings.Any(warning => !allowed.Contains(warning)))
                return false;
        }
        return seen.SetEquals(PrinterCollectorIds);
    }

    // Independent of the public degraded bit. Only known telemetry limitations
    // can be tolerated. This conveys no Windows job rights or approval.
    internal (bool Degraded, IReadOnlyList<ComponentHealth> Components, bool PrinterControlReady, bool AutomationReadOnlyEvidenceReady) CaptureOverviewHealth(ServiceConfiguration configuration)
    {
        lock (_printerReadinessGate)
        {
            var knownScope=IsKnownScopeReadyUnderGate();
            return (Degraded, Snapshot(), knownScope && PrinterModeAllows(configuration), knownScope && ReadOnlyEvidenceModeAllows(configuration));
        }
    }

    internal bool IsPrinterControlReady(ServiceConfiguration configuration)
    {
        lock (_printerReadinessGate) return PrinterModeAllows(configuration) && IsKnownScopeReadyUnderGate();
    }

    private static bool PrinterModeAllows(ServiceConfiguration configuration) =>
        configuration.ConfigurationAvailable && configuration.Mode == OperatingMode.Confirmation && !configuration.ReadOnly && !configuration.KillSwitch;

    // This typed result conveys only readiness to display narrowly scoped read-only
    // evidence. It is not approval for any action or maintenance review.
    private static bool ReadOnlyEvidenceModeAllows(ServiceConfiguration configuration) =>
        configuration.ConfigurationAvailable && (configuration.Mode is OperatingMode.Shadow or OperatingMode.Confirmation) && !configuration.KillSwitch;

    private bool IsKnownScopeReadyUnderGate()
    {
        if (!_printerCycleAllowed || !_printerCycleCompleted || _printerCycleTimestamp is not { } started) return false;
        var elapsed = _clock.GetElapsedTime(started, _clock.GetTimestamp());
        if (elapsed < TimeSpan.Zero || elapsed > PrinterCycleMaxAge) return false;
        foreach (var component in new[] { "administration", "diagnostics", "publication", "collection_worker" })
            if (!_components.TryGetValue(component, out var required) || required.Degraded || required.Code != "healthy") return false;
        foreach (var component in _components.Values)
        {
            if (PrinterCollectorIds.Contains(component.Component) || component.Component == "collectors") continue;
            if (component.Component is not ("administration" or "diagnostics" or "publication" or "collection_worker") ||
                component.Degraded || component.Code != "healthy") return false;
        }
        return true;
    }
}
