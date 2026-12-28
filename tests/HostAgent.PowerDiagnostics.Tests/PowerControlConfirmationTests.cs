using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Providers;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class PowerControlConfirmationTests
{
    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    private static readonly PowerTimeout ThirtyMinutes = PowerTimeout.Timed(TimeSpan.FromMinutes(30));

    [Fact]
    public async Task Genuine_plan_confirmation_returns_only_the_bound_typed_payload_once()
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance);
        Assert.True(prepared.IsReady, prepared.DenialReason.ToString());
        fixture.Advance(1);
        var fresh = await fixture.ReadAsync();

        var confirmed = fixture.Coordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance);
        Assert.True(confirmed.IsConfirmed, confirmed.DenialReason.ToString());
        var payload = Assert.IsType<PowerControlConfirmedPayload>(confirmed.Payload);
        Assert.Equal(PowerControlConfirmedOperation.PlanChange, payload.Operation);
        Assert.Same(prepared.Preview, payload.PlanChange);
        Assert.Equal(HighPerformance, payload.SelectedSchemeGuid);
        Assert.Null(payload.TimeoutChange);
        Assert.Null(payload.Target);
        Assert.Equal(fixture.Now, payload.ConfirmedAtUtc);
        Assert.Equal(original.Diagnostics.MeasuredAtUtc.Add(PowerControlPreviewBuilder.MaximumEvidenceAge), payload.ExpiresAtUtc);
        Assert.False(payload.ExecutionAttempted);
        Assert.False(payload.Succeeded);

        AssertDenied(PowerControlConfirmationDenialReason.AlreadyConsumed,
            fixture.Coordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        Assert.False(fixture.Coordinator.Cancel(prepared));
        Assert.Equal(2, fixture.Provider.DiagnosticsReads);
        Assert.Equal(2, fixture.Provider.CatalogReads);
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Timeout_payload_preserves_exact_target_current_requested_and_choice()
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        var prepared = fixture.Coordinator.PrepareTimeoutChange(original.Diagnostics, original.Catalog, PowerSettingTarget.DcSleep, PowerTimeout.Never);
        Assert.True(prepared.IsReady, prepared.DenialReason.ToString());
        fixture.Advance(3);
        var fresh = await fixture.ReadAsync();

        var result = fixture.Coordinator.ConfirmTimeoutChange(
            prepared, fresh.Diagnostics, fresh.Catalog, PowerSettingTarget.DcSleep,
            PowerTimeout.Timed(TimeSpan.FromMinutes(15)), PowerTimeout.Never);
        Assert.True(result.IsConfirmed, result.DenialReason.ToString());
        var payload = Assert.IsType<PowerControlConfirmedPayload>(result.Payload);
        Assert.Equal(PowerControlConfirmedOperation.TimeoutChange, payload.Operation);
        Assert.Same(prepared.Preview, payload.TimeoutChange);
        Assert.Null(payload.PlanChange);
        Assert.Null(payload.SelectedSchemeGuid);
        Assert.Equal(PowerSettingTarget.DcSleep, payload.Target);
        Assert.Equal(PowerTimeout.Timed(TimeSpan.FromMinutes(15)), payload.CurrentTimeout);
        Assert.Equal(PowerTimeout.Never, payload.RequestedTimeout);
        Assert.Equal(prepared.Preview!.RequestedChoice, payload.RequestedChoice);
        Assert.False(payload.ExecutionAttempted);
        Assert.False(payload.Succeeded);
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Theory]
    [InlineData("original_pair")]
    [InlineData("original_diagnostics")]
    [InlineData("original_catalog")]
    [InlineData("equal_timestamps")]
    [InlineData("before_grant")]
    public async Task Reused_or_pregrant_evidence_is_never_fresh(string reuse)
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        (PowerDiagnosticsSnapshot Diagnostics, PowerPlanCatalogRead Catalog) fresh = original;
        if (reuse == "before_grant")
        {
            fixture.Advance(1);
            fresh = await fixture.ReadAsync();
            fixture.Advance(1);
        }

        var prepared = fixture.Coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance);
        Assert.True(prepared.IsReady);
        if (reuse != "before_grant")
        {
            if (reuse != "equal_timestamps")
                fixture.Advance(1);
            var reread = await fixture.ReadAsync();
            fresh = reuse switch
            {
                "original_pair" => original,
                "original_diagnostics" => (original.Diagnostics, reread.Catalog),
                "original_catalog" => (reread.Diagnostics, original.Catalog),
                _ => reread
            };
        }

        AssertDenied(PowerControlConfirmationDenialReason.EvidenceTimestampInvalid,
            fixture.Coordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        AssertDenied(PowerControlConfirmationDenialReason.AlreadyConsumed,
            fixture.Coordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Theory]
    [InlineData("copied_diagnostics", PowerControlConfirmationDenialReason.ConflictingProvenance)]
    [InlineData("copied_catalog", PowerControlConfirmationDenialReason.MissingProvenance)]
    [InlineData("foreign_diagnostics", PowerControlConfirmationDenialReason.ConflictingProvenance)]
    [InlineData("foreign_catalog", PowerControlConfirmationDenialReason.ConflictingProvenance)]
    [InlineData("simulated", PowerControlConfirmationDenialReason.SimulatedEvidence)]
    [InlineData("missing", PowerControlConfirmationDenialReason.PreviewDenied)]
    public async Task Confirmation_rejects_copied_foreign_simulated_or_missing_fresh_evidence(
        string kind, PowerControlConfirmationDenialReason reason)
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance);
        Assert.True(prepared.IsReady);
        fixture.Advance(1);
        var fresh = await fixture.ReadAsync();
        var foreign = new Fixture(simulated: kind == "simulated");
        foreign.Advance(1);
        var other = await foreign.ReadAsync();
        PowerDiagnosticsSnapshot? diagnostics = kind switch
        {
            "copied_diagnostics" => fresh.Diagnostics with { },
            "foreign_diagnostics" or "simulated" => other.Diagnostics,
            "missing" => null,
            _ => fresh.Diagnostics
        };
        var catalog = kind switch
        {
            "copied_catalog" => new PowerPlanCatalogRead(fresh.Catalog.Catalog, fresh.Catalog.CapturedAtUtc),
            "foreign_catalog" => other.Catalog,
            _ => fresh.Catalog
        };

        AssertDenied(reason, fixture.Coordinator.ConfirmPlanChange(prepared, diagnostics, catalog, HighPerformance));
        Assert.Equal(0, fixture.Provider.Writes + foreign.Provider.Writes);
    }

    [Theory]
    [InlineData("copied")]
    [InlineData("constructed")]
    public async Task Unissued_preview_cannot_receive_a_grant(string kind)
    {
        var fixture = new Fixture();
        var sample = await fixture.ReadAsync();
        var built = PowerControlPreviewBuilder.PreparePlanChange(sample.Diagnostics, sample.Catalog, HighPerformance, fixture.Now);
        var original = Assert.IsType<PowerPlanChangePreview>(built.Preview);
        var forged = kind == "copied"
            ? original with { }
            : new PowerPlanChangePreview(original.Evidence, original.SelectedSchemeGuid, original.SelectedPlanName, original.SelectedPlanKind);
        var denied = fixture.Coordinator.PreparePlanChange(forged);
        Assert.False(denied.IsReady);
        Assert.Null(denied.Grant);
        Assert.Equal(PowerControlConfirmationDenialReason.PreviewNotIssued, denied.DenialReason);
        Assert.False(fixture.Coordinator.Cancel(forged));

        var valid = fixture.Coordinator.PreparePlanChange(original);
        Assert.True(valid.IsReady, valid.DenialReason.ToString());
        fixture.Advance(1);
        var fresh = await fixture.ReadAsync();
        AssertDenied(PowerControlConfirmationDenialReason.PreviewNotIssued,
            fixture.Coordinator.ConfirmPlanChange(forged, valid.Grant, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        Assert.True(fixture.Coordinator.ConfirmPlanChange(valid, fresh.Diagnostics, fresh.Catalog, HighPerformance).IsConfirmed);
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Forged_or_mismatched_grant_cannot_consume_a_genuine_grant()
    {
        var fixture = new Fixture();
        var sample = await fixture.ReadAsync();
        var previous = fixture.Coordinator.PreparePlanChange(sample.Diagnostics, sample.Catalog, PowerSaver);
        var prepared = fixture.Coordinator.PreparePlanChange(sample.Diagnostics, sample.Catalog, HighPerformance);
        var genuine = Assert.IsType<PowerControlConfirmationGrant>(prepared.Grant);
        var copied = new PowerControlConfirmationGrant(
            genuine.CoordinatorId, genuine.PreviewReference, genuine.Nonce, genuine.GrantedAtUtc, genuine.ExpiresAtUtc);
        fixture.Advance(1);
        var fresh = await fixture.ReadAsync();

        AssertDenied(PowerControlConfirmationDenialReason.GrantRequired,
            fixture.Coordinator.ConfirmPlanChange(prepared.Preview, null, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        AssertDenied(PowerControlConfirmationDenialReason.GrantMismatch,
            fixture.Coordinator.ConfirmPlanChange(prepared.Preview, copied, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        AssertDenied(PowerControlConfirmationDenialReason.GrantMismatch,
            fixture.Coordinator.ConfirmPlanChange(prepared.Preview, previous.Grant, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        Assert.True(fixture.Coordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance).IsConfirmed);
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Foreign_coordinator_cannot_cancel_regrant_or_consume_owned_preview()
    {
        var fixture = new Fixture();
        var sample = await fixture.ReadAsync();
        var foreignCoordinator = new PowerControlConfirmationCoordinator(() => fixture.Now);
        var prepared = fixture.Coordinator.PreparePlanChange(sample.Diagnostics, sample.Catalog, HighPerformance);
        var foreignPrepared = foreignCoordinator.PreparePlanChange(sample.Diagnostics, sample.Catalog, PowerSaver);
        Assert.True(prepared.IsReady);
        Assert.True(foreignPrepared.IsReady);
        Assert.False(foreignCoordinator.Cancel(prepared));
        Assert.False(fixture.Coordinator.Cancel(foreignPrepared.Preview));
        Assert.Equal(PowerControlConfirmationDenialReason.GrantNotIssued,
            foreignCoordinator.PreparePlanChange(prepared.Preview).DenialReason);
        fixture.Advance(1);
        var fresh = await fixture.ReadAsync();

        AssertDenied(PowerControlConfirmationDenialReason.GrantNotIssued,
            foreignCoordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        AssertDenied(PowerControlConfirmationDenialReason.GrantNotIssued,
            foreignCoordinator.ConfirmPlanChange(prepared.Preview, foreignPrepared.Grant, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        Assert.True(fixture.Coordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance).IsConfirmed);
        Assert.True(foreignCoordinator.ConfirmPlanChange(foreignPrepared, fresh.Diagnostics, fresh.Catalog, PowerSaver).IsConfirmed);
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Concurrent_confirmation_is_single_use()
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance);
        fixture.Advance(1);
        var fresh = await fixture.ReadAsync();
        var attempts = Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
            fixture.Coordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance)));
        var results = await Task.WhenAll(attempts);

        Assert.Single(results, result => result.IsConfirmed);
        Assert.All(results.Where(result => !result.IsConfirmed),
            result => AssertDenied(PowerControlConfirmationDenialReason.AlreadyConsumed, result));
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Concurrent_grant_issuance_for_same_preview_is_single_owner()
    {
        var fixture = new Fixture();
        var sample = await fixture.ReadAsync();
        var preview = Assert.IsType<PowerPlanChangePreview>(PowerControlPreviewBuilder.PreparePlanChange(
            sample.Diagnostics, sample.Catalog, HighPerformance, fixture.Now).Preview);
        var other = new PowerControlConfirmationCoordinator(() => fixture.Now);
        var grants = await Task.WhenAll(
            Task.Run(() => fixture.Coordinator.PreparePlanChange(preview)),
            Task.Run(() => other.PreparePlanChange(preview)));

        Assert.Single(grants, grant => grant.IsReady);
        var owner = grants[0].IsReady ? fixture.Coordinator : other;
        var stranger = grants[0].IsReady ? other : fixture.Coordinator;
        Assert.False(stranger.Cancel(preview));
        Assert.True(owner.Cancel(preview));
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Cancel_and_replacement_are_permanent_for_the_original_preview()
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        var canceled = fixture.Coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance);
        Assert.True(fixture.Coordinator.Cancel(canceled));
        Assert.False(fixture.Coordinator.Cancel(canceled));
        Assert.Equal(PowerControlConfirmationDenialReason.Canceled, fixture.Coordinator.PreparePlanChange(canceled.Preview).DenialReason);
        var replaced = fixture.Coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance);
        var replacement = fixture.Coordinator.PrepareTimeoutChange(original.Diagnostics, original.Catalog, PowerSettingTarget.AcSleep, PowerTimeout.Never);
        Assert.True(replacement.IsReady);
        fixture.Advance(1);
        var fresh = await fixture.ReadAsync();

        AssertDenied(PowerControlConfirmationDenialReason.Canceled,
            fixture.Coordinator.ConfirmPlanChange(canceled, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        AssertDenied(PowerControlConfirmationDenialReason.ReplacedPreview,
            fixture.Coordinator.ConfirmPlanChange(replaced, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        Assert.True(fixture.Coordinator.ConfirmTimeoutChange(replacement, fresh.Diagnostics, fresh.Catalog, PowerSettingTarget.AcSleep, PowerTimeout.Never).IsConfirmed);
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Valid_grant_with_wrong_operation_is_consumed_and_cannot_be_retried()
    {
        var fixture = new Fixture();
        var sample = await fixture.ReadAsync();
        var plan = fixture.Coordinator.PreparePlanChange(sample.Diagnostics, sample.Catalog, HighPerformance);
        fixture.Advance(1);
        var fresh = await fixture.ReadAsync();
        AssertDenied(PowerControlConfirmationDenialReason.WrongOperation,
            fixture.Coordinator.ConfirmPlanChange(plan, fresh.Diagnostics, fresh.Catalog, PowerSaver));
        AssertDenied(PowerControlConfirmationDenialReason.AlreadyConsumed,
            fixture.Coordinator.ConfirmPlanChange(plan, fresh.Diagnostics, fresh.Catalog, HighPerformance));

        var timeout = fixture.Coordinator.PrepareTimeoutChange(fresh.Diagnostics, fresh.Catalog, PowerSettingTarget.DcSleep, PowerTimeout.Never);
        fixture.Advance(1);
        var latest = await fixture.ReadAsync();
        AssertDenied(PowerControlConfirmationDenialReason.WrongOperation,
            fixture.Coordinator.ConfirmTimeoutChange(timeout, latest.Diagnostics, latest.Catalog,
                PowerSettingTarget.DcSleep, ThirtyMinutes, PowerTimeout.Never));
        AssertDenied(PowerControlConfirmationDenialReason.AlreadyConsumed,
            fixture.Coordinator.ConfirmTimeoutChange(timeout, latest.Diagnostics, latest.Catalog, PowerSettingTarget.DcSleep, PowerTimeout.Never));
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Theory]
    [InlineData("active_changed")]
    [InlineData("selected_name_changed")]
    [InlineData("selected_kind_changed")]
    [InlineData("selected_removed")]
    [InlineData("active_name_changed")]
    [InlineData("catalog_source_changed")]
    [InlineData("diagnostics_source_changed")]
    public async Task Fresh_but_changed_plan_identity_or_source_is_rejected(string mutation)
    {
        var fixture = new Fixture();
        var sample = await fixture.ReadAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(sample.Diagnostics, sample.Catalog, HighPerformance);
        fixture.Advance(1);
        if (mutation == "active_changed")
        {
            fixture.Provider.Raw = fixture.Provider.Raw with { ActiveScheme = new ActiveSchemeRaw(true, PowerSaver, "Power saver") };
            fixture.Provider.Catalog = Catalog(PowerSaver);
        }
        else if (mutation == "diagnostics_source_changed")
        {
            fixture.Provider.SourceDescription = "different source";
        }
        else
        {
            var catalog = fixture.Provider.Catalog;
            var plans = catalog.Plans.ToArray();
            if (mutation == "selected_removed")
                plans = plans.Where(plan => plan.Guid != HighPerformance).ToArray();
            else if (mutation == "selected_name_changed")
                plans = plans.Select(plan => plan.Guid == HighPerformance ? plan with { Name = "Renamed selected" } : plan).ToArray();
            else if (mutation == "selected_kind_changed")
                plans = plans.Select(plan => plan.Guid == HighPerformance ? plan with { Kind = PowerPlanKind.Other } : plan).ToArray();
            else if (mutation == "active_name_changed")
                plans = plans.Select(plan => plan.IsActive ? plan with { Name = "Renamed active" } : plan).ToArray();
            fixture.Provider.Catalog = catalog with { Plans = plans, DataSource = mutation == "catalog_source_changed" ? "different catalog source" : catalog.DataSource };
        }
        var fresh = await fixture.ReadAsync();

        AssertDenied(PowerControlConfirmationDenialReason.EvidenceChanged,
            fixture.Coordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Theory]
    [InlineData("changed_current")]
    [InlineData("battery_missing")]
    public async Task Timeout_revalidates_current_value_and_battery_evidence(string mutation)
    {
        var fixture = new Fixture();
        var sample = await fixture.ReadAsync();
        var prepared = fixture.Coordinator.PrepareTimeoutChange(sample.Diagnostics, sample.Catalog, PowerSettingTarget.DcSleep, PowerTimeout.Never);
        fixture.Advance(1);
        fixture.Provider.Raw = mutation == "changed_current"
            ? TestData.Laptop(timeouts: new IdleTimeoutsRaw(true, 1800, 1200, 600, 300))
            : TestData.Laptop(batteryFlag: 128);
        var fresh = await fixture.ReadAsync();

        AssertDenied(PowerControlConfirmationDenialReason.EvidenceChanged,
            fixture.Coordinator.ConfirmTimeoutChange(prepared, fresh.Diagnostics, fresh.Catalog, PowerSettingTarget.DcSleep, PowerTimeout.Never));
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Expiry_is_not_extended_by_delayed_grant_or_fresh_evidence()
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        var built = PowerControlPreviewBuilder.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance, fixture.Now);
        fixture.Advance(20);
        var prepared = fixture.Coordinator.PreparePlanChange(built.Preview);
        Assert.Equal(original.Diagnostics.MeasuredAtUtc.AddSeconds(30), prepared.ExpiresAtUtc);
        Assert.Equal(fixture.Now, prepared.Grant!.GrantedAtUtc);
        fixture.Advance(9);
        var fresh = await fixture.ReadAsync();
        var result = fixture.Coordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance);
        Assert.True(result.IsConfirmed, result.DenialReason.ToString());
        Assert.Equal(prepared.ExpiresAtUtc, result.Payload!.ExpiresAtUtc);
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Expiry_boundary_and_backward_clock_fail_closed()
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance);
        fixture.Advance(-1);
        AssertDenied(PowerControlConfirmationDenialReason.ClockInvalid,
            fixture.Coordinator.ConfirmPlanChange(prepared, original.Diagnostics, original.Catalog, HighPerformance));
        fixture.Advance(31);
        var fresh = await fixture.ReadAsync();
        AssertDenied(PowerControlConfirmationDenialReason.Expired,
            fixture.Coordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        Assert.False(fixture.Coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance).IsReady);
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Expiry_crossing_during_revalidation_cannot_return_payload()
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        var reads = 0;
        var coordinator = new PowerControlConfirmationCoordinator(() => ++reads >= 3
            ? original.Diagnostics.MeasuredAtUtc.AddSeconds(30)
            : fixture.Now);
        var prepared = coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance);
        fixture.Advance(29);
        var fresh = await fixture.ReadAsync();
        AssertDenied(PowerControlConfirmationDenialReason.Expired,
            coordinator.ConfirmPlanChange(prepared, fresh.Diagnostics, fresh.Catalog, HighPerformance));
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Diagnostic_read_started_before_grant_and_completed_after_grant_is_denied()
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        fixture.Advance(1);
        var delayed = new TaskCompletionSource<PowerRawData>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.PendingDiagnostics = delayed;
        var pending = fixture.Service.RefreshAsync();
        Assert.Equal(2, fixture.Provider.DiagnosticsReads);
        Assert.False(pending.IsCompleted);

        fixture.Advance(1);
        var prepared = fixture.Coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance);
        Assert.True(prepared.IsReady);
        fixture.Advance(1);
        delayed.SetResult(fixture.Provider.Raw);
        var freshDiagnostics = await pending;
        var freshCatalog = await fixture.Service.ReadPlanCatalogSnapshotAsync();
        Assert.True(freshDiagnostics.MeasuredAtUtc > prepared.Grant!.GrantedAtUtc);
        AssertDenied(PowerControlConfirmationDenialReason.EvidenceTimestampInvalid,
            fixture.Coordinator.ConfirmPlanChange(prepared, freshDiagnostics, freshCatalog, HighPerformance));
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Catalog_read_started_before_grant_and_completed_after_grant_is_denied()
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        fixture.Advance(1);
        var delayed = new TaskCompletionSource<PowerPlanCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.PendingCatalog = delayed;
        var pending = fixture.Service.ReadPlanCatalogSnapshotAsync();
        Assert.Equal(2, fixture.Provider.CatalogReads);
        Assert.False(pending.IsCompleted);

        fixture.Advance(1);
        var prepared = fixture.Coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance);
        Assert.True(prepared.IsReady);
        fixture.Advance(1);
        delayed.SetResult(fixture.Provider.Catalog);
        var freshCatalog = await pending;
        fixture.Advance(1);
        var freshDiagnostics = await fixture.Service.RefreshAsync();
        Assert.True(freshCatalog.CapturedAtUtc > prepared.Grant!.GrantedAtUtc);
        AssertDenied(PowerControlConfirmationDenialReason.EvidenceTimestampInvalid,
            fixture.Coordinator.ConfirmPlanChange(prepared, freshDiagnostics, freshCatalog, HighPerformance));
        Assert.Equal(0, fixture.Provider.Writes);
    }

    [Fact]
    public async Task Queued_diagnostic_call_only_counts_when_provider_read_actually_starts_under_gate()
    {
        var fixture = new Fixture();
        var original = await fixture.ReadAsync();
        fixture.Advance(1);
        var delayed = new TaskCompletionSource<PowerPlanCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.PendingCatalog = delayed;
        var holding = fixture.Service.ReadPlanCatalogSnapshotAsync();
        var pending = fixture.Service.RefreshAsync();
        Assert.Equal(1, fixture.Provider.DiagnosticsReads);
        Assert.False(pending.IsCompleted);
        fixture.Advance(1);
        var prepared = fixture.Coordinator.PreparePlanChange(original.Diagnostics, original.Catalog, HighPerformance);
        Assert.True(prepared.IsReady);
        fixture.Advance(1);
        fixture.Provider.PendingCatalog = null;
        delayed.SetResult(fixture.Provider.Catalog);
        await holding;
        var freshDiagnostics = await pending;
        var freshCatalog = await fixture.Service.ReadPlanCatalogSnapshotAsync();
        Assert.True(fixture.Coordinator.ConfirmPlanChange(prepared, freshDiagnostics, freshCatalog, HighPerformance).IsConfirmed);
        Assert.Equal(0, fixture.Provider.Writes);
    }

    private static void AssertDenied(PowerControlConfirmationDenialReason reason, PowerControlConfirmationResult result)
    {
        Assert.False(result.IsConfirmed);
        Assert.Equal(PowerControlConfirmationStatus.Denied, result.Status);
        Assert.Equal(reason, result.DenialReason);
        Assert.Null(result.Payload);
    }

    private static PowerPlanCatalog Catalog(Guid active) => new(
        DataAvailability.Available,
        [
            new PowerPlanOption(Balanced, "Balanced", active == Balanced, PowerPlanKind.Balanced),
            new PowerPlanOption(HighPerformance, "High performance", active == HighPerformance, PowerPlanKind.HighPerformance),
            new PowerPlanOption(PowerSaver, "Power saver", active == PowerSaver, PowerPlanKind.PowerSaver)
        ],
        active, null, "Fake catalog");

    private sealed class Fixture
    {
        public Fixture(bool simulated = false)
        {
            Provider = new FakeProvider(simulated);
            Service = new PowerDiagnosticsService(Provider, () => Now);
            Coordinator = new PowerControlConfirmationCoordinator(() => Now);
        }

        public DateTimeOffset Now { get; private set; } = TestData.Now;
        public FakeProvider Provider { get; }
        public PowerDiagnosticsService Service { get; }
        public PowerControlConfirmationCoordinator Coordinator { get; }
        public void Advance(int seconds) => Now = Now.AddSeconds(seconds);

        public async Task<(PowerDiagnosticsSnapshot Diagnostics, PowerPlanCatalogRead Catalog)> ReadAsync() =>
            (await Service.RefreshAsync(), await Service.ReadPlanCatalogSnapshotAsync());
    }

    private sealed class FakeProvider(bool simulated) : IPowerDataProvider
    {
        public string SourceDescription { get; set; } = "Fake diagnostics provider";
        public bool IsSimulated => simulated;
        public PowerRawData Raw { get; set; } = TestData.Laptop();
        public PowerPlanCatalog Catalog { get; set; } = PowerControlConfirmationTests.Catalog(Balanced);
        public int DiagnosticsReads { get; private set; }
        public int CatalogReads { get; private set; }
        public int Writes { get; private set; }
        public TaskCompletionSource<PowerRawData>? PendingDiagnostics { get; set; }
        public TaskCompletionSource<PowerPlanCatalog>? PendingCatalog { get; set; }

        public Task<PowerRawData> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DiagnosticsReads++;
            return PendingDiagnostics?.Task ?? Task.FromResult(Raw);
        }

        public Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CatalogReads++;
            return PendingCatalog?.Task ?? Task.FromResult(Catalog);
        }

        public Task<PowerPlanSwitchResult> SetActivePlanAsync(Guid schemeGuid, CancellationToken cancellationToken = default)
        {
            Writes++;
            throw new InvalidOperationException("Confirmation contract must never write.");
        }

        public Task<PowerTimeoutUpdateResult> SetTimeoutAsync(Guid expectedActiveSchemeGuid, PowerSettingTarget target, PowerTimeout timeout, CancellationToken cancellationToken = default)
        {
            Writes++;
            throw new InvalidOperationException("Confirmation contract must never write.");
        }
    }
}
