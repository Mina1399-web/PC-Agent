using HostAgent.Desktop;
using HostAgent.PowerDiagnostics.Models;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class PowerDiagnosticsOrbitTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-26T12:00:00Z");

    private static PowerDiagnosticsSnapshot Snapshot(DateTimeOffset measuredAt, DataAvailability availability = DataAvailability.Available,
        DiagnosticsRunState runState = DiagnosticsRunState.Succeeded, string[]? failures = null, bool simulated = false) =>
        new(measuredAt, runState, null, null,
            new PowerSupplySnapshot(availability, PowerSourceKind.Ac, BatteryChargingState.NoBattery,
                BatteryChargeLevel.Unknown, false, null, null, null, null, "Windows API"),
            new PowerPlanSnapshot(availability, Guid.NewGuid(), "Balanced", PowerTimeout.Unknown, PowerTimeout.Unknown,
                PowerTimeout.Unknown, PowerTimeout.Unknown, null, [], "Windows API"),
            new SleepCapabilitiesSnapshot(availability, null, null, null, null, null, HibernateAvailability.Unknown,
                null, null, null, null, null, null, "Windows API"),
            new BatteryHealthSnapshot(availability, false, null, null, null, null, null, null, "no_battery", false, "Windows API"),
            PowerCfgVerificationSnapshot.NotRun(), failures ?? [], "Windows API", simulated);

    [Fact]
    public void Power_diagnostic_availability_never_upgrades_stale_future_or_simulated_samples()
    {
        Assert.Equal("available", SituationSubsystemView.PowerDiagnosticsState(Snapshot(Now.AddSeconds(-15)), Now));
        Assert.Equal("partial", SituationSubsystemView.PowerDiagnosticsState(Snapshot(Now.AddSeconds(-15), failures: ["battery_unavailable"]), Now));
        Assert.Equal("stale", SituationSubsystemView.PowerDiagnosticsState(Snapshot(Now.AddMinutes(-4)), Now));
        Assert.Equal("unknown", SituationSubsystemView.PowerDiagnosticsState(Snapshot(Now.AddSeconds(1)), Now));
        Assert.Equal("unknown", SituationSubsystemView.PowerDiagnosticsState(Snapshot(Now, simulated: true), Now));
        Assert.Equal("unavailable", SituationSubsystemView.PowerDiagnosticsState(
            Snapshot(Now, DataAvailability.Unavailable, DiagnosticsRunState.Error), Now));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("cs-CZ")]
    [InlineData("de")]
    public void Power_diagnostic_orbit_copy_is_localized(string language)
    {
        var localization = TestLocalization.Czech();
        localization.SelectLanguage(language);
        foreach (var key in new[]
        {
            "OrbitPowerDiagnosticsHeading", "OrbitPowerDiagnosticsRead", "OrbitPowerDiagnosticsAvailable",
            "OrbitPowerDiagnosticsPartial", "OrbitPowerDiagnosticsStale", "OrbitPowerDiagnosticsUnavailable",
            "OrbitPowerDiagnosticsUnknown", "OrbitPowerDiagnosticsMeasuredAge", "OrbitPowerSource",
            "OrbitBatteryCharge", "OrbitPowerPlan", "OrbitPowerPreviewHeading", "OrbitPowerPreviewChoice",
            "OrbitPowerPreviewClear", "OrbitPowerPreviewReady", "OrbitPowerPreviewPlan",
            "OrbitPowerPreviewTimeout", "OrbitPowerPreviewExpires", "OrbitPowerPreviewExpired",
            "OrbitPowerPreviewUnavailable", "OrbitPowerPreviewChoose", "OrbitPowerPreviewPlanChoice",
            "OrbitPowerPreviewTimeoutChoice", "OrbitPowerTargetAcSleep", "OrbitPowerTargetDcSleep",
            "OrbitPowerTargetAcDisplay", "OrbitPowerTargetDcDisplay", "OrbitPowerPreviewDeniedMissingEvidence",
            "OrbitPowerPreviewDeniedMissingProvenance", "OrbitPowerPreviewDeniedSimulated",
            "OrbitPowerPreviewDeniedUnsuccessful", "OrbitPowerPreviewDeniedIncompletePlan",
            "OrbitPowerPreviewDeniedCatalog", "OrbitPowerPreviewDeniedConflictingPlan",
            "OrbitPowerPreviewDeniedConflictingProvenance", "OrbitPowerPreviewDeniedConflictingSource",
            "OrbitPowerPreviewDeniedTimestamp", "OrbitPowerPreviewDeniedStale",
            "OrbitPowerPreviewDeniedPlanUnavailable", "OrbitPowerPreviewDeniedNoChange",
            "OrbitPowerPreviewDeniedTimeoutTarget", "OrbitPowerPreviewDeniedBattery",
            "OrbitPowerPreviewDeniedTimeoutUnknown", "OrbitPowerPreviewDeniedTimeoutUnsupported",
            "OrbitPowerPreviewDeniedUnavailable"
        })
            Assert.NotEqual(key, localization.Text(key));
    }
}
