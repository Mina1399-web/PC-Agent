using HostAgent.PowerDiagnostics.Models;

namespace HostAgent.PowerDiagnostics.Providers;

public enum PowerSimulationScenario
{
    LaptopOnBattery,
    DesktopWithoutBattery,
    UnknownValues,
    ApiUnavailable
}

public sealed class SimulatedPowerDataProvider : IPowerDataProvider
{
    private static readonly Guid BalancedGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformanceGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid PowerSaverGuid = new("a1841308-3541-4fab-bc81-f71556f20b4a");

    private readonly PowerSimulationScenario _scenario;
    private readonly object _gate = new();
    private int _refreshCount;
    private Guid _activeSchemeGuid;
    private uint? _acSleep;
    private uint? _dcSleep;
    private uint? _acDisplay;
    private uint? _dcDisplay;

    public SimulatedPowerDataProvider(PowerSimulationScenario scenario)
    {
        _scenario = scenario;
        (Guid, uint?, uint?, uint?, uint?) initial = scenario switch
        {
            PowerSimulationScenario.LaptopOnBattery => (BalancedGuid, (uint?)1800, 900, 600, 300),
            PowerSimulationScenario.UnknownValues => (BalancedGuid, uint.MaxValue, 0, null, null),
            _ => (HighPerformanceGuid, (uint?)0, 0, 1200, 600)
        };
        (_activeSchemeGuid, _acSleep, _dcSleep, _acDisplay, _dcDisplay) = initial;
    }

    public string SourceDescription => "Simulated provider (" + _scenario + ")";

    public bool IsSimulated => true;

