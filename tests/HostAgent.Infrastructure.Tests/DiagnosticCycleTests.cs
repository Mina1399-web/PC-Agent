using System.Reflection;
using System.Text.Json;
using HostAgent.Core.Contracts;
using HostAgent.Core.Metrics;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Inventory;
using HostAgent.Core.Models.Storage;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Core.Models.Security;
using HostAgent.Core.Orchestration;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Storage;
using HostAgent.Service;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class DiagnosticCycleTests
{
    [Fact]
    public async Task Current_supported_but_disabled_Secure_Boot_snapshot_round_trips_as_one_open_host_incident()
    {
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "secure-boot-roundtrip.db");
        var source = new MutableSecureBootStatusEvidenceSource(new(
            SecureBootStatusEvidence.RegistrySource, "available", Now, null, false, true));
        string incidentId;

        await using (var store = new SqliteHostAgentStore(path))
        {
            using var processor = new DiagnosticCycleProcessor(store, null, null, source);
            var incident = Assert.Single(await processor.ProcessAsync(Now, CancellationToken.None));
            incidentId = incident.IncidentId;
            Assert.Equal("secure_boot_not_enabled:host", incident.CorrelationKey);
            Assert.Equal(IncidentLifecycleState.Detected, incident.State);
            Assert.Equal("review_secure_boot_settings", incident.LatestDiagnosis.RecommendedRemediation.RecommendationCode);
            var evidence = Assert.Single(incident.LatestDiagnosis.Evidence, item => item.SecureBootStatus is not null);
            Assert.Equal("secure_boot.status", evidence.Source);
            Assert.Equal(SecureBootStatusEvidence.RegistrySource, evidence.SecureBootStatus!.Source);
            Assert.Equal(Now, evidence.SecureBootStatus.ObservedAtUtc);
            Assert.False(evidence.SecureBootStatus.Enabled);
            Assert.True(evidence.SecureBootStatus.Capable);

            var duplicate = Assert.Single(await processor.ProcessAsync(Now.AddSeconds(30), CancellationToken.None));
            Assert.Equal(incidentId, duplicate.IncidentId);
            Assert.Single(await store.ReadIncidentHeadsAsync(CancellationToken.None));

            source.Status = source.Status with { ObservedAtUtc = Now.AddMinutes(1), Enabled = true };
            Assert.Empty(await processor.ProcessAsync(Now.AddMinutes(1), CancellationToken.None));
            var stillOpen = Assert.IsType<Incident>(await store.ReadIncidentAsync(incidentId, CancellationToken.None));
            Assert.Equal(IncidentLifecycleState.Detected, stillOpen.State);
        }

        await using var reopened = new SqliteHostAgentStore(path);
        var persisted = Assert.IsType<Incident>(await reopened.ReadIncidentAsync(incidentId, CancellationToken.None));
        Assert.Equal("secure_boot_not_enabled", persisted.LatestDiagnosis.ProbableRootCause.Code);
        var savedEvidence = Assert.Single(persisted.LatestDiagnosis.Evidence, item => item.SecureBootStatus is not null);
        Assert.Equal(SecureBootStatusEvidence.RegistrySource, savedEvidence.SecureBootStatus!.Source);
        Assert.Equal(Now, savedEvidence.SecureBootStatus.ObservedAtUtc);
        Assert.False(savedEvidence.SecureBootStatus.Enabled);
        Assert.True(savedEvidence.SecureBootStatus.Capable);
    }

    [Fact]
    public async Task Fresh_disk_failure_prediction_round_trips_and_later_no_prediction_does_not_auto_resolve()
    {
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "disk-health-roundtrip.db");
        var sampleAt = Now;
        DiskTelemetry Sample(bool failure, DateTimeOffset at) => new([], null,
            [new DiskHealthTelemetry("PhysicalDrive0", failure ? "FailurePredicted" : "NoFailurePredicted",
                failure ? "smart_failure_predicted" : null) { ObservedAtUtc = at.AddSeconds(-1) }])
        {
            HealthCoverage = new DiskHealthCoverage(DiskHealthCoverage.StoragePredictFailureSource,
                at.AddSeconds(-2), at, DiskHealthCoverage.DeviceScoped, DiskHealthCoverage.BoundedIndexScan,
                DiskHealthCoverage.CandidateIndexLimit, 1)
        };
        var collector = new DiskHealthCollector(sampleAt, Sample(true, sampleAt));
        string incidentId;

        await using (var store = new SqliteHostAgentStore(path))
        {
            var job = new TelemetryCollectionJob<DiskTelemetry>(collector, store);
            Assert.Equal(CollectorStatus.Success, await job.CollectAndPersistAsync(CancellationToken.None));
            using var processor = new DiagnosticCycleProcessor(store);
            var incident = Assert.Single(await processor.ProcessAsync(sampleAt, CancellationToken.None));
            incidentId = incident.IncidentId;
            Assert.Equal("disk_failure_predicted:PhysicalDrive0", incident.CorrelationKey);
            Assert.Equal("back_up_and_check_disk", incident.LatestDiagnosis.RecommendedRemediation.RecommendationCode);
            var detail = Assert.Single(incident.LatestDiagnosis.Evidence, item => item.DiskHealth is not null).DiskHealth!;
            Assert.Equal(DiskHealthCoverage.StoragePredictFailureSource, detail.Source);
            Assert.Equal("PhysicalDrive0", detail.DeviceId);
            Assert.Equal(sampleAt.AddSeconds(-1), detail.DeviceObservedAtUtc);
            Assert.Equal(DiskHealthCoverage.BoundedIndexScan, detail.CoverageReason);
            Assert.Equal(64, detail.CandidateIndexesChecked);
            Assert.Equal(1, detail.DevicesResponded);

            var repeated = Assert.Single(await processor.ProcessAsync(sampleAt.AddSeconds(30), CancellationToken.None));
            Assert.Equal(incidentId, repeated.IncidentId);
            Assert.Single(await store.ReadIncidentHeadsAsync(CancellationToken.None));

            collector.SampleAt = sampleAt.AddSeconds(45);
            collector.Value = Sample(false, collector.SampleAt);
            Assert.Equal(CollectorStatus.Success, await job.CollectAndPersistAsync(CancellationToken.None));
            Assert.Empty(await processor.ProcessAsync(collector.SampleAt, CancellationToken.None));
            var remainsOpen = Assert.IsType<Incident>(await store.ReadIncidentAsync(incidentId, CancellationToken.None));
            Assert.Equal(IncidentLifecycleState.Detected, remainsOpen.State);
        }

        await using var reopened = new SqliteHostAgentStore(path);
        var persisted = Assert.IsType<Incident>(await reopened.ReadIncidentAsync(incidentId, CancellationToken.None));
        Assert.Equal("disk_failure_predicted", persisted.LatestDiagnosis.ProbableRootCause.Code);
        Assert.Equal("PhysicalDrive0", persisted.LatestDiagnosis.ProbableRootCause.Subject);
        var saved = Assert.Single(persisted.LatestDiagnosis.Evidence, item => item.DiskHealth is not null).DiskHealth!;
        Assert.Equal(DiskHealthCoverage.StoragePredictFailureSource, saved.Source);
        Assert.Equal(sampleAt, saved.CompletedAtUtc);
        Assert.Equal("smart_failure_predicted", saved.FailureCode);
    }

    [Fact]
    public async Task Stale_future_unavailable_and_incomplete_Secure_Boot_samples_do_not_start_a_diagnostic_cycle()
    {
        var invalid = new[]
        {
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource, "available", Now.AddMinutes(-16), null, false, true),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource, "available", Now.AddSeconds(1), null, false, true),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource, "unavailable", Now, "access_denied", null, null),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource, "available", Now, null, false, null)
        };

        foreach (var status in invalid)
        {
            var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "secure-boot-invalid.db");
            await using var store = new SqliteHostAgentStore(path);
            var source = new MutableSecureBootStatusEvidenceSource(status);
            using var processor = new DiagnosticCycleProcessor(store, null, null, source);
            Assert.Empty(await processor.ProcessAsync(Now, CancellationToken.None));
            Assert.Empty(await store.ReadIncidentHeadsAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task Current_Defender_partial_false_flag_round_trips_as_one_open_host_incident()
    {
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "defender-roundtrip.db");
        var source = new MutableDefenderStatusEvidenceSource(new(
            DefenderStatusEvidence.WindowsWmiSource, "partial", Now, "protection_not_enabled", "active", true, false, true));
        string incidentId;

        await using (var store = new SqliteHostAgentStore(path))
        {
            using var processor = new DiagnosticCycleProcessor(store, null, source);
            var incident = Assert.Single(await processor.ProcessAsync(Now, CancellationToken.None));
            incidentId = incident.IncidentId;
            Assert.Equal("defender_protection_limited:host", incident.CorrelationKey);
            Assert.Equal("review_windows_security", incident.LatestDiagnosis.RecommendedRemediation.RecommendationCode);
            Assert.Contains(incident.LatestDiagnosis.Evidence, item => item.Source == "defender.protection"
                && item.DefenderStatus?.State == "partial"
                && item.DefenderStatus.Reason == "protection_not_enabled"
                && item.DefenderStatus.RealTimeProtectionEnabled is false
                && item.DefenderStatus.OnAccessProtectionEnabled is true);

            var duplicate = Assert.Single(await processor.ProcessAsync(Now.AddSeconds(30), CancellationToken.None));
            Assert.Equal(incidentId, duplicate.IncidentId);
            Assert.Single(await store.ReadIncidentHeadsAsync(CancellationToken.None));

            source.Status = new(DefenderStatusEvidence.WindowsWmiSource, "active", Now.AddMinutes(1), null,
                "active", true, true, true);
            Assert.Empty(await processor.ProcessAsync(Now.AddMinutes(1), CancellationToken.None));
            var stillOpen = Assert.IsType<Incident>(await store.ReadIncidentAsync(incidentId, CancellationToken.None));
            Assert.Equal(IncidentLifecycleState.Detected, stillOpen.State);
        }

        await using var reopened = new SqliteHostAgentStore(path);
        var persisted = Assert.IsType<Incident>(await reopened.ReadIncidentAsync(incidentId, CancellationToken.None));
        Assert.Equal("defender_protection_limited", persisted.LatestDiagnosis.ProbableRootCause.Code);
        var evidence = Assert.Single(persisted.LatestDiagnosis.Evidence, item => item.DefenderStatus is not null);
        Assert.Equal(DefenderStatusEvidence.WindowsWmiSource, evidence.DefenderStatus!.Source);
        Assert.Equal(Now, evidence.DefenderStatus.ObservedAtUtc);
        Assert.Equal("partial", evidence.DefenderStatus.State);
        Assert.Equal("active", evidence.DefenderStatus.RunningMode);
        Assert.True(evidence.DefenderStatus.AntimalwareServiceEnabled);
        Assert.False(evidence.DefenderStatus.RealTimeProtectionEnabled);
        Assert.True(evidence.DefenderStatus.OnAccessProtectionEnabled);
    }

    [Fact]
    public async Task Defender_sample_outside_freshness_window_does_not_start_a_diagnostic_cycle()
    {
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "defender-stale.db");
        await using var store = new SqliteHostAgentStore(path);
        var source = new MutableDefenderStatusEvidenceSource(new(
            DefenderStatusEvidence.WindowsWmiSource, "partial", Now.AddMinutes(-16), "protection_not_enabled", "active", true, false, true));
        using var processor = new DiagnosticCycleProcessor(store, null, source);

        Assert.Empty(await processor.ProcessAsync(Now, CancellationToken.None));
        source.Status = source.Status with { ObservedAtUtc = Now.AddSeconds(1) };
        Assert.Empty(await processor.ProcessAsync(Now, CancellationToken.None));
        Assert.Empty(await store.ReadIncidentsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Cached_firewall_profile_warning_round_trips_and_later_enabled_sample_does_not_auto_resolve()
    {
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "firewall-roundtrip.db");
        var cache = new FirewallPostureCache();
        cache.Publish(new(WindowsFirewallPostureReader.Source, Now, "local_settings", "partial",
            "profile_read_incomplete", 0x3,
            [new("domain", false, "available", null), new("private", null, "unavailable", "access_denied")]),
            CancellationToken.None);
        string incidentId;

        await using (var store = new SqliteHostAgentStore(path))
        {
            using var processor = new DiagnosticCycleProcessor(store, null, null, null, cache);
            var incident = Assert.Single(await processor.ProcessAsync(Now, CancellationToken.None));
            incidentId = incident.IncidentId;
            Assert.Equal("firewall_profile_disabled:domain", incident.CorrelationKey);
            Assert.Equal("review_firewall_profile", incident.LatestDiagnosis.RecommendedRemediation.RecommendationCode);
            var evidence = Assert.Single(incident.LatestDiagnosis.Evidence, item => item.FirewallPosture is not null);
            Assert.Equal("firewall.profile.domain", evidence.Source);
            Assert.Equal("partial", evidence.FirewallPosture!.State);
            Assert.Equal("profile_read_incomplete", evidence.FirewallPosture.Reason);
            Assert.Equal("domain", evidence.FirewallPosture.Profile);
            Assert.False(evidence.FirewallPosture.LocalEnabled);

            var duplicate = Assert.Single(await processor.ProcessAsync(Now.AddSeconds(30), CancellationToken.None));
            Assert.Equal(incidentId, duplicate.IncidentId);
            Assert.Single(await store.ReadIncidentHeadsAsync(CancellationToken.None));

            cache.Publish(new(WindowsFirewallPostureReader.Source, Now.AddMinutes(1), "local_settings", "available",
                null, 0x1, [new("domain", true, "available", null)]), CancellationToken.None);
            Assert.Empty(await processor.ProcessAsync(Now.AddMinutes(1), CancellationToken.None));
            var stillOpen = Assert.IsType<Incident>(await store.ReadIncidentAsync(incidentId, CancellationToken.None));
            Assert.Equal(IncidentLifecycleState.Detected, stillOpen.State);
        }

        await using var reopened = new SqliteHostAgentStore(path);
        var persisted = Assert.IsType<Incident>(await reopened.ReadIncidentAsync(incidentId, CancellationToken.None));
        var savedEvidence = Assert.Single(persisted.LatestDiagnosis.Evidence, item => item.FirewallPosture is not null);
        Assert.Equal(FirewallPostureEvidence.LocalSettingsSource, savedEvidence.FirewallPosture!.Source);
        Assert.Equal("domain", savedEvidence.FirewallPosture.Profile);
        Assert.Equal(Now, savedEvidence.FirewallPosture.ObservedAtUtc);
        Assert.False(savedEvidence.FirewallPosture.LocalEnabled);
    }

    [Fact]
    public async Task Fresh_partial_pnp_report_creates_host_incident_without_other_telemetry_and_never_auto_resolves_it()
    {
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "pnp-roundtrip.db");
        var source = new MutableDeviceHealthEvidenceSource(new("unhealthy",
            new(DeviceHealthReport.Source, Now, "partial", "enumeration_limit"), 8, 6,
            [
                new(Guid.Parse("4d36e96f-e325-11ce-bfc1-08002be10318"), 10, "unhealthy", "unhealthy",
                    DeviceName: "Network adapter", DeviceReference: "pnp-0123456789abcdef0123456789abcdef", IdentityStatus: "identified"),
                new(null, 28, "unhealthy", "unhealthy", IdentityStatus: "unknown")
            ]));
        string incidentId;

        await using (var store = new SqliteHostAgentStore(path))
        {
            using var processor = new DiagnosticCycleProcessor(store, source);
            var incident = Assert.Single(await processor.ProcessAsync(Now, CancellationToken.None));
            incidentId = incident.IncidentId;
            Assert.Equal("device_health_problem:host", incident.CorrelationKey);
            Assert.Equal(IncidentLifecycleState.Detected, incident.State);
            Assert.Equal(3, incident.LatestDiagnosis.Evidence.Count);

            source.Report = new("healthy", new(DeviceHealthReport.Source, Now.AddMinutes(1), "available", null),
                8, 8, []);
            Assert.Empty(await processor.ProcessAsync(Now.AddMinutes(1), CancellationToken.None));

            var stillOpen = Assert.IsType<Incident>(await store.ReadIncidentAsync(incidentId, CancellationToken.None));
            Assert.Equal(IncidentLifecycleState.Detected, stillOpen.State);
            Assert.Equal(Now, stillOpen.UpdatedAtUtc);
        }

        await using var reopened = new SqliteHostAgentStore(path);
        var persisted = Assert.IsType<Incident>(await reopened.ReadIncidentAsync(incidentId, CancellationToken.None));
        Assert.Equal("device_health_problem", persisted.LatestDiagnosis.ProbableRootCause.Code);
        Assert.Equal("review_device_health", persisted.LatestDiagnosis.RecommendedRemediation.RecommendationCode);
        Assert.Contains(persisted.LatestDiagnosis.Evidence, item => item.Source == "device_health.pnp"
            && item.Observation.Contains("partial", StringComparison.Ordinal)
            && item.Observation.Contains("enumeration_limit", StringComparison.Ordinal));
        var findings = persisted.LatestDiagnosis.Evidence.Where(item => item.Source == "device_health.pnp.finding").ToArray();
        Assert.Equal(2, findings.Length);
        Assert.Contains(findings, item => item.DeviceHealth?.DeviceName == "Network adapter"
            && item.DeviceHealth.CoverageStatus == "partial"
            && item.DeviceHealth.DeviceReference == "pnp-0123456789abcdef0123456789abcdef");
        Assert.All(persisted.LatestDiagnosis.Evidence, item => Assert.DoesNotContain("RAW-INSTANCE-SENTINEL",
            item.Observation, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pnp_only_expired_or_future_report_does_not_start_a_diagnostic_cycle()
    {
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "pnp-invalid.db");
        await using var store = new SqliteHostAgentStore(path);
        var source = new MutableDeviceHealthEvidenceSource(new("unhealthy",
            new(DeviceHealthReport.Source, Now.AddMinutes(-16), "available", null), 1, 1,
            [new(null, 10, "unhealthy", "unhealthy")]));
        using var processor = new DiagnosticCycleProcessor(store, source);

        Assert.Empty(await processor.ProcessAsync(Now, CancellationToken.None));
        source.Report = source.Report with
        {
            Coverage = source.Report.Coverage with { AtUtc = Now.AddSeconds(1) }
        };
        Assert.Empty(await processor.ProcessAsync(Now, CancellationToken.None));
        Assert.Empty(await store.ReadIncidentsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Telemetry_at_three_minute_boundary_is_included_but_older_data_is_excluded()
    {
        var boundaryPath = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "boundary.db");
        await using var boundaryStore = new SqliteHostAgentStore(boundaryPath);
        await new TelemetryCollectionJob<CpuMemoryTelemetry>(
            new CpuCollector(Now.AddMinutes(-3), 10), boundaryStore, new CpuMemoryMetricProjector())
            .CollectAndPersistAsync(CancellationToken.None);

        using var boundaryProcessor = new DiagnosticCycleProcessor(boundaryStore);
        var incident = Assert.Single(await boundaryProcessor.ProcessAsync(Now, CancellationToken.None));
        Assert.Equal("memory_pressure", incident.LatestDiagnosis.ProbableRootCause.Code);

        var stalePath = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "stale.db");
        await using var staleStore = new SqliteHostAgentStore(stalePath);
        await new TelemetryCollectionJob<CpuMemoryTelemetry>(
            new CpuCollector(Now.AddMinutes(-3).AddSeconds(-1), 10), staleStore, new CpuMemoryMetricProjector())
            .CollectAndPersistAsync(CancellationToken.None);

        using var staleProcessor = new DiagnosticCycleProcessor(staleStore);
        Assert.Empty(await staleProcessor.ProcessAsync(Now, CancellationToken.None));
    }

    [Fact]
    public async Task Partial_wer_event_round_trips_into_incident_evidence_with_source_and_warning()
    {
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "wer-roundtrip.db");
        var sampledAt = DateTimeOffset.Parse("2026-10-11T12:00:00Z");
        var occurredAt = sampledAt.AddMinutes(-11);
        const string warningCode = "eventlog_query_truncated";
        const long recordId = 15000;
        var wer = new EventLogEntryMetadata("System", "Microsoft-Windows-WER-SystemErrorReporting", recordId, 1001,
            "Error", occurredAt, "synthetic-host")
        {
            EventFingerprint = "wer-record-15000",
            BugCheckCode = 0x1A,
            BugCheckParameters = [0x1234, 0x5678, 0x9abc, 0xdef0],
            CrashDumpFileName = "101126-1200-01.dmp"
        };
        var result = CollectorResult<EventLogTelemetry>.Partial("event-log", sampledAt,
            new EventLogTelemetry(sampledAt, [wer], []), [warningCode]);

        string incidentId;
        await using (var store = new SqliteHostAgentStore(path))
        {
            var job = new TelemetryCollectionJob<EventLogTelemetry>(new EventLogCollector(result), store,
                new EventLogMetricProjector());
            Assert.Equal(CollectorStatus.Partial, await job.CollectAndPersistAsync(CancellationToken.None));

            using var processor = new DiagnosticCycleProcessor(store);
            var incident = Assert.Single(await processor.ProcessAsync(sampledAt, CancellationToken.None));
            incidentId = incident.IncidentId;
            Assert.Equal("bugcheck:0x1A", incident.CorrelationKey);
        }

        await using var reopened = new SqliteHostAgentStore(path);
        var persisted = Assert.IsType<Incident>(await reopened.ReadIncidentAsync(incidentId, CancellationToken.None));
        var snapshot = Assert.Single(persisted.Snapshots);
        Assert.Equal(incidentId, snapshot.IncidentId);
        Assert.Equal(sampledAt, snapshot.CapturedAtUtc);

        var persistedEvent = Assert.Single(Assert.IsType<EventLogTelemetry>(snapshot.EventLog).Events);
        Assert.Equal("System", persistedEvent.LogName);
        Assert.Equal("Microsoft-Windows-WER-SystemErrorReporting", persistedEvent.Provider);
        Assert.Equal(recordId, persistedEvent.RecordId);
        Assert.Equal(1001, persistedEvent.EventId);
        Assert.Equal(occurredAt, persistedEvent.OccurredAtUtc);
        Assert.Equal("synthetic-host", persistedEvent.MachineName);
        Assert.Equal("wer-record-15000", persistedEvent.EventFingerprint);
        Assert.Equal((uint)0x1A, persistedEvent.BugCheckCode);
        Assert.Equal(new ulong[] { 0x1234, 0x5678, 0x9abc, 0xdef0 }, persistedEvent.BugCheckParameters);
        Assert.Equal("101126-1200-01.dmp", persistedEvent.CrashDumpFileName);

        Assert.Equal("windows_bugcheck", persisted.LatestDiagnosis.ProbableRootCause.Code);
        Assert.Null(persisted.LatestDiagnosis.ProbableRootCause.Subject);
        Assert.Equal("analyze_crash_dump", persisted.LatestDiagnosis.RecommendedRemediation.RecommendationCode);
        Assert.Contains(persisted.LatestDiagnosis.Evidence, evidence =>
            evidence.Source == "eventlog.bugcheck" && evidence.ObservedAtUtc == occurredAt);
        var linkedEvidence = Assert.Single(persisted.LatestDiagnosis.Evidence, evidence => evidence.Source == "eventlog.bugcheck");
        Assert.Equal(recordId, linkedEvidence.WerEvent?.RecordId);
        Assert.Equal("System", linkedEvidence.WerEvent?.LogName);
        Assert.Equal("Microsoft-Windows-WER-SystemErrorReporting", linkedEvidence.WerEvent?.Provider);
        Assert.Equal(occurredAt, linkedEvidence.WerEvent?.OccurredAtUtc);

        var health = Assert.IsType<ServiceHealthSnapshot>(
            await reopened.ReadLatestServiceHealthAsync("event-log", sampledAt, CancellationToken.None));
        Assert.Equal("Partial", health.Status);
        using var healthPayload = JsonDocument.Parse(health.PayloadJson);
        Assert.Equal(warningCode, healthPayload.RootElement.GetProperty("Warnings")[0].GetString());

        var telemetry = Assert.Single(await reopened.ReadTelemetrySnapshotsAsync("event-log", sampledAt.AddSeconds(-1),
            sampledAt.AddSeconds(1), 5, CancellationToken.None));
        using var telemetryPayload = JsonDocument.Parse(telemetry.PayloadJson);
        Assert.Equal("event-log", telemetryPayload.RootElement.GetProperty("CollectorId").GetString());
        Assert.Equal((int)CollectorStatus.Partial, telemetryPayload.RootElement.GetProperty("Status").GetInt32());
        Assert.Equal(warningCode, telemetryPayload.RootElement.GetProperty("Warnings")[0].GetString());
    }

    [Theory]
    [InlineData(7031)]
    [InlineData(7034)]
    public async Task Partial_scm_service_crash_event_round_trips_into_incident_evidence(int eventId)
    {
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "scm-roundtrip.db");
        var sampledAt = DateTimeOffset.Parse("2026-10-11T12:00:00Z");
        var occurredAt = sampledAt.AddMinutes(-4);
        const string warningCode = "event_log_application_unavailable";
        var recordId = 20731 + eventId;
        const string serviceName = "Print Spooler";
        var eventFingerprint = $"scm-record-{eventId}";
        var scmEvent = new EventLogEntryMetadata("System", "Service Control Manager", recordId, eventId,
            "Error", occurredAt, "synthetic-host")
        {
            AffectedServiceName = serviceName,
            EventFingerprint = eventFingerprint
        };
        var result = CollectorResult<EventLogTelemetry>.Partial("event-log", sampledAt,
            new EventLogTelemetry(sampledAt, [scmEvent], []), [warningCode]);

        string incidentId;
        await using (var store = new SqliteHostAgentStore(path))
        {
            var job = new TelemetryCollectionJob<EventLogTelemetry>(new EventLogCollector(result), store,
                new EventLogMetricProjector());
            Assert.Equal(CollectorStatus.Partial, await job.CollectAndPersistAsync(CancellationToken.None));

            using var processor = new DiagnosticCycleProcessor(store);
            var incident = Assert.Single(await processor.ProcessAsync(sampledAt, CancellationToken.None));
            incidentId = incident.IncidentId;
        }

        await using var reopened = new SqliteHostAgentStore(path);
        var persisted = Assert.IsType<Incident>(await reopened.ReadIncidentAsync(incidentId, CancellationToken.None));
        var snapshot = Assert.Single(persisted.Snapshots);
        Assert.Equal(incidentId, snapshot.IncidentId);
        Assert.Equal(sampledAt, snapshot.CapturedAtUtc);

        var persistedEvent = Assert.Single(Assert.IsType<EventLogTelemetry>(snapshot.EventLog).Events);
        Assert.Equal("System", persistedEvent.LogName);
        Assert.Equal("Service Control Manager", persistedEvent.Provider);
        Assert.Equal(recordId, persistedEvent.RecordId);
        Assert.Equal(eventId, persistedEvent.EventId);
        Assert.Equal(occurredAt, persistedEvent.OccurredAtUtc);
        Assert.Equal("synthetic-host", persistedEvent.MachineName);
        Assert.Equal(serviceName, persistedEvent.AffectedServiceName);
        Assert.Equal(eventFingerprint, persistedEvent.EventFingerprint);

        Assert.Equal("service_crash", persisted.LatestDiagnosis.ProbableRootCause.Code);
        Assert.Equal(serviceName, persisted.LatestDiagnosis.ProbableRootCause.Subject);
        Assert.Equal("inspect_service_failure", persisted.LatestDiagnosis.RecommendedRemediation.RecommendationCode);
        Assert.Contains(persisted.LatestDiagnosis.Evidence, evidence =>
            evidence.Source == "eventlog.service-crash" && evidence.ObservedAtUtc == occurredAt);

        var health = Assert.IsType<ServiceHealthSnapshot>(
            await reopened.ReadLatestServiceHealthAsync("event-log", sampledAt, CancellationToken.None));
        Assert.Equal("Partial", health.Status);
        using var healthPayload = JsonDocument.Parse(health.PayloadJson);
        Assert.Equal(warningCode, healthPayload.RootElement.GetProperty("Warnings")[0].GetString());

        var telemetry = Assert.Single(await reopened.ReadTelemetrySnapshotsAsync("event-log", sampledAt.AddSeconds(-1),
            sampledAt.AddSeconds(1), 5, CancellationToken.None));
        using var telemetryPayload = JsonDocument.Parse(telemetry.PayloadJson);
        Assert.Equal("event-log", telemetryPayload.RootElement.GetProperty("CollectorId").GetString());
        Assert.Equal((int)CollectorStatus.Partial, telemetryPayload.RootElement.GetProperty("Status").GetInt32());
        Assert.Equal(warningCode, telemetryPayload.RootElement.GetProperty("Warnings")[0].GetString());
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-11T12:00:00Z");

    private sealed class DiskHealthCollector(DateTimeOffset sampleAt, DiskTelemetry value) : ITelemetryCollector<DiskTelemetry>
    {
        public string CollectorId => "disk";
        public DateTimeOffset SampleAt { get; set; } = sampleAt;
        public DiskTelemetry Value { get; set; } = value;

        public ValueTask<CollectorResult<DiskTelemetry>> CollectAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(CollectorResult<DiskTelemetry>.Success(CollectorId, SampleAt, Value));
        }
    }

    [Fact]
    public async Task Persisted_collection_feeds_baselines_diagnostics_incidents_and_restart_deduplication()
    {
        var type = typeof(TelemetryCollectionJob<>).Assembly.GetType("HostAgent.Core.Orchestration.DiagnosticCycleProcessor");
        Assert.NotNull(type);
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "cycle.db");
        await using var store = new SqliteHostAgentStore(path);
        for (var minute = -4; minute <= 0; minute++)
        {
            var collector = new CpuCollector(Now.AddMinutes(minute));
            await new TelemetryCollectionJob<CpuMemoryTelemetry>(collector, store, new CpuMemoryMetricProjector()).CollectAndPersistAsync(CancellationToken.None);
        }
        var processor = Activator.CreateInstance(type!, store)!;
        var first = Assert.Single(await Process(processor, Now));
        Assert.Equal(60, first.LatestDiagnosis.Confidence);
        Assert.Equal("cpu_host_saturation", first.LatestDiagnosis.ProbableRootCause.Code);
        Assert.Equal(3, first.Snapshots[0].Baselines.Count);
        await new TelemetryCollectionJob<CpuMemoryTelemetry>(new CpuCollector(Now.AddMinutes(1)), store, new CpuMemoryMetricProjector()).CollectAndPersistAsync(CancellationToken.None);
        var restarted = Activator.CreateInstance(type!, store)!;
        var second = Assert.Single(await Process(restarted, Now.AddMinutes(1)));
        Assert.Equal(first.IncidentId, second.IncidentId);
        Assert.Equal(2, second.RecurrenceCount);
        Assert.Single(await store.ReadIncidentsAsync(CancellationToken.None));
        Assert.Empty(await Process(restarted, Now.AddMinutes(10)));
    }

    [Fact]
    public async Task Failed_incident_persistence_is_retried_without_losing_the_detected_snapshot()
    {
        var type = typeof(TelemetryCollectionJob<>).Assembly.GetType("HostAgent.Core.Orchestration.DiagnosticCycleProcessor");
        Assert.NotNull(type);
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "retry.db");
        await using var store = new SqliteHostAgentStore(path);
        await new TelemetryCollectionJob<CpuMemoryTelemetry>(new CpuCollector(Now, 10), store, new CpuMemoryMetricProjector()).CollectAndPersistAsync(CancellationToken.None);
        // A fixed memory diagnosis is sufficient here; CPU must not diagnose a lone high sample.
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER reject_incident BEFORE INSERT ON incident_snapshots BEGIN SELECT RAISE(ABORT, 'fixture'); END;";
        command.ExecuteNonQuery();
        var processor = Activator.CreateInstance(type!, store)!;
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => Process(processor, Now));
        Assert.Empty(await store.ReadIncidentsAsync(CancellationToken.None));
        command.CommandText = "DROP TRIGGER reject_incident;";
        command.ExecuteNonQuery();
        var retry = Assert.Single(await Process(processor, Now));
        Assert.Single(retry.Snapshots);
        Assert.Equal(1, retry.RecurrenceCount);
        Assert.Equal(96, retry.LatestDiagnosis.Confidence);
    }

    private static async Task<IReadOnlyList<Incident>> Process(object processor, DateTimeOffset at) =>
        await (ValueTask<IReadOnlyList<Incident>>)processor.GetType().GetMethod("ProcessAsync")!.Invoke(processor, [at, CancellationToken.None])!;

    [Fact]
    public async Task Fixed_critical_rules_survive_global_restore_capacity_and_adaptive_failure()
    {
        var path = Path.Combine(Path.GetTempPath(), "HostAgentTests", Guid.NewGuid().ToString("N"), "capacity.db");
        await using var store = new SqliteHostAgentStore(path);
        await new TelemetryCollectionJob<CpuMemoryTelemetry>(new CpuCollector(Now, 10), store, new CpuMemoryMetricProjector()).CollectAndPersistAsync(CancellationToken.None);
        var proxy = DispatchProxy.Create<IHostAgentStore, CapacityStoreProxy>();
        ((CapacityStoreProxy)(object)proxy).Inner = store;
        using var processor = new DiagnosticCycleProcessor(proxy);
        var incident = Assert.Single(await processor.ProcessAsync(Now, CancellationToken.None));
        Assert.Equal("memory_pressure", incident.LatestDiagnosis.ProbableRootCause.Code);
        Assert.Equal(96, incident.LatestDiagnosis.Confidence);
        ((CapacityStoreProxy)(object)proxy).FailAdaptive = true;
        using var degraded = new DiagnosticCycleProcessor(proxy);
        Assert.Equal(96, Assert.Single(await degraded.ProcessAsync(Now, CancellationToken.None)).LatestDiagnosis.Confidence);
    }

    public class CapacityStoreProxy : DispatchProxy
    {
        public IHostAgentStore Inner { get; set; } = null!;
        public bool FailAdaptive { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "ReadMetricSamplesAsync" && (DateTimeOffset)args![1]! - (DateTimeOffset)args[0]! > TimeSpan.FromMinutes(5))
                throw new InvalidOperationException("Metric restore exceeded its bounded read capacity.");
            if (FailAdaptive && targetMethod.Name == "ReadMetricSeriesAsync" && (string)args![0]! != "cpu.usage.percent")
                throw new InvalidOperationException("Adaptive restore capacity fixture.");
            return targetMethod.Invoke(Inner, args);
        }
    }

    private sealed class CpuCollector(DateTimeOffset at, long available = 500) : ITelemetryCollector<CpuMemoryTelemetry>
    {
        public string CollectorId => "cpu-memory";
        public ValueTask<CollectorResult<CpuMemoryTelemetry>> CollectAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(CollectorResult<CpuMemoryTelemetry>.Success(CollectorId, at,
                new(97, 1000, available, null, null, [new(17, "Indexer", 83, 500, null)], [])));
    }

    private sealed class EventLogCollector(CollectorResult<EventLogTelemetry> result) : ITelemetryCollector<EventLogTelemetry>
    {
        public string CollectorId => "event-log";
        public ValueTask<CollectorResult<EventLogTelemetry>> CollectAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(result);
    }

    private sealed class MutableDeviceHealthEvidenceSource(DeviceHealthReport report) : IDeviceHealthEvidenceSource
    {
        public DeviceHealthReport Report { get; set; } = report;
        public DeviceHealthReport Read(DateTimeOffset nowUtc) => Report.At(nowUtc);
    }

    private sealed class MutableDefenderStatusEvidenceSource(DefenderStatusEvidence status) : IDefenderStatusEvidenceSource
    {
        public DefenderStatusEvidence Status { get; set; } = status;
        public DefenderStatusEvidence ReadDiagnosticStatus(DateTimeOffset nowUtc) => Status;
    }

    private sealed class MutableSecureBootStatusEvidenceSource(SecureBootStatusEvidence status) : ISecureBootStatusEvidenceSource
    {
        public SecureBootStatusEvidence Status { get; set; } = status;
        public SecureBootStatusEvidence ReadDiagnosticStatus(DateTimeOffset nowUtc) => Status;
    }
}
