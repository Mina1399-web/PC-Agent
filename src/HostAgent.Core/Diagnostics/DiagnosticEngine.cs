using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HostAgent.Core.Contracts;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Baseline;
using HostAgent.Core.Models.Diagnosis;
using HostAgent.Core.Models.Inventory;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Core.Models.Security;

namespace HostAgent.Core.Diagnostics;

public sealed class DiagnosticEngine : IDiagnosticEngine
{
    private static readonly TimeSpan CpuWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan EventCorrelationWindow = TimeSpan.FromHours(24);
    private const double SustainedCpuThresholdPercent = 85;
    private const double MemoryPressureThresholdPercent = 95;
    private const double DiskCriticalThresholdPercent = 98;

    public ValueTask<IReadOnlyList<Diagnosis>> EvaluateAsync(
        HostEvidence evidence,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(evidence.Baselines);
        ArgumentNullException.ThrowIfNull(evidence.RecentMetrics);
        cancellationToken.ThrowIfCancellationRequested();

        var diagnoses = new List<Diagnosis>();
        AddCpuDiagnosis(evidence, diagnoses);
        AddMemoryDiagnosis(evidence, diagnoses);
        AddDiskDiagnoses(evidence, diagnoses);
        AddNetworkDiagnoses(evidence, diagnoses);
        AddBugCheckDiagnoses(evidence, diagnoses);
        AddSavedWindowsEventDiagnoses(evidence, diagnoses);
        AddServiceDiagnoses(evidence, diagnoses);
        AddDeviceHealthDiagnoses(evidence, diagnoses);
        AddDefenderDiagnoses(evidence, diagnoses);
        AddSecureBootDiagnoses(evidence, diagnoses);
        AddFirewallPostureDiagnoses(evidence, diagnoses);
        AddAdaptiveDiagnoses(evidence, diagnoses);
        return ValueTask.FromResult<IReadOnlyList<Diagnosis>>(diagnoses.AsReadOnly());
    }

    private static void AddCpuDiagnosis(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        var samples = evidence.RecentMetrics
            .Where(sample => sample.MetricName == "cpu.usage.percent"
                && sample.Scope == "host"
                && sample.SampledAtUtc <= evidence.SampledAtUtc
                && sample.SampledAtUtc >= evidence.SampledAtUtc - CpuWindow)
            .OrderBy(static sample => sample.SampledAtUtc)
            .ToArray();
        var sustained = GetSustainedCpuSamples(samples);
        if (sustained.Count < 5
            || sustained[^1].SampledAtUtc - sustained[0].SampledAtUtc < TimeSpan.FromMinutes(4))
        {
            return;
        }

        var evidenceItems = sustained
            .Select(sample => Evidence(
                "cpu.usage.percent",
                $"CPU usage was {sample.Value.ToString("F1", CultureInfo.InvariantCulture)}%.",
                sample.Value,
                sample.SampledAtUtc))
            .ToList();
        if (SelectConcurrentCpuContributor(evidence, sustained[0].SampledAtUtc, sustained[^1].SampledAtUtc)
            is { } contributor)
        {
            evidenceItems.Add(Evidence(
                "process.cpu.concurrent_contributor",
                "A process CPU measurement overlapped the sustained host CPU window; timing overlap does not establish cause.",
                contributor.CpuUsagePercent,
                contributor.CpuIntervalThroughUtc) with { ProcessCpuContributor = contributor });
        }
        var confidence = 60 + Math.Min(15, (sustained.Count - 5) * 3);
        diagnoses.Add(CreateDiagnosis(
            "cpu_sustained:host",
            evidence.SampledAtUtc,
            DiagnosisSeverity.High,
            confidence,
            evidenceItems.AsReadOnly(),
            new ProbableRootCause("cpu_host_saturation", "Sustained host CPU saturation", null),
            [],
            new RemediationRecommendation("inspect_host_cpu_load",
                "Review CPU usage over time and check whether the current workload is expected.")));
    }

    private static ProcessCpuContributorEvidenceDetail? SelectConcurrentCpuContributor(
        HostEvidence evidence,
        DateTimeOffset hostWindowFromUtc,
        DateTimeOffset hostWindowThroughUtc)
    {
        var telemetry = evidence.ProcessServices;
        var processes = telemetry?.Processes;
        var coverage = telemetry?.ProcessCpuCoverage;
        if (processes is not { Count: > 0 and <= 4096 }
            || coverage is null
            || coverage.Source != ProcessCpuCoverage.WindowsProcessCpuSource
            || coverage.Status != "available"
            || coverage.Reason is not null
            || coverage.StartedAtUtc > coverage.CompletedAtUtc
            || coverage.CompletedAtUtc > evidence.SampledAtUtc
            || evidence.SampledAtUtc - coverage.CompletedAtUtc > ProcessCpuCoverage.MaximumAge
            || coverage.ProcessesEnumerated is < 1 or > 4096
            || coverage.CpuIntervalsMeasured is < 1 or > 4096
            || coverage.CpuIntervalsMeasured > coverage.ProcessesEnumerated)
            return null;

        return processes
            .Where(process => process.ProcessId > 0
                && process.CpuIdentityVerified
                && process.ProcessName is { Length: > 0 and <= 64 }
                && process.StartedAtUtc is { } startedAtUtc
                && process.CpuUsagePercent is > 0 and <= 100
                && process.CpuIntervalFromUtc is { } intervalFromUtc
                && process.CpuIntervalThroughUtc is { } intervalThroughUtc
                && startedAtUtc <= intervalFromUtc
                && intervalFromUtc < intervalThroughUtc
                && intervalThroughUtc - intervalFromUtc <= ProcessCpuCoverage.MaximumInterval
                && intervalThroughUtc >= coverage.StartedAtUtc
                && intervalThroughUtc <= coverage.CompletedAtUtc
                && coverage.CompletedAtUtc - intervalThroughUtc <= ProcessCpuCoverage.MaximumAge
                && intervalThroughUtc <= evidence.SampledAtUtc
                && intervalFromUtc < hostWindowThroughUtc
                && intervalThroughUtc > hostWindowFromUtc)
            .OrderByDescending(static process => process.CpuUsagePercent)
            .ThenBy(static process => process.ProcessId)
            .Select(process => new ProcessCpuContributorEvidenceDetail(
                ProcessCpuCoverage.WindowsProcessCpuSource,
                coverage.Status,
                process.ProcessId,
                process.ProcessName,
                process.StartedAtUtc!.Value,
                process.CpuUsagePercent!.Value,
                process.CpuIntervalFromUtc!.Value,
                process.CpuIntervalThroughUtc!.Value,
                coverage.StartedAtUtc,
                coverage.CompletedAtUtc,
                coverage.ProcessesEnumerated,
                coverage.CpuIntervalsMeasured))
            .FirstOrDefault();
    }

