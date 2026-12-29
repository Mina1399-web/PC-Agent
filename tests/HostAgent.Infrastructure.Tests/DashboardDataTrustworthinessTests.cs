using System.Text.Json;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Core.Dashboard;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Service;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class DashboardDataTrustworthinessTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("valid", "available", null, 0d)]
    [InlineData("missing", "unknown", "missing_sample", null)]
    [InlineData("invalid", "unavailable", "invalid_sample", null)]
    [InlineData("stale", "stale", "sample_expired", null)]
    [InlineData("denied", "unavailable", "access_denied", null)]
    public async Task Memory_preserves_provenance_without_falling_back_after_a_new_failure(
        string input, string status, string? reason, double? expectedValue)
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var at = input == "stale" ? Now.AddMinutes(-4) : Now.AddSeconds(-10);
        if (input != "missing")
        {
            await Save(fixture, "cpu-memory", at, 0, new
            {
                CpuUsagePercent = 15, TotalPhysicalMemoryBytes = input == "invalid" ? 0 : 100,
                AvailablePhysicalMemoryBytes = 100, MemoryPressurePercent = 0
            });
        }
        if (input == "denied")
        {
            at = Now;
            await fixture.Store.SaveServiceHealthAsync(new("cpu-memory", at, "Unavailable",
                """{"ErrorCode":"global_memory_status_access_denied","Private":"fixture-secret"}"""), default);
        }

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });
        var state = Assert.IsType<ViewOverviewData>(view.DataState).Memory;
        Assert.Equal("GlobalMemoryStatusEx", state.Source);
        Assert.Equal(status, state.Status);
        Assert.Equal(reason, state.Reason);
        Assert.Equal(input == "missing" ? (DateTimeOffset?)null : at, state.AtUtc);
        Assert.Equal(expectedValue, view.Memory?.Value);
    }

    [Theory]
    [InlineData(null, 0, "available", null)]
    [InlineData("service_catalog_access_denied", 0, "unavailable", "access_denied")]
    [InlineData("some_service_states_unavailable", 1, "partial", "incomplete_sample")]
    [InlineData("service_list_truncated", 1, "partial", "incomplete_sample")]
    public async Task Empty_service_list_is_distinct_from_denied_and_partial_reads(
        string? warning, int rows, string status, string? reason)
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "process-services", Now, warning is null ? 0 : 1, new
        {
            Processes = Array.Empty<object>(),
            Services = Enumerable.Repeat(new { ServiceName = "fixture", DisplayName = "Fixture", Status = 4 }, rows).ToArray(),
            ServiceChanges = Array.Empty<object>()
        }, warning);
        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });
        Assert.Equal(rows, view.Services.Count);
        var states = Assert.IsType<ViewOverviewData>(view.DataState);
        Assert.Equal(status, states.Services.Status);
        Assert.Equal(reason, states.Services.Reason);
        Assert.Equal("available", states.Processes.Status);
    }

    [Fact]
    public async Task Overview_exposes_bounded_disk_failure_prediction_without_claiming_unavailable_health()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "disk", Now, 0, new
        {
            Volumes = new[] { new { RootPath = "C:\\", VolumeLabel = "System", FileSystem = "NTFS",
                CapacityBytes = 100L, UsedBytes = 40L, FreeBytes = 60L, UsedPercent = 40d } },
            Health = new[]
            {
                new { DeviceId = "PhysicalDrive0", Status = "FailurePredicted", FailureCode = (string?)"smart_failure_predicted", ObservedAtUtc = Now.AddMilliseconds(-500) },
                new { DeviceId = "PhysicalDrive1", Status = "NoFailurePredicted", FailureCode = (string?)null, ObservedAtUtc = Now.AddMilliseconds(-500) }
            },
            HealthCoverage = CompleteDiskHealthCoverage(2)
        });

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });

        Assert.Equal(new[] { "PhysicalDrive0", "PhysicalDrive1" }, (view.DiskHealth??[]).Select(x => x.DeviceId));
        Assert.Equal("available", view.DiskHealthState?.Status);
        Assert.Null(view.DiskHealthState?.Reason);
        Assert.Equal("FailurePredicted", view.DiskHealth![0].Status);
    }

    [Fact]
    public async Task Overview_marks_missing_disk_health_unavailable_and_keeps_volume_data()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "disk", Now, 1, new
        {
            Volumes = new[] { new { RootPath = "C:\\", VolumeLabel = "System", FileSystem = "NTFS",
                CapacityBytes = 100L, UsedBytes = 40L, FreeBytes = 60L, UsedPercent = 40d } },
            Health = Array.Empty<object>(),
            HealthCoverage = UnavailableDiskHealthCoverage()
        }, "smart_health_unavailable");

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });

        Assert.Single(view.Disks);
        Assert.Empty(view.DiskHealth??[]);
        Assert.Equal("unavailable", view.DiskHealthState?.Status);
        Assert.Equal(DiskHealthCoverage.NoSupportedResponses, view.DiskHealthState?.Reason);
    }

    [Fact]
    public async Task Overview_surfaces_access_denied_disk_health_without_claiming_health()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "disk", Now, 1, new
        {
            Volumes = new[] { new { RootPath = "C:\\", VolumeLabel = "System", FileSystem = "NTFS",
                CapacityBytes = 100L, UsedBytes = 40L, FreeBytes = 60L, UsedPercent = 40d } },
            Health = Array.Empty<object>(),
            HealthCoverage = DeniedDiskHealthCoverage()
        }, "smart_health_unavailable");

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });

        Assert.Single(view.Disks);
        Assert.Empty(view.DiskHealth??[]);
        Assert.Equal("unavailable", view.DiskHealthState?.Status);
        Assert.Equal(DiskHealthCoverage.NoResponsesAccessDenied, view.DiskHealthState?.Reason);
    }

    [Fact]
    public async Task Invalid_disk_health_rows_do_not_discard_valid_volume_evidence()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "disk", Now, 0, new
        {
            Volumes = new[] { new { RootPath = "C:\\", VolumeLabel = "System", FileSystem = "NTFS",
                CapacityBytes = 100L, UsedBytes = 40L, FreeBytes = 60L, UsedPercent = 40d } },
            Health = new object?[]
            {
                null,
                new { DeviceId = "PhysicalDrive 0", Status = "NoFailurePredicted", FailureCode = (string?)null },
                new { DeviceId = "PhysicalDrive0", Status = "NoFailurePredicted", FailureCode = (string?)null }
            }
        });

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });

        Assert.Single(view.Disks);
        Assert.Single(view.DiskHealth??[]);
        Assert.Equal("partial", view.DiskHealthState?.Status);
        Assert.Equal("incomplete_sample", view.DiskHealthState?.Reason);
    }

    [Fact]
    public async Task Device_unavailable_health_row_is_preserved_under_complete_coverage()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "disk", Now, 0, new
        {
            Volumes = new[] { new { RootPath = "C:\\", VolumeLabel = "System", FileSystem = "NTFS",
                CapacityBytes = 100L, UsedBytes = 40L, FreeBytes = 60L, UsedPercent = 40d } },
            Health = new[]
            {
                new { DeviceId = "PhysicalDrive0", Status = "DeviceUnavailable", FailureCode = (string?)null,
                    ObservedAtUtc = Now.AddMilliseconds(-500) }
            },
            HealthCoverage = CompleteDiskHealthCoverage(1)
        });

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });

        // This status describes a complete current read; the row still explicitly says its device was unavailable.
        Assert.Equal("available", view.DiskHealthState?.Status);
        var row = Assert.Single(view.DiskHealth??[]);
        Assert.Equal("DeviceUnavailable", row.Status);
        Assert.Null(row.FailureCode);
    }

    [Fact]
    public async Task Missing_disk_health_coverage_metadata_remains_unknown_and_keeps_volume_data()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "disk", Now, 0, new
        {
            Volumes = new[] { new { RootPath = "C:\\", VolumeLabel = "System", FileSystem = "NTFS",
                CapacityBytes = 100L, UsedBytes = 40L, FreeBytes = 60L, UsedPercent = 40d } },
            Health = new[]
            {
                new { DeviceId = "PhysicalDrive0", Status = "NoFailurePredicted", FailureCode = (string?)null,
                    ObservedAtUtc = Now.AddMilliseconds(-500) }
            }
        });

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });

        Assert.Single(view.Disks);
        Assert.Single(view.DiskHealth??[]);
        Assert.Equal("unavailable", view.DiskHealthState?.Status);
        Assert.Equal("coverage_metadata_unavailable", view.DiskHealthState?.Reason);
    }

    [Fact]
    public async Task Malformed_health_with_only_unavailable_rows_is_not_reported_as_partial_coverage()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "disk", Now, 0, new
        {
            Volumes = new[] { new { RootPath = "C:\\", VolumeLabel = "System", FileSystem = "NTFS",
                CapacityBytes = 100L, UsedBytes = 40L, FreeBytes = 60L, UsedPercent = 40d } },
            Health = new object?[]
            {
                null,
                new { DeviceId = "PhysicalDrive0", Status = "DeviceUnavailable", FailureCode = (string?)null }
            }
        });

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });

        Assert.Single(view.Disks);
        Assert.Single(view.DiskHealth??[]);
        Assert.Equal("unavailable", view.DiskHealthState?.Status);
        Assert.Equal("invalid_sample", view.DiskHealthState?.Reason);
    }

    [Fact]
    public async Task Disk_health_is_bounded_to_64_canonical_rows()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "disk", Now, 0, new
        {
            Volumes = new[] { new { RootPath = "C:\\", VolumeLabel = "System", FileSystem = "NTFS",
                CapacityBytes = 100L, UsedBytes = 40L, FreeBytes = 60L, UsedPercent = 40d } },
            Health = Enumerable.Range(0, 64).Select(index => new
            {
                DeviceId = "PhysicalDrive" + index,
                Status = "NoFailurePredicted",
                FailureCode = (string?)null,
                ObservedAtUtc = Now.AddMilliseconds(-500)
            }).ToArray(),
            HealthCoverage = CompleteDiskHealthCoverage(64)
        });

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });

        Assert.Equal(64, view.DiskHealth?.Count);
        Assert.Equal("available", view.DiskHealthState?.Status);
    }

    [Fact]
    public async Task Over_limit_disk_health_preserves_volume_data_and_marks_coverage_incomplete()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "disk", Now, 0, new
        {
            Volumes = new[] { new { RootPath = "C:\\", VolumeLabel = "System", FileSystem = "NTFS",
                CapacityBytes = 100L, UsedBytes = 40L, FreeBytes = 60L, UsedPercent = 40d } },
            Health = Enumerable.Range(0, 65).Select(index => new
            {
                DeviceId = "PhysicalDrive" + (index % 64),
                Status = "NoFailurePredicted",
                FailureCode = (string?)null
            }).ToArray()
        });

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });

        Assert.Single(view.Disks);
        Assert.Equal(64, view.DiskHealth?.Count);
        Assert.Equal("partial", view.DiskHealthState?.Status);
        Assert.Equal("incomplete_sample", view.DiskHealthState?.Reason);
    }

    [Fact]
    public async Task Conflicting_disk_health_rows_do_not_appear_as_complete_evidence()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "disk", Now, 0, new
        {
            Volumes = new[] { new { RootPath = "C:\\", VolumeLabel = "System", FileSystem = "NTFS",
                CapacityBytes = 100L, UsedBytes = 40L, FreeBytes = 60L, UsedPercent = 40d } },
            Health = new[]
            {
                new { DeviceId = "PhysicalDrive0", Status = "FailurePredicted", FailureCode = (string?)"smart_failure_predicted" },
                new { DeviceId = "PhysicalDrive0", Status = "NoFailurePredicted", FailureCode = (string?)null }
            }
        });

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });

        Assert.Single(view.Disks);
        Assert.Empty(view.DiskHealth??[]);
        Assert.Equal("unavailable", view.DiskHealthState?.Status);
        Assert.Equal("invalid_sample", view.DiskHealthState?.Reason);
    }

    [Fact]
    public async Task Legacy_ram_zero_requires_matching_raw_bytes_in_history()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var valid = Now.AddHours(-1);
        var invalid = valid.AddMinutes(-30);
        var unproven = invalid.AddMinutes(-30);
        foreach (var at in new[] { valid, invalid, unproven })
            await fixture.Store.SaveMetricSampleAsync(new(Guid.NewGuid(), "memory.used.percent", "host", at, 0), default);
        foreach (var at in new[] { valid, invalid })
            await Save(fixture, "cpu-memory", at, 0, new { TotalPhysicalMemoryBytes = at == valid ? 100 : 0, AvailablePhysicalMemoryBytes = 100 });
        var point = Assert.Single(await Read<ViewMetric[]>(fixture, "history", new { metric = "memory" }));
        Assert.Equal(valid, point.AtUtc);
        Assert.Equal(0d, point.Value);
    }

    [Fact]
    public async Task Legacy_snapshot_without_provenance_remains_readable()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        await Save(fixture, "cpu-memory", Now.AddSeconds(-10), 0, new
        {
            CpuUsagePercent = 15,
            TotalPhysicalMemoryBytes = 100,
            AvailablePhysicalMemoryBytes = 100,
            MemoryPressurePercent = 0
        });

        var view = await Read<DashboardSnapshot>(fixture, "overview", new { });
        var state = Assert.IsType<ViewOverviewData>(view.DataState).Memory;

        Assert.Equal("available", state.Status);
        Assert.Equal(0d, view.Memory?.Value);
    }

    private static DiskHealthCoverage CompleteDiskHealthCoverage(int devicesResponded) =>
        new(DiskHealthCoverage.StoragePredictFailureSource, Now.AddSeconds(-1), Now,
            DiskHealthCoverage.DeviceScoped, DiskHealthCoverage.BoundedIndexScan,
            DiskHealthCoverage.CandidateIndexLimit, devicesResponded);

    private static DiskHealthCoverage UnavailableDiskHealthCoverage() =>
        new(DiskHealthCoverage.StoragePredictFailureSource, Now.AddSeconds(-1), Now,
            DiskHealthCoverage.Unavailable, DiskHealthCoverage.NoSupportedResponses,
            DiskHealthCoverage.CandidateIndexLimit, 0);

    private static DiskHealthCoverage DeniedDiskHealthCoverage() =>
        new(DiskHealthCoverage.StoragePredictFailureSource, Now.AddSeconds(-1), Now,
            DiskHealthCoverage.Unavailable, DiskHealthCoverage.NoResponsesAccessDenied,
            DiskHealthCoverage.CandidateIndexLimit, 0);

    private static async Task Save(OperatingModeTests.Fixture fixture, string collector, DateTimeOffset at,
        int status, object value, string? warning = null) =>
        await fixture.Store.SaveTelemetrySnapshotAsync(new(Guid.NewGuid(), collector, 1, at,
            JsonSerializer.Serialize(new { CollectorId = collector, Status = status, Value = value,
                Warnings = warning is null ? Array.Empty<string>() : new[] { warning } })), default);

    private static async Task<T> Read<T>(OperatingModeTests.Fixture fixture, string command, object body)
    {
        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), new Clock());
        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request(command, body), default));
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain("fixture-secret", reply.RootElement.GetRawText());
        return reply.RootElement.GetProperty("data").Deserialize<T>()!;
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
