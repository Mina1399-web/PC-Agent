using HostAgent.PowerDiagnostics.Localization;
using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Providers;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class ControlTests
{
    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");

    [Fact]
    public async Task Simulated_plan_catalog_lists_plans_and_active_plan()
    {
        var service = new PowerDiagnosticsService(new SimulatedPowerDataProvider(PowerSimulationScenario.LaptopOnBattery), () => TestData.Now);

        var catalog = await service.ReadPlanCatalogAsync();

        Assert.Equal(DataAvailability.Available, catalog.Availability);
        Assert.Equal(3, catalog.Plans.Count);
        Assert.Equal(Balanced, catalog.ActiveSchemeGuid);
        Assert.Single(catalog.Plans, plan => plan.IsActive);
        Assert.Equal(PowerPlanKind.Balanced, catalog.Plans.Single(plan => plan.IsActive).Kind);
    }

    [Fact]
    public async Task Simulated_plan_switch_changes_active_plan_and_reads_back()
    {
        var provider = new SimulatedPowerDataProvider(PowerSimulationScenario.LaptopOnBattery);
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);

        var result = await service.SetActivePlanAsync(HighPerformance);
        var snapshot = await service.RefreshAsync();
        var catalog = await service.ReadPlanCatalogAsync();

        Assert.True(result.Result.Succeeded);
        Assert.Equal(HighPerformance, result.ActiveSchemeGuid);
        Assert.Equal(Balanced, result.PreviousSchemeGuid);
        Assert.Equal(HighPerformance, snapshot.PowerPlan.SchemeGuid);
        Assert.Equal(HighPerformance, catalog.ActiveSchemeGuid);
    }

    [Fact]
    public async Task Simulated_timeout_update_changes_value_and_reads_back()
    {
        var provider = new SimulatedPowerDataProvider(PowerSimulationScenario.LaptopOnBattery);
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);
        var requested = PowerTimeout.Timed(TimeSpan.FromMinutes(45));

        var result = await service.SetTimeoutAsync(Balanced, PowerSettingTarget.DcDisplay, requested);
        var snapshot = await service.RefreshAsync();

        Assert.True(result.Result.Succeeded);
        Assert.True(result.ConfigurationSaved);
        Assert.True(result.SchemeActivated);
        Assert.True(result.ReadBackVerified);
        Assert.Equal(Balanced, result.ActualActiveSchemeGuid);
        Assert.Equal(PowerTimeoutKind.Timed, result.ReadBackTimeout?.Kind);
        Assert.Equal(requested, result.ReadBackTimeout);
        Assert.Equal(PowerTimeoutKind.Timed, snapshot.PowerPlan.DcDisplayTimeout.Kind);
        Assert.Equal(TimeSpan.FromMinutes(45), snapshot.PowerPlan.DcDisplayTimeout.Duration);
    }

    [Fact]
    public async Task Simulated_timeout_never_is_applied_as_zero()
    {
        var provider = new SimulatedPowerDataProvider(PowerSimulationScenario.LaptopOnBattery);
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);

        var result = await service.SetTimeoutAsync(Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Never);
        var snapshot = await service.RefreshAsync();

        Assert.True(result.Result.Succeeded);
        Assert.Equal(PowerTimeoutKind.Never, snapshot.PowerPlan.AcSleepTimeout.Kind);
    }

    [Fact]
    public async Task Unknown_plan_is_rejected_without_changing_state()
    {
        var provider = new SimulatedPowerDataProvider(PowerSimulationScenario.LaptopOnBattery);
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);
        var unknown = Guid.NewGuid();

        var result = await service.SetActivePlanAsync(unknown);
        var snapshot = await service.RefreshAsync();

        Assert.False(result.Result.Succeeded);
        Assert.Equal(PowerControlOutcome.InvalidRequest, result.Result.Outcome);
        Assert.Equal("control_plan_not_found", result.Result.ErrorCode);
        Assert.Equal(Balanced, snapshot.PowerPlan.SchemeGuid);
    }

    [Fact]
    public async Task Timeout_out_of_range_is_rejected()
    {
        var provider = new SimulatedPowerDataProvider(PowerSimulationScenario.LaptopOnBattery);
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);
        var tooLong = PowerTimeout.Timed(TimeSpan.FromMinutes(PowerControlOptions.MaxTimeoutMinutes + 1));

        var result = await service.SetTimeoutAsync(Balanced, PowerSettingTarget.AcSleep, tooLong);

        Assert.False(result.Result.Succeeded);
        Assert.Equal(PowerControlOutcome.InvalidRequest, result.Result.Outcome);
        Assert.Equal("control_invalid_timeout", result.Result.ErrorCode);
    }

    [Fact]
    public async Task Unknown_or_missing_timeout_cannot_be_written()
    {
        var provider = new SimulatedPowerDataProvider(PowerSimulationScenario.LaptopOnBattery);
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);

        var unknown = await service.SetTimeoutAsync(Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Unknown);
        var unavailable = await service.SetTimeoutAsync(Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Unavailable);

        Assert.Equal(PowerControlOutcome.InvalidRequest, unknown.Result.Outcome);
        Assert.Equal(PowerControlOutcome.InvalidRequest, unavailable.Result.Outcome);
    }

    [Fact]
    public async Task Api_unavailable_simulation_returns_control_failure()
    {
        var service = new PowerDiagnosticsService(new SimulatedPowerDataProvider(PowerSimulationScenario.ApiUnavailable), () => TestData.Now);

        var catalog = await service.ReadPlanCatalogAsync();
        var switchResult = await service.SetActivePlanAsync(HighPerformance);
        var timeoutResult = await service.SetTimeoutAsync(Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Never);

        Assert.Equal(DataAvailability.Unavailable, catalog.Availability);
        Assert.Equal("control_api_unavailable", catalog.FailureCode);
        Assert.Equal(PowerControlOutcome.Failed, switchResult.Result.Outcome);
        Assert.Equal("control_api_unavailable", switchResult.Result.ErrorCode);
        Assert.Equal(PowerControlOutcome.Failed, timeoutResult.Result.Outcome);
    }

    [Fact]
    public async Task Unknown_values_simulation_returns_access_denied()
    {
        var service = new PowerDiagnosticsService(new SimulatedPowerDataProvider(PowerSimulationScenario.UnknownValues), () => TestData.Now);

        var result = await service.SetActivePlanAsync(Balanced);

        Assert.Equal(PowerControlOutcome.Unauthorized, result.Result.Outcome);
        Assert.Equal("access_denied_simulated", result.Result.ErrorCode);
    }

    [Fact]
    public async Task Canceled_control_call_returns_canceled_without_invoking_provider()
    {
        var called = false;
        var provider = new StaticPowerDataProvider(
            _ => Task.FromResult(TestData.Laptop()),
            switchPlan: (_, _) =>
            {
                called = true;
                return Task.FromResult(TestData.SwitchResult(Balanced));
            });
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await service.SetActivePlanAsync(Balanced, cts.Token);

        Assert.False(called);
        Assert.Equal(PowerControlOutcome.Canceled, result.Result.Outcome);
        Assert.Equal("canceled", result.Result.ErrorCode);
    }

    [Fact]
    public async Task Provider_exception_is_returned_as_failed_control_result()
    {
        var provider = new StaticPowerDataProvider(
            _ => Task.FromResult(TestData.Laptop()),
            setTimeout: (_, _, _, _) => Task.FromException<PowerTimeoutUpdateResult>(new InvalidOperationException("boom")));
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);

        var result = await service.SetTimeoutAsync(Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Never);

        Assert.False(result.Result.Succeeded);
        Assert.Equal(PowerControlOutcome.Failed, result.Result.Outcome);
        Assert.Equal("control_exception", result.Result.ErrorCode);
        Assert.Contains("InvalidOperationException", result.Result.Detail);
    }

    [Fact]
    public async Task Control_operations_are_serialized_with_refresh()
    {
        var active = 0;
        var maxActive = 0;
        var gate = new object();
        var provider = new StaticPowerDataProvider(
            async _ =>
            {
                lock (gate) maxActive = Math.Max(maxActive, Interlocked.Increment(ref active));
                await Task.Delay(10);
                Interlocked.Decrement(ref active);
                return TestData.Laptop();
            },
            switchPlan: async (guid, _) =>
            {
                lock (gate) maxActive = Math.Max(maxActive, Interlocked.Increment(ref active));
                await Task.Delay(10);
                Interlocked.Decrement(ref active);
                return TestData.SwitchResult(guid);
            });
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);

        var refresh = service.RefreshAsync();
        var switchTask = service.SetActivePlanAsync(Balanced);
        await Task.WhenAll(refresh, switchTask);

        Assert.Equal(1, maxActive);
    }

    [Fact]
    public async Task Simulated_desktop_plan_switch_persists_across_refreshes()
    {
        var provider = new SimulatedPowerDataProvider(PowerSimulationScenario.DesktopWithoutBattery);
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);

        var first = await service.SetActivePlanAsync(PowerSaver);
        var second = await service.SetActivePlanAsync(Balanced);
        var snapshot = await service.RefreshAsync();

        Assert.True(first.Result.Succeeded);
        Assert.True(second.Result.Succeeded);
        Assert.Equal(Balanced, snapshot.PowerPlan.SchemeGuid);
    }

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void Control_failure_codes_are_localized_in_all_languages(string language)
    {
        foreach (var code in new[]
        {
            "control_plan_not_found",
            "control_no_active_plan",
            "control_invalid_timeout",
            "control_readback_mismatch",
            "control_readback_failed",
            "control_invalid_target",
            "control_plan_changed",
            "control_activation_failed",
            "control_api_unavailable",
            "control_win32_5",
            "control_exception"
        })
        {
            var text = PowerDiagnosticsText.FormatFailure(code, language);
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.DoesNotContain(code, text);
        }
    }

    [Fact]
    public void Timeout_choices_cover_never_and_are_sorted()
    {
        var choices = PowerControlOptions.TimeoutChoices;

        Assert.Equal(0, choices[0].Minutes);
        Assert.True(choices[0].IsNever);
        Assert.Equal(choices.Select(choice => choice.Minutes).OrderBy(minutes => minutes), choices.Select(choice => choice.Minutes));
        Assert.All(choices.Skip(1), choice => Assert.False(choice.IsNever));
    }
}
