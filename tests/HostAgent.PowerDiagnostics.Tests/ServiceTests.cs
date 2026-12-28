using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Providers;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class ServiceTests
{
    [Fact]
    public async Task Provider_error_is_reported_as_error_snapshot()
    {
        var provider = StaticPowerDataProvider.Throwing(new InvalidOperationException("boom"));
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);

        var snapshot = await service.RefreshAsync();

        Assert.Equal(DiagnosticsRunState.Error, snapshot.RunState);
        Assert.Equal("provider_error", snapshot.ErrorCode);
        Assert.Contains("InvalidOperationException", snapshot.ErrorMessage);
        Assert.True(snapshot.IsSimulated);
        Assert.Equal(DataAvailability.Unavailable, snapshot.PowerSupply.Availability);
        Assert.Equal("Simulated test provider", snapshot.DataSource);
    }

    [Fact]
    public async Task Pre_canceled_token_returns_canceled_without_reading_provider()
    {
        var called = false;
        var provider = new StaticPowerDataProvider(_ =>
        {
            called = true;
            return Task.FromResult(TestData.Laptop());
        });
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);
        using var source = new CancellationTokenSource();
        source.Cancel();

        var snapshot = await service.RefreshAsync(source.Token);

        Assert.False(called);
        Assert.Equal(DiagnosticsRunState.Canceled, snapshot.RunState);
        Assert.Equal("canceled", snapshot.ErrorCode);
        Assert.Equal("canceled", snapshot.ErrorMessage);
    }

    [Fact]
    public async Task Cancellation_during_provider_read_returns_canceled()
    {
        var provider = new StaticPowerDataProvider(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return TestData.Laptop();
        });
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);
        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));

        var snapshot = await service.RefreshAsync(source.Token);

        Assert.Equal(DiagnosticsRunState.Canceled, snapshot.RunState);
    }

    [Fact]
    public async Task Repeated_refresh_returns_fresh_measurements_and_serializes_calls()
    {
        var calls = 0;
        var current = 0;
        var maxConcurrent = 0;
        var gate = new object();
        var provider = new StaticPowerDataProvider(async _ =>
        {
            var now = Interlocked.Increment(ref current);
            lock (gate) maxConcurrent = Math.Max(maxConcurrent, now);
            await Task.Delay(5);
            Interlocked.Increment(ref calls);
            Interlocked.Decrement(ref current);
            return TestData.Laptop(percent: (byte)(50 + calls));
        });
        var tick = TestData.Now;
        var service = new PowerDiagnosticsService(provider, () => tick);

        var first = await service.RefreshAsync();
        tick = tick.AddMinutes(1);
        var second = await service.RefreshAsync();

        Assert.Equal(2, calls);
        Assert.Equal(1, maxConcurrent);
        Assert.NotEqual(first.MeasuredAtUtc, second.MeasuredAtUtc);
        Assert.NotEqual(first.PowerSupply.BatteryPercent, second.PowerSupply.BatteryPercent);
    }

    [Fact]
    public async Task Null_provider_result_is_reported_as_error()
    {
        var provider = new StaticPowerDataProvider(_ => Task.FromResult<PowerRawData>(null!));
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);

        var snapshot = await service.RefreshAsync();

        Assert.Equal(DiagnosticsRunState.Error, snapshot.RunState);
        Assert.Equal("empty_provider_result", snapshot.ErrorCode);
        Assert.Equal("empty_provider_result", snapshot.ErrorMessage);
    }

    [Fact]
    public async Task Simulated_provider_is_marked_simulated_and_source_is_descriptive()
    {
        var service = new PowerDiagnosticsService(new SimulatedPowerDataProvider(PowerSimulationScenario.LaptopOnBattery), () => TestData.Now);

        var snapshot = await service.RefreshAsync();

        Assert.True(service.IsSimulated);
        Assert.True(snapshot.IsSimulated);
        Assert.Contains("Simulated", snapshot.DataSource);
        Assert.Equal(DiagnosticsRunState.Succeeded, snapshot.RunState);
        Assert.Equal(PowerCfgVerificationStatus.NotRun, snapshot.PowerCfgVerification.Status);
        Assert.Equal(DataAvailability.Available, snapshot.PowerSupply.Availability);
        Assert.True(snapshot.PowerSupply.BatteryPresent);
        Assert.Equal(DataAvailability.Available, snapshot.BatteryHealth.Availability);
    }

    [Fact]
    public async Task Canceled_waiter_returns_canceled_snapshot_without_throwing()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new StaticPowerDataProvider(async token =>
        {
            firstStarted.TrySetResult();
            await releaseFirst.Task.WaitAsync(token);
            return TestData.Laptop();
        });
        var service = new PowerDiagnosticsService(provider, () => TestData.Now);

        var first = service.RefreshAsync();
        await firstStarted.Task;
        using var waiterCts = new CancellationTokenSource();
        var second = service.RefreshAsync(waiterCts.Token);
        waiterCts.Cancel();
        var canceled = await second;
        releaseFirst.SetResult();
        var firstSnapshot = await first;

        Assert.Equal(DiagnosticsRunState.Canceled, canceled.RunState);
        Assert.Equal("canceled", canceled.ErrorCode);
        Assert.Equal(DiagnosticsRunState.Succeeded, firstSnapshot.RunState);
    }

    [Fact]
    public async Task Desktop_simulation_has_no_battery_and_does_not_fake_verification()
    {
        var service = new PowerDiagnosticsService(new SimulatedPowerDataProvider(PowerSimulationScenario.DesktopWithoutBattery), () => TestData.Now);

        var snapshot = await service.RefreshAsync();

        Assert.True(snapshot.IsSimulated);
        Assert.Equal(DataAvailability.Available, snapshot.PowerPlan.Availability);
        Assert.Equal(PowerTimeoutKind.Never, snapshot.PowerPlan.AcSleepTimeout.Kind);
        Assert.Equal(PowerTimeoutKind.Never, snapshot.PowerPlan.DcSleepTimeout.Kind);
        Assert.False(snapshot.BatteryHealth.BatteryPresent);
        Assert.Equal("no_battery", snapshot.BatteryHealth.UnavailableReason);
        Assert.False(snapshot.BatteryHealth.VerificationPerformed);
        Assert.Equal(PowerCfgVerificationStatus.NotRun, snapshot.PowerCfgVerification.Status);
    }
}