    public Task<PowerRawData> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var refresh = Interlocked.Increment(ref _refreshCount);
        return Task.FromResult(CreateScenario(refresh));
    }

    private PowerRawData CreateScenario(int refresh)
    {
        Guid activeScheme;
        uint? acSleep;
        uint? dcSleep;
        uint? acDisplay;
        uint? dcDisplay;
        lock (_gate)
        {
            activeScheme = _activeSchemeGuid;
            acSleep = _acSleep;
            dcSleep = _dcSleep;
            acDisplay = _acDisplay;
            dcDisplay = _dcDisplay;
        }

        return _scenario switch
        {
            PowerSimulationScenario.LaptopOnBattery => new PowerRawData(
                new SystemPowerStatusRaw(true, 0, 0, (byte)Math.Max(5, 74 - refresh), 0, 5400, 21600),
                new ActiveSchemeRaw(true, activeScheme, PlanName(activeScheme)),
                new IdleTimeoutsRaw(true, acSleep, dcSleep, acDisplay, dcDisplay),
                new SleepCapabilitiesRaw(true, false, false, true, true, true, true, false, true, true, true, true, true, false),
                new BatteryHealthRaw(true, 1, true, "Simulated Li-ion pack", "BAT0", 56000, 49000, 214, false),
                null,
                []),
            PowerSimulationScenario.DesktopWithoutBattery => new PowerRawData(
                new SystemPowerStatusRaw(true, 1, 128, 255, 0, 0, 0),
                new ActiveSchemeRaw(true, activeScheme, PlanName(activeScheme)),
                new IdleTimeoutsRaw(true, acSleep, dcSleep, acDisplay, dcDisplay),
                new SleepCapabilitiesRaw(true, false, false, true, true, true, false, false, true, true, false, false, false, false),
                new BatteryHealthRaw(true, 0, false, null, null, null, null, null, false),
                null,
                []),
            PowerSimulationScenario.UnknownValues => new PowerRawData(
                new SystemPowerStatusRaw(true, 255, 255, 255, 255, uint.MaxValue, uint.MaxValue),
                new ActiveSchemeRaw(true, activeScheme, null),
                new IdleTimeoutsRaw(true, acSleep, dcSleep, acDisplay, dcDisplay),
                new SleepCapabilitiesRaw(true, false, false, false, true, false, false, false, false, false, false, true, false, false),
                new BatteryHealthRaw(true, 2, false, null, null, 0, 0, null, true),
                null,
                ["PowerReadFriendlyName_failed_empty", "PowerReadValueIndex_failed_display_ac_87", "PowerReadValueIndex_failed_display_dc_87"]),
            _ => new PowerRawData(
                null,
                null,
                null,
                null,
                null,
                null,
                ["GetSystemPowerStatus_failed", "PowerGetActiveScheme_failed_5", "GetPwrCapabilities_failed", "BatteryHealth_skipped_missing_prerequisites"])
        };
    }

    public Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_scenario == PowerSimulationScenario.ApiUnavailable)
        {
            return Task.FromResult(new PowerPlanCatalog(
                DataAvailability.Unavailable,
                [],
                null,
                "control_api_unavailable",
                SourceDescription));
        }

        lock (_gate)
        {
            var plans = new List<PowerPlanOption>
            {
                new(BalancedGuid, PlanName(BalancedGuid), _activeSchemeGuid == BalancedGuid, PowerPlanKind.Balanced),
                new(HighPerformanceGuid, PlanName(HighPerformanceGuid), _activeSchemeGuid == HighPerformanceGuid, PowerPlanKind.HighPerformance),
                new(PowerSaverGuid, PlanName(PowerSaverGuid), _activeSchemeGuid == PowerSaverGuid, PowerPlanKind.PowerSaver)
            };
            return Task.FromResult(new PowerPlanCatalog(
                DataAvailability.Available,
                plans,
                _activeSchemeGuid,
                null,
                SourceDescription));
        }
    }

    public Task<PowerPlanSwitchResult> SetActivePlanAsync(Guid schemeGuid, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsControlBlocked(out var blocked))
            return Task.FromResult(new PowerPlanSwitchResult(blocked, null, null));

        if (schemeGuid != BalancedGuid && schemeGuid != HighPerformanceGuid && schemeGuid != PowerSaverGuid)
        {
            return Task.FromResult(new PowerPlanSwitchResult(
                new PowerControlResult(PowerControlOutcome.InvalidRequest, "set_active_plan", "control_plan_not_found", null, DateTimeOffset.UtcNow),
                null,
                null));
        }

        lock (_gate)
        {
            var previous = _activeSchemeGuid;
            _activeSchemeGuid = schemeGuid;
            return Task.FromResult(new PowerPlanSwitchResult(
                new PowerControlResult(PowerControlOutcome.Succeeded, "set_active_plan", null, null, DateTimeOffset.UtcNow),
                previous,
                schemeGuid));
        }
    }

    public Task<PowerTimeoutUpdateResult> SetTimeoutAsync(
        Guid expectedActiveSchemeGuid,
        PowerSettingTarget target,
        PowerTimeout timeout,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsControlBlocked(out var blocked))
            return Task.FromResult(new PowerTimeoutUpdateResult(blocked, target, timeout, null, expectedActiveSchemeGuid));

        if (!Enum.IsDefined(target))
        {
            return Task.FromResult(new PowerTimeoutUpdateResult(
                new PowerControlResult(PowerControlOutcome.InvalidRequest, "set_timeout", "control_invalid_target", null, DateTimeOffset.UtcNow),
                target,
                timeout,
                null,
                expectedActiveSchemeGuid));
        }

        if (!TryToSeconds(timeout, out var seconds) || seconds == uint.MaxValue)
        {
            return Task.FromResult(new PowerTimeoutUpdateResult(
                new PowerControlResult(PowerControlOutcome.InvalidRequest, "set_timeout", "control_invalid_timeout", null, DateTimeOffset.UtcNow),
                target,
                timeout,
                null,
                expectedActiveSchemeGuid));
        }

        lock (_gate)
        {
            if (_activeSchemeGuid != expectedActiveSchemeGuid)
            {
                return Task.FromResult(new PowerTimeoutUpdateResult(
                    new PowerControlResult(PowerControlOutcome.InvalidRequest, "set_timeout", "control_plan_changed", null, DateTimeOffset.UtcNow),
                    target,
                    timeout,
                    null,
                    expectedActiveSchemeGuid,
                    ActualActiveSchemeGuid: _activeSchemeGuid));
            }

            switch (target)
            {
                case PowerSettingTarget.AcSleep:
                    _acSleep = seconds;
                    break;
                case PowerSettingTarget.DcSleep:
                    _dcSleep = seconds;
                    break;
                case PowerSettingTarget.AcDisplay:
                    _acDisplay = seconds;
                    break;
                case PowerSettingTarget.DcDisplay:
                    _dcDisplay = seconds;
                    break;
            }

            return Task.FromResult(new PowerTimeoutUpdateResult(
                new PowerControlResult(PowerControlOutcome.Succeeded, "set_timeout", null, null, DateTimeOffset.UtcNow),
                target,
                timeout,
                timeout,
                _activeSchemeGuid,
                ConfigurationSaved: true,
                SchemeActivated: true,
                ReadBackVerified: true,
                ActualActiveSchemeGuid: _activeSchemeGuid));
        }
    }

    private bool IsControlBlocked(out PowerControlResult result)
    {
        if (_scenario == PowerSimulationScenario.ApiUnavailable)
        {
            result = new PowerControlResult(PowerControlOutcome.Failed, "control", "control_api_unavailable", null, DateTimeOffset.UtcNow);
            return true;
        }

        if (_scenario == PowerSimulationScenario.UnknownValues)
        {
            result = new PowerControlResult(PowerControlOutcome.Unauthorized, "control", "access_denied_simulated", null, DateTimeOffset.UtcNow);
            return true;
        }

        result = new PowerControlResult(PowerControlOutcome.Succeeded, "control", null, null, DateTimeOffset.UtcNow);
        return false;
    }

    private static bool TryToSeconds(PowerTimeout timeout, out uint? seconds)
    {
        seconds = null;
        if (timeout.Kind == PowerTimeoutKind.Never)
        {
            seconds = 0;
            return true;
        }

        if (timeout.Kind == PowerTimeoutKind.Timed && timeout.Duration is not null)
        {
            var value = timeout.Duration.Value;
            if (value < TimeSpan.Zero || value.TotalMinutes > PowerControlOptions.MaxTimeoutMinutes)
                return false;
            seconds = (uint)Math.Round(value.TotalSeconds);
            return true;
        }

        return false;
    }

    private static string PlanName(Guid guid) => guid switch
    {
        { } g when g == BalancedGuid => "Balanced (simulated)",
        { } g when g == HighPerformanceGuid => "High performance (simulated)",
        { } g when g == PowerSaverGuid => "Power saver (simulated)",
        _ => "Custom plan (simulated)"
    };
}