    private static IReadOnlyList<MetricSample> GetSustainedCpuSamples(IReadOnlyList<MetricSample> samples)
    {
        var observations = samples
            .GroupBy(static sample => sample.SampledAtUtc)
            .Select(static group => new
            {
                Sample = group.First(),
                HasConflictingValues = group.Select(static sample => sample.Value).Distinct().Skip(1).Any()
            })
            .OrderBy(static observation => observation.Sample.SampledAtUtc)
            .ToArray();
        var suffix = new List<MetricSample>();
        for (var index = observations.Length - 1; index >= 0; index--)
        {
            var observation = observations[index];
            var sample = observation.Sample;
            if (observation.HasConflictingValues
                || sample.Value is not (>= SustainedCpuThresholdPercent and <= 100)
                || (suffix.Count > 0
                    && suffix[^1].SampledAtUtc - sample.SampledAtUtc > TimeSpan.FromSeconds(90)))
            {
                break;
            }

            suffix.Add(sample);
        }

        suffix.Reverse();
        return suffix;
    }

    private static void AddMemoryDiagnosis(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        if (evidence.CpuMemory?.MemoryPressurePercent is not { } pressure || pressure < MemoryPressureThresholdPercent)
        {
            return;
        }

        var severity = pressure >= 99 ? DiagnosisSeverity.Critical : DiagnosisSeverity.High;
        diagnoses.Add(CreateDiagnosis(
            "memory_pressure:host",
            evidence.SampledAtUtc,
            severity,
            pressure >= 99 ? 96 : 90,
            [Evidence(
                "memory.pressure",
                $"Physical memory pressure is {pressure.ToString("F1", CultureInfo.InvariantCulture)}%.",
                pressure,
                evidence.SampledAtUtc)],
            new ProbableRootCause("memory_pressure", "Available physical memory is critically low", null),
            ["low_available_memory"],
            new RemediationRecommendation("inspect_memory_consumers", "Review top memory consumers and current workload.")));
    }

    private static void AddDiskDiagnoses(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        if (evidence.Disk is null)
        {
            return;
        }

        foreach (var volume in evidence.Disk.Volumes
                     .Where(volume => volume.HasValidCapacity && (volume.UsedPercent >= DiskSpacePolicy.LowSpaceUsedPercent
                         || volume.FreeBytes < DiskSpacePolicy.LowSpaceFreeBytes))
                     .OrderByDescending(static volume => volume.UsedPercent))
        {
            var relatedEvents = evidence.EventLog?.Events
                .Where(entry => IsRelatedDiskError(entry, evidence.SampledAtUtc))
                .ToArray() ?? [];
            var secondary = new List<string>();
            foreach (var entry in relatedEvents)
            {
                if (IsWindowsUpdateProvider(entry.Provider))
                {
                    secondary.Add("windows_update_errors");
                }

                if (IsPagefileProvider(entry.Provider))
                {
                    secondary.Add("pagefile_errors");
                }
            }

            var evidenceItems = new List<DiagnosticEvidence>
            {
                Evidence(
                    "disk.capacity",
                    $"Volume {volume.RootPath} is {volume.UsedPercent.ToString("F1", CultureInfo.InvariantCulture)}% full with {volume.FreeBytes} bytes free.",
                    volume.UsedPercent,
                    evidence.SampledAtUtc)
            };
            evidenceItems.AddRange(relatedEvents.Select(entry => Evidence(
                "eventlog." + entry.Provider,
                $"{entry.LogName} event {entry.EventId} from {entry.Provider} has level {entry.Level}.",
                null,
                entry.OccurredAtUtc ?? evidence.SampledAtUtc)));

            var critical = volume.UsedPercent >= DiskCriticalThresholdPercent
                || volume.FreeBytes < DiskSpacePolicy.LowSpaceFreeBytes;
            diagnoses.Add(CreateDiagnosis(
                "disk_capacity:" + volume.RootPath.TrimEnd('\\').ToUpperInvariant(),
                evidence.SampledAtUtc,
                critical ? DiagnosisSeverity.Critical : DiagnosisSeverity.High,
                relatedEvents.Length == 0 ? 82 : 94,
                evidenceItems,
                new ProbableRootCause(
                    "disk_capacity",
                    "Insufficient free space on a host volume",
                    volume.RootPath),
                secondary.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                new RemediationRecommendation("review_disk_capacity", "Review disk usage and identify approved cleanup options.")));
        }

        AddDiskHealthDiagnoses(evidence, diagnoses);
    }

