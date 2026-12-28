using HostAgent.PowerDiagnostics.Models;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class EvaluatorTests
{
    [Fact]
    public void Laptop_on_battery_reports_expected_power_and_battery_state()
    {
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Laptop(), TestData.Now, "test");

        Assert.Equal(DiagnosticsRunState.Succeeded, snapshot.RunState);
        Assert.Null(snapshot.ErrorCode);
        Assert.False(snapshot.IsSimulated);
        Assert.Equal(DataAvailability.Available, snapshot.PowerSupply.Availability);
        Assert.Equal(PowerSourceKind.Battery, snapshot.PowerSupply.Source);
        Assert.Equal(BatteryChargingState.Discharging, snapshot.PowerSupply.ChargingState);
        Assert.Equal(BatteryChargeLevel.Normal, snapshot.PowerSupply.ChargeLevel);
        Assert.True(snapshot.PowerSupply.BatteryPresent);
        Assert.Equal(62, snapshot.PowerSupply.BatteryPercent);
        Assert.Equal(TimeSpan.FromSeconds(7200), snapshot.PowerSupply.RemainingTime);
        Assert.False(snapshot.PowerSupply.EnergySaverOn);
        Assert.Null(snapshot.PowerSupply.PartialReason);
        Assert.Equal("GetSystemPowerStatus", snapshot.PowerSupply.DataSource);
    }

    [Fact]
    public void Desktop_without_battery_reports_no_battery_and_does_not_claim_battery_verification()
    {
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Desktop(), TestData.Now, "test");

        Assert.Equal(PowerSourceKind.Ac, snapshot.PowerSupply.Source);
        Assert.Equal(BatteryChargingState.NoBattery, snapshot.PowerSupply.ChargingState);
        Assert.False(snapshot.PowerSupply.BatteryPresent);
        Assert.Null(snapshot.PowerSupply.BatteryPercent);
        Assert.Null(snapshot.PowerSupply.RemainingTime);
        Assert.Equal(DataAvailability.Available, snapshot.PowerSupply.Availability);
        Assert.Equal(DataAvailability.Unavailable, snapshot.BatteryHealth.Availability);
        Assert.False(snapshot.BatteryHealth.BatteryPresent);
        Assert.Equal("no_battery", snapshot.BatteryHealth.UnavailableReason);
        Assert.Null(snapshot.BatteryHealth.HealthPercent);
        Assert.Null(snapshot.BatteryHealth.WearPercent);
        Assert.False(snapshot.BatteryHealth.VerificationPerformed);
    }

    [Fact]
    public void Positive_system_battery_with_empty_enumeration_reports_partial_contradiction()
    {
        var health = new BatteryHealthRaw(true, 0, false, null, null, null, null, null, false);
        var raw = TestData.Laptop(batteryFlag: 0, health: health);

        var snapshot = PowerDiagnosticsEvaluator.Evaluate(raw, TestData.Now, "test");

        Assert.True(snapshot.PowerSupply.BatteryPresent);
        Assert.True(snapshot.BatteryHealth.BatteryPresent);
        Assert.Equal(DataAvailability.Partial, snapshot.BatteryHealth.Availability);
        Assert.Equal("battery_enumeration_mismatch", snapshot.BatteryHealth.UnavailableReason);
        Assert.False(snapshot.BatteryHealth.VerificationPerformed);
        Assert.Null(snapshot.BatteryHealth.HealthPercent);
        Assert.Null(snapshot.BatteryHealth.DesignCapacityWh);
    }

    [Fact]
    public void Explicit_no_battery_system_flag_is_not_overridden_by_positive_enumeration()
    {
        var raw = TestData.Laptop(batteryFlag: 128);

        var snapshot = PowerDiagnosticsEvaluator.Evaluate(raw, TestData.Now, "test");

        Assert.False(snapshot.PowerSupply.BatteryPresent);
        Assert.False(snapshot.BatteryHealth.BatteryPresent);
        Assert.Equal("no_battery", snapshot.BatteryHealth.UnavailableReason);
    }

    [Fact]
    public void Unknown_system_presence_with_empty_enumeration_remains_no_battery()
    {
        var health = new BatteryHealthRaw(true, 0, false, null, null, null, null, null, false);
        var raw = TestData.Laptop(batteryFlag: 255, health: health);

        var snapshot = PowerDiagnosticsEvaluator.Evaluate(raw, TestData.Now, "test");

        Assert.False(snapshot.BatteryHealth.BatteryPresent);
        Assert.Equal("no_battery", snapshot.BatteryHealth.UnavailableReason);
    }

    [Fact]
    public void Zero_timeouts_are_never_and_do_not_make_active_plan_partial()
    {
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Desktop(), TestData.Now, "test");
        var plan = snapshot.PowerPlan;

        Assert.Equal(DataAvailability.Available, plan.Availability);
        Assert.Null(plan.PartialReason);
        Assert.Empty(plan.Issues);
        Assert.Equal(PowerTimeoutKind.Never, plan.AcSleepTimeout.Kind);
        Assert.Equal(PowerTimeoutKind.Never, plan.DcSleepTimeout.Kind);
        Assert.Equal(PowerTimeoutKind.Timed, plan.AcDisplayTimeout.Kind);
        Assert.Equal(TimeSpan.FromSeconds(1200), plan.AcDisplayTimeout.Duration);
        Assert.Equal(PowerTimeoutKind.Timed, plan.DcDisplayTimeout.Kind);
        Assert.Equal(TimeSpan.FromSeconds(600), plan.DcDisplayTimeout.Duration);
    }

    [Fact]
    public void Failed_plan_timeout_reports_partial_with_concrete_failure_code()
    {
        var raw = TestData.Laptop(
            timeouts: new IdleTimeoutsRaw(true, 0, null, 600, 300),
            failures: ["PowerReadValueIndex_failed_sleep_dc_87"]);

        var snapshot = PowerDiagnosticsEvaluator.Evaluate(raw, TestData.Now, "test");
        var plan = snapshot.PowerPlan;

        Assert.Equal(DataAvailability.Partial, plan.Availability);
        Assert.Equal("PowerReadValueIndex_failed_sleep_dc_87", plan.PartialReason);
        Assert.Contains("PowerReadValueIndex_failed_sleep_dc_87", plan.Issues);
        Assert.Equal(PowerTimeoutKind.Unavailable, plan.DcSleepTimeout.Kind);
        Assert.Equal(PowerTimeoutKind.Never, plan.AcSleepTimeout.Kind);
    }

    [Fact]
    public void Missing_plan_friendly_name_is_partial_with_explicit_reason()
    {
        var raw = TestData.Laptop() with
        {
            ActiveScheme = new ActiveSchemeRaw(true, new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), null),
            SectionFailures = ["PowerReadFriendlyName_failed_0"]
        };

        var snapshot = PowerDiagnosticsEvaluator.Evaluate(raw, TestData.Now, "test");

        Assert.Equal(DataAvailability.Partial, snapshot.PowerPlan.Availability);
        Assert.Equal("PowerReadFriendlyName_failed_0", snapshot.PowerPlan.PartialReason);
        Assert.Equal(PowerTimeoutKind.Timed, snapshot.PowerPlan.AcSleepTimeout.Kind);
    }

    [Fact]
    public void Unknown_values_are_not_exposed_as_measurements()
    {
        var raw = TestData.Laptop() with
        {
            SystemPowerStatus = new SystemPowerStatusRaw(true, 255, 255, 255, 255, uint.MaxValue, uint.MaxValue)
        };
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(raw, TestData.Now, "test");

        Assert.Equal(PowerSourceKind.Unknown, snapshot.PowerSupply.Source);
        Assert.Equal(BatteryChargingState.Unknown, snapshot.PowerSupply.ChargingState);
        Assert.Equal(BatteryChargeLevel.Unknown, snapshot.PowerSupply.ChargeLevel);
        Assert.Null(snapshot.PowerSupply.BatteryPercent);
        Assert.Null(snapshot.PowerSupply.RemainingTime);
        Assert.Null(snapshot.PowerSupply.EnergySaverOn);
        Assert.Equal(DataAvailability.Partial, snapshot.PowerSupply.Availability);
        Assert.Equal("ac_line_unknown", snapshot.PowerSupply.PartialReason);
    }

    [Fact]
    public void Invalid_percent_and_sentinel_timeouts_are_not_exposed_as_values()
    {
        var raw = TestData.Laptop(
            percent: 101,
            timeouts: new IdleTimeoutsRaw(true, uint.MaxValue, 0, null, 1500),
            failures: ["PowerReadValueIndex_failed_display_ac_5"]);
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(raw, TestData.Now, "test");

        Assert.Null(snapshot.PowerSupply.BatteryPercent);
        Assert.Equal(PowerTimeoutKind.Unknown, snapshot.PowerPlan.AcSleepTimeout.Kind);
        Assert.Equal(PowerTimeoutKind.Never, snapshot.PowerPlan.DcSleepTimeout.Kind);
        Assert.Equal(PowerTimeoutKind.Unavailable, snapshot.PowerPlan.AcDisplayTimeout.Kind);
        Assert.Equal(PowerTimeoutKind.Timed, snapshot.PowerPlan.DcDisplayTimeout.Kind);
        Assert.Equal(TimeSpan.FromSeconds(1500), snapshot.PowerPlan.DcDisplayTimeout.Duration);
        Assert.Equal(DataAvailability.Partial, snapshot.PowerPlan.Availability);
        Assert.Contains("timeout_sleep_ac_unknown", snapshot.PowerPlan.Issues);
        Assert.Contains("PowerReadValueIndex_failed_display_ac_5", snapshot.PowerPlan.Issues);
    }

    [Fact]
    public void Unavailable_apis_produce_unavailable_sections_without_throwing()
    {
        var raw = new PowerRawData(null, null, null, null, null, null, ["all_apis_unavailable"]);
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(raw, TestData.Now, "test");

        Assert.Equal(DataAvailability.Unavailable, snapshot.PowerSupply.Availability);
        Assert.Equal(DataAvailability.Unavailable, snapshot.PowerPlan.Availability);
        Assert.Equal(DataAvailability.Unavailable, snapshot.SleepCapabilities.Availability);
        Assert.Equal(DataAvailability.Unavailable, snapshot.BatteryHealth.Availability);
        Assert.Equal(PowerCfgVerificationStatus.NotRun, snapshot.PowerCfgVerification.Status);
        Assert.Single(snapshot.SectionFailures);
    }

    [Theory]
    [InlineData(true, true, HibernateAvailability.Available)]
    [InlineData(true, false, HibernateAvailability.Disabled)]
    [InlineData(false, true, HibernateAvailability.Unsupported)]
    [InlineData(false, false, HibernateAvailability.Unsupported)]
    public void Hibernate_support_and_activation_are_reported_separately(
        bool s4Supported, bool hiberFilePresent, HibernateAvailability expected)
    {
        var caps = new SleepCapabilitiesRaw(
            true, false, false, true, s4Supported, true, hiberFilePresent, false, true, true, true, true, false, false);
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Laptop(caps: caps), TestData.Now, "test");

        Assert.Equal(s4Supported, snapshot.SleepCapabilities.HibernateSupported);
        Assert.Equal(hiberFilePresent, snapshot.SleepCapabilities.HibernateEnabled);
        Assert.Equal(expected, snapshot.SleepCapabilities.HibernateAvailability);
        Assert.True(snapshot.SleepCapabilities.StandbyS3);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Fast_system_s4_maps_to_hybrid_sleep_and_hiberboot_is_separate(bool hybridSleep, bool hiberboot)
    {
        var caps = new SleepCapabilitiesRaw(
            true, false, false, true, true, true, true, false, true, true, true, true, hybridSleep, hiberboot);
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Laptop(caps: caps), TestData.Now, "test");

        Assert.Equal(hybridSleep, snapshot.SleepCapabilities.HybridSleepSupported);
        Assert.Equal(hiberboot, snapshot.SleepCapabilities.Hiberboot);
    }

    [Fact]
    public void Modern_standby_and_hybrid_sleep_capabilities_are_mapped()
    {
        var caps = new SleepCapabilitiesRaw(true, false, false, true, true, true, true, true, true, true, true, true, true, false);
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Laptop(caps: caps), TestData.Now, "test");

        Assert.True(snapshot.SleepCapabilities.StandbyS3);
        Assert.True(snapshot.SleepCapabilities.ModernStandbySupported);
        Assert.True(snapshot.SleepCapabilities.HybridSleepSupported);
        Assert.False(snapshot.SleepCapabilities.Hiberboot);
        Assert.True(snapshot.SleepCapabilities.LidPresent);
    }

    [Fact]
    public void Battery_health_is_computed_only_for_same_verified_battery()
    {
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Laptop(), TestData.Now, "test");

        Assert.Equal(DataAvailability.Available, snapshot.BatteryHealth.Availability);
        Assert.True(snapshot.BatteryHealth.BatteryPresent);
        Assert.True(snapshot.BatteryHealth.VerificationPerformed);
        Assert.Equal(56.0, snapshot.BatteryHealth.DesignCapacityWh);
        Assert.Equal(49.0, snapshot.BatteryHealth.FullChargedCapacityWh);
        Assert.Equal(87.5, snapshot.BatteryHealth.HealthPercent);
        Assert.Equal(12.5, snapshot.BatteryHealth.WearPercent);
        Assert.Equal(214, snapshot.BatteryHealth.CycleCount);
    }

    [Theory]
    [InlineData(2, true, 56000u, 49000u, false, "multiple_or_unverified_batteries")]
    [InlineData(1, false, 56000u, 49000u, false, "multiple_or_unverified_batteries")]
    [InlineData(1, true, 56000u, 49000u, true, "capacity_unverified")]
    [InlineData(1, true, 0u, 49000u, false, "capacity_unverified")]
    [InlineData(1, true, 56000u, 0u, false, "capacity_unverified")]
    public void Unreliable_battery_capacity_is_reported_unavailable(
        int count, bool sameBattery, uint design, uint full, bool relative, string reason)
    {
        var health = new BatteryHealthRaw(true, count, sameBattery, "BAT0", "BAT0", design, full, 10, relative);
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Laptop(health: health), TestData.Now, "test");

        Assert.Equal(DataAvailability.Unavailable, snapshot.BatteryHealth.Availability);
        Assert.Equal(reason, snapshot.BatteryHealth.UnavailableReason);
        Assert.False(snapshot.BatteryHealth.VerificationPerformed);
        Assert.Null(snapshot.BatteryHealth.HealthPercent);
    }

    [Fact]
    public void Inconsistent_capacity_ratio_is_rejected()
    {
        var health = new BatteryHealthRaw(true, 1, true, "BAT0", "BAT0", 10000, 60000, 1, false);
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Laptop(health: health), TestData.Now, "test");

        Assert.Equal("capacity_inconsistent", snapshot.BatteryHealth.UnavailableReason);
        Assert.Null(snapshot.BatteryHealth.WearPercent);
        Assert.False(snapshot.BatteryHealth.VerificationPerformed);
    }

    [Fact]
    public void Energy_saver_on_is_reported()
    {
        var snapshot = PowerDiagnosticsEvaluator.Evaluate(TestData.Laptop(systemStatus: 1), TestData.Now, "test");
        Assert.True(snapshot.PowerSupply.EnergySaverOn);
    }

    [Fact]
    public void Matching_powercfg_output_verifies_desktop_snapshot()
    {
        var raw = TestData.Desktop() with { PowerCfg = TestData.MatchingDesktopPowerCfg() };

        var snapshot = PowerDiagnosticsEvaluator.Evaluate(raw, TestData.Now, "test");

        Assert.Equal(PowerCfgVerificationStatus.Match, snapshot.PowerCfgVerification.Status);
        Assert.Empty(snapshot.PowerCfgVerification.Differences);
    }

    [Fact]
    public void Powercfg_mismatch_is_reported_with_specific_differences()
    {
        var powerCfg = TestData.MatchingDesktopPowerCfg() with
        {
            ActiveSchemeGuid = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"),
            AcDisplaySeconds = 900,
            AvailableSleepStates = ["S1"],
            UnavailableSleepStates = ["S2", "S3", "Hibernate", "S0"]
        };
        var raw = TestData.Desktop() with { PowerCfg = powerCfg };

        var snapshot = PowerDiagnosticsEvaluator.Evaluate(raw, TestData.Now, "test");

        Assert.Equal(PowerCfgVerificationStatus.Mismatch, snapshot.PowerCfgVerification.Status);
        Assert.Contains("active_scheme_mismatch", snapshot.PowerCfgVerification.Differences);
        Assert.Contains("display_ac_mismatch", snapshot.PowerCfgVerification.Differences);
        Assert.Contains("standby_s1_mismatch", snapshot.PowerCfgVerification.Differences);
        Assert.Contains("standby_s3_mismatch", snapshot.PowerCfgVerification.Differences);
    }
}
