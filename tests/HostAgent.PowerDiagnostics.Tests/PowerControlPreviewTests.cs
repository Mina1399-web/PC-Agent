using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Providers;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class PowerControlPreviewTests
{
    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private const string Source = "Windows API (live system data)";

    [Fact]
    public void Plan_preview_binds_current_catalog_and_selected_supported_plan()
    {
        var now = TestData.Now;
        var snapshot = Snapshot(now - TimeSpan.FromSeconds(2));
        var catalogRead = CatalogRead(now - TimeSpan.FromSeconds(1));

        var result = PowerControlPreviewBuilder.PreparePlanChange(snapshot, catalogRead, HighPerformance, now);

        Assert.True(result.IsReady);
        Assert.NotNull(result.Preview);
        Assert.Equal(Balanced, result.Preview.Evidence.ActiveSchemeGuid);
        Assert.Equal("Balanced", result.Preview.Evidence.ActivePlanName);
        Assert.Equal(HighPerformance, result.Preview.SelectedSchemeGuid);
        Assert.Equal("High performance", result.Preview.SelectedPlanName);
        Assert.Equal(now.Add(PowerControlPreviewBuilder.PreviewLifetime), result.Preview.Evidence.ExpiresAtUtc);
        Assert.True(result.Preview.ConfirmationRequired);
    }

    [Fact]
    public void Timeout_preview_binds_target_current_value_and_existing_choice()
    {
        var now = TestData.Now;
        var result = PowerControlPreviewBuilder.PrepareTimeoutChange(
            Snapshot(now - TimeSpan.FromSeconds(2)), CatalogRead(now - TimeSpan.FromSeconds(1)),
            PowerSettingTarget.AcSleep, PowerTimeout.Never, now);

        Assert.True(result.IsReady);
        Assert.NotNull(result.Preview);
        Assert.Equal(PowerSettingTarget.AcSleep, result.Preview.Target);
        Assert.Equal(PowerTimeout.Timed(TimeSpan.FromMinutes(30)), result.Preview.CurrentTimeout);
        Assert.Equal(PowerTimeout.Never, result.Preview.RequestedTimeout);
        Assert.True(result.Preview.RequestedChoice.IsNever);
    }

    [Fact]
    public async Task Catalog_snapshot_read_is_timestamped_by_service_clock()
    {
        var service = new PowerDiagnosticsService(
            new SimulatedPowerDataProvider(PowerSimulationScenario.LaptopOnBattery), () => TestData.Now);

        var read = await service.ReadPlanCatalogSnapshotAsync();

        Assert.Equal(TestData.Now, read.CapturedAtUtc);
        Assert.Equal(DataAvailability.Available, read.Catalog.Availability);
    }

    [Fact]
    public void Catalog_read_freezes_provider_plan_list()
    {
        var sourcePlans = new List<PowerPlanOption>
        {
            new(Balanced, "Balanced", true, PowerPlanKind.Balanced),
            new(HighPerformance, "High performance", false, PowerPlanKind.HighPerformance)
        };
        var catalog = new PowerPlanCatalog(DataAvailability.Available, sourcePlans, Balanced, null, Source);
        var read = new PowerPlanCatalogRead(catalog, TestData.Now);
        sourcePlans.Clear();

        var result = PowerControlPreviewBuilder.PreparePlanChange(
            Snapshot(TestData.Now), read, HighPerformance, TestData.Now);

        Assert.True(result.IsReady);
        Assert.Equal(2, read.Catalog.Plans.Count);
    }

    [Theory]
    [InlineData(DataAvailability.Partial)]
    [InlineData(DataAvailability.Unavailable)]
    public void Partial_or_unavailable_catalog_is_rejected(DataAvailability availability)
    {
        var now = TestData.Now;
        var read = WithCatalog(CatalogRead(now), availability);

        var result = PowerControlPreviewBuilder.PreparePlanChange(Snapshot(now), read, HighPerformance, now);

        Assert.Equal(PowerControlPreviewDenialReason.UnsupportedPlanCatalog, result.DenialReason);
        Assert.Null(result.Preview);
    }

    [Fact]
    public void Stale_or_future_evidence_is_rejected()
    {
        var now = TestData.Now;
        var stale = PowerControlPreviewBuilder.PreparePlanChange(
            Snapshot(now - PowerControlPreviewBuilder.MaximumEvidenceAge - TimeSpan.FromSeconds(1)),
            CatalogRead(now), HighPerformance, now);
        var futureCatalog = PowerControlPreviewBuilder.PreparePlanChange(
            Snapshot(now), CatalogRead(now.AddSeconds(1)), HighPerformance, now);

        Assert.Equal(PowerControlPreviewDenialReason.EvidenceStale, stale.DenialReason);
        Assert.Equal(PowerControlPreviewDenialReason.EvidenceTimestampInvalid, futureCatalog.DenialReason);
    }

    [Fact]
    public void Simulated_or_failed_diagnostics_are_rejected()
    {
        var now = TestData.Now;
        var simulated = PowerControlPreviewBuilder.PreparePlanChange(
            Snapshot(now, simulated: true), CatalogRead(now), HighPerformance, now);
        var failed = PowerControlPreviewBuilder.PreparePlanChange(
            Snapshot(now) with { RunState = DiagnosticsRunState.Error }, CatalogRead(now), HighPerformance, now);

        Assert.Equal(PowerControlPreviewDenialReason.SimulatedEvidence, simulated.DenialReason);
        Assert.Equal(PowerControlPreviewDenialReason.UnsuccessfulDiagnostics, failed.DenialReason);
    }

    [Fact]
    public void Conflicting_active_plan_or_source_is_rejected()
    {
        var now = TestData.Now;
        var snapshot = Snapshot(now);
        var conflictingPlan = snapshot with
        {
            PowerPlan = snapshot.PowerPlan with { SchemeGuid = HighPerformance }
        };
        var conflictingSource = WithCatalog(CatalogRead(now), source: "Different provider");

        Assert.Equal(PowerControlPreviewDenialReason.ConflictingActivePlan,
            PowerControlPreviewBuilder.PreparePlanChange(conflictingPlan, CatalogRead(now), HighPerformance, now).DenialReason);
        Assert.Equal(PowerControlPreviewDenialReason.ConflictingDataSource,
            PowerControlPreviewBuilder.PreparePlanChange(snapshot, conflictingSource, HighPerformance, now).DenialReason);
    }

    [Fact]
    public void Invalid_or_unchanged_plan_choice_is_rejected()
    {
        var now = TestData.Now;
        var snapshot = Snapshot(now);
        var catalog = CatalogRead(now);

        var unknown = PowerControlPreviewBuilder.PreparePlanChange(snapshot, catalog, Guid.NewGuid(), now);
        var unchanged = PowerControlPreviewBuilder.PreparePlanChange(snapshot, catalog, Balanced, now);

        Assert.Equal(PowerControlPreviewDenialReason.SelectedPlanUnavailable, unknown.DenialReason);
        Assert.Equal(PowerControlPreviewDenialReason.NoChangeRequested, unchanged.DenialReason);
    }

    [Fact]
    public void Unsupported_timeout_target_choice_and_unknown_current_value_are_rejected()
    {
        var now = TestData.Now;
        var snapshot = Snapshot(now);
        var catalog = CatalogRead(now);
        var invalidTarget = PowerControlPreviewBuilder.PrepareTimeoutChange(
            snapshot, catalog, (PowerSettingTarget)99, PowerTimeout.Never, now);
        var unsupportedChoice = PowerControlPreviewBuilder.PrepareTimeoutChange(
            snapshot, catalog, PowerSettingTarget.AcSleep, PowerTimeout.Timed(TimeSpan.FromMinutes(3)), now);
        var unknownCurrent = PowerControlPreviewBuilder.PrepareTimeoutChange(
            snapshot with { PowerPlan = snapshot.PowerPlan with { AcSleepTimeout = PowerTimeout.Unknown } },
            catalog, PowerSettingTarget.AcSleep, PowerTimeout.Never, now);

        Assert.Equal(PowerControlPreviewDenialReason.InvalidTimeoutTarget, invalidTarget.DenialReason);
        Assert.Equal(PowerControlPreviewDenialReason.TimeoutChoiceUnsupported, unsupportedChoice.DenialReason);
        Assert.Equal(PowerControlPreviewDenialReason.TimeoutCurrentValueUnknown, unknownCurrent.DenialReason);
    }

    private static PowerDiagnosticsSnapshot Snapshot(DateTimeOffset measuredAt, bool simulated = false) =>
        PowerDiagnosticsEvaluator.Evaluate(TestData.Laptop(), measuredAt, Source, simulated);

    private static PowerPlanCatalogRead CatalogRead(DateTimeOffset capturedAt, string? source = null)
    {
        source ??= Source;
        return new PowerPlanCatalogRead(
            new PowerPlanCatalog(
                DataAvailability.Available,
                [
                    new PowerPlanOption(Balanced, "Balanced", true, PowerPlanKind.Balanced),
                    new PowerPlanOption(HighPerformance, "High performance", false, PowerPlanKind.HighPerformance),
                    new PowerPlanOption(new Guid("a1841308-3541-4fab-bc81-f71556f20b4a"), "Power saver", false, PowerPlanKind.PowerSaver)
                ],
                Balanced,
                null,
                source),
            capturedAt);
    }

    private static PowerPlanCatalogRead WithCatalog(
        PowerPlanCatalogRead read,
        DataAvailability? availability = null,
        string? source = null) =>
        new(read.Catalog with
        {
            Availability = availability ?? read.Catalog.Availability,
            DataSource = source ?? read.Catalog.DataSource
        }, read.CapturedAtUtc);
}