    private static void AddDiskHealthDiagnoses(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        var disk = evidence.Disk;
        var coverage = disk?.HealthCoverage;
        if (disk is null || coverage is null
            || coverage.Source != DiskHealthCoverage.StoragePredictFailureSource
            || coverage.Status != DiskHealthCoverage.DeviceScoped
            || coverage.Reason != DiskHealthCoverage.BoundedIndexScan
            || coverage.CompletedAtUtc is not { } completedAtUtc
            || coverage.CandidateIndexesChecked != DiskHealthCoverage.CandidateIndexLimit
            || coverage.DevicesResponded != disk.Health.Count
            || disk.Health.Count == 0
            || coverage.RequestedAtUtc > completedAtUtc
            || completedAtUtc > evidence.SampledAtUtc
            || evidence.SampledAtUtc - completedAtUtc > DiskHealthCoverage.MaximumAge)
        {
            return;
        }

        foreach (var group in disk.Health.GroupBy(static item => item.DeviceId, StringComparer.Ordinal))
        {
            if (group.Count() != 1)
            {
                continue;
            }

            var device = group.First();
            if (!IsCanonicalPhysicalDrive(device.DeviceId)
                || device.Status != "FailurePredicted"
                || device.FailureCode != "smart_failure_predicted"
                || device.ObservedAtUtc is not { } deviceObservedAtUtc
                || deviceObservedAtUtc < coverage.RequestedAtUtc
                || deviceObservedAtUtc > completedAtUtc
                || deviceObservedAtUtc > evidence.SampledAtUtc
                || evidence.SampledAtUtc - deviceObservedAtUtc > DiskHealthCoverage.MaximumAge)
            {
                continue;
            }

            var detail = new DiskHealthEvidenceDetail(
                coverage.Source,
                device.DeviceId,
                device.Status,
                device.FailureCode,
                deviceObservedAtUtc,
                coverage.RequestedAtUtc,
                completedAtUtc,
                coverage.Status,
                coverage.Reason,
                coverage.CandidateIndexesChecked.Value,
                coverage.DevicesResponded.Value);
            var diagnosticEvidence = Evidence(
                "disk.health.failure_prediction",
                $"Windows reported a possible disk failure for {device.DeviceId}.",
                null,
                deviceObservedAtUtc) with { DiskHealth = detail };

            diagnoses.Add(CreateDiagnosis(
                "disk_failure_predicted:" + device.DeviceId,
                deviceObservedAtUtc,
                DiagnosisSeverity.Warning,
                100,
                [diagnosticEvidence],
                new ProbableRootCause(
                    "disk_failure_predicted",
                    "Windows reports that this physical disk may fail",
                    device.DeviceId),
                [],
                new RemediationRecommendation(
                    "back_up_and_check_disk",
                    "Back up important files, then check this disk with its manufacturer or a technician. This reading does not confirm that the disk has failed.")));
        }
    }

