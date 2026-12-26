namespace HostAgent.PowerDiagnostics.Models;

public sealed record PowerRawData(
    SystemPowerStatusRaw? SystemPowerStatus,
    ActiveSchemeRaw? ActiveScheme,
    IdleTimeoutsRaw? IdleTimeouts,
    SleepCapabilitiesRaw? SleepCapabilities,
    BatteryHealthRaw? BatteryHealth,
    PowerCfgRaw? PowerCfg,
    IReadOnlyList<string> SectionFailures);

public sealed record PowerCfgRaw(
    bool GetActiveSchemeSucceeded,
    bool QuerySucceeded,
    bool AvailabilitySucceeded,
    Guid? ActiveSchemeGuid,
    string? ActiveSchemeName,
    uint? AcSleepSeconds,
    uint? DcSleepSeconds,
    uint? AcDisplaySeconds,
    uint? DcDisplaySeconds,
    IReadOnlyList<string> AvailableSleepStates,
    IReadOnlyList<string> UnavailableSleepStates,
    IReadOnlyList<string> Failures);

public sealed record SystemPowerStatusRaw(
    bool Succeeded,
    byte AcLineStatus,
    byte BatteryFlag,
    byte BatteryLifePercent,
    byte SystemStatusFlag,
    uint BatteryLifeTimeSeconds,
    uint BatteryFullLifeTimeSeconds);

public sealed record ActiveSchemeRaw(
    bool Succeeded,
    Guid? SchemeGuid,
    string? FriendlyName);

public sealed record IdleTimeoutsRaw(
    bool SchemeReadSucceeded,
    uint? AcSleepSeconds,
    uint? DcSleepSeconds,
    uint? AcDisplaySeconds,
    uint? DcDisplaySeconds);

public sealed record SleepCapabilitiesRaw(
    bool Succeeded,
    bool SystemS1,
    bool SystemS2,
    bool SystemS3,
    bool SystemS4,
    bool SystemS5,
    bool HiberFilePresent,
    bool AoAc,
    bool LidPresent,
    bool PowerButtonPresent,
    bool SleepButtonPresent,
    bool SystemBatteriesPresent,
    bool HybridSleepSupported,
    bool Hiberboot);

public sealed record BatteryHealthRaw(
    bool Succeeded,
    int BatteryDeviceCount,
    bool SameBatteryVerified,
    string? DeviceName,
    string? DeviceIdentity,
    uint? DesignCapacityMilliwattHours,
    uint? FullChargedCapacityMilliwattHours,
    uint? CycleCount,
    bool CapacityIsRelative);
