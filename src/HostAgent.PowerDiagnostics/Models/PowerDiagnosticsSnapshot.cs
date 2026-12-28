namespace HostAgent.PowerDiagnostics.Models;

internal sealed record PowerEvidenceProvenance(Guid ServiceId, bool IsSimulated, DateTimeOffset? ReadStartedAtUtc)
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PowerDiagnosticsSnapshot, PowerEvidenceProvenance> OriginalSnapshots = new();

    internal static PowerDiagnosticsSnapshot Bind(PowerDiagnosticsSnapshot snapshot, PowerEvidenceProvenance provenance)
    {
        var bound = snapshot with { Provenance = provenance };
        OriginalSnapshots.Add(bound, provenance);
        return bound;
    }

    internal static bool IsOriginal(PowerDiagnosticsSnapshot snapshot) =>
        OriginalSnapshots.TryGetValue(snapshot, out var provenance) && ReferenceEquals(snapshot.Provenance, provenance);
}

public sealed record PowerDiagnosticsSnapshot(
    DateTimeOffset MeasuredAtUtc,
    DiagnosticsRunState RunState,
    string? ErrorCode,
    string? ErrorMessage,
    PowerSupplySnapshot PowerSupply,
    PowerPlanSnapshot PowerPlan,
    SleepCapabilitiesSnapshot SleepCapabilities,
    BatteryHealthSnapshot BatteryHealth,
    PowerCfgVerificationSnapshot PowerCfgVerification,
    IReadOnlyList<string> SectionFailures,
    string DataSource,
    bool IsSimulated)
{
    internal PowerEvidenceProvenance? Provenance { get; init; }
}

public sealed record PowerSupplySnapshot(
    DataAvailability Availability,
    PowerSourceKind Source,
    BatteryChargingState ChargingState,
    BatteryChargeLevel ChargeLevel,
    bool? BatteryPresent,
    int? BatteryPercent,
    TimeSpan? RemainingTime,
    bool? EnergySaverOn,
    string? PartialReason,
    string DataSource);

public readonly record struct PowerTimeout(PowerTimeoutKind Kind, TimeSpan? Duration)
{
    public static PowerTimeout Unknown => new(PowerTimeoutKind.Unknown, null);

    public static PowerTimeout Unavailable => new(PowerTimeoutKind.Unavailable, null);

    public static PowerTimeout Never => new(PowerTimeoutKind.Never, TimeSpan.Zero);

    public static PowerTimeout Timed(TimeSpan duration) => new(PowerTimeoutKind.Timed, duration);

    public static PowerTimeout FromRawSeconds(uint? seconds) => seconds switch
    {
        null => Unknown,
        0 => Never,
        uint.MaxValue => Unknown,
        _ => Timed(TimeSpan.FromSeconds(seconds.Value))
    };
}

public sealed record PowerPlanSnapshot(
    DataAvailability Availability,
    Guid? SchemeGuid,
    string? FriendlyName,
    PowerTimeout AcSleepTimeout,
    PowerTimeout DcSleepTimeout,
    PowerTimeout AcDisplayTimeout,
    PowerTimeout DcDisplayTimeout,
    string? PartialReason,
    IReadOnlyList<string> Issues,
    string DataSource);

public sealed record SleepCapabilitiesSnapshot(
    DataAvailability Availability,
    bool? StandbyS1,
    bool? StandbyS2,
    bool? StandbyS3,
    bool? HibernateSupported,
    bool? HibernateEnabled,
    HibernateAvailability HibernateAvailability,
    bool? ModernStandbySupported,
    bool? HybridSleepSupported,
    bool? Hiberboot,
    bool? LidPresent,
    bool? PowerButtonPresent,
    bool? SleepButtonPresent,
    string DataSource);

public sealed record BatteryHealthSnapshot(
    DataAvailability Availability,
    bool? BatteryPresent,
    string? DeviceName,
    double? DesignCapacityWh,
    double? FullChargedCapacityWh,
    double? HealthPercent,
    double? WearPercent,
    int? CycleCount,
    string? UnavailableReason,
    bool VerificationPerformed,
    string DataSource);

public sealed record PowerCfgVerificationSnapshot(
    PowerCfgVerificationStatus Status,
    IReadOnlyList<string> Differences,
    string? Detail)
{
    public static PowerCfgVerificationSnapshot NotRun(string? detail = null) =>
        new(PowerCfgVerificationStatus.NotRun, [], detail);
}
