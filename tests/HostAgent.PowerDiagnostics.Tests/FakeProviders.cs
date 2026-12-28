using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Providers;

namespace HostAgent.PowerDiagnostics.Tests;

internal sealed class StaticPowerDataProvider : IPowerDataProvider
{
    private readonly Func<CancellationToken, Task<PowerRawData>> _read;
    private readonly Func<CancellationToken, Task<PowerPlanCatalog>>? _readCatalog;
    private readonly Func<Guid, CancellationToken, Task<PowerPlanSwitchResult>>? _switchPlan;
    private readonly Func<Guid, PowerSettingTarget, PowerTimeout, CancellationToken, Task<PowerTimeoutUpdateResult>>? _setTimeout;

    public StaticPowerDataProvider(
        Func<CancellationToken, Task<PowerRawData>> read,
        Func<CancellationToken, Task<PowerPlanCatalog>>? readCatalog = null,
        Func<Guid, CancellationToken, Task<PowerPlanSwitchResult>>? switchPlan = null,
        Func<Guid, PowerSettingTarget, PowerTimeout, CancellationToken, Task<PowerTimeoutUpdateResult>>? setTimeout = null)
    {
        _read = read;
        _readCatalog = readCatalog;
        _switchPlan = switchPlan;
        _setTimeout = setTimeout;
    }

    public string SourceDescription => "Simulated test provider";

    public bool IsSimulated => true;

    public Task<PowerRawData> ReadAsync(CancellationToken cancellationToken = default) => _read(cancellationToken);

    public Task<PowerPlanCatalog> ReadPlanCatalogAsync(CancellationToken cancellationToken = default) =>
        _readCatalog is not null
            ? _readCatalog(cancellationToken)
            : Task.FromResult(TestData.PlanCatalog());

    public Task<PowerPlanSwitchResult> SetActivePlanAsync(Guid schemeGuid, CancellationToken cancellationToken = default) =>
        _switchPlan is not null
            ? _switchPlan(schemeGuid, cancellationToken)
            : Task.FromResult(TestData.SwitchResult(schemeGuid));

    public Task<PowerTimeoutUpdateResult> SetTimeoutAsync(
        Guid expectedActiveSchemeGuid,
        PowerSettingTarget target,
        PowerTimeout timeout,
        CancellationToken cancellationToken = default) =>
        _setTimeout is not null
            ? _setTimeout(expectedActiveSchemeGuid, target, timeout, cancellationToken)
            : Task.FromResult(TestData.TimeoutResult(target, timeout, expectedActiveSchemeGuid));

    public static StaticPowerDataProvider From(PowerRawData data) =>
        new(_ => Task.FromResult(data));

    public static StaticPowerDataProvider Throwing(Exception error) =>
        new(_ => Task.FromException<PowerRawData>(error));
}

internal static class TestData
{
    public static readonly DateTimeOffset Now = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

    public static PowerRawData Laptop(
        byte acLine = 0,
        byte batteryFlag = 0,
        byte percent = 62,
        uint lifeSeconds = 7200,
        byte systemStatus = 0,
        BatteryHealthRaw? health = null,
        SleepCapabilitiesRaw? caps = null,
        IdleTimeoutsRaw? timeouts = null,
        PowerCfgRaw? powerCfg = null,
        IReadOnlyList<string>? failures = null) => new(
        new SystemPowerStatusRaw(true, acLine, batteryFlag, percent, systemStatus, lifeSeconds, 21600),
        new ActiveSchemeRaw(true, new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), "Balanced"),
        timeouts ?? new IdleTimeoutsRaw(true, 1800, 900, 600, 300),
        caps ?? new SleepCapabilitiesRaw(true, false, false, true, true, true, true, false, true, true, true, true, false, false),
        health ?? new BatteryHealthRaw(true, 1, true, "BAT0", "BAT0", 56000, 49000, 214, false),
        powerCfg,
        failures ?? []);

    public static PowerRawData Desktop() => new(
        new SystemPowerStatusRaw(true, 1, 128, 255, 0, 0, 0),
        new ActiveSchemeRaw(true, new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"), "High performance"),
        new IdleTimeoutsRaw(true, 0, 0, 1200, 600),
        new SleepCapabilitiesRaw(true, false, false, true, true, true, false, false, true, true, false, false, false, false),
        new BatteryHealthRaw(true, 0, false, null, null, null, null, null, false),
        null,
        []);

    public static PowerCfgRaw MatchingDesktopPowerCfg() => new(
        true,
        true,
        true,
        new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"),
        "High performance",
        0,
        0,
        1200,
        600,
        ["S3"],
        ["S1", "S2", "Hibernate", "S0", "HybridSleep", "FastStartup"],
        []);

    public static PowerPlanCatalog PlanCatalog(Guid? active = null)
    {
        var activeGuid = active ?? new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
        return new PowerPlanCatalog(
            DataAvailability.Available,
            [
                new PowerPlanOption(new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), "Balanced", activeGuid == new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), PowerPlanKind.Balanced),
                new PowerPlanOption(activeGuid, "High performance", true, PowerPlanKind.HighPerformance),
                new PowerPlanOption(new Guid("a1841308-3541-4fab-bc81-f71556f20b4a"), "Power saver", activeGuid == new Guid("a1841308-3541-4fab-bc81-f71556f20b4a"), PowerPlanKind.PowerSaver)
            ],
            activeGuid,
            null,
            "Test catalog");
    }

    public static PowerPlanSwitchResult SwitchResult(Guid guid) =>
        new(new PowerControlResult(PowerControlOutcome.Succeeded, "set_active_plan", null, null, Now), null, guid);

    public static PowerTimeoutUpdateResult TimeoutResult(PowerSettingTarget target, PowerTimeout timeout, Guid? schemeGuid = null) =>
        new(new PowerControlResult(PowerControlOutcome.Succeeded, "set_timeout", null, null, Now), target, timeout, timeout, schemeGuid, true, true, true);
}