    private static bool IsCanonicalPhysicalDrive(string? value)
    {
        const string prefix = "PhysicalDrive";
        if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var suffix = value.AsSpan(prefix.Length);
        return suffix.Length is 1 or 2
            && suffix.IndexOfAnyExceptInRange('0', '9') < 0
            && (suffix.Length == 1 || suffix[0] != '0')
            && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            && index is >= 0 and < DiskHealthCoverage.CandidateIndexLimit
            && string.Equals(value, prefix + index.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private static bool IsRelatedDiskError(EventLogEntryMetadata entry, DateTimeOffset sampledAtUtc)
    {
        var isError = entry.Level.Equals("Error", StringComparison.OrdinalIgnoreCase)
            || entry.Level.Equals("Critical", StringComparison.OrdinalIgnoreCase);
        var recent = entry.OccurredAtUtc is { } occurredAt
            && occurredAt <= sampledAtUtc
            && sampledAtUtc - occurredAt <= EventCorrelationWindow;
        return isError && recent && (IsWindowsUpdateProvider(entry.Provider) || IsPagefileProvider(entry.Provider));
    }

    private static bool IsWindowsUpdateProvider(string provider) =>
        provider.Contains("WindowsUpdateClient", StringComparison.OrdinalIgnoreCase);

    private static bool IsPagefileProvider(string provider) =>
        provider.Contains("volmgr", StringComparison.OrdinalIgnoreCase)
        || provider.Contains("pagefile", StringComparison.OrdinalIgnoreCase)
        || provider.Contains("paging", StringComparison.OrdinalIgnoreCase);

    private static void AddNetworkDiagnoses(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        var probes = evidence.Network?.Probes;
        if (probes is null || probes.Count == 0)
        {
            return;
        }

        var gatewayFailed = probes.Any(static probe => probe.Kind == NetworkProbeKind.Gateway
            && probe.Status is NetworkProbeStatus.Failed or NetworkProbeStatus.TimedOut);
        var gatewaySucceeded = probes.Any(static probe => probe.Kind == NetworkProbeKind.Gateway
            && probe.Status == NetworkProbeStatus.Succeeded);
        var ipFailed = probes.Any(static probe => probe.Kind == NetworkProbeKind.InternetIp
            && probe.Status is NetworkProbeStatus.Failed or NetworkProbeStatus.TimedOut);
        var ipSucceeded = probes.Any(static probe => probe.Kind == NetworkProbeKind.InternetIp
            && probe.Status == NetworkProbeStatus.Succeeded);
        var dnsFailed = probes.Any(static probe => probe.Kind == NetworkProbeKind.DnsResolution
            && probe.Status is NetworkProbeStatus.Failed or NetworkProbeStatus.TimedOut);

        if (ipSucceeded && dnsFailed)
        {
            diagnoses.Add(CreateNetworkDiagnosis(
                evidence,
                probes,
                "dns_failure",
                "IP connectivity works while DNS resolution fails",
                "check_dns_resolution",
                90,
                ["name_resolution_unavailable"]));
        }
        else if (gatewayFailed && ipFailed)
        {
            diagnoses.Add(CreateNetworkDiagnosis(
                evidence,
                probes,
                "gateway_failure",
                "The configured gateway did not respond to the reachability probe",
                "check_gateway",
                90,
                dnsFailed
                    ? ["internet_unreachable", "dns_resolution_failed"]
                    : ["internet_unreachable"]));
        }
        else if (gatewaySucceeded && ipFailed)
        {
            diagnoses.Add(CreateNetworkDiagnosis(
                evidence,
                probes,
                "internet_connectivity_failure",
                "The gateway responds but external IP connectivity fails",
                "check_internet_connectivity",
                80,
                dnsFailed ? ["dns_resolution_failed"] : []));
        }
    }

    private static Diagnosis CreateNetworkDiagnosis(
        HostEvidence hostEvidence,
        IReadOnlyList<NetworkProbeResult> probes,
        string causeCode,
        string summary,
        string recommendationCode,
        int confidence,
        IReadOnlyList<string> secondarySymptoms)
    {
        var evidence = probes
            .Where(static probe => probe.Kind is NetworkProbeKind.Gateway or NetworkProbeKind.InternetIp or NetworkProbeKind.DnsResolution)
            .Select(probe => Evidence(
                "network." + probe.Kind,
                $"{probe.Kind} probe to {probe.Target} {probe.Status}.",
                probe.LatencyMilliseconds,
                hostEvidence.SampledAtUtc))
            .ToArray();
        return CreateDiagnosis(
            "network:" + causeCode,
            hostEvidence.SampledAtUtc,
            DiagnosisSeverity.High,
            confidence,
            evidence,
            new ProbableRootCause(causeCode, summary, null),
            secondarySymptoms,
            new RemediationRecommendation(recommendationCode, "Review adapter configuration and repeat a bounded connectivity check."));
    }

    private static void AddServiceDiagnoses(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        var services = evidence.ProcessServices ?? new ProcessServiceTelemetry([], [], []);

        var crashedEvents = evidence.EventLog?.Events
            .Where(entry => entry.LogName.Equals("System", StringComparison.OrdinalIgnoreCase)
                && entry.Provider.Equals("Service Control Manager", StringComparison.OrdinalIgnoreCase)
                && entry.EventId is 7031 or 7034
                && entry.OccurredAtUtc is { } occurredAt
                && occurredAt <= evidence.SampledAtUtc
                && evidence.SampledAtUtc - occurredAt <= EventCorrelationWindow
                && (entry.Level.Equals("Error", StringComparison.OrdinalIgnoreCase)
                    || entry.Level.Equals("Critical", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(entry => entry.OccurredAtUtc)
            .ToArray() ?? [];

        string? ServiceName(EventLogEntryMetadata entry)
        {
            var name = entry.AffectedServiceName?.Trim();
            if (string.IsNullOrWhiteSpace(name)) return null;
            return services.Services.FirstOrDefault(service =>
                service.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase)
                || service.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase))?.ServiceName ?? name;
        }

        var failedChanges = services.ServiceChanges
            .Where(change => change.PreviousStatus == HostServiceStatus.Running
                && change.CurrentStatus == HostServiceStatus.Stopped
                && change.ObservedAtUtc <= evidence.SampledAtUtc
                && evidence.SampledAtUtc - change.ObservedAtUtc <= EventCorrelationWindow)
            .GroupBy(static change => change.ServiceName, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.OrderByDescending(change => change.ObservedAtUtc).First()).ToArray();

        foreach (var change in failedChanges)
        {
            if (crashedEvents.Any(crash => string.Equals(ServiceName(crash), change.ServiceName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var service = services.Services.FirstOrDefault(item =>
                item.ServiceName.Equals(change.ServiceName, StringComparison.OrdinalIgnoreCase));
            if (service?.StartMode == HostServiceStartMode.Manual
                || service is { StartMode: HostServiceStartMode.Automatic, HasTriggers: true })
            {
                // Demand-start and trigger services may stop normally when work completes.
                // Without SCM crash metadata, its transition alone does not prove a failure.
                continue;
            }
            if (service is not null && service.Status != HostServiceStatus.Stopped)
            {
                continue;
            }

            diagnoses.Add(CreateDiagnosis(
                "service_failure:" + change.ServiceName.ToUpperInvariant(),
                evidence.SampledAtUtc,
                // The transition establishes a stop, not its exit outcome or a crash.
                // The available telemetry has no historical exit result; do not infer
                // failure (or a clean exit) from the current service status.
                DiagnosisSeverity.Warning,
                50,
                [Evidence(
                    "service.state_change",
                    $"Service {change.ServiceName} changed from {change.PreviousStatus} to {change.CurrentStatus}.",
                    null,
                    change.ObservedAtUtc)],
                new ProbableRootCause("service_stopped", "A previously running service stopped; the cause has not been established", change.ServiceName),
                [],
                new RemediationRecommendation("inspect_service_failure", "Check whether the service is expected to run and review recent Event Log metadata; the stop cause is unconfirmed.")));
        }

        var crashKeys = new HashSet<string>(StringComparer.Ordinal);
        var unidentifiedOccurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < crashedEvents.Length; index++)
        {
            var crash = crashedEvents[index];
            var name = ServiceName(crash);
            var eventIdentity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                crash.MachineName, crash.LogName, crash.Provider, crash.EventId, crash.RecordId,
                OccurredAtUtc = crash.OccurredAtUtc!.Value.ToUniversalTime(), crash.EventFingerprint
            }))));
            if (name is null && crash.RecordId is null && crash.EventFingerprint is null)
            {
                var ordinal = unidentifiedOccurrences.GetValueOrDefault(eventIdentity);
                unidentifiedOccurrences[eventIdentity] = ordinal + 1;
                eventIdentity += ":" + ordinal.ToString(CultureInfo.InvariantCulture);
            }
            var key = name is null ? "service_crash:event:" + eventIdentity
                : "service_failure:" + name.ToUpperInvariant();
            if (!crashKeys.Add(key)) continue;

            var eventAt = crash.OccurredAtUtc!.Value;
            var corroboration = name is null || !services.Services.Any(service =>
                service.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase)
                && service is { Status:HostServiceStatus.Stopped, StartMode:HostServiceStartMode.Automatic, HasTriggers:false })
                ? null
                : failedChanges.FirstOrDefault(change =>
                    change.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase)
                    && ViewFreshness.IsFresh(eventAt, evidence.SampledAtUtc)
                    && ViewFreshness.IsFresh(change.ObservedAtUtc, evidence.SampledAtUtc));
            var crashEvidence = Evidence("eventlog.service-crash",
                $"Service Control Manager event {crash.EventId} was recorded.", null, eventAt);
            diagnoses.Add(CreateDiagnosis(
                key,
                evidence.SampledAtUtc,
                DiagnosisSeverity.High,
                corroboration is null ? 78 : 85,
                corroboration is null ? [crashEvidence] :
                    [crashEvidence, Evidence("service.state_change", "The same service changed from running to stopped.", null, corroboration.ObservedAtUtc)],
                new ProbableRootCause("service_crash", "Windows recorded an unexpected service termination",
                    name ?? "Unidentified service; event " + eventIdentity),
                [],
                new RemediationRecommendation("inspect_service_failure", "Review the affected service and its recovery settings.")));
        }
    }

    private static void AddBugCheckDiagnoses(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        var bugchecks = evidence.EventLog?.Events
            .Where(entry => entry.LogName.Equals("System", StringComparison.OrdinalIgnoreCase)
                && entry.Provider.Equals("Microsoft-Windows-WER-SystemErrorReporting", StringComparison.OrdinalIgnoreCase)
                && entry.EventId == 1001
                && entry.OccurredAtUtc is { } occurredAt
                && occurredAt <= evidence.SampledAtUtc
                && evidence.SampledAtUtc - occurredAt <= EventCorrelationWindow
                && (entry.Level.Equals("Error", StringComparison.OrdinalIgnoreCase)
                    || entry.Level.Equals("Critical", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(entry => entry.OccurredAtUtc)
            .ToArray() ?? [];
        if (bugchecks.Length == 0) return;

        foreach (var group in bugchecks.GroupBy(entry => entry.BugCheckCode))
        {
            var occurrences = group.TakeLast(16).ToArray();
            var code = group.Key;
            var knownIrqlFailure = code == 0xA;
            var codeText = code is { } value ? $"0x{value:X}" : "unknown stop code";
            var evidenceItems = new List<DiagnosticEvidence>();
            foreach (var entry in occurrences)
            {
                var occurredAt = entry.OccurredAtUtc!.Value;
                var bugcheckEvidence = Evidence(
                    "eventlog.bugcheck",
                    $"Windows recorded bugcheck {codeText} (Event 1001, record {entry.RecordId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}).",
                    code,
                    occurredAt);
                evidenceItems.Add(bugcheckEvidence with { WerEvent = WerEventEvidenceReference.From(entry) });
                for (var index = 0; index < entry.BugCheckParameters.Count; index++)
                {
                    evidenceItems.Add(Evidence(
                        $"bugcheck.parameter.{index + 1}",
                        $"Bugcheck parameter {index + 1} was 0x{entry.BugCheckParameters[index]:X}.",
                        null,
                        occurredAt));
                }
                if (entry.CrashDumpFileName is { Length: > 0 } dumpName)
                {
                    evidenceItems.Add(Evidence(
                        "bugcheck.dump",
                        $"Windows referenced %SystemRoot%\\Minidump\\{dumpName}.",
                        null,
                        occurredAt));
                }
            }

            var secondary = occurrences.Length > 1
                ? new[] { "repeated_bugcheck_events", "driver_attribution_pending_dump_analysis" }
                : new[] { "driver_attribution_pending_dump_analysis" };
            var summary = knownIrqlFailure
                ? "The kernel hit IRQL_NOT_LESS_OR_EQUAL (0xA), an invalid memory access at elevated IRQL; the faulty driver is not identified by this event."
                : $"Windows recorded bugcheck {codeText}; the faulty driver is not identified by this Event Log record.";
            var correlationKey = code is { } knownCode ? $"bugcheck:0x{knownCode:X}" : "windows_bugcheck";
            var dump = occurrences.LastOrDefault(entry => entry.CrashDumpFileName is { Length: > 0 })?.CrashDumpFileName;
            var dumpInstruction = dump is null
                ? "Open the corresponding crash dump in WinDbg"
                : $"Open %SystemRoot%\\Minidump\\{dump} in WinDbg";
            diagnoses.Add(CreateDiagnosis(
                correlationKey,
                evidence.SampledAtUtc,
                DiagnosisSeverity.High,
                knownIrqlFailure ? 88 : 70,
                evidenceItems.AsReadOnly(),
                new ProbableRootCause(knownIrqlFailure ? "bugcheck_irql_not_less_or_equal" : "windows_bugcheck", summary, null),
                secondary,
                new RemediationRecommendation(
                    "analyze_crash_dump",
                    $"{dumpInstruction} with !analyze -v to identify the faulting driver before changing or disabling drivers.")));
        }
    }

    private static void AddSavedWindowsEventDiagnoses(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        foreach (var entry in evidence.EventLog?.Events ?? [])
        {
            if (entry.OccurredAtUtc is not { } occurredAt
                || occurredAt > evidence.SampledAtUtc
                || evidence.SampledAtUtc - occurredAt > EventCorrelationWindow
                || SavedWindowsEventReference.From(entry) is not { } reference)
                continue;

            if (reference.EventId == 18)
            {
                var wheaEvidence = Evidence("eventlog.whea",
                    $"Windows recorded WHEA-Logger event 18 at {occurredAt:O}.", null, occurredAt)
                    with { SavedWindowsEvent = reference };
                diagnoses.Add(CreateDiagnosis(
                    "whea_event_recorded:" + reference.CorrelationKey(), evidence.SampledAtUtc,
                    DiagnosisSeverity.Information, 100, [wheaEvidence],
                    new ProbableRootCause("whea_event_recorded", "Windows recorded a WHEA-Logger event 18.", null),
                    [], new RemediationRecommendation("review_saved_whea_event",
                        "Review this saved event. Its details have not been interpreted as a cause or a particular component.")));
                continue;
            }

            if (entry.Level is not ("Error" or "Critical"))
                continue;

            var eventName = reference.EventId == 41
                ? "Kernel-Power unexpected-shutdown indicator"
                : "Windows unexpected-shutdown indicator";
            var savedEvidence = Evidence("eventlog.unexpected-shutdown",
                $"Windows recorded a {eventName} (Event {reference.EventId}); this does not establish a cause or outage duration.",
                null, occurredAt) with { SavedWindowsEvent = reference };

            diagnoses.Add(CreateDiagnosis(
                "unexpected_shutdown_event:" + reference.CorrelationKey(),
                evidence.SampledAtUtc,
                DiagnosisSeverity.Warning,
                100,
                [savedEvidence],
                new ProbableRootCause("unexpected_shutdown_event",
                    "Windows recorded an unexpected-shutdown indicator; its cause and duration are unknown", null),
                [],
                new RemediationRecommendation("review_saved_shutdown_event",
                    "Review this saved Windows event. It does not identify why the shutdown occurred or how long the device was unavailable.")));
        }
    }

    private static void AddAdaptiveDiagnoses(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        foreach (var baseline in evidence.Baselines.Where(static assessment =>
                     assessment.AdaptiveSignal is AdaptiveSignal.Anomaly or AdaptiveSignal.Informational))
        {
            if (baseline.MetricName.StartsWith("cpu.usage", StringComparison.OrdinalIgnoreCase)
                || baseline.MetricName.StartsWith("memory.used", StringComparison.OrdinalIgnoreCase)
                || baseline.MetricName.StartsWith("disk.used", StringComparison.OrdinalIgnoreCase)
                || baseline.MetricName.StartsWith("network.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var informational = baseline.AdaptiveSignal == AdaptiveSignal.Informational;
            diagnoses.Add(CreateDiagnosis(
                $"adaptive:{baseline.MetricName}:{baseline.Scope}",
                evidence.SampledAtUtc,
                informational ? DiagnosisSeverity.Information : DiagnosisSeverity.Warning,
                Math.Clamp(baseline.Confidence, 0, 100),
                [Evidence(
                    "baseline." + baseline.MetricName,
                    $"{baseline.MetricName} for {baseline.Scope} deviated from its robust baseline.",
                    baseline.CurrentValue,
                    baseline.SampledAtUtc)],
                new ProbableRootCause(
                    "adaptive_metric_deviation",
                    "A metric differs from its recent robust baseline",
                    baseline.MetricName + ":" + baseline.Scope),
                [],
                new RemediationRecommendation("review_metric_trend", "Review the metric trend and related host telemetry.")));
        }
    }

    private static void AddDeviceHealthDiagnoses(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        var report = evidence.DeviceHealth;
        if (report is null
            || report.Outcome != "unhealthy"
            || report.Coverage.Status is not ("available" or "partial")
            || report.Coverage.AtUtc is not { } observedAt
            || observedAt > evidence.SampledAtUtc
            || evidence.SampledAtUtc - observedAt > DeviceHealthReport.MaximumAge
            || report.Findings is null)
            return;

        var findings = report.Findings
            .Where(static finding => finding is not null && finding.State == "unhealthy")
            .Take(32)
            .ToArray();
        if (findings.Length == 0) return;

        var reason = IsBoundedCode(report.Coverage.Reason) ? report.Coverage.Reason! : "unspecified";
        var enumeratedCount = Math.Clamp(report.Enumerated, 0, 1024);
        var checkedCount = Math.Clamp(report.Checked, 0, enumeratedCount);
        var reportDetail = new DeviceHealthEvidenceDetail(report.Coverage.Status, reason, checkedCount,
            enumeratedCount, null, null, null, null);
        var items = new List<DiagnosticEvidence>
        {
            Evidence("device_health.pnp",
                $"Windows PnP reported {findings.Length} device problem(s); coverage {report.Coverage.Status}; " +
                $"checked {checkedCount} of {enumeratedCount} entries; reason {reason}.",
                findings.Length, observedAt) with { DeviceHealth = reportDetail }
        };

        foreach (var finding in findings)
        {
            var details = new List<string> { "Windows PnP reports an unhealthy device." };
            if (finding.ProblemCode is { } problemCode)
                details.Add($"Windows problem code {problemCode.ToString(CultureInfo.InvariantCulture)}.");
            else
                details.Add("Windows problem code is unavailable.");
            if (finding.DeviceClass is { } deviceClass)
                details.Add($"Device class {deviceClass:D}.");
            if (IsPseudonymousDeviceReference(finding.DeviceReference))
                details.Add($"Pseudonymous device reference (stable during this service run; rotates after service restart): {finding.DeviceReference}.");
            else
                details.Add("Device reference is unavailable.");
            items.Add(Evidence("device_health.pnp.finding", string.Join(" ", details),
                finding.ProblemCode is { } code ? code : null, observedAt) with
            {
                DeviceHealth = reportDetail with
                {
                    DeviceName = SafeDeviceName(finding.DeviceName),
                    DeviceClass = finding.DeviceClass,
                    ProblemCode = finding.ProblemCode,
                    DeviceReference = IsPseudonymousDeviceReference(finding.DeviceReference) ? finding.DeviceReference : null,
                    FindingState = finding.State == "unhealthy" ? finding.State : "unknown",
                    IdentityStatus = finding.IdentityStatus is "identified" or "unknown" ? finding.IdentityStatus : "unknown"
                }
            });
        }

        diagnoses.Add(CreateDiagnosis(
            "device_health_problem:host",
            observedAt,
            DiagnosisSeverity.Warning,
            70,
            items.AsReadOnly(),
            new ProbableRootCause("device_health_problem",
                "Windows reports one or more devices with a problem; this check does not establish the cause or its effect.", null),
            [],
            new RemediationRecommendation("review_device_health",
                "Review the related device details in Hardware & Devices. This check does not identify a safe repair.")));
    }

    private static void AddDefenderDiagnoses(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        var status = evidence.DefenderStatus;
        if (status is null
            || status.Source != DefenderStatusEvidence.WindowsWmiSource
            || status.State != "partial"
            || status.Reason != "protection_not_enabled"
            || status.RunningMode != "active"
            || status.AntimalwareServiceEnabled is not true
            || status.ObservedAtUtc is not { } observedAt
            || observedAt > evidence.SampledAtUtc
            || evidence.SampledAtUtc - observedAt > DefenderStatusEvidence.MaximumAge)
            return;

        var realTimeDisabled = status.RealTimeProtectionEnabled is false;
        var onAccessDisabled = status.OnAccessProtectionEnabled is false;
        if (!realTimeDisabled && !onAccessDisabled) return;

        var description = realTimeDisabled && onAccessDisabled
            ? "real-time and on-access protection"
            : realTimeDisabled ? "real-time protection" : "on-access protection";
        var detail = new DefenderStatusEvidence(
            status.Source, status.State, observedAt, status.Reason, status.RunningMode,
            status.AntimalwareServiceEnabled, status.RealTimeProtectionEnabled,
            status.OnAccessProtectionEnabled);

        diagnoses.Add(CreateDiagnosis(
            "defender_protection_limited:host",
            observedAt,
            DiagnosisSeverity.Warning,
            100,
            [Evidence(
                "defender.protection",
                $"Microsoft Defender reports {description} turned off. This does not establish whether another antivirus is protecting the computer.",
                null,
                observedAt) with { DefenderStatus = detail }],
            new ProbableRootCause(
                "defender_protection_limited",
                $"The current Windows Defender sample reports {description} turned off; this check does not assess other antivirus software or overall protection.",
                null),
            [],
            new RemediationRecommendation(
                "review_windows_security",
                "Review Virus & threat protection in Windows Security. Host Agent does not change security settings.")));
    }

    private static void AddSecureBootDiagnoses(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        var status = evidence.SecureBootStatus;
        if (status is null
            || status.Source != SecureBootStatusEvidence.RegistrySource
            || status.State != "available"
            || status.Reason is not null
            || status.Capable is not true
            || status.Enabled is not false
            || status.ObservedAtUtc is not { } observedAt
            || observedAt > evidence.SampledAtUtc
            || evidence.SampledAtUtc - observedAt > SecureBootStatusEvidence.MaximumAge)
            return;

        var detail = new SecureBootStatusEvidence(status.Source, status.State, observedAt,
            status.Reason, status.Enabled, status.Capable);
        diagnoses.Add(CreateDiagnosis(
            "secure_boot_not_enabled:host",
            observedAt,
            DiagnosisSeverity.Warning,
            100,
            [Evidence(
                "secure_boot.status",
                "Windows reports that Secure Boot is supported on this computer but is currently disabled. This observation alone does not establish that the computer is unsafe.",
                null,
                observedAt) with { SecureBootStatus = detail }],
            new ProbableRootCause(
                "secure_boot_not_enabled",
                "Windows reports that Secure Boot is supported but disabled; this does not establish the computer's overall security state.",
                null),
            [],
            new RemediationRecommendation(
                "review_secure_boot_settings",
                "Manually review the Secure Boot setting in the computer's firmware settings. Host Agent does not change firmware or boot settings.")));
    }

    private static void AddFirewallPostureDiagnoses(HostEvidence evidence, ICollection<Diagnosis> diagnoses)
    {
        var rows = evidence.FirewallPosture;
        if (rows is null || rows.Count is < 1 or > 3) return;

        foreach (var row in rows)
        {
            var profileFlag = FirewallPostureEvidence.ProfileFlag(row.Profile);
            if (profileFlag is null
                || row.Source != FirewallPostureEvidence.LocalSettingsSource
                || row.Scope != FirewallPostureEvidence.LocalSettingsScope
                || row.ObservedAtUtc is not { } observedAt
                || observedAt > evidence.SampledAtUtc
                || evidence.SampledAtUtc - observedAt > FirewallPostureEvidence.MaximumAge
                || row.ActiveProfileMask is not { } activeMask
                || activeMask <= 0
                || (activeMask & ~FirewallPostureEvidence.KnownProfileMask) != 0
                || (activeMask & profileFlag.Value) == 0
                || row.ProfileState != "available"
                || row.ProfileReason is not null
                || row.LocalEnabled is not false)
                continue;

            var reportIsComplete = row.State == "available" && row.Reason is null;
            var reportHasOnlyAnotherProfileGap = row.State == "partial" && row.Reason == "profile_read_incomplete";
            if ((!reportIsComplete && !reportHasOnlyAnotherProfileGap)
                || rows.Count(candidate => candidate.Profile == row.Profile) != 1)
                continue;

            var displayProfile = row.Profile switch
            {
                "domain" => "Domain",
                "private" => "Private",
                _ => "Public"
            };
            var detail = row with { };
            diagnoses.Add(CreateDiagnosis(
                $"firewall_profile_disabled:{row.Profile}",
                observedAt,
                DiagnosisSeverity.Warning,
                100,
                [Evidence(
                    $"firewall.profile.{row.Profile}",
                    $"Windows reports its local firewall setting is off for the {displayProfile} profile. Effective policy may differ.",
                    null,
                    observedAt) with { FirewallPosture = detail }],
                new ProbableRootCause(
                    "firewall_profile_disabled",
                    $"Windows reports the local firewall setting is off for the {displayProfile} profile; this does not establish the effective firewall policy.",
                    row.Profile),
                [],
                new RemediationRecommendation(
                    "review_firewall_profile",
                    $"Review the {displayProfile} network profile in Windows Security or ask the device administrator. Host Agent does not change firewall settings.")));
        }
    }

    private static bool IsBoundedCode(string? value) => value is { Length: > 0 and <= 64 }
        && value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static bool IsPseudonymousDeviceReference(string? value) => value is { Length: 36 }
        && value.StartsWith("pnp-", StringComparison.Ordinal)
        && value.AsSpan(4).ToString().All(Uri.IsHexDigit);

    private static string? SafeDeviceName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var result = new StringBuilder(Math.Min(value.Length, 128));
        var runeCount = 0;
        var pendingSpace = false;
        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsWhiteSpace(rune) || category is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                if (result.Length > 0) pendingSpace = true;
                continue;
            }
            if (runeCount >= 128) break;
            if (pendingSpace)
            {
                result.Append(' ');
                runeCount++;
                pendingSpace = false;
                if (runeCount >= 128) break;
            }
            result.Append(rune.ToString());
            runeCount++;
        }
        return result.Length == 0 ? null : result.ToString();
    }

    private static Diagnosis CreateDiagnosis(
        string correlationKey,
        DateTimeOffset observedAtUtc,
        DiagnosisSeverity severity,
        int confidence,
        IReadOnlyList<DiagnosticEvidence> evidence,
        ProbableRootCause rootCause,
        IReadOnlyList<string> secondarySymptoms,
        RemediationRecommendation remediation) =>
        new(
            Guid.NewGuid().ToString("N"),
            correlationKey,
            observedAtUtc.ToUniversalTime(),
            severity,
            Math.Clamp(confidence, 0, 100),
            evidence,
            rootCause,
            secondarySymptoms,
            remediation,
            IncidentLifecycleState.Detected);

    private static DiagnosticEvidence Evidence(
        string source,
        string observation,
        double? value,
        DateTimeOffset observedAtUtc) =>
        new(Guid.NewGuid().ToString("N"), source, observation, value, observedAtUtc.ToUniversalTime());
}
