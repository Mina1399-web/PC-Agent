using System.Text.Json;
using HostAgent.Core.Contracts;
using HostAgent.Core.Diagnostics;
using HostAgent.Core.Models.Baseline;
using HostAgent.Core.Models.Diagnosis;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Inventory;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Core.Models.Security;

namespace HostAgent.Core.Orchestration;

public sealed class DiagnosticCycleProcessor(
    IHostAgentStore store,
    IDeviceHealthEvidenceSource? deviceHealthSource,
    IDefenderStatusEvidenceSource? defenderStatusSource,
    ISecureBootStatusEvidenceSource? secureBootStatusSource = null,
    IFirewallPostureEvidenceSource? firewallPostureSource = null) : IDisposable
{
    public DiagnosticCycleProcessor(IHostAgentStore store, IDeviceHealthEvidenceSource? deviceHealthSource)
        : this(store, deviceHealthSource, null, null, null) { }

    public DiagnosticCycleProcessor(IHostAgentStore store) : this(store, null, null, null, null) { }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly BaselineEngine _baseline = new();
    private readonly Dictionary<(string Metric, string Scope), (DateTimeOffset At, Guid Id)> _lastSamples = [];
    private readonly Dictionary<(string Metric, string Scope), BaselineAssessment> _assessments = [];
    public string? BaselineFailureCode { get; private set; }
    public string? TelemetryFailureCode { get; private set; }

    public async ValueTask<IReadOnlyList<Incident>> ProcessAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            BaselineFailureCode = null;
            TelemetryFailureCode = null;
            try
            {
                var origins = await store.ReadBaselineOriginsAsync(cancellationToken);
                if (origins.Count > 4096) BaselineFailureCode = "baseline_series_capacity";
                foreach (var origin in origins.Take(4096))
                {
                    var key = (origin.MetricName, origin.Scope);
                    var initialized = _lastSamples.TryGetValue(key, out var last);
                    var series = await store.ReadMetricSeriesAsync(origin.MetricName, origin.Scope,
                        initialized ? last.At : nowUtc.AddDays(-30), nowUtc, 50_000, cancellationToken);
                    if (series.Count == 0) continue;
                    if (!initialized)
                    {
                        await _baseline.RestoreSeriesAsync(series.Take(series.Count - 1).ToArray(), origin, cancellationToken);
                        series = [series[^1]];
                    }
                    foreach (var sample in series.Where(sample => !initialized || sample.SampledAtUtc > last.At
                        || (sample.SampledAtUtc == last.At && sample.SampleId != last.Id)))
                    {
                        _assessments[key] = await _baseline.ObserveAsync(sample.MetricName, sample.Scope, sample.SampledAtUtc, sample.Value, cancellationToken);
                        _lastSamples[key] = (sample.SampledAtUtc, sample.SampleId);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // Adaptive availability never gates fixed critical rules. Expose a bounded health code to the coordinator.
                BaselineFailureCode = "baseline_restore_failed";
            }
            var assessments = _assessments.Values.Where(value => value.SampledAtUtc >= nowUtc.AddMinutes(-2)
                && value.SampledAtUtc <= nowUtc).ToArray();
            var samples = await store.ReadMetricSeriesAsync("cpu.usage.percent", "host", nowUtc.AddMinutes(-5), nowUtc, 500, cancellationToken);

            var timestamps = new List<DateTimeOffset>();
            var cpuAt = (DateTimeOffset?)null;
            async ValueTask<T?> Latest<T>(string collectorId) where T : class
            {
                var records = await store.ReadTelemetrySnapshotsAsync(collectorId, nowUtc.AddMinutes(-3), nowUtc, 1, cancellationToken);
                if (records.Count == 0) return null;
                var record = records[0];
                var attempt = await store.ReadLatestServiceHealthAsync(collectorId, nowUtc, cancellationToken);
                if (attempt is not null && (attempt.ObservedAtUtc > record.SampledAtUtc
                    || (attempt.ObservedAtUtc == record.SampledAtUtc && attempt.Status is not ("Success" or "Partial"))))
                    return null;
                if (record.PayloadSchemaVersion != 1)
                {
                    TelemetryFailureCode ??= "telemetry_schema_unsupported";
                    return null;
                }

                T? value;
                try
                {
                    using var document = JsonDocument.Parse(record.PayloadJson);
                    if (!document.RootElement.TryGetProperty("Value", out var payload))
                    {
                        TelemetryFailureCode ??= "telemetry_payload_invalid";
                        return null;
                    }

                    value = payload.Deserialize<T>();
                    if (value is null || !HasRequiredCollections(value))
                    {
                        TelemetryFailureCode ??= "telemetry_payload_invalid";
                        return null;
                    }
                }
                catch (Exception error) when (error is JsonException or InvalidOperationException
                    or KeyNotFoundException or NotSupportedException)
                {
                    TelemetryFailureCode ??= "telemetry_payload_invalid";
                    return null;
                }

                if (value is not null)
                {
                    timestamps.Add(record.SampledAtUtc);
                    if (collectorId == "cpu-memory") cpuAt = record.SampledAtUtc;
                }
                return value;
            }

            var system = await Latest<SystemTelemetry>("system");
            var cpu = await Latest<CpuMemoryTelemetry>("cpu-memory");
            var disk = await Latest<DiskTelemetry>("disk");
            if (disk?.HealthCoverage is { } diskCoverage
                && diskCoverage.Source == DiskHealthCoverage.StoragePredictFailureSource
                && diskCoverage.CompletedAtUtc is { } diskHealthAt
                && diskHealthAt <= nowUtc
                && nowUtc - diskHealthAt <= DiskHealthCoverage.MaximumAge)
                timestamps.Add(diskHealthAt);
            var services = await Latest<ProcessServiceTelemetry>("process-services");
            if (services?.ProcessCpuCoverage is { } processCpuCoverage
                && processCpuCoverage.Source == ProcessCpuCoverage.WindowsProcessCpuSource
                && processCpuCoverage.Status is "available" or "partial" or "unavailable"
                && processCpuCoverage.CompletedAtUtc >= processCpuCoverage.StartedAtUtc
                && processCpuCoverage.CompletedAtUtc <= nowUtc
                && nowUtc - processCpuCoverage.CompletedAtUtc <= ProcessCpuCoverage.MaximumAge)
                timestamps.Add(processCpuCoverage.CompletedAtUtc);
            var network = await Latest<NetworkTelemetry>("network");
            var events = await Latest<EventLogTelemetry>("event-log");
            var deviceHealth = deviceHealthSource?.Read(nowUtc);
            if (IsCurrentDeviceHealthReport(deviceHealth, nowUtc, out var deviceHealthAt))
                timestamps.Add(deviceHealthAt);
            var defenderStatus = defenderStatusSource?.ReadDiagnosticStatus(nowUtc);
            if (IsCurrentDefenderStatusSample(defenderStatus, nowUtc, out var defenderStatusAt))
                timestamps.Add(defenderStatusAt);
            var secureBootStatus = secureBootStatusSource?.ReadDiagnosticStatus(nowUtc);
            if (IsCurrentSecureBootStatusSample(secureBootStatus, nowUtc, out var secureBootStatusAt))
                timestamps.Add(secureBootStatusAt);
            var firewallPosture = firewallPostureSource?.ReadDiagnosticStatus(nowUtc) ?? [];
            if (IsCurrentFirewallPostureSample(firewallPosture, nowUtc, out var firewallPostureAt))
                timestamps.Add(firewallPostureAt);
            if (timestamps.Count == 0) return [];
            var observedAt = timestamps.Max();
            // Current and adaptive conclusions must stop when a newer read failed.
            var currentAssessments = assessments.Where(assessment => assessment.MetricName switch
            {
                "cpu.usage.percent" => cpu?.CpuUsagePercent is >= 0 and <= 100 && assessment.SampledAtUtc == cpuAt,
                "memory.used.percent" or "memory.available.bytes" => cpu?.MemoryPressurePercent is not null && assessment.SampledAtUtc == cpuAt,
                "memory.commit.used.percent" => cpu?.CommitPressurePercent is not null && assessment.SampledAtUtc == cpuAt,
                _ => true
            }).ToArray();
            var evidence = new HostEvidence(observedAt, system, cpu, disk, services, network, events, currentAssessments,
                cpu?.CpuUsagePercent is >= 0 and <= 100 && samples.LastOrDefault()?.SampledAtUtc == cpuAt
                    ? samples.Where(sample => sample.SampledAtUtc >= observedAt.AddMinutes(-5)).ToArray() : [], deviceHealth,
                defenderStatus, secureBootStatus, firewallPosture);
            var diagnoses = await new DiagnosticEngine().EvaluateAsync(evidence, cancellationToken);
            var incidents = new IncidentEngine();
            incidents.Restore(await store.ReadIncidentHeadsAsync(cancellationToken));
            var updated = new List<Incident>();
            foreach (var diagnosis in diagnoses)
            {
                var snapshot = new IncidentSnapshot(Guid.NewGuid().ToString("N"), "", observedAt,
                    system, cpu, disk, services, network, events, currentAssessments, diagnosis.Evidence);
                var incident = await incidents.ApplyAsync(diagnosis, snapshot, cancellationToken);
                await store.SaveIncidentBundleAsync(incident, cancellationToken);
                updated.Add(incident);
            }
            return updated;
        }
        finally { _gate.Release(); }
    }

    private static bool HasRequiredCollections(object value) => value switch
    {
        CpuMemoryTelemetry cpu => HasRequiredItems(cpu.TopProcessesByCpu) && HasRequiredItems(cpu.TopProcessesByMemory),
        DiskTelemetry disk => HasRequiredItems(disk.Volumes) && HasRequiredItems(disk.Health),
        ProcessServiceTelemetry processServices => HasRequiredItems(processServices.Processes)
            && HasRequiredItems(processServices.Services) && HasRequiredItems(processServices.ServiceChanges),
        NetworkTelemetry network => HasRequiredItems(network.Adapters) && HasRequiredItems(network.Probes),
        EventLogTelemetry eventLog => HasRequiredItems(eventLog.Events) && HasRequiredItems(eventLog.Checkpoints),
        _ => true
    };

    private static bool IsCurrentDeviceHealthReport(DeviceHealthReport? report, DateTimeOffset nowUtc,
        out DateTimeOffset sampledAtUtc)
    {
        sampledAtUtc = default;
        if (report?.Coverage.AtUtc is not { } atUtc
            || atUtc > nowUtc
            || nowUtc - atUtc > DeviceHealthReport.MaximumAge
            || report.Coverage.Status is not ("available" or "partial"))
            return false;

        sampledAtUtc = atUtc;
        return true;
    }

    private static bool IsCurrentDefenderStatusSample(DefenderStatusEvidence? report, DateTimeOffset nowUtc,
        out DateTimeOffset sampledAtUtc)
    {
        sampledAtUtc = default;
        if (report?.State is not ("active" or "partial")
            || report.ObservedAtUtc is not { } atUtc
            || atUtc > nowUtc
            || nowUtc - atUtc > DefenderStatusEvidence.MaximumAge)
            return false;

        sampledAtUtc = atUtc;
        return true;
    }

    private static bool IsCurrentSecureBootStatusSample(SecureBootStatusEvidence? report, DateTimeOffset nowUtc,
        out DateTimeOffset sampledAtUtc)
    {
        sampledAtUtc = default;
        if (report?.State != "available"
            || report.Reason is not null
            || report.ObservedAtUtc is not { } atUtc
            || atUtc > nowUtc
            || nowUtc - atUtc > SecureBootStatusEvidence.MaximumAge)
            return false;

        sampledAtUtc = atUtc;
        return true;
    }

    private static bool IsCurrentFirewallPostureSample(IReadOnlyList<FirewallPostureEvidence> rows,
        DateTimeOffset nowUtc, out DateTimeOffset sampledAtUtc)
    {
        sampledAtUtc = default;
        var sample = rows.FirstOrDefault(row => row.Source == FirewallPostureEvidence.LocalSettingsSource
            && row.Scope == FirewallPostureEvidence.LocalSettingsScope
            && (row.State == "available" && row.Reason is null
                || row.State == "partial" && row.Reason == "profile_read_incomplete")
            && row.ObservedAtUtc is { } atUtc
            && atUtc <= nowUtc
            && nowUtc - atUtc <= FirewallPostureEvidence.MaximumAge);
        if (sample?.ObservedAtUtc is not { } currentAt) return false;
        sampledAtUtc = currentAt;
        return true;
    }

    private static bool HasRequiredItems<T>(IReadOnlyList<T>? values) where T : class
        => values is not null && values.All(static value => value is not null);

    public async ValueTask<Incident> TransitionAsync(string incidentId, IncidentLifecycleState state,
        IncidentSnapshot snapshot, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var engine = new IncidentEngine();
            var incident = await store.ReadIncidentAsync(incidentId, cancellationToken)
                ?? throw new KeyNotFoundException("Unknown incident.");
            engine.Restore([incident]);
            var updated = await engine.TransitionAsync(incidentId, state, snapshot, cancellationToken);
            await store.SaveIncidentBundleAsync(updated, cancellationToken);
            return updated;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask<Incident> TransitionLifecycleAsync(string incidentId, IncidentLifecycleState state,
        DateTimeOffset transitionedAtUtc, CancellationToken cancellationToken)
    {
        if (state == IncidentLifecycleState.Resolved)
            throw new InvalidOperationException("Resolution requires a fresh diagnostic observation.");

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var incident = await store.ReadIncidentAsync(incidentId, cancellationToken)
                ?? throw new KeyNotFoundException("Unknown incident.");
            if (state == incident.State) return incident;
            if (transitionedAtUtc < incident.UpdatedAtUtc
                || !IncidentEngine.CanTransition(incident.State, state))
                throw new InvalidOperationException("The incident lifecycle transition is invalid or predates current state.");

            var updated = incident with
            {
                State = state,
                UpdatedAtUtc = transitionedAtUtc,
                LatestDiagnosis = incident.LatestDiagnosis with { IncidentState = state }
            };
            await store.SaveIncidentBundleAsync(updated, cancellationToken);
            return updated;
        }
        finally { _gate.Release(); }
    }

    public void Dispose() => _gate.Dispose();
}
