using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Native;
using HostAgent.PowerDiagnostics.Providers;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class PowerGuardedExecutionTests
{
    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    private static readonly PowerTimeout ThirtyMinutes = PowerTimeout.Timed(TimeSpan.FromMinutes(30));

    [Fact]
    public async Task Confirmed_plan_change_performs_exactly_one_verified_action()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        Assert.True(prepared.IsReady, prepared.DenialReason.ToString());
        fixture.Advance(1);

        var result = await fixture.ExecutePlanAsync(prepared);

        Assert.True(result.Succeeded, result.Outcome + ":" + result.ErrorCode);
        Assert.Equal(PowerGuardedExecutionOutcome.Succeeded, result.Outcome);
        Assert.Equal(HighPerformance, result.ActualActiveSchemeGuid);
        Assert.Equal(1, fixture.Native.SetActiveCalls);
        Assert.Equal(0, fixture.Native.WriteCalls);
    }

    [Fact]
    public async Task Confirmed_timeout_change_performs_exactly_one_verified_action()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PrepareTimeoutChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, PowerSettingTarget.AcSleep, PowerTimeout.Never);
        Assert.True(prepared.IsReady, prepared.DenialReason.ToString());
        fixture.Advance(1);

        var result = await fixture.ExecuteTimeoutAsync(prepared);

        Assert.True(result.Succeeded, result.Outcome + ":" + result.ErrorCode);
        Assert.Equal(PowerTimeout.Never, result.ReadBackTimeout);
        Assert.Equal(0u, fixture.Native.LastWrittenValue);
        Assert.Equal(1, fixture.Native.WriteCalls);
        Assert.Equal(1, fixture.Native.SetActiveCalls);
        Assert.Equal(Balanced, result.ActualActiveSchemeGuid);
    }

    [Fact]
    public async Task Repeat_execution_of_same_preparation_is_rejected_as_already_consumed()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        var first = await fixture.ExecutePlanAsync(prepared);
        Assert.True(first.Succeeded, first.Outcome.ToString());

        fixture.Advance(1);
        var second = await fixture.ExecutePlanAsync(prepared);

        AssertDenied(PowerGuardedExecutionDenialReason.AlreadyConsumed, second);
        Assert.Equal(1, fixture.Native.SetActiveCalls);
        Assert.Equal(0, fixture.Native.WriteCalls);
    }

    [Fact]
    public async Task Concurrent_execution_of_same_preparation_writes_exactly_once()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);

        var results = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => Task.Run(() => fixture.ExecutePlanAsync(prepared))));

        Assert.Single(results, result => result.Succeeded);
        Assert.All(results.Where(result => !result.Succeeded), result =>
            AssertDenied(PowerGuardedExecutionDenialReason.AlreadyConsumed, result));
        Assert.Equal(1, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Foreign_coordinator_cannot_execute_a_foreign_preparation()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        var foreign = new PowerControlConfirmationCoordinator(() => fixture.Now);

        var result = await fixture.Service.ExecuteConfirmedPlanChangeAsync(foreign, prepared, CancellationToken.None);

        AssertDenied(PowerGuardedExecutionDenialReason.GrantNotIssued, result);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
        Assert.Equal(0, fixture.Native.WriteCalls);
    }

    [Fact]
    public async Task Canceled_by_user_before_dispatch_is_reported_canceled_without_write()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await fixture.Service.ExecuteConfirmedPlanChangeAsync(
            fixture.Coordinator, prepared, cts.Token);

        Assert.True(result.Canceled);
        Assert.Equal(PowerGuardedExecutionOutcome.Canceled, result.Outcome);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
        Assert.Equal(0, fixture.Native.WriteCalls);
        var replay = await fixture.ExecutePlanAsync(prepared);
        AssertDenied(PowerGuardedExecutionDenialReason.Canceled, replay);
    }

    [Fact]
    public async Task Canceled_by_coordinator_before_dispatch_is_reported_canceled_without_write()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        Assert.True(fixture.Coordinator.Cancel(prepared));

        var result = await fixture.ExecutePlanAsync(prepared);

        AssertDenied(PowerGuardedExecutionDenialReason.Canceled, result);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Stale_preparation_after_expiry_is_rejected_without_write()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(31);

        var result = await fixture.ExecutePlanAsync(prepared);

        AssertDenied(PowerGuardedExecutionDenialReason.Expired, result);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Backward_clock_is_rejected_before_dispatch()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(-5);

        var result = await fixture.ExecutePlanAsync(prepared);

        AssertDenied(PowerGuardedExecutionDenialReason.ClockInvalid, result);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Changed_active_plan_between_confirmation_and_dispatch_is_not_written()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        // Mutate the live scheme only after the coordinator has revalidated, so this exercises the
        // provider's own pre-write active-scheme verification rather than the coordinator check.
        fixture.BeforeGuarded(() => fixture.Native.Active = PowerSaver);

        var result = await fixture.ExecutePlanAsync(prepared);

        Assert.False(result.Succeeded);
        Assert.Equal(PowerGuardedExecutionOutcome.Denied, result.Outcome);
        Assert.False(result.ExecutionAttempted);
        Assert.Equal("control_plan_changed", result.ErrorCode);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Changed_current_timeout_between_confirmation_and_dispatch_is_not_written()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PrepareTimeoutChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, PowerSettingTarget.AcSleep, PowerTimeout.Never);
        fixture.Advance(1);
        // Mutate the current value only after coordinator revalidation to exercise the provider's own
        // immediately-before-write current-value verification.
        fixture.BeforeGuarded(() => fixture.Native.SetValue(
            Balanced, PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, true, 1200));

        var result = await fixture.ExecuteTimeoutAsync(prepared);

        Assert.False(result.Succeeded);
        Assert.Equal(PowerGuardedExecutionOutcome.Denied, result.Outcome);
        Assert.False(result.ExecutionAttempted);
        Assert.Equal("control_timeout_changed", result.ErrorCode);
        Assert.Equal(0, fixture.Native.WriteCalls);
    }

    [Fact]
    public async Task Simulated_provider_evidence_is_never_executed()
    {
        var fixture = await GuardedFixture.CreateAsync(simulated: true);
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);

        var result = await fixture.ExecutePlanAsync(prepared);

        Assert.False(result.Succeeded);
        Assert.Equal(PowerGuardedExecutionOutcome.Denied, result.Outcome);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Provider_without_guarded_capability_fails_closed()
    {
        var fixture = await GuardedFixture.CreateAsync(guarded: false);
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);

        var result = await fixture.ExecutePlanAsync(prepared);

        AssertDenied(PowerGuardedExecutionDenialReason.GuardedProviderUnavailable, result);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
        Assert.Equal(0, fixture.Native.WriteCalls);
    }

    [Fact]
    public async Task Null_preparation_is_malformed_and_never_writes()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var result = await fixture.Service.ExecuteConfirmedPlanChangeAsync(
            fixture.Coordinator, null!, CancellationToken.None);
        AssertDenied(PowerGuardedExecutionDenialReason.MalformedRequest, result);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Cross_service_preparation_from_other_coordinator_instance_is_rejected()
    {
        var first = await GuardedFixture.CreateAsync();
        var prepared = first.Coordinator.PreparePlanChange(
            first.Sample.Diagnostics, first.Sample.Catalog, HighPerformance);
        var second = await GuardedFixture.CreateAsync();
        second.Advance(1);

        var result = await second.Service.ExecuteConfirmedPlanChangeAsync(
            second.Coordinator, prepared, CancellationToken.None);

        AssertDenied(PowerGuardedExecutionDenialReason.GrantNotIssued, result);
        Assert.Equal(0, second.Native.SetActiveCalls);
        Assert.Equal(0, first.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Partial_readback_mismatch_is_not_success()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        fixture.Native.ActiveAfterSet = PowerSaver;

        var result = await fixture.ExecutePlanAsync(prepared);

        Assert.False(result.Succeeded);
        Assert.Equal(PowerGuardedExecutionOutcome.Partial, result.Outcome);
        Assert.Equal("control_readback_mismatch", result.ErrorCode);
        Assert.Equal(1, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Provider_exception_after_dispatch_is_uncertain_and_never_claims_success()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        fixture.ThrowOnGuarded();

        var result = await fixture.ExecutePlanAsync(prepared);

        Assert.False(result.Succeeded);
        Assert.Equal(PowerGuardedExecutionOutcome.Uncertain, result.Outcome);
        Assert.Equal("control_provider_exception", result.ErrorCode);
        Assert.Null(result.Detail);
    }

    [Fact]
    public async Task Unusable_catalog_fails_closed_without_write()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(
            fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        fixture.Native.FailFriendlyName = true;

        var result = await fixture.ExecutePlanAsync(prepared);

        Assert.False(result.Succeeded);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Fresh_service_pair_detects_changed_timeout_before_provider_dispatch()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PrepareTimeoutChange(fixture.Sample.Diagnostics, fixture.Sample.Catalog,
            PowerSettingTarget.AcSleep, PowerTimeout.Never);
        var provider = (FakeGuardedProvider)fixture.Provider;
        fixture.Native.SetValue(Balanced, PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, true, 1200);
        fixture.Advance(1);
        var result = await fixture.ExecuteTimeoutAsync(prepared);
        AssertDenied(PowerGuardedExecutionDenialReason.EvidenceChanged, result);
        Assert.Equal(2, provider.Reads);
        Assert.Equal(2, provider.CatalogReads);
        Assert.Null(provider.Context);
        Assert.Equal(0, fixture.Native.WriteCalls);
    }

    [Fact]
    public async Task Authoritative_connection_invalidation_at_prewrite_barrier_blocks_native_write()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Service.BeforeNativeMutationCheckForTesting = () =>
        {
            reached.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("prewrite_barrier_timeout");
        };

        var execution = Task.Run(() => fixture.ExecutePlanAsync(prepared));
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.ExecutionConnectedAndFresh = false; // authoritative state changes without a UI render
        }
        finally { release.Set(); }

        var result = await execution;
        AssertDenied(PowerGuardedExecutionDenialReason.EvidenceChanged, result);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Active_kill_switch_at_prewrite_barrier_blocks_native_write()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var prepared = fixture.Coordinator.PreparePlanChange(fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Service.BeforeNativeMutationCheckForTesting = () =>
        {
            reached.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("prewrite_barrier_timeout");
        };

        var execution = Task.Run(() => fixture.ExecutePlanAsync(prepared));
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.KillSwitchActive = true; // authoritative policy changes without a UI render
        }
        finally { release.Set(); }

        var result = await execution;
        AssertDenied(PowerGuardedExecutionDenialReason.EvidenceChanged, result);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Same_coordinator_cannot_execute_through_another_service()
    {
        var first = await GuardedFixture.CreateAsync();
        var second = await GuardedFixture.CreateAsync();
        var preparation = first.Coordinator.PreparePlanChange(first.Sample.Diagnostics, first.Sample.Catalog, HighPerformance);
        first.Advance(1);
        second.Advance(1);
        var result = await second.Service.ExecuteConfirmedPlanChangeAsync(first.Coordinator, preparation, CancellationToken.None);
        AssertDenied(PowerGuardedExecutionDenialReason.ConflictingProvenance, result);
        Assert.Equal(0, second.Native.SetActiveCalls);
        Assert.Equal(0, first.Native.SetActiveCalls);
    }

    [Theory]
    [InlineData(31, false)]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    public async Task Native_final_read_cannot_outlive_confirmation_or_cancellation(int seconds, bool cancel)
    {
        var fixture = await GuardedFixture.CreateAsync();
        var preparation = fixture.Coordinator.PreparePlanChange(fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        using var cts = new CancellationTokenSource();
        fixture.BeforeGuarded(() =>
        {
            var reads = 0;
            fixture.Native.OnGetActive = () =>
            {
                if (++reads != 2) return;
                fixture.Advance(seconds);
                if (cancel) cts.Cancel();
            };
        });
        var result = await fixture.Service.ExecuteConfirmedPlanChangeAsync(fixture.Coordinator, preparation, cts.Token);
        Assert.False(result.Succeeded);
        Assert.False(result.ExecutionAttempted);
        Assert.Equal(cancel ? PowerGuardedExecutionDenialReason.Canceled :
            seconds < 0 ? PowerGuardedExecutionDenialReason.ClockInvalid : PowerGuardedExecutionDenialReason.Expired,
            result.DenialReason);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("rollback")]
    [InlineData("activation_failed")]
    [InlineData("changed_active")]
    [InlineData("stored_mismatch")]
    [InlineData("readback_failed")]
    public async Task Timeout_never_claims_success_after_incomplete_apply(string failure)
    {
        var fixture = await GuardedFixture.CreateAsync();
        var preparation = fixture.Coordinator.PrepareTimeoutChange(fixture.Sample.Diagnostics, fixture.Sample.Catalog,
            PowerSettingTarget.AcSleep, PowerTimeout.Never);
        fixture.Advance(1);
        using var cts = new CancellationTokenSource();
        fixture.Native.OnWrite = () =>
        {
            if (failure == "canceled") cts.Cancel();
            if (failure == "expired") fixture.Advance(31);
            if (failure == "rollback") fixture.Advance(-1);
            if (failure == "changed_active") fixture.Native.Active = PowerSaver;
        };
        if (failure == "activation_failed") fixture.Native.ActivationError = 5;
        if (failure == "stored_mismatch") fixture.Native.OverrideWrittenValue = 1200;
        if (failure == "readback_failed") fixture.Native.FailReadAfterWrite = true;
        var result = await fixture.Service.ExecuteConfirmedTimeoutChangeAsync(fixture.Coordinator, preparation, cts.Token);
        Assert.False(result.Succeeded);
        Assert.True(result.ExecutionAttempted);
        Assert.Equal(failure == "readback_failed" ? PowerGuardedExecutionOutcome.Uncertain : PowerGuardedExecutionOutcome.Partial, result.Outcome);
        Assert.Equal(1, fixture.Native.WriteCalls);
        Assert.Equal(failure == "activation_failed" ? 1 : 0, fixture.Native.SetActiveCalls);
        AssertDenied(PowerGuardedExecutionDenialReason.AlreadyConsumed, await fixture.ExecuteTimeoutAsync(preparation));
        Assert.Equal(1, fixture.Native.WriteCalls);
    }

    [Fact]
    public async Task Exact_context_is_bound_to_provider_payload_and_one_dispatch()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var preparation = fixture.Coordinator.PreparePlanChange(fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        var provider = (FakeGuardedProvider)fixture.Provider;
        fixture.Advance(1);
        provider.InspectContext = (context, payload) =>
        {
            var foreignNative = new FakeGuardedNativeApi();
            var denied = WindowsPowerGuardedControl.ExecutePlanChange(foreignNative, new object(), payload, context, CancellationToken.None);
            AssertDenied(PowerGuardedExecutionDenialReason.GrantNotIssued, denied);
            Assert.Equal(0, foreignNative.SetActiveCalls);
        };
        Assert.True((await fixture.ExecutePlanAsync(preparation)).Succeeded);
        var replay = WindowsPowerGuardedControl.ExecutePlanChange(fixture.Native, provider, provider.Payload!, provider.Context!, CancellationToken.None);
        AssertDenied(PowerGuardedExecutionDenialReason.GrantNotIssued, replay);
        Assert.Equal(1, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task Provider_cancellation_exception_after_mutation_is_uncertain_not_canceled()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var preparation = fixture.Coordinator.PreparePlanChange(fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        using var cts = new CancellationTokenSource();
        ((FakeGuardedProvider)fixture.Provider).ThrowCancellationAfterGuarded = true;
        fixture.Native.OnGetActive = () => { if (fixture.Native.SetActiveCalls != 0) cts.Cancel(); };
        var result = await fixture.Service.ExecuteConfirmedPlanChangeAsync(fixture.Coordinator, preparation, cts.Token);
        Assert.Equal(PowerGuardedExecutionOutcome.Uncertain, result.Outcome);
        Assert.True(result.ExecutionAttempted);
        Assert.Equal(1, fixture.Native.SetActiveCalls);
    }

    [Fact]
    public async Task False_success_without_claim_and_mutation_is_not_accepted()
    {
        var fixture = await GuardedFixture.CreateAsync();
        var preparation = fixture.Coordinator.PreparePlanChange(fixture.Sample.Diagnostics, fixture.Sample.Catalog, HighPerformance);
        fixture.Advance(1);
        ((FakeGuardedProvider)fixture.Provider).OverrideResult = PowerGuardedExecutionResult.SucceededResult(
            "guarded_set_active_plan", HighPerformance, null, fixture.Now);
        var result = await fixture.ExecutePlanAsync(preparation);
        Assert.Equal(PowerGuardedExecutionOutcome.Uncertain, result.Outcome);
        Assert.Equal(0, fixture.Native.SetActiveCalls);
    }

    private static void AssertDenied(PowerGuardedExecutionDenialReason reason, PowerGuardedExecutionResult result)
    {
        Assert.False(result.Succeeded);
        Assert.Equal(PowerGuardedExecutionOutcome.Denied, result.Outcome);
        Assert.Equal(reason, result.DenialReason);
    }

    private sealed class GuardedFixture
    {
        public DateTimeOffset Now { get; private set; } = TestData.Now;
        public bool ExecutionConnectedAndFresh { get; set; } = true;
        public bool KillSwitchActive { get; set; }
        public IPowerDataProvider Provider { get; private set; } = null!;
        public PowerDiagnosticsService Service { get; private set; } = null!;
        public PowerControlConfirmationCoordinator Coordinator { get; private set; } = null!;
        public FakeGuardedNativeApi Native { get; private set; } = null!;
        public (PowerDiagnosticsSnapshot Diagnostics, PowerPlanCatalogRead Catalog) Sample { get; private set; }

        public void SetActiveScheme(Guid scheme) => Native.Active = scheme;

        public void ThrowOnGuarded() => ((FakeGuardedProvider)Provider).ThrowOnGuarded = true;

        public void BeforeGuarded(Action action) => ((FakeGuardedProvider)Provider).BeforeGuarded = action;

        public void Advance(int seconds) => Now = Now.AddSeconds(seconds);

        public static async Task<GuardedFixture> CreateAsync(bool simulated = false, bool guarded = true)
        {
            var native = new FakeGuardedNativeApi { Active = Balanced, Schemes = [Balanced, HighPerformance, PowerSaver] };
            native.SetValue(Balanced, PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, true, 1800);
            native.SetValue(Balanced, PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, false, 900);
            native.SetValue(Balanced, PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, true, 600);
            native.SetValue(Balanced, PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, false, 300);

            var fixture = new GuardedFixture { Native = native };
            IPowerDataProvider provider = guarded
                ? new FakeGuardedProvider(native, simulated, () => fixture.Now)
                : new UnguardedProvider(native, simulated);
            fixture.Provider = provider;
            fixture.Service = new PowerDiagnosticsService(provider, () => fixture.Now,
                () => fixture.ExecutionConnectedAndFresh && !fixture.KillSwitchActive);
            fixture.Coordinator = new PowerControlConfirmationCoordinator(() => fixture.Now);
            fixture.Sample = (await fixture.Service.RefreshAsync(), await fixture.Service.ReadPlanCatalogSnapshotAsync());
            return fixture;
        }

        public Task<PowerGuardedExecutionResult> ExecutePlanAsync(
            PowerControlConfirmationPreparation<PowerPlanChangePreview> preparation) =>
            Service.ExecuteConfirmedPlanChangeAsync(Coordinator, preparation, CancellationToken.None);

        public Task<PowerGuardedExecutionResult> ExecuteTimeoutAsync(
            PowerControlConfirmationPreparation<PowerTimeoutChangePreview> preparation) =>
            Service.ExecuteConfirmedTimeoutChangeAsync(Coordinator, preparation, CancellationToken.None);
    }

    private sealed class FakeGuardedProvider : IPowerDataProvider, IPowerGuardedControlProvider
    {
        private readonly FakeGuardedNativeApi _native;
        private readonly bool _simulated;
        private readonly Func<DateTimeOffset> _utcNow;

        public FakeGuardedProvider(FakeGuardedNativeApi native, bool simulated, Func<DateTimeOffset> utcNow)
        {
            _native = native;
            _simulated = simulated;
            _utcNow = utcNow;
        }

        public string SourceDescription => "Guarded fake provider";
        public bool IsSimulated => _simulated;
        public bool ThrowOnGuarded { get; set; }
        public bool ThrowCancellationAfterGuarded { get; set; }
        public PowerGuardedExecutionContext? Context { get; private set; }
        public PowerControlConfirmedPayload? Payload { get; private set; }
        public Action<PowerGuardedExecutionContext, PowerControlConfirmedPayload>? InspectContext { get; set; }
        public PowerGuardedExecutionResult? OverrideResult { get; set; }
        public int Reads { get; private set; }
        public int CatalogReads { get; private set; }
        public Action? BeforeGuarded { get; set; }

        public Task<PowerRawData> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ++Reads;
            return Task.FromResult(_native.CreateRaw());
        }

        public Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ++CatalogReads;
            return Task.FromResult(WindowsPowerControl.ReadPlanCatalog(_native, cancellationToken));
        }

        public Task<PowerPlanSwitchResult> SetActivePlanAsync(Guid schemeGuid, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Legacy unguarded path must never be called.");

        public Task<PowerTimeoutUpdateResult> SetTimeoutAsync(
            Guid expectedActiveSchemeGuid,
            PowerSettingTarget target,
            PowerTimeout timeout,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Legacy unguarded path must never be called.");

        public Task<PowerGuardedExecutionResult> ExecuteGuardedPlanChangeAsync(
            PowerControlConfirmedPayload confirmedPayload,
            PowerGuardedExecutionContext context,
            CancellationToken cancellationToken)
        {
            if (ThrowOnGuarded)
                throw new InvalidOperationException("simulated provider failure with sensitive detail");
            Context = context;
            Payload = confirmedPayload;
            InspectContext?.Invoke(context, confirmedPayload);
            BeforeGuarded?.Invoke();
            if (OverrideResult is not null) return Task.FromResult(OverrideResult);
            var result = WindowsPowerGuardedControl.ExecutePlanChange(
                _native, this, confirmedPayload, context, cancellationToken);
            if (ThrowCancellationAfterGuarded) throw new OperationCanceledException();
            return Task.FromResult(result);
        }

        public Task<PowerGuardedExecutionResult> ExecuteGuardedTimeoutChangeAsync(
            PowerControlConfirmedPayload confirmedPayload,
            PowerGuardedExecutionContext context,
            CancellationToken cancellationToken)
        {
            if (ThrowOnGuarded)
                throw new InvalidOperationException("simulated provider failure with sensitive detail");
            Context = context;
            Payload = confirmedPayload;
            InspectContext?.Invoke(context, confirmedPayload);
            BeforeGuarded?.Invoke();
            if (OverrideResult is not null) return Task.FromResult(OverrideResult);
            var result = WindowsPowerGuardedControl.ExecuteTimeoutChange(
                _native, this, confirmedPayload, context, cancellationToken);
            if (ThrowCancellationAfterGuarded) throw new OperationCanceledException();
            return Task.FromResult(result);
        }
    }

    private sealed class UnguardedProvider : IPowerDataProvider
    {
        private readonly FakeGuardedNativeApi _native;
        private readonly bool _simulated;

        public UnguardedProvider(FakeGuardedNativeApi native, bool simulated)
        {
            _native = native;
            _simulated = simulated;
        }

        public string SourceDescription => "Unguarded fake provider";
        public bool IsSimulated => _simulated;

        public Task<PowerRawData> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_native.CreateRaw());

        public Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(WindowsPowerControl.ReadPlanCatalog(_native, cancellationToken));

        public Task<PowerPlanSwitchResult> SetActivePlanAsync(Guid schemeGuid, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Legacy unguarded path must never be called.");

        public Task<PowerTimeoutUpdateResult> SetTimeoutAsync(
            Guid expectedActiveSchemeGuid,
            PowerSettingTarget target,
            PowerTimeout timeout,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Legacy unguarded path must never be called.");
    }

    private sealed class FakeGuardedNativeApi : IPowerControlNativeApi
    {
        private readonly Dictionary<(Guid Scheme, Guid Group, Guid Setting, bool IsAc), uint> _values = [];

        public Guid? Active { get; set; } = Balanced;
        public IReadOnlyList<Guid> Schemes { get; set; } = [];
        public bool FailFriendlyName { get; set; }
        public Guid? ActiveAfterSet { get; set; }
        public int SetActiveCalls { get; private set; }
        public int WriteCalls { get; private set; }
        public uint LastWrittenValue { get; private set; }
        public Action? OnGetActive { get; set; }
        public Action? OnWrite { get; set; }
        public uint ActivationError { get; set; }
        public uint? OverrideWrittenValue { get; set; }
        public bool FailReadAfterWrite { get; set; }
        public PowerRawData CreateRaw()
        {
            var active = Active;
            return TestData.Laptop(
                timeouts: new IdleTimeoutsRaw(true,
                    Value(active, PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, true),
                    Value(active, PowerNativeMethods.SubSleep, PowerNativeMethods.SleepIdleTimeout, false),
                    Value(active, PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, true),
                    Value(active, PowerNativeMethods.SubVideo, PowerNativeMethods.DisplayIdleTimeout, false))) with
                { ActiveScheme = new ActiveSchemeRaw(active is not null, active,
                    active == Balanced ? "Balanced" : active == HighPerformance ? "High performance" : "Power saver") };
        }
        private uint? Value(Guid? scheme, Guid group, Guid setting, bool ac) =>
            scheme is { } id && _values.TryGetValue((id, group, setting, ac), out var value) ? value : null;

        public void SetValue(Guid scheme, Guid group, Guid setting, bool isAc, uint value) =>
            _values[(scheme, group, setting, isAc)] = value;

        public uint GetActiveScheme(out Guid? schemeGuid)
        {
            OnGetActive?.Invoke();
            schemeGuid = Active;
            return Active is null ? 2u : 0u;
        }

        public uint EnumerateSchemes(uint index, out Guid schemeGuid)
        {
            if (index >= Schemes.Count)
            {
                schemeGuid = Guid.Empty;
                return PowerControlNativeAdapter.ErrorNoMoreItems;
            }
            schemeGuid = Schemes[(int)index];
            return 0;
        }

        public uint ReadFriendlyName(Guid schemeGuid, out string? friendlyName)
        {
            if (FailFriendlyName)
            {
                friendlyName = null;
                return 87;
            }
            friendlyName = schemeGuid == Balanced ? "Balanced"
                : schemeGuid == HighPerformance ? "High performance"
                : "Power saver";
            return 0;
        }

        public uint ReadValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, bool isAc, out uint value)
        {
            value = _values.TryGetValue((schemeGuid, subGroupGuid, settingGuid, isAc), out var stored) ? stored : 0u;
            return FailReadAfterWrite && WriteCalls > 0 ? 87u : 0u;
        }

        public uint WriteValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, bool isAc, uint value)
        {
            WriteCalls++;
            LastWrittenValue = value;
            _values[(schemeGuid, subGroupGuid, settingGuid, isAc)] = OverrideWrittenValue ?? value;
            OnWrite?.Invoke();
            return 0;
        }

        public uint SetActiveScheme(Guid schemeGuid)
        {
            SetActiveCalls++;
            if (ActivationError != 0) return ActivationError;
            Active = ActiveAfterSet ?? schemeGuid;
            return 0;
        }
    }
}
