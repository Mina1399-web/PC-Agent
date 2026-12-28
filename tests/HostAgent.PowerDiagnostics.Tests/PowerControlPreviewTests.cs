using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Providers;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class PowerControlPreviewTests
{
    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    private const string DiagnosticsSource = "Windows API (live system data)";
    private const string CatalogSource = "PowerEnumerate / PowerReadFriendlyName";

    [Fact]
    public async Task Service_bound_genuine_evidence_with_distinct_labels_prepares_previews()
    {
        var service = NewService();
        var snapshot = await service.RefreshAsync();
        var catalogRead = await service.ReadPlanCatalogSnapshotAsync();

        Assert.NotEqual(snapshot.DataSource, catalogRead.Catalog.DataSource);

        var plan = PowerControlPreviewBuilder.PreparePlanChange(snapshot, catalogRead, HighPerformance, TestData.Now);

        Assert.True(plan.IsReady, plan.DenialReason?.ToString());
        Assert.NotNull(plan.Preview);
        Assert.Equal(Balanced, plan.Preview.Evidence.ActiveSchemeGuid);
        Assert.Equal("Balanced", plan.Preview.Evidence.ActivePlanName);
        Assert.Equal(HighPerformance, plan.Preview.SelectedSchemeGuid);
        Assert.Equal("High performance", plan.Preview.SelectedPlanName);
        Assert.Equal(TestData.Now.Add(PowerControlPreviewBuilder.PreviewLifetime), plan.Preview.Evidence.ExpiresAtUtc);
        Assert.True(plan.Preview.ConfirmationRequired);

        var timeout = PowerControlPreviewBuilder.PrepareTimeoutChange(
            snapshot, catalogRead, PowerSettingTarget.DcSleep, PowerTimeout.Never, TestData.Now);

        Assert.True(timeout.IsReady, timeout.DenialReason?.ToString());
        Assert.NotNull(timeout.Preview);
        Assert.Equal(PowerSettingTarget.DcSleep, timeout.Preview.Target);
        Assert.Equal(PowerTimeout.Timed(TimeSpan.FromMinutes(15)), timeout.Preview.CurrentTimeout);
        Assert.Equal(PowerTimeout.Never, timeout.Preview.RequestedTimeout);
        Assert.True(timeout.Preview.RequestedChoice.IsNever);
        Assert.True(timeout.Preview.ConfirmationRequired);
    }

    [Fact]
    public async Task Catalog_snapshot_read_is_timestamped_by_service_clock()
    {
        var service = NewService();

        var read = await service.ReadPlanCatalogSnapshotAsync();

        Assert.Equal(TestData.Now, read.CapturedAtUtc);
        Assert.Equal(DataAvailability.Available, read.Catalog.Availability);
        Assert.Equal(CatalogSource, read.Catalog.DataSource);
    }

    [Fact]
    public void Catalog_read_freezes_provider_plan_list()
    {
        var sourcePlans = new List<PowerPlanOption>
        {
            new(Balanced, "Balanced", true, PowerPlanKind.Balanced),
            new(HighPerformance, "High performance", false, PowerPlanKind.HighPerformance)
        };
        var catalog = new PowerPlanCatalog(DataAvailability.Available, sourcePlans, Balanced, null, CatalogSource);
        var read = new PowerPlanCatalogRead(catalog, TestData.Now);
        sourcePlans.Clear();

        Assert.Equal(2, read.Catalog.Plans.Count);
    }

    [Theory]
    [InlineData(DataAvailability.Partial)]
    [InlineData(DataAvailability.Unavailable)]
    public async Task Missing_or_partial_plan_evidence_is_rejected(DataAvailability availability)
    {
        var service = NewService();
        var snapshot = await service.RefreshAsync();
        var catalogRead = await service.ReadPlanCatalogSnapshotAsync();
        var mutated = snapshot with { PowerPlan = snapshot.PowerPlan with { Availability = availability } };

        var result = PowerControlPreviewBuilder.PreparePlanChange(mutated, catalogRead, HighPerformance, TestData.Now);

        Assert.Equal(PowerControlPreviewDenialReason.IncompletePlanEvidence, result.DenialReason);
        Assert.Null(result.Preview);
    }

    [Fact]
    public async Task Missing_plan_identity_and_contradictory_active_plan_are_rejected()
    {
        var service = NewService();
        var snapshot = await service.RefreshAsync();
        var catalogRead = await service.ReadPlanCatalogSnapshotAsync();
        var missingScheme = snapshot with { PowerPlan = snapshot.PowerPlan with { SchemeGuid = null } };
        var contradictory = snapshot with { PowerPlan = snapshot.PowerPlan with { SchemeGuid = HighPerformance } };

        Assert.Equal(PowerControlPreviewDenialReason.IncompletePlanEvidence,
            PowerControlPreviewBuilder.PreparePlanChange(missingScheme, catalogRead, HighPerformance, TestData.Now).DenialReason);
        Assert.Equal(PowerControlPreviewDenialReason.ConflictingActivePlan,
            PowerControlPreviewBuilder.PreparePlanChange(contradictory, catalogRead, PowerSaver, TestData.Now).DenialReason);
    }

    [Fact]
    public async Task Foreign_service_evidence_with_matching_labels_is_rejected()
    {
        var diagnosticsService = NewService();
        var catalogService = NewService();
        var snapshot = await diagnosticsService.RefreshAsync();
        var catalogRead = await catalogService.ReadPlanCatalogSnapshotAsync();

        Assert.NotEqual(snapshot.DataSource, catalogRead.Catalog.DataSource);

        var result = PowerControlPreviewBuilder.PreparePlanChange(snapshot, catalogRead, HighPerformance, TestData.Now);

        Assert.Equal(PowerControlPreviewDenialReason.ConflictingProvenance, result.DenialReason);
    }

    [Fact]
    public async Task Missing_provenance_is_rejected_even_with_matching_labels()
    {
        var service = NewService();
        var snapshot = await service.RefreshAsync();
        var catalogRead = await service.ReadPlanCatalogSnapshotAsync();
        var callerCatalog = new PowerPlanCatalogRead(Catalog(), TestData.Now);
        var callerSnapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Laptop(), TestData.Now, DiagnosticsSource);

        Assert.Null(callerCatalog.Provenance);
        Assert.Null(callerSnapshot.Provenance);
        Assert.Equal(PowerControlPreviewDenialReason.MissingProvenance,
            PowerControlPreviewBuilder.PreparePlanChange(snapshot, callerCatalog, HighPerformance, TestData.Now).DenialReason);
        Assert.Equal(PowerControlPreviewDenialReason.MissingProvenance,
            PowerControlPreviewBuilder.PreparePlanChange(callerSnapshot, catalogRead, HighPerformance, TestData.Now).DenialReason);
    }

    [Fact]
    public async Task Simulated_evidence_is_rejected()
    {
        var simulatedService = NewService(simulated: true);
        var simulatedSnapshot = await simulatedService.RefreshAsync();
        var simulatedCatalog = await simulatedService.ReadPlanCatalogSnapshotAsync();

        var simulatedDiagnostics = PowerControlPreviewBuilder.PreparePlanChange(
            simulatedSnapshot, simulatedCatalog, HighPerformance, TestData.Now);
        Assert.Equal(PowerControlPreviewDenialReason.SimulatedEvidence, simulatedDiagnostics.DenialReason);

        var genuineService = NewService();
        var genuineSnapshot = await genuineService.RefreshAsync();
        var simulatedCatalogResult = PowerControlPreviewBuilder.PreparePlanChange(
            genuineSnapshot, simulatedCatalog, HighPerformance, TestData.Now);
        Assert.Equal(PowerControlPreviewDenialReason.SimulatedEvidence, simulatedCatalogResult.DenialReason);
    }

    [Fact]
    public async Task Failed_diagnostics_are_rejected()
    {
        var service = NewService();
        var snapshot = await service.RefreshAsync();
        var catalogRead = await service.ReadPlanCatalogSnapshotAsync();
        var failed = snapshot with { RunState = DiagnosticsRunState.Error };

        var result = PowerControlPreviewBuilder.PreparePlanChange(failed, catalogRead, HighPerformance, TestData.Now);

        Assert.Equal(PowerControlPreviewDenialReason.UnsuccessfulDiagnostics, result.DenialReason);
    }

    [Fact]
    public async Task Stale_or_future_evidence_is_rejected()
    {
        var clock = TestData.Now;
        var service = new PowerDiagnosticsService(Provider(), () => clock);
        var snapshot = await service.RefreshAsync();
        var catalogRead = await service.ReadPlanCatalogSnapshotAsync();

        var stale = PowerControlPreviewBuilder.PreparePlanChange(
            snapshot, catalogRead, HighPerformance,
            clock.Add(PowerControlPreviewBuilder.MaximumEvidenceAge).AddSeconds(1));
        Assert.Equal(PowerControlPreviewDenialReason.EvidenceStale, stale.DenialReason);

        clock = TestData.Now.AddSeconds(1);
        var futureCatalog = await service.ReadPlanCatalogSnapshotAsync();
        var future = PowerControlPreviewBuilder.PreparePlanChange(
            snapshot, futureCatalog, HighPerformance, TestData.Now);
        Assert.Equal(PowerControlPreviewDenialReason.EvidenceTimestampInvalid, future.DenialReason);
    }

    [Fact]
    public async Task Invalid_current_dc_timeout_evidence_is_rejected()
    {
        var service = NewService();
        var snapshot = await service.RefreshAsync();
        var catalogRead = await service.ReadPlanCatalogSnapshotAsync();
        var cases = new (string Label, PowerTimeout Timeout)[]
        {
            ("unknown", PowerTimeout.Unknown),
            ("unavailable", PowerTimeout.Unavailable),
            ("zero-timed", new(PowerTimeoutKind.Timed, TimeSpan.Zero)),
            ("fractional-second", new(PowerTimeoutKind.Timed, TimeSpan.FromMilliseconds(500))),
            ("contradictory-never", new(PowerTimeoutKind.Never, TimeSpan.FromMinutes(1)))
        };

        foreach (var (label, timeout) in cases)
        {
            var mutated = snapshot with { PowerPlan = snapshot.PowerPlan with { DcSleepTimeout = timeout } };
            var result = PowerControlPreviewBuilder.PrepareTimeoutChange(
                mutated, catalogRead, PowerSettingTarget.DcSleep, PowerTimeout.Never, TestData.Now);
            Assert.True(result.DenialReason == PowerControlPreviewDenialReason.TimeoutCurrentValueUnknown,
                label + ": " + result.DenialReason);
        }
    }

    [Fact]
    public async Task Unsupported_huge_requested_timeout_is_rejected()
    {
        var service = NewService();
        var snapshot = await service.RefreshAsync();
        var catalogRead = await service.ReadPlanCatalogSnapshotAsync();

        var result = PowerControlPreviewBuilder.PrepareTimeoutChange(
            snapshot, catalogRead, PowerSettingTarget.AcSleep,
            PowerTimeout.Timed(TimeSpan.FromDays(10)), TestData.Now);

        Assert.Equal(PowerControlPreviewDenialReason.TimeoutChoiceUnsupported, result.DenialReason);
    }

    [Fact]
    public async Task Exact_plan_guid_and_no_change_are_required()
    {
        var service = NewService();
        var snapshot = await service.RefreshAsync();
        var catalogRead = await service.ReadPlanCatalogSnapshotAsync();
        var nearMiss = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635d");

        var unknown = PowerControlPreviewBuilder.PreparePlanChange(snapshot, catalogRead, nearMiss, TestData.Now);
        var unchanged = PowerControlPreviewBuilder.PreparePlanChange(snapshot, catalogRead, Balanced, TestData.Now);

        Assert.Equal(PowerControlPreviewDenialReason.SelectedPlanUnavailable, unknown.DenialReason);
        Assert.Equal(PowerControlPreviewDenialReason.NoChangeRequested, unchanged.DenialReason);
    }

    [Fact]
    public async Task Invalid_timeout_target_is_rejected()
    {
        var service = NewService();
        var snapshot = await service.RefreshAsync();
        var catalogRead = await service.ReadPlanCatalogSnapshotAsync();

        var result = PowerControlPreviewBuilder.PrepareTimeoutChange(
            snapshot, catalogRead, (PowerSettingTarget)99, PowerTimeout.Never, TestData.Now);

        Assert.Equal(PowerControlPreviewDenialReason.InvalidTimeoutTarget, result.DenialReason);
    }

    [Fact]
    public async Task Valid_looking_copied_snapshot_cannot_carry_original_provenance()
    {
        var service = NewService();
        var original = await service.RefreshAsync();
        var catalog = await service.ReadPlanCatalogSnapshotAsync();
        var copied = original with { MeasuredAtUtc = original.MeasuredAtUtc.AddTicks(-1) };
        Assert.Equal(PowerControlPreviewDenialReason.ConflictingProvenance,
            PowerControlPreviewBuilder.PreparePlanChange(copied, catalog, HighPerformance, TestData.Now).DenialReason);
        Assert.Equal(PowerControlPreviewDenialReason.ConflictingProvenance,
            PowerControlPreviewBuilder.PrepareTimeoutChange(copied, catalog, PowerSettingTarget.AcSleep, PowerTimeout.Never, TestData.Now).DenialReason);
    }

    [Fact]
    public async Task Dc_requires_known_complete_battery_evidence()
    {
        var service = NewService();
        var snapshot = await service.RefreshAsync();
        var catalog = await service.ReadPlanCatalogSnapshotAsync();
        foreach (var supply in new[] { snapshot.PowerSupply with { BatteryPresent = false }, snapshot.PowerSupply with { Availability = DataAvailability.Partial }, snapshot.PowerSupply with { BatteryPresent = null } })
        {
            var invalid = snapshot with { PowerSupply = supply };
            Assert.Equal(PowerControlPreviewDenialReason.BatteryEvidenceUnavailable,
                PowerControlPreviewBuilder.PrepareTimeoutChange(invalid, catalog, PowerSettingTarget.DcSleep, PowerTimeout.Never, TestData.Now).DenialReason);
        }
    }

    [Fact]
    public async Task Preview_does_not_extend_original_evidence_lifetime()
    {
        var service = NewService();
        var snapshot = await service.RefreshAsync();
        var catalog = await service.ReadPlanCatalogSnapshotAsync();
        var now = TestData.Now.AddSeconds(20);
        var preview = PowerControlPreviewBuilder.PreparePlanChange(snapshot, catalog, HighPerformance, now);
        Assert.True(preview.IsReady);
        Assert.Equal(TestData.Now.Add(PowerControlPreviewBuilder.MaximumEvidenceAge), preview.Preview!.Evidence.ExpiresAtUtc);
        Assert.Equal(PowerControlPreviewDenialReason.EvidenceStale, PowerControlPreviewBuilder.PreparePlanChange(snapshot, catalog, HighPerformance, preview.Preview.Evidence.ExpiresAtUtc).DenialReason);
    }

    private static PowerDiagnosticsService NewService(bool simulated = false) =>
        new(Provider(simulated), () => TestData.Now);

    private static FakePowerProvider Provider(bool simulated = false) =>
        new(() => TestData.Laptop(), Catalog(), simulated);

    private static PowerPlanCatalog Catalog(Guid? active = null, string source = CatalogSource)
    {
        var activeGuid = active ?? Balanced;
        return new PowerPlanCatalog(
            DataAvailability.Available,
            [
                new PowerPlanOption(Balanced, "Balanced", activeGuid == Balanced, PowerPlanKind.Balanced),
                new PowerPlanOption(HighPerformance, "High performance", activeGuid == HighPerformance, PowerPlanKind.HighPerformance),
                new PowerPlanOption(PowerSaver, "Power saver", activeGuid == PowerSaver, PowerPlanKind.PowerSaver)
            ],
            activeGuid,
            null,
            source);
    }

    private sealed class FakePowerProvider : IPowerDataProvider
    {
        private readonly Func<PowerRawData> _read;
        private readonly PowerPlanCatalog _catalog;

        public FakePowerProvider(Func<PowerRawData> read, PowerPlanCatalog catalog, bool simulated)
        {
            _read = read;
            _catalog = catalog;
            IsSimulated = simulated;
        }

        public string SourceDescription => DiagnosticsSource;
        public bool IsSimulated { get; }

        public Task<PowerRawData> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_read());
        }

        public Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_catalog);
        }

        public Task<PowerPlanSwitchResult> SetActivePlanAsync(Guid schemeGuid, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PowerTimeoutUpdateResult> SetTimeoutAsync(
            Guid expectedActiveSchemeGuid,
            PowerSettingTarget target,
            PowerTimeout timeout,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
