using System.Collections;
using System.Reflection;
using System.Text.Json;
using HostAgent.Core.Models.Diagnosis;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Core.Models.Security;
using Xunit;

namespace HostAgent.Core.Tests;

public sealed class DiagnosticEngineTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 10, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Fresh_explicit_disk_failure_prediction_creates_a_device_scoped_warning()
    {
        var health = new DiskHealthTelemetry("PhysicalDrive0", "FailurePredicted", "smart_failure_predicted")
        { ObservedAtUtc = Now };
        var coverage = new DiskHealthCoverage(DiskHealthCoverage.StoragePredictFailureSource,
            Now.AddSeconds(-1), Now, DiskHealthCoverage.DeviceScoped, DiskHealthCoverage.BoundedIndexScan, 64, 1);
        var disk = new DiskTelemetry([], null, [health]) { HealthCoverage = coverage };

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(disk: disk)));

        Assert.Equal("disk_failure_predicted:PhysicalDrive0", ReadProperty(diagnosis, "CorrelationKey"));
        Assert.Equal("Warning", ReadProperty(diagnosis, "Severity")?.ToString());
        Assert.Equal("disk_failure_predicted", ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"));
        Assert.Equal("back_up_and_check_disk", ReadProperty(ReadProperty(diagnosis, "RecommendedRemediation")!, "RecommendationCode"));
        var evidence = Assert.Single(Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence")).Cast<object>());
        var detail = Assert.IsType<DiskHealthEvidenceDetail>(ReadProperty(evidence, "DiskHealth"));
        Assert.Equal(DiskHealthCoverage.StoragePredictFailureSource, detail.Source);
        Assert.Equal("PhysicalDrive0", detail.DeviceId);
        Assert.Equal(Now, detail.DeviceObservedAtUtc);
        Assert.Equal(DiskHealthCoverage.DeviceScoped, detail.CoverageStatus);
        Assert.Equal(64, detail.CandidateIndexesChecked);
        Assert.Equal(1, detail.DevicesResponded);
    }

    [Fact]
    public async Task Missing_unavailable_stale_future_or_malformed_disk_health_coverage_never_claims_failure_or_health()
    {
        var row = new DiskHealthTelemetry("PhysicalDrive0", "FailurePredicted", "smart_failure_predicted")
        { ObservedAtUtc = Now };
        var goodCoverage = ValidDiskCoverage(1);
        var invalid = new[]
        {
            new DiskTelemetry([], null, [row]),
            new DiskTelemetry([], null, [row]) { HealthCoverage = goodCoverage with { Source = "other" } },
            new DiskTelemetry([], null, [row]) { HealthCoverage = goodCoverage with { Status = DiskHealthCoverage.Unavailable } },
            new DiskTelemetry([], null, [row]) { HealthCoverage = goodCoverage with { Reason = "unknown_coverage" } },
            new DiskTelemetry([], null, [row]) { HealthCoverage = goodCoverage with { CandidateIndexesChecked = 63 } },
            new DiskTelemetry([], null, [row]) { HealthCoverage = goodCoverage with { DevicesResponded = 0 } },
            new DiskTelemetry([], null, [row]) { HealthCoverage = goodCoverage with { CompletedAtUtc = Now.AddSeconds(1) } },
            new DiskTelemetry([], null, [row with { ObservedAtUtc = Now.AddSeconds(1) }]) { HealthCoverage = goodCoverage },
            new DiskTelemetry([], null, [row with { ObservedAtUtc = Now.AddMinutes(-6) }]) { HealthCoverage = goodCoverage },
            new DiskTelemetry([], null, [row with { DeviceId = "PhysicalDrive64" }]) { HealthCoverage = goodCoverage },
            new DiskTelemetry([], null, [row with { FailureCode = "other_failure_code" }]) { HealthCoverage = goodCoverage },
            new DiskTelemetry([], null, [row with { Status = "NoFailurePredicted", FailureCode = null }]) { HealthCoverage = goodCoverage },
            new DiskTelemetry([], null, [row, row]) { HealthCoverage = ValidDiskCoverage(2) }
        };

        foreach (var disk in invalid)
            Assert.Empty(await EvaluateAsync(CreateEvidence(disk: disk)));
    }

    [Fact]
    public async Task Explicit_no_failure_result_is_scoped_to_its_device_and_sample()
    {
        var noFailure = new DiskHealthTelemetry("PhysicalDrive0", "NoFailurePredicted", null)
        { ObservedAtUtc = Now };
        var failure = new DiskHealthTelemetry("PhysicalDrive1", "FailurePredicted", "smart_failure_predicted")
        { ObservedAtUtc = Now };
        var disk = new DiskTelemetry([], null, [noFailure, failure]) { HealthCoverage = ValidDiskCoverage(2) };

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(disk: disk)));

        Assert.Equal("disk_failure_predicted:PhysicalDrive1", ReadProperty(diagnosis, "CorrelationKey"));
    }

    private static DiskHealthCoverage ValidDiskCoverage(int respondedDevices) => new(
        DiskHealthCoverage.StoragePredictFailureSource,
        Now.AddSeconds(-1),
        Now,
        DiskHealthCoverage.DeviceScoped,
        DiskHealthCoverage.BoundedIndexScan,
        DiskHealthCoverage.CandidateIndexLimit,
        respondedDevices);

    [Fact]
    public async Task Secure_Boot_warning_requires_fresh_supported_and_explicitly_disabled_status()
    {
        var status = new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,
            "available", Now, null, false, true);

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(secureBootStatus: status)));

        Assert.Equal("secure_boot_not_enabled:host", ReadProperty(diagnosis, "CorrelationKey"));
        Assert.Equal("Warning", ReadProperty(diagnosis, "Severity")?.ToString());
        Assert.Equal(100, ReadInt32(diagnosis, "Confidence"));
        Assert.Equal("secure_boot_not_enabled", ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"));
        Assert.Equal("review_secure_boot_settings", ReadProperty(ReadProperty(diagnosis, "RecommendedRemediation")!, "RecommendationCode"));
        var evidence = Assert.Single(Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence")).Cast<object>());
        Assert.Equal("secure_boot.status", ReadProperty(evidence, "Source"));
        var snapshot = Assert.IsType<SecureBootStatusEvidence>(ReadProperty(evidence, "SecureBootStatus"));
        Assert.Equal(SecureBootStatusEvidence.RegistrySource, snapshot.Source);
        Assert.Equal("available", snapshot.State);
        Assert.Null(snapshot.Reason);
        Assert.False(snapshot.Enabled);
        Assert.True(snapshot.Capable);
    }

    [Fact]
    public async Task Secure_Boot_fifteen_minute_boundary_is_valid_but_unknown_contradictory_stale_and_future_samples_are_not()
    {
        var boundary = new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,
            "available", Now.AddMinutes(-15), null, false, true);
        Assert.Single(await EvaluateAsync(CreateEvidence(secureBootStatus: boundary)));

        var invalid = new[]
        {
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"available",Now,null,true,true),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"available",Now,null,false,false),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"available",Now,null,false,null),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"available",Now,null,null,true),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"available",Now,"unexpected_reason",false,true),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"partial",Now,null,false,true),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"malformed",Now,null,false,true),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"unavailable",Now,"access_denied",false,true),
            new SecureBootStatusEvidence("unexpected-source","available",Now,null,false,true),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"available",null,null,false,true),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"available",Now.AddMinutes(-16),null,false,true),
            new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"available",Now.AddSeconds(1),null,false,true)
        };

        foreach (var sample in invalid)
            Assert.Empty(await EvaluateAsync(CreateEvidence(secureBootStatus: sample)));
    }

    [Theory]
    [InlineData(false, true, "real-time")]
    [InlineData(true, false, "on-access")]
    [InlineData(false, false, "real-time")]
    public async Task Current_active_Defender_partial_with_an_explicit_false_flag_creates_direct_observation(
        bool realTime, bool onAccess, string expectedFlag)
    {
        var status = new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource, "partial", Now,
            "protection_not_enabled", "active", true, realTime, onAccess);

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(defenderStatus: status)));

        Assert.Equal("defender_protection_limited:host", ReadProperty(diagnosis, "CorrelationKey"));
        Assert.Equal("Warning", ReadProperty(diagnosis, "Severity")?.ToString());
        Assert.Equal(100, ReadInt32(diagnosis, "Confidence"));
        Assert.Equal("defender_protection_limited", ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"));
        Assert.Equal("review_windows_security", ReadProperty(ReadProperty(diagnosis, "RecommendedRemediation")!, "RecommendationCode"));
        var evidence = Assert.Single(Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence")).Cast<object>());
        Assert.Equal("defender.protection", ReadProperty(evidence, "Source"));
        Assert.Contains(expectedFlag, Assert.IsType<string>(ReadProperty(evidence, "Observation")));
        var snapshot = Assert.IsType<DefenderStatusEvidence>(ReadProperty(evidence, "DefenderStatus"));
        Assert.Equal("partial", snapshot.State);
        Assert.Equal("protection_not_enabled", snapshot.Reason);
        Assert.Equal(realTime, snapshot.RealTimeProtectionEnabled);
        Assert.Equal(onAccess, snapshot.OnAccessProtectionEnabled);
    }

    [Fact]
    public async Task Defender_sample_at_the_fifteen_minute_freshness_boundary_is_still_accepted()
    {
        var status = new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource, "partial", Now.AddMinutes(-15),
            "protection_not_enabled", "active", true, false, true);

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(defenderStatus: status)));

        Assert.Equal("defender_protection_limited:host", ReadProperty(diagnosis, "CorrelationKey"));
    }

    [Fact]
    public async Task Passive_disabled_unknown_malformed_stale_and_future_Defender_samples_do_not_create_diagnoses()
    {
        var invalid = new[]
        {
            new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource,"passive",Now,null,"passive",true,false,false),
            new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource,"partial",Now,"protection_not_enabled","side_by_side_passive",true,false,false),
            new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource,"partial",Now,"protection_not_enabled","edr_block",true,false,true),
            new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource,"disabled",Now,"protection_not_enabled","active",false,false,false),
            new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource,"partial",Now,"missing_fields","active",true,false,null),
            new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource,"partial",Now,"protection_not_enabled","active",true,null,null),
            new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource,"active",Now,"protection_not_enabled","active",true,false,true),
            new DefenderStatusEvidence("unexpected-source","partial",Now,"protection_not_enabled","active",true,false,true),
            new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource,"unavailable",Now,"access_denied",null,null,false,false),
            new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource,"partial",Now.AddMinutes(-16),"protection_not_enabled","active",true,false,true),
            new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource,"partial",Now.AddSeconds(1),"protection_not_enabled","active",true,false,true)
        };

        foreach (var sample in invalid)
            Assert.Empty(await EvaluateAsync(CreateEvidence(defenderStatus: sample)));
    }

    [Fact]
    public async Task Fresh_explicitly_disabled_active_firewall_profiles_create_profile_scoped_warnings()
    {
        var profiles = new[]
        {
            new FirewallPostureEvidence(FirewallPostureEvidence.LocalSettingsSource,
                FirewallPostureEvidence.LocalSettingsScope, "available", null, Now, 0x5,
                "domain", "available", null, false),
            new FirewallPostureEvidence(FirewallPostureEvidence.LocalSettingsSource,
                FirewallPostureEvidence.LocalSettingsScope, "available", null, Now, 0x5,
                "public", "available", null, false)
        };

        var diagnoses = await EvaluateAsync(CreateEvidence(firewallPosture: profiles));

        Assert.Equal(2, diagnoses.Count);
        Assert.Equal(new[] { "firewall_profile_disabled:domain", "firewall_profile_disabled:public" },
            diagnoses.Select(diagnosis => (string)ReadProperty(diagnosis, "CorrelationKey")!).Order().ToArray());
        foreach (var diagnosis in diagnoses)
        {
            Assert.Equal("Warning", ReadProperty(diagnosis, "Severity")?.ToString());
            Assert.Equal(100, ReadInt32(diagnosis, "Confidence"));
            Assert.Equal("firewall_profile_disabled", ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"));
            Assert.Equal("review_firewall_profile", ReadProperty(ReadProperty(diagnosis, "RecommendedRemediation")!, "RecommendationCode"));
            var evidence = Assert.Single(Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence")).Cast<object>());
            var detail = Assert.IsType<FirewallPostureEvidence>(ReadProperty(evidence, "FirewallPosture"));
            Assert.False(detail.LocalEnabled);
            Assert.Equal(FirewallPostureEvidence.LocalSettingsSource, detail.Source);
            Assert.Equal(FirewallPostureEvidence.LocalSettingsScope, detail.Scope);
        }
    }

    [Fact]
    public async Task Partial_report_can_warn_only_for_an_explicitly_disabled_available_active_profile()
    {
        var profiles = new[]
        {
            new FirewallPostureEvidence(FirewallPostureEvidence.LocalSettingsSource,
                FirewallPostureEvidence.LocalSettingsScope, "partial", "profile_read_incomplete", Now, 0x3,
                "domain", "unavailable", "access_denied", null),
            new FirewallPostureEvidence(FirewallPostureEvidence.LocalSettingsSource,
                FirewallPostureEvidence.LocalSettingsScope, "partial", "profile_read_incomplete", Now, 0x3,
                "private", "available", null, false)
        };

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(firewallPosture: profiles)));

        Assert.Equal("firewall_profile_disabled:private", ReadProperty(diagnosis, "CorrelationKey"));
        var evidence = Assert.Single(Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence")).Cast<object>());
        var detail = Assert.IsType<FirewallPostureEvidence>(ReadProperty(evidence, "FirewallPosture"));
        Assert.Equal("partial", detail.State);
        Assert.Equal("profile_read_incomplete", detail.Reason);
        Assert.Equal("private", detail.Profile);
    }

    [Fact]
    public async Task Firewall_profile_sample_at_the_fifteen_minute_boundary_is_still_accepted()
    {
        var status = new FirewallPostureEvidence(FirewallPostureEvidence.LocalSettingsSource,
            FirewallPostureEvidence.LocalSettingsScope, "available", null, Now.AddMinutes(-15), 0x2,
            "private", "available", null, false);

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(firewallPosture: [status])));

        Assert.Equal("firewall_profile_disabled:private", ReadProperty(diagnosis, "CorrelationKey"));
    }

    [Fact]
    public async Task Unknown_failed_stale_future_or_malformed_firewall_posture_never_creates_a_disabled_diagnosis()
    {
        FirewallPostureEvidence Row(string profile = "private", string state = "available", string? reason = null,
            DateTimeOffset? at = null, int? mask = 0x2, string profileState = "available",
            string? profileReason = null, bool? enabled = false, string source = FirewallPostureEvidence.LocalSettingsSource,
            string scope = FirewallPostureEvidence.LocalSettingsScope) => new(source, scope, state, reason,
                at ?? Now, mask, profile, profileState, profileReason, enabled);

        var invalidReports = new IReadOnlyList<FirewallPostureEvidence>[]
        {
            [Row(state: "partial", reason: "unknown_profile_bits", mask: 0x82)],
            [Row(state: "partial", reason: "no_active_profiles", mask: 0)],
            [Row(state: "unknown", reason: "policy_read_failed")],
            [Row(state: "unavailable", reason: "access_denied")],
            [Row(at: Now.AddMinutes(-16))],
            [Row(at: Now.AddSeconds(1))],
            [Row(mask: null)],
            [Row(mask: 0x1)],
            [Row(profile: "work")],
            [Row(profileState: "unknown", profileReason: "policy_read_failed", enabled: null)],
            [Row(enabled: null)],
            [Row(state: "partial", reason: "profile_read_incomplete", profileState: "unavailable", profileReason: "access_denied", enabled: null)],
            [Row(source: "unexpected-source")],
            [Row(scope: "effective_policy")],
            [Row(state: "partial", reason: "profile_read_incomplete"), Row()]
        };

        foreach (var sample in invalidReports)
            Assert.Empty(await EvaluateAsync(CreateEvidence(firewallPosture: sample)));
    }

    [Fact]
    public async Task Isolated_cpu_spike_is_ignored_even_with_a_dominant_legacy_process()
    {
        var spikeEvidence = CreateEvidence(
            cpuMemory: CreateCpu(96, new ProcessResourceUsage(17, "Updater", 90, 500_000_000, null)),
            recentMetrics: [CpuSample(Now, 96)]);
        Assert.Empty(await EvaluateAsync(spikeEvidence));
    }

    [Theory]
    [InlineData(5, 60, 60)]
    [InlineData(10, 30, 75)]
    public async Task Sustained_cpu_diagnosis_is_host_only_with_or_without_legacy_processes(
        int sampleCount, int sampleIntervalSeconds, int expectedConfidence)
    {
        var metrics = Enumerable.Range(1 - sampleCount, sampleCount)
            .Select(offset => CpuSample(Now.AddSeconds(offset * sampleIntervalSeconds), 95))
            .ToArray();
        var legacyProcesses = CreateCpu(97,
            new ProcessResourceUsage(17, "Indexer", 83, 500_000_000, null),
            new ProcessResourceUsage(18, "Browser", 12, 700_000_000, null),
            new ProcessResourceUsage(19, "Service", 5, 100_000_000, null));

        foreach (var cpu in new CpuMemoryTelemetry?[] { null, legacyProcesses })
        {
            var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(cpuMemory: cpu, recentMetrics: metrics)));
            Assert.Equal("High", ReadProperty(diagnosis, "Severity")?.ToString());
            Assert.Equal("cpu_sustained:host", ReadProperty(diagnosis, "CorrelationKey"));
            var cause = ReadProperty(diagnosis, "ProbableRootCause")!;
            Assert.Equal("cpu_host_saturation", ReadProperty(cause, "Code"));
            Assert.Null(ReadProperty(cause, "Subject"));
            Assert.Equal(expectedConfidence, ReadInt32(diagnosis, "Confidence"));
            var recommendation = ReadProperty(diagnosis, "RecommendedRemediation")!;
            Assert.Equal("inspect_host_cpu_load", ReadProperty(recommendation, "RecommendationCode"));

            var items = Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence")).Cast<object>().ToArray();
            Assert.All(items, item => Assert.Equal("cpu.usage.percent", ReadProperty(item, "Source")));
            Assert.Equal(metrics.Select(sample => sample.SampledAtUtc),
                items.Select(item => Assert.IsType<DateTimeOffset>(ReadProperty(item, "ObservedAtUtc"))));
        }
    }

    [Fact]
    public async Task Sustained_cpu_adds_one_verified_concurrent_contributor_without_claiming_cause()
    {
        var metrics = Enumerable.Range(-4, 5)
            .Select(offset => CpuSample(Now.AddMinutes(offset), 95))
            .ToArray();
        var snapshotStarted = Now.AddMinutes(-2.6);
        var snapshotCompleted = Now.AddSeconds(-10);
        var intervalFrom = Now.AddMinutes(-2.5);
        var intervalThrough = Now.AddMinutes(-2);
        var processStarted = Now.AddHours(-2);
        var process = new ProcessTelemetry(42, "SyntheticWorker", null, 37.5, null, processStarted)
        {
            CpuIdentityVerified = true,
            CpuIntervalFromUtc = intervalFrom,
            CpuIntervalThroughUtc = intervalThrough
        };
        var telemetry = new ProcessServiceTelemetry([process], [], [])
        {
            ProcessCpuCoverage = new(ProcessCpuCoverage.WindowsProcessCpuSource, snapshotStarted,
                snapshotCompleted, "available", null, 1, 1)
        };

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(
            processServices: telemetry,
            recentMetrics: metrics)));
        var cause = ReadProperty(diagnosis, "ProbableRootCause")!;
        Assert.Equal("cpu_host_saturation", ReadProperty(cause, "Code"));
        Assert.Null(ReadProperty(cause, "Subject"));

        var items = Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence")).Cast<object>().ToArray();
        Assert.Equal(6, items.Length);
        var contributorEvidence = Assert.Single(items,
            item => ReadProperty(item, "ProcessCpuContributor") is not null);
        Assert.Equal("process.cpu.concurrent_contributor", ReadProperty(contributorEvidence, "Source"));
        Assert.Equal(intervalThrough, ReadProperty(contributorEvidence, "ObservedAtUtc"));
        var contributor = ReadProperty(contributorEvidence, "ProcessCpuContributor")!;
        Assert.Equal(42, ReadProperty(contributor, "ProcessId"));
        Assert.Equal("SyntheticWorker", ReadProperty(contributor, "ProcessName"));
        Assert.Equal(processStarted, ReadProperty(contributor, "ProcessStartedAtUtc"));
        Assert.Equal(intervalFrom, ReadProperty(contributor, "CpuIntervalFromUtc"));
        Assert.Equal(intervalThrough, ReadProperty(contributor, "CpuIntervalThroughUtc"));
        Assert.Contains("does not establish cause", Assert.IsType<string>(ReadProperty(contributorEvidence, "Observation")));
    }

    [Fact]
    public async Task Sustained_cpu_stays_host_only_when_process_snapshot_or_overlap_is_untrusted()
    {
        var metrics = Enumerable.Range(-4, 5)
            .Select(offset => CpuSample(Now.AddMinutes(offset), 95))
            .ToArray();

        ProcessServiceTelemetry Snapshot(
            string status = "available",
            DateTimeOffset? completedAt = null,
            DateTimeOffset? intervalFrom = null,
            DateTimeOffset? intervalThrough = null,
            bool identityVerified = true,
            DateTimeOffset? processStartedAt = null,
            double cpuPercent = 37.5,
            int enumerated = 1,
            int intervalsMeasured = 1,
            string source = ProcessCpuCoverage.WindowsProcessCpuSource,
            bool includeInterval = true,
            DateTimeOffset? snapshotStartedAt = null)
        {
            var completed = completedAt ?? Now.AddSeconds(-10);
            var from = intervalFrom ?? Now.AddMinutes(-2.5);
            var through = intervalThrough ?? Now.AddMinutes(-2);
            var processStart = processStartedAt ?? Now.AddHours(-2);
            var process = new ProcessTelemetry(42, "SyntheticWorker", null, cpuPercent, null, processStart)
            {
                CpuIdentityVerified = identityVerified,
                CpuIntervalFromUtc = includeInterval ? from : null,
                CpuIntervalThroughUtc = includeInterval ? through : null
            };
            return new ProcessServiceTelemetry([process], [], [])
            {
                ProcessCpuCoverage = new(source, snapshotStartedAt ?? completed.AddMinutes(-2.5), completed,
                    status, status == "available" ? null : "incomplete_sample", enumerated, intervalsMeasured)
            };
        }

        var cases = new[]
        {
            Snapshot(status: "partial"),
            Snapshot(cpuPercent: 0),
            Snapshot(completedAt: Now.AddMinutes(-3).AddSeconds(-1),
                intervalFrom: Now.AddMinutes(-3.5), intervalThrough: Now.AddMinutes(-3).AddSeconds(-1)),
            Snapshot(completedAt: Now.AddSeconds(5)),
            Snapshot(enumerated: 4097),
            Snapshot(identityVerified: false),
            Snapshot(includeInterval: false),
            Snapshot(intervalFrom: Now.AddMinutes(-5.5), intervalThrough: Now.AddMinutes(-5)),
            Snapshot(intervalFrom: Now.AddMinutes(-4.5), intervalThrough: Now.AddMinutes(-1)),
            Snapshot(snapshotStartedAt: Now.AddMinutes(-1)),
            Snapshot(processStartedAt: Now.AddMinutes(-2)),
            Snapshot(source: "unexpected-process-source")
        };

        foreach (var processServices in cases)
        {
            var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(
                processServices: processServices,
                recentMetrics: metrics)));
            var items = Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence")).Cast<object>().ToArray();
            Assert.Equal(5, items.Length);
            Assert.All(items, item => Assert.Null(ReadProperty(item, "ProcessCpuContributor")));
            Assert.Equal("cpu_host_saturation", ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"));
        }
    }

    [Fact]
    public async Task Duplicate_cpu_timestamp_does_not_supply_a_fifth_sustained_sample()
    {
        var repeatedAt = Now.AddMinutes(-3);
        var samples = new[]
        {
            CpuSample(Now.AddMinutes(-4.5), 95),
            CpuSample(repeatedAt, 95),
            CpuSample(repeatedAt, 95),
            CpuSample(Now.AddMinutes(-1.5), 95),
            CpuSample(Now, 95)
        };

        Assert.Empty(await EvaluateAsync(CreateEvidence(recentMetrics: samples)));
    }

    [Fact]
    public async Task Identical_cpu_duplicates_are_merged_without_increasing_confidence()
    {
        var samples = Enumerable.Range(0, 5)
            .Select(index => CpuSample(Now.AddMinutes(index - 4), 95))
            .ToList();
        samples.Add(CpuSample(Now.AddMinutes(-2), 95));

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(
            cpuMemory: CreateCpu(95, new ProcessResourceUsage(17, "Worker", 80, 100, null)),
            recentMetrics: samples)));

        Assert.Equal(60, ReadInt32(diagnosis, "Confidence"));
    }

    [Fact]
    public async Task Conflicting_cpu_values_at_one_timestamp_break_the_sustained_series()
    {
        var conflictingAt = Now.AddMinutes(-2);
        var samples = Enumerable.Range(0, 5)
            .Select(index => CpuSample(Now.AddMinutes(index - 4), 95))
            .Append(CpuSample(conflictingAt, 96))
            .ToArray();

        Assert.Empty(await EvaluateAsync(CreateEvidence(recentMetrics: samples)));
    }

    [Fact]
    public async Task Sustained_cpu_series_accepts_exactly_ninety_second_gaps_but_not_longer_gaps()
    {
        var accepted = new[]
        {
            CpuSample(Now.AddMinutes(-4.5), 95),
            CpuSample(Now.AddMinutes(-3.5), 95),
            CpuSample(Now.AddMinutes(-2), 95),
            CpuSample(Now.AddMinutes(-1), 95),
            CpuSample(Now, 95)
        };
        Assert.Equal(60, ReadInt32(Assert.Single(await EvaluateAsync(CreateEvidence(recentMetrics: accepted))), "Confidence"));

        var overLimit = accepted.ToArray();
        overLimit[2] = CpuSample(Now.AddMinutes(-2).AddTicks(1), 95);
        Assert.Empty(await EvaluateAsync(CreateEvidence(recentMetrics: overLimit)));
    }

    [Fact]
    public async Task Full_disk_with_update_error_is_one_correlated_disk_root_cause()
    {
        var evidence = CreateEvidence(
            disk: new DiskTelemetry(
                [new DiskVolumeTelemetry("C:\\", "System", "NTFS", 100_000, 98_000, 2_000, 98)],
                null,
                []),
            eventLog: new EventLogTelemetry(
                Now,
                [new EventLogEntryMetadata("System", "WindowsUpdateClient", 42, 20, "Error", Now, "host")],
                []));

        var diagnosis = Assert.Single(await EvaluateAsync(evidence));
        var root = ReadProperty(diagnosis, "ProbableRootCause")!;
        Assert.Equal("disk_capacity", ReadProperty(root, "Code"));
        Assert.Equal("Critical", ReadProperty(diagnosis, "Severity")?.ToString());
        Assert.Contains("windows_update_errors", ReadStrings(diagnosis, "SecondarySymptoms"));
        Assert.Equal(94, ReadInt32(diagnosis, "Confidence"));
    }

    [Fact]
    public async Task Network_rules_distinguish_dns_failure_from_gateway_failure()
    {
        var dnsDiagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(network: new NetworkTelemetry(
            [],
            [Probe(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Succeeded),
             Probe(NetworkProbeKind.InternetIp, "203.0.113.1", NetworkProbeStatus.Succeeded),
             Probe(NetworkProbeKind.DnsResolution, "example.test", NetworkProbeStatus.Failed)]))));
        Assert.Equal("dns_failure", ReadProperty(ReadProperty(dnsDiagnosis, "ProbableRootCause")!, "Code"));
        Assert.Equal(90, ReadInt32(dnsDiagnosis, "Confidence"));

        var gatewayDiagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(network: new NetworkTelemetry(
            [],
            [Probe(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Failed),
             Probe(NetworkProbeKind.InternetIp, "203.0.113.1", NetworkProbeStatus.Failed),
             Probe(NetworkProbeKind.DnsResolution, "example.test", NetworkProbeStatus.Failed)]))));
        Assert.Equal("gateway_failure", ReadProperty(ReadProperty(gatewayDiagnosis, "ProbableRootCause")!, "Code"));
        Assert.Equal(90, ReadInt32(gatewayDiagnosis, "Confidence"));
    }

    [Fact]
    public async Task Successful_ip_reachability_keeps_dns_failure_specific_when_gateway_probe_times_out()
    {
        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(network: new NetworkTelemetry(
            [],
            [Probe(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.TimedOut),
             Probe(NetworkProbeKind.InternetIp, "203.0.113.1", NetworkProbeStatus.Succeeded),
             Probe(NetworkProbeKind.DnsResolution, "example.test", NetworkProbeStatus.Failed)]))));

        Assert.Equal("dns_failure", ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"));
        Assert.Contains("name_resolution_unavailable", ReadStrings(diagnosis, "SecondarySymptoms"));
        Assert.DoesNotContain("internet_unreachable", ReadStrings(diagnosis, "SecondarySymptoms"));
    }

    [Fact]
    public async Task Gateway_probe_failure_alone_does_not_override_successful_ip_and_dns_reachability()
    {
        var diagnoses = await EvaluateAsync(CreateEvidence(network: new NetworkTelemetry(
            [],
            [Probe(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Failed),
             Probe(NetworkProbeKind.InternetIp, "203.0.113.1", NetworkProbeStatus.Succeeded),
             Probe(NetworkProbeKind.DnsResolution, "example.test", NetworkProbeStatus.Succeeded)])));

        Assert.Empty(diagnoses);
    }

    [Fact]
    public async Task Unavailable_external_ip_probe_does_not_turn_gateway_failure_into_a_diagnosis()
    {
        var diagnoses = await EvaluateAsync(CreateEvidence(network: new NetworkTelemetry(
            [],
            [Probe(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Failed),
             Probe(NetworkProbeKind.InternetIp, "203.0.113.1", NetworkProbeStatus.Unavailable),
             Probe(NetworkProbeKind.DnsResolution, "example.test", NetworkProbeStatus.Unavailable)])));

        Assert.Empty(diagnoses);
    }

    [Fact]
    public async Task Fixed_memory_pressure_and_service_stop_produce_deterministic_diagnoses()
    {
        var evidence = CreateEvidence(
            cpuMemory: CreateCpu(5, [new ProcessResourceUsage(1, "Worker", 1, 970, null)], availableBytes: 30),
            processServices: new ProcessServiceTelemetry(
                [],
                [new ServiceTelemetry("Spooler", "Print Spooler", HostServiceStatus.Stopped)],
                [new ServiceStateChange("Spooler", HostServiceStatus.Running, HostServiceStatus.Stopped, Now)]));

        var diagnoses = await EvaluateAsync(evidence);
        Assert.Equal(2, diagnoses.Count);
        Assert.Contains(diagnoses, diagnosis =>
            Equals(ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"), "memory_pressure")
            && ReadProperty(diagnosis, "Severity")?.ToString() == "High");
        Assert.Contains(diagnoses, diagnosis =>
            Equals(ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"), "service_stopped")
            && Equals(ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Subject"), "Spooler"));
        Assert.Equal(90, ReadInt32(diagnoses.Single(item => Equals(ReadProperty(ReadProperty(item, "ProbableRootCause")!, "Code"), "memory_pressure")), "Confidence"));
        var serviceDiagnosis = diagnoses.Single(item => Equals(ReadProperty(ReadProperty(item, "ProbableRootCause")!, "Code"), "service_stopped"));
        Assert.Equal("Warning", ReadProperty(serviceDiagnosis, "Severity")?.ToString());
        Assert.Equal(50, ReadInt32(serviceDiagnosis, "Confidence"));
        var recommendation = ReadProperty(serviceDiagnosis, "RecommendedRemediation")!;
        Assert.Equal("inspect_service_failure", ReadProperty(recommendation, "RecommendationCode"));
        Assert.Contains("stop cause is unconfirmed", (string)ReadProperty(recommendation, "Summary")!);
    }

    [Fact]
    public async Task Manual_demand_start_service_stopping_without_crash_evidence_is_not_a_high_confidence_failure()
    {
        // Numeric enum values keep this regression compilable before ServiceTelemetry
        // gains the StartMode field; currently JSON ignores that field and the test is RED.
        var service = JsonSerializer.Deserialize<ServiceTelemetry>(
            """{"ServiceName":"FrameServer","DisplayName":"Windows Camera Frame Server","Status":1,"StartMode":2}""");
        Assert.NotNull(service);

        var evidence = CreateEvidence(
            processServices: new ProcessServiceTelemetry(
                [],
                [service],
                [new ServiceStateChange("FrameServer", HostServiceStatus.Running, HostServiceStatus.Stopped, Now)]),
            eventLog: new EventLogTelemetry(Now, [], []));

        Assert.Empty(await EvaluateAsync(evidence));
    }

    [Theory]
    [InlineData(true, false, 0)]
    [InlineData(false, false, 50)]
    [InlineData(true, true, 78)]
    [InlineData(false, true, 85)]
    public async Task Automatic_trigger_service_stop_requires_crash_evidence_for_failure(bool hasTriggers, bool crash, int confidence)
    {
        var service = JsonSerializer.Deserialize<ServiceTelemetry>(
            $$"""{"ServiceName":"SyntheticTrigger","DisplayName":"Synthetic trigger","Status":1,"StartMode":1,"HasTriggers":{{hasTriggers.ToString().ToLowerInvariant()}}}""")!;
        var diagnoses = await EvaluateAsync(CreateEvidence(
            processServices: new ProcessServiceTelemetry([], [service],
                [new ServiceStateChange(service.ServiceName, HostServiceStatus.Running, HostServiceStatus.Stopped, Now)]),
            eventLog: new EventLogTelemetry(Now, crash ? [Crash(42, service.ServiceName)] : [], [])));
        if (confidence == 0) Assert.Empty(diagnoses);
        else
        {
            var diagnosis = Assert.Single(diagnoses);
            Assert.Equal(confidence, ReadInt32(diagnosis, "Confidence"));
            Assert.Equal(crash ? "High" : "Warning", ReadProperty(diagnosis, "Severity")?.ToString());
            Assert.Equal(crash ? "service_crash" : "service_stopped",
                ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"));
        }
    }

    [Theory]
    [InlineData(-1441, 0)]
    [InlineData(-1440, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public async Task Scm_crash_respects_exact_24_hour_window(int minutes, int expectedCount)
    {
        var diagnoses = await EvaluateAsync(CreateEvidence(
            processServices: new ProcessServiceTelemetry([], [], []),
            eventLog: new EventLogTelemetry(Now,
                [new EventLogEntryMetadata("System", "Service Control Manager", 42, 7031, "Error", Now.AddMinutes(minutes), "host")], [])));
        Assert.Equal(expectedCount, diagnoses.Count);
        if (expectedCount == 1) Assert.Equal(78, ReadInt32(Assert.Single(diagnoses), "Confidence"));
    }

    [Fact]
    public async Task Scm_crash_without_timestamp_is_not_current_evidence()
    {
        Assert.Empty(await EvaluateAsync(CreateEvidence(
            processServices: new ProcessServiceTelemetry([], [], []),
            eventLog: new EventLogTelemetry(Now,
                [new EventLogEntryMetadata("System", "Service Control Manager", 42, 7034, "Error", null, "host")], []))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(42L)]
    public async Task Crash_subjects_and_keys_separate_services_even_with_missing_or_equal_record_ids(long? recordId)
    {
        var first = Crash(recordId, "Spooler");
        var second = Crash(recordId, "OtherService");
        var diagnoses = await EvaluateAsync(CreateEvidence(
            processServices: new ProcessServiceTelemetry([], [], []),
            eventLog: new EventLogTelemetry(Now, [first, second], [])));
        Assert.Equal(2, diagnoses.Count);
        Assert.Equal(2, diagnoses.Select(item => ReadProperty(item, "CorrelationKey")).Distinct().Count());
        Assert.Contains(diagnoses, item => Equals(ReadProperty(ReadProperty(item, "ProbableRootCause")!, "Subject"), "Spooler"));
        Assert.All(diagnoses, item => Assert.Equal(78, ReadInt32(item, "Confidence")));
    }

    [Fact]
    public async Task Crash_for_same_service_has_stable_key_without_process_collector_and_does_not_hide_other_stop()
    {
        var events = new EventLogTelemetry(Now, [Crash(null, "Spooler")], []);
        var first = Assert.Single(await EvaluateAsync(CreateEvidence(eventLog: events)));
        var second = Assert.Single(await EvaluateAsync(CreateEvidence(eventLog: events with { Events = [Crash(99, "spooler")] })));
        Assert.Equal(ReadProperty(first, "CorrelationKey"), ReadProperty(second, "CorrelationKey"));
        var mixed = await EvaluateAsync(CreateEvidence(eventLog: events,
            processServices: new ProcessServiceTelemetry([], [],
                [new ServiceStateChange("OtherService", HostServiceStatus.Running, HostServiceStatus.Stopped, Now)])));
        Assert.Equal(2, mixed.Count);
        var unrelatedStop = mixed.Single(item => Equals(ReadProperty(ReadProperty(item, "ProbableRootCause")!, "Subject"), "OtherService"));
        Assert.Equal("Warning", ReadProperty(unrelatedStop, "Severity")?.ToString());
        Assert.Equal(50, ReadInt32(unrelatedStop, "Confidence"));
        Assert.Equal("High", ReadProperty(mixed.Single(item => Equals(ReadProperty(ReadProperty(item, "ProbableRootCause")!, "Subject"), "Spooler")), "Severity")?.ToString());
    }

    [Fact]
    public async Task Unidentified_crashes_without_ids_get_stable_distinct_event_keys()
    {
        var one = new EventLogEntryMetadata("System", "Service Control Manager", null, 7031, "Error", Now, "host");
        var two = one with { OccurredAtUtc = Now.AddMinutes(-1) };
        var host = CreateEvidence(processServices: new ProcessServiceTelemetry([], [], []),
            eventLog: new EventLogTelemetry(Now, [one, two], []));
        var first = await EvaluateAsync(host);
        var second = await EvaluateAsync(host);
        Assert.Equal(2, first.Select(item => ReadProperty(item, "CorrelationKey")).Distinct().Count());
        Assert.Equal(first.Select(item => ReadProperty(item, "CorrelationKey")), second.Select(item => ReadProperty(item, "CorrelationKey")));
        Assert.All(first, item => Assert.NotNull(ReadProperty(ReadProperty(item, "ProbableRootCause")!, "Subject")));
        var reversed = await EvaluateAsync(CreateEvidence(processServices: new ProcessServiceTelemetry([], [], []),
            eventLog: new EventLogTelemetry(Now, [two, one], [])));
        Assert.Equal(first.Select(item => ReadProperty(item, "CorrelationKey")).OrderBy(item => item),
            reversed.Select(item => ReadProperty(item, "CorrelationKey")).OrderBy(item => item));
    }

    private static EventLogEntryMetadata Crash(long? id, string service)
    {
        var metadata = new EventLogEntryMetadata("System", "Service Control Manager", id, 7031, "Error", Now, "host");
        var property = typeof(EventLogEntryMetadata).GetProperty("AffectedServiceName");
        Assert.NotNull(property);
        property!.SetValue(metadata, service);
        return metadata;
    }

    [Theory]
    [InlineData(-1, 85)]
    [InlineData(-10, 78)]
    public async Task Service_crash_confidence_requires_a_recent_matching_stop(int eventAgeMinutes,int confidence)
    {
        var result=Assert.Single(await EvaluateAsync(CreateEvidence(
            processServices:new ProcessServiceTelemetry([], [new("Spooler","Print Spooler",HostServiceStatus.Stopped,HostServiceStartMode.Automatic,false)],
                [new("Spooler",HostServiceStatus.Running,HostServiceStatus.Stopped,Now)]),
            eventLog:new EventLogTelemetry(Now,[Crash(42,"Print Spooler") with {OccurredAtUtc=Now.AddMinutes(eventAgeMinutes)}],[]))));
        Assert.Equal(confidence,ReadInt32(result,"Confidence"));
    }

    [Theory]
    [InlineData(null, 82)]
    [InlineData(-1441, 82)]
    [InlineData(1, 82)]
    [InlineData(-1440, 94)]
    [InlineData(0, 94)]
    public async Task Disk_corroboration_requires_known_contemporaneous_timestamp(int? minutes, int confidence)
    {
        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(
            disk: new DiskTelemetry([new DiskVolumeTelemetry("C:\\", "System", "NTFS", 100_000, 98_000, 2_000, 98)], null, []),
            eventLog: new EventLogTelemetry(Now,
                [new EventLogEntryMetadata("System", "WindowsUpdateClient", 42, 20, "Error", minutes is { } value ? Now.AddMinutes(value) : null, "host")], []))));
        Assert.Equal(confidence, ReadInt32(diagnosis, "Confidence"));
        Assert.Equal(confidence == 94, ReadStrings(diagnosis, "SecondarySymptoms").Contains("windows_update_errors"));
    }

    [Fact]
    public async Task Internet_failure_is_distinct_from_dns_and_gateway_failure_with_exact_confidence()
    {
        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(network: new NetworkTelemetry([],
            [Probe(NetworkProbeKind.Gateway, "192.0.2.1", NetworkProbeStatus.Succeeded),
             Probe(NetworkProbeKind.InternetIp, "203.0.113.1", NetworkProbeStatus.Failed),
             Probe(NetworkProbeKind.DnsResolution, "example.test", NetworkProbeStatus.Failed)]))));
        Assert.Equal("internet_connectivity_failure", ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"));
        Assert.Equal(80, ReadInt32(diagnosis, "Confidence"));
        Assert.Contains("dns_resolution_failed", ReadStrings(diagnosis, "SecondarySymptoms"));
    }

    [Fact]
    public async Task Wer_bugcheck_is_classified_without_claiming_a_faulty_driver_and_recommends_dump_analysis()
    {
        var eventLog = new EventLogTelemetry(Now,
            [new EventLogEntryMetadata("System", "Microsoft-Windows-WER-SystemErrorReporting", 15000, 1001,
                "Error", Now, "host")], []);

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(eventLog: eventLog)));

        var root = ReadProperty(diagnosis, "ProbableRootCause")!;
        Assert.Equal("windows_bugcheck", ReadProperty(root, "Code"));
        Assert.Null(ReadProperty(root, "Subject"));
        Assert.Contains("faulty driver is not identified", (string)ReadProperty(root, "Summary")!);
        Assert.Equal(70, ReadInt32(diagnosis, "Confidence"));
        var recommendation = ReadProperty(diagnosis, "RecommendedRemediation")!;
        Assert.Equal("analyze_crash_dump", ReadProperty(recommendation, "RecommendationCode"));
        Assert.Contains("Open the corresponding crash dump in WinDbg", (string)ReadProperty(recommendation, "Summary")!);
        Assert.Contains("driver_attribution_pending_dump_analysis", ReadStrings(diagnosis, "SecondarySymptoms"));
    }

    [Fact]
    public async Task Irql_not_less_or_equal_explains_stop_code_parameters_and_dump_without_identifying_a_driver()
    {
        var crash = new EventLogEntryMetadata("System", "Microsoft-Windows-WER-SystemErrorReporting", 15000, 1001,
            "Error", Now, "host")
        {
            BugCheckCode = 0xA,
            BugCheckParameters = [0xffff9280d9724024, 0xff, 0x26, 0xfffff802bd4b77e0],
            CrashDumpFileName = "101226-15000-01.dmp"
        };

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(eventLog: new EventLogTelemetry(Now, [crash], []))));

        var root = ReadProperty(diagnosis, "ProbableRootCause")!;
        Assert.Equal("bugcheck_irql_not_less_or_equal", ReadProperty(root, "Code"));
        Assert.Null(ReadProperty(root, "Subject"));
        Assert.Contains("faulty driver is not identified", (string)ReadProperty(root, "Summary")!);
        Assert.Equal(88, ReadInt32(diagnosis, "Confidence"));
        var evidence = Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence"))!.Cast<object>().ToArray();
        Assert.Contains(evidence, item => ((string)ReadProperty(item, "Observation")!).Contains("0xA", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(evidence, item => ((string)ReadProperty(item, "Observation")!).Contains("0xffff9280d9724024", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(evidence, item => ((string)ReadProperty(item, "Observation")!).Contains("101226-15000-01.dmp", StringComparison.Ordinal));
        var recommendation = ReadProperty(diagnosis, "RecommendedRemediation")!;
        Assert.Equal("analyze_crash_dump", ReadProperty(recommendation, "RecommendationCode"));
        Assert.Contains("!analyze -v", (string)ReadProperty(recommendation, "Summary")!);
        Assert.Contains("driver_attribution_pending_dump_analysis", ReadStrings(diagnosis, "SecondarySymptoms"));
    }

    [Theory]
    [InlineData(-1441, 0)]
    [InlineData(-1440, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public async Task Bugcheck_correlation_uses_only_timestamped_events_inside_the_24_hour_window(int minutes, int expectedCount)
    {
        var crash = new EventLogEntryMetadata("System", "Microsoft-Windows-WER-SystemErrorReporting", 42, 1001,
            "Error", Now.AddMinutes(minutes), "host") { BugCheckCode = 0xA };

        var diagnoses = await EvaluateAsync(CreateEvidence(eventLog: new EventLogTelemetry(Now, [crash], [])));

        Assert.Equal(expectedCount, diagnoses.Count);
        if (expectedCount == 1) Assert.Equal(88, ReadInt32(Assert.Single(diagnoses), "Confidence"));
    }

    [Fact]
    public async Task Repeated_same_stop_code_is_one_diagnosis_with_stable_correlation_and_recurrence_evidence()
    {
        var first = new EventLogEntryMetadata("System", "Microsoft-Windows-WER-SystemErrorReporting", 42, 1001,
            "Error", Now.AddHours(-4), "host") { BugCheckCode = 0xA };
        var second = first with { RecordId = 43, OccurredAtUtc = Now };

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(eventLog: new EventLogTelemetry(Now, [first, second], []))));

        Assert.Equal("bugcheck:0xA", ReadProperty(diagnosis, "CorrelationKey"));
        Assert.Equal("bugcheck:0xA", ReadProperty(Assert.Single(await EvaluateAsync(CreateEvidence(
            eventLog: new EventLogTelemetry(Now, [second], [])))), "CorrelationKey"));
        Assert.Contains("repeated_bugcheck_events", ReadStrings(diagnosis, "SecondarySymptoms"));
        var evidence = Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence"))!.Cast<object>().ToArray();
        Assert.Equal(2, evidence.Length);
        var references = evidence.Select(item => ReadProperty(item, "WerEvent")).ToArray();
        Assert.All(references, reference => Assert.NotNull(reference));
        Assert.Equal(new long?[] { 42, 43 }, references
            .Select(reference => (long?)ReadProperty(reference!, "RecordId"))
            .OrderBy(recordId => recordId));
        Assert.All(references, reference => Assert.Equal(1001, ReadInt32(reference!, "EventId")));
    }

    [Fact]
    public async Task Wer_event_without_record_identity_keeps_generic_evidence_without_a_link()
    {
        var crash = new EventLogEntryMetadata("System", "Microsoft-Windows-WER-SystemErrorReporting", null, 1001,
            "Error", Now, "host") { BugCheckCode = 0xA };

        var diagnosis = Assert.Single(await EvaluateAsync(CreateEvidence(eventLog: new EventLogTelemetry(Now, [crash], []))));
        var evidence = Assert.Single(Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence")).Cast<object>());

        Assert.Equal("eventlog.bugcheck", ReadProperty(evidence, "Source"));
        Assert.Null(ReadProperty(evidence, "WerEvent"));
    }

    [Fact]
    public async Task Unexpected_shutdown_diagnoses_only_exact_timestamped_saved_event_pairs()
    {
        var records = new[]
        {
            new EventLogEntryMetadata("System", "Microsoft-Windows-Kernel-Power", 4101, 41, "Critical", Now.AddHours(-24), "host"),
            new EventLogEntryMetadata("System", "EventLog", 6008, 6008, "Error", Now, "host"),
            new EventLogEntryMetadata("System", "OtherProvider", 4102, 41, "Critical", Now, "host"),
            new EventLogEntryMetadata("System", "Microsoft-Windows-Kernel-Power", 4103, 6008, "Error", Now, "host"),
            new EventLogEntryMetadata("System", "EventLog", 4104, 41, "Error", Now, "host"),
            new EventLogEntryMetadata("Application", "EventLog", 4105, 6008, "Error", Now, "host"),
            new EventLogEntryMetadata("System", "Microsoft-Windows-Kernel-Power", null, 41, "Critical", Now, "host"),
            new EventLogEntryMetadata("System", "EventLog", 4107, 6008, "Error", null, "host"),
            new EventLogEntryMetadata("System", "Microsoft-Windows-Kernel-Power", 4108, 41, "Critical", Now.AddTicks(1), "host"),
            new EventLogEntryMetadata("System", "EventLog", 4109, 6008, "Error", Now.AddHours(-24).AddTicks(-1), "host")
        };

        var partialEventLog = new EventLogTelemetry(Now, records, [])
        {
            SystemServiceCoverage = new(SystemServiceEventCoverage.SystemSource,
                SystemServiceEventCoverage.Incomplete, null, Now, "event_log_system_truncated")
        };
        var diagnoses = await EvaluateAsync(CreateEvidence(eventLog: partialEventLog));

        Assert.Equal(2, diagnoses.Count);
        Assert.All(diagnoses, diagnosis =>
        {
            Assert.Equal("unexpected_shutdown_event", ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"));
            Assert.Equal("review_saved_shutdown_event", ReadProperty(ReadProperty(diagnosis, "RecommendedRemediation")!, "RecommendationCode"));
            Assert.Contains("cause", (string)ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Summary")!);
            Assert.Contains("how long", (string)ReadProperty(ReadProperty(diagnosis, "RecommendedRemediation")!, "Summary")!);
        });
        var references = diagnoses.Select(diagnosis =>
            ReadProperty(Assert.Single(Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence"))!.Cast<object>()), "SavedWindowsEvent")!).ToArray();
        Assert.Equal(new[] { 41, 6008 }, references.Select(reference => ReadInt32(reference, "EventId")).OrderBy(id => id));
        Assert.Equal(4101L, ReadInt64(references.Single(reference => ReadInt32(reference, "EventId") == 41), "RecordId"));
        Assert.Equal(6008L, ReadInt64(references.Single(reference => ReadInt32(reference, "EventId") == 6008), "RecordId"));
    }

    [Fact]
    public async Task Nearby_event_41_and_6008_remain_separate_saved_observations_with_stable_identity()
    {
        var kernelPower = new EventLogEntryMetadata("System", "Microsoft-Windows-Kernel-Power", 501, 41,
            "Critical", Now.AddMinutes(-1), "host");
        var eventLog = new EventLogEntryMetadata("System", "EventLog", 502, 6008,
            "Error", Now, "host");

        var first = await EvaluateAsync(CreateEvidence(eventLog: new EventLogTelemetry(Now, [kernelPower, eventLog], [])));
        var repeated = await EvaluateAsync(CreateEvidence(eventLog: new EventLogTelemetry(Now, [eventLog, kernelPower], [])));

        Assert.Equal(2, first.Count);
        Assert.Equal(first.Select(item => ReadProperty(item, "CorrelationKey")).OrderBy(value => value),
            repeated.Select(item => ReadProperty(item, "CorrelationKey")).OrderBy(value => value));
        Assert.Equal(2, first.Select(item => ReadProperty(item, "CorrelationKey")).Distinct().Count());
    }

    [Fact]
    public async Task WHEA_event_18_is_only_a_saved_observation_and_requires_exact_fresh_system_identity()
    {
        var records = new[]
        {
            new EventLogEntryMetadata("System", "Microsoft-Windows-WHEA-Logger", 8101, 18, "Information", Now, "host"),
            new EventLogEntryMetadata("System", "OtherProvider", 8102, 18, "Error", Now, "host"),
            new EventLogEntryMetadata("System", "Microsoft-Windows-WHEA-Logger", 8103, 17, "Error", Now, "host"),
            new EventLogEntryMetadata("Application", "Microsoft-Windows-WHEA-Logger", 8104, 18, "Error", Now, "host"),
            new EventLogEntryMetadata("System", "Microsoft-Windows-WHEA-Logger", null, 18, "Error", Now, "host"),
            new EventLogEntryMetadata("System", "Microsoft-Windows-WHEA-Logger", 8106, 18, "Error", null, "host"),
            new EventLogEntryMetadata("System", "Microsoft-Windows-WHEA-Logger", 8107, 18, "Error", Now.AddTicks(1), "host"),
            new EventLogEntryMetadata("System", "Microsoft-Windows-WHEA-Logger", 8108, 18, "Error", Now.AddHours(-24).AddTicks(-1), "host")
        };

        var diagnoses = await EvaluateAsync(CreateEvidence(eventLog: new EventLogTelemetry(Now, records, [])));

        var diagnosis = Assert.Single(diagnoses);
        Assert.Equal("whea_event_recorded", ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"));
        Assert.Equal("Information", ReadProperty(diagnosis, "Severity")!.ToString());
        Assert.Contains("WHEA-Logger event 18", (string)ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Summary")!);
        Assert.Equal("review_saved_whea_event", ReadProperty(ReadProperty(diagnosis, "RecommendedRemediation")!, "RecommendationCode"));
        Assert.Contains("not been interpreted", (string)ReadProperty(ReadProperty(diagnosis, "RecommendedRemediation")!, "Summary")!);
        var reference = Assert.Single(Assert.IsAssignableFrom<IEnumerable>(ReadProperty(diagnosis, "Evidence"))!.Cast<object>());
        Assert.Equal(8101L, ReadInt64(ReadProperty(reference, "SavedWindowsEvent")!, "RecordId"));
    }

    private static long ReadInt64(object instance, string name) =>
        Convert.ToInt64(ReadProperty(instance, name), System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(7, 25, "Information")]
    [InlineData(8, 56, "Warning")]
    [InlineData(31, 80, "Warning")]
    public async Task Adaptive_diagnosis_preserves_learning_mode_confidence(int day, int confidence, string severity)
    {
        var engine = new HostAgent.Core.Diagnostics.BaselineEngine();
        var start = Now.AddDays(-day);
        for (var index = 0; index <= 5; index++)
            await engine.ObserveAsync("disk.latency.ms", "C:\\", start.AddDays(index), 10);
        var assessment = await engine.ObserveAsync("disk.latency.ms", "C:\\", Now, 80);
        var evidence = new HostAgent.Core.Models.Diagnosis.HostEvidence(Now, null, null, null, null, null, null, [assessment], []);
        var diagnosis = Assert.Single(await EvaluateAsync(evidence));
        Assert.Equal("adaptive_metric_deviation", ReadProperty(ReadProperty(diagnosis, "ProbableRootCause")!, "Code"));
        Assert.Equal(confidence, ReadInt32(diagnosis, "Confidence"));
        Assert.Equal(severity, ReadProperty(diagnosis, "Severity")!.ToString());
    }

    private static MetricSample CpuSample(DateTimeOffset sampledAtUtc, double value) =>
        new(Guid.NewGuid(), "cpu.usage.percent", "host", sampledAtUtc, value);

    private static CpuMemoryTelemetry CreateCpu(
        double cpu,
        params ProcessResourceUsage[] topProcesses) =>
        CreateCpu(cpu, topProcesses, availableBytes: 500);

    private static CpuMemoryTelemetry CreateCpu(
        double cpu,
        ProcessResourceUsage[] topProcesses,
        long availableBytes) =>
        new(cpu, 1_000, availableBytes, null, null, topProcesses, topProcesses);

    private static NetworkProbeResult Probe(
        NetworkProbeKind kind,
        string target,
        NetworkProbeStatus status) =>
        new(kind, target, status, TimeSpan.FromMilliseconds(2), status == NetworkProbeStatus.Succeeded ? 2 : null, null, null);

    private static object CreateEvidence(
        SystemTelemetry? system = null,
        CpuMemoryTelemetry? cpuMemory = null,
        DiskTelemetry? disk = null,
        ProcessServiceTelemetry? processServices = null,
        NetworkTelemetry? network = null,
        EventLogTelemetry? eventLog = null,
        IReadOnlyList<MetricSample>? recentMetrics = null,
        DefenderStatusEvidence? defenderStatus = null,
        SecureBootStatusEvidence? secureBootStatus = null,
        IReadOnlyList<FirewallPostureEvidence>? firewallPosture = null)
    {
        var assembly = typeof(CollectorResult<>).Assembly;
        var evidenceType = assembly.GetType("HostAgent.Core.Models.Diagnosis.HostEvidence");
        Assert.NotNull(evidenceType);
        var assessmentType = assembly.GetType("HostAgent.Core.Models.Baseline.BaselineAssessment");
        Assert.NotNull(assessmentType);
        var baselineList = Activator.CreateInstance(typeof(List<>).MakeGenericType(assessmentType!));
        var constructor = evidenceType!.GetConstructors().Single();
        var evidence = constructor.Invoke(
        [
            Now,
            system,
            cpuMemory,
            disk,
            processServices,
            network,
            eventLog,
            baselineList,
            recentMetrics ?? Array.Empty<MetricSample>(),
            null,
            defenderStatus,
            secureBootStatus,
            firewallPosture
        ]);
        return evidence;
    }

    private static async Task<IReadOnlyList<object>> EvaluateAsync(object evidence)
    {
        var engineType = typeof(CollectorResult<>).Assembly.GetType("HostAgent.Core.Diagnostics.DiagnosticEngine");
        Assert.NotNull(engineType);
        var engine = Activator.CreateInstance(engineType!);
        Assert.NotNull(engine);
        var evaluate = engineType!.GetMethod("EvaluateAsync", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(evaluate);
        var boxedValueTask = evaluate!.Invoke(engine, [evidence, CancellationToken.None]);
        Assert.NotNull(boxedValueTask);
        var asTask = boxedValueTask!.GetType().GetMethod("AsTask", Type.EmptyTypes);
        Assert.NotNull(asTask);
        var task = Assert.IsAssignableFrom<Task>(asTask!.Invoke(boxedValueTask, null));
        await task;
        var result = task.GetType().GetProperty("Result")!.GetValue(task) as IEnumerable;
        Assert.NotNull(result);
        return result!.Cast<object>().ToArray();
    }

    private static object? ReadProperty(object instance, string name) =>
        instance.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)?.GetValue(instance);

    private static int ReadInt32(object instance, string name) =>
        Assert.IsType<int>(ReadProperty(instance, name));

    private static IReadOnlyList<string> ReadStrings(object instance, string name) =>
        Assert.IsAssignableFrom<IEnumerable<string>>(ReadProperty(instance, name)).ToArray();
}
