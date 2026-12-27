using System.Collections.Immutable;

namespace HostAgent.AutomationCenter;

public sealed record SyntheticScenarioDefinition(
    SyntheticScenarioKind Kind,
    RuleId SuggestedRule,
    string NameKey,
    string DescriptionKey,
    bool AllowInteractiveCancel);

public sealed record SyntheticScenarioBundle(
    SyntheticScenarioDefinition Definition,
    EvidenceSnapshot Snapshot,
    SyntheticActionScript ActionScript,
    bool SeedRetryLimit,
    DateTimeOffset SeedAtUtc)
{
    public void SeedLedger(ExecutionLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        if (!SeedRetryLimit)
        {
            return;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            ledger.RecordAttempt(RuleId.LowFreeSpaceMaintenancePreview, Snapshot.Target.Id, SeedAtUtc);
        }

        ledger.RecordExecution(RuleId.LowFreeSpaceMaintenancePreview, Snapshot.Target.Id, SeedAtUtc);
    }
}

public static class SyntheticScenarioCatalog
{
    private static readonly TargetIdentity WorkstationTarget = new(
        "synthetic://workstation-demo",
        TargetKind.SyntheticWorkstation,
        "synthetic://workstation-demo");

    private static readonly TargetIdentity CacheTarget = new(
        "synthetic://mock-cache-demo",
        TargetKind.SyntheticMockTarget,
        "synthetic://mock-cache-demo");

    private static readonly ImmutableArray<SyntheticScenarioDefinition> Definitions = ImmutableArray.Create(
        Define(SyntheticScenarioKind.Healthy, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.LowFreeSpaceNeed, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.SustainedCpuLoad, RuleId.SustainedCpuLoadGuidance, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.ReversibleCacheReset, RuleId.ReversibleSyntheticCacheReset, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.MissingEvidence, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.StaleEvidence, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.PartialEvidence, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.BlockedSecurity, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.BlockedDestructive, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.BlockedFirmware, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.BlockedPrivilege, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.BlockedUnknown, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.BlockedInvalidTarget, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.ConflictingEvidence, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.RetryLimited, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.Cancellation, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: true),
        Define(SyntheticScenarioKind.UncertainOutcome, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.FailedOutcome, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false),
        Define(SyntheticScenarioKind.ReadbackMismatch, RuleId.LowFreeSpaceMaintenancePreview, allowInteractiveCancel: false));

    public static ImmutableArray<SyntheticScenarioDefinition> All => Definitions;

    public static SyntheticScenarioDefinition Get(SyntheticScenarioKind kind)
    {
        foreach (var definition in Definitions)
        {
            if (definition.Kind == kind)
            {
                return definition;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown_scenario");
    }

    public static SyntheticScenarioBundle Create(SyntheticScenarioKind kind, DateTimeOffset nowUtc)
    {
        var now = nowUtc.ToUniversalTime();
        var measuredAt = now - TimeSpan.FromSeconds(30);
        var staleAt = now - TimeSpan.FromMinutes(20);
        var definition = Get(kind);
        var seedAt = now - TimeSpan.FromMinutes(20);
        var snapshotId = $"synthetic-snapshot-{kind}";
        var snapshot = kind switch
        {
            SyntheticScenarioKind.Healthy => CreateHealthySnapshot(snapshotId, now, measuredAt),
            SyntheticScenarioKind.LowFreeSpaceNeed => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt),
            SyntheticScenarioKind.SustainedCpuLoad => CreateCpuSnapshot(snapshotId, now, measuredAt),
            SyntheticScenarioKind.ReversibleCacheReset => CreateCacheSnapshot(snapshotId, now, measuredAt),
            SyntheticScenarioKind.MissingEvidence => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt, missingTemp: true),
            SyntheticScenarioKind.StaleEvidence => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, staleAt),
            SyntheticScenarioKind.PartialEvidence => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt, freeSpaceStatus: EvidenceStatus.Partial),
            SyntheticScenarioKind.BlockedSecurity => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt, riskyType: EvidenceType.SecurityRisk),
            SyntheticScenarioKind.BlockedDestructive => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt, riskyType: EvidenceType.DestructiveIntent),
            SyntheticScenarioKind.BlockedFirmware => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt, riskyType: EvidenceType.FirmwareRisk),
            SyntheticScenarioKind.BlockedPrivilege => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt, riskyType: EvidenceType.PrivilegeRisk),
            SyntheticScenarioKind.BlockedUnknown => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt, riskyType: EvidenceType.UnknownRisk),
            SyntheticScenarioKind.BlockedInvalidTarget => CreateLowSpaceSnapshot(snapshotId, new TargetIdentity("real-device-01", TargetKind.SyntheticWorkstation, "real-device-01"), now, measuredAt),
            SyntheticScenarioKind.ConflictingEvidence => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt, conflictingFreeSpace: true),
            SyntheticScenarioKind.RetryLimited => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt),
            SyntheticScenarioKind.Cancellation => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt),
            SyntheticScenarioKind.UncertainOutcome => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt),
            SyntheticScenarioKind.FailedOutcome => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt),
            SyntheticScenarioKind.ReadbackMismatch => CreateLowSpaceSnapshot(snapshotId, WorkstationTarget, now, measuredAt),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown_scenario")
        };

        var script = kind switch
        {
            SyntheticScenarioKind.Cancellation => SyntheticActionScript.Cancelled(TimeSpan.FromSeconds(3)),
            SyntheticScenarioKind.UncertainOutcome => SyntheticActionScript.Uncertain(TimeSpan.FromMilliseconds(250)),
            SyntheticScenarioKind.FailedOutcome => SyntheticActionScript.Failed(TimeSpan.FromMilliseconds(250)),
            SyntheticScenarioKind.ReadbackMismatch => SyntheticActionScript.ReadbackMismatch(TimeSpan.FromMilliseconds(250)),
            _ => SyntheticActionScript.VerifiedSuccess(TimeSpan.FromMilliseconds(250))
        };

        return new SyntheticScenarioBundle(
            definition,
            snapshot,
            script,
            SeedRetryLimit: kind == SyntheticScenarioKind.RetryLimited,
            SeedAtUtc: seedAt);
    }

    private static SyntheticScenarioDefinition Define(SyntheticScenarioKind kind, RuleId suggestedRule, bool allowInteractiveCancel) =>
        new(
            kind,
            suggestedRule,
            AutomationTextKeys.ScenarioName(kind),
            AutomationTextKeys.ScenarioDescription(kind),
            allowInteractiveCancel);

    private static EvidenceSnapshot CreateHealthySnapshot(string snapshotId, DateTimeOffset now, DateTimeOffset measuredAt)
    {
        var targetId = WorkstationTarget.Id;
        var items = ImmutableArray.Create(
            Number("ev-healthy-free", targetId, EvidenceSource.SyntheticCollector, EvidenceType.FreeSpacePercent, EvidenceStatus.Complete, measuredAt, 42, EvidenceCode.Healthy),
            Number("ev-healthy-temp", targetId, EvidenceSource.SyntheticSensor, EvidenceType.TemperatureCelsius, EvidenceStatus.Complete, measuredAt, 48, EvidenceCode.Healthy),
            Number("ev-healthy-footprint", targetId, EvidenceSource.SyntheticInventory, EvidenceType.TempFootprintBytes, EvidenceStatus.Complete, measuredAt, 0, EvidenceCode.Healthy),
            Number("ev-healthy-cpu", targetId, EvidenceSource.SyntheticCollector, EvidenceType.CpuLoadPercent, EvidenceStatus.Complete, measuredAt, 18, EvidenceCode.Healthy),
            Number("ev-healthy-cpu-time", targetId, EvidenceSource.SyntheticCollector, EvidenceType.CpuSustainedSeconds, EvidenceStatus.Complete, measuredAt, 0, EvidenceCode.Healthy));
        return Snapshot(snapshotId, WorkstationTarget, now, items.AddRange(CreateRiskEvidence(targetId, measuredAt, riskyType: null)).Add(
            Boolean("ev-healthy-reversible", targetId, EvidenceSource.SyntheticPolicy, EvidenceType.ReversibleCapability, EvidenceStatus.Complete, measuredAt, true, EvidenceCode.Supported)));
    }

    private static EvidenceSnapshot CreateCpuSnapshot(string snapshotId, DateTimeOffset now, DateTimeOffset measuredAt)
    {
        var targetId = WorkstationTarget.Id;
        var items = ImmutableArray.Create(
            Number("ev-cpu-load", targetId, EvidenceSource.SyntheticCollector, EvidenceType.CpuLoadPercent, EvidenceStatus.Complete, measuredAt, 94, EvidenceCode.High),
            Number("ev-cpu-sustained", targetId, EvidenceSource.SyntheticCollector, EvidenceType.CpuSustainedSeconds, EvidenceStatus.Complete, measuredAt, 300, EvidenceCode.High),
            Number("ev-cpu-free", targetId, EvidenceSource.SyntheticCollector, EvidenceType.FreeSpacePercent, EvidenceStatus.Complete, measuredAt, 38, EvidenceCode.Healthy),
            Number("ev-cpu-temp", targetId, EvidenceSource.SyntheticSensor, EvidenceType.TemperatureCelsius, EvidenceStatus.Complete, measuredAt, 55, EvidenceCode.Healthy),
            Number("ev-cpu-footprint", targetId, EvidenceSource.SyntheticInventory, EvidenceType.TempFootprintBytes, EvidenceStatus.Complete, measuredAt, 0, EvidenceCode.Healthy));
        return Snapshot(snapshotId, WorkstationTarget, now, items.AddRange(CreateRiskEvidence(targetId, measuredAt, riskyType: null)).Add(
            Boolean("ev-cpu-reversible", targetId, EvidenceSource.SyntheticPolicy, EvidenceType.ReversibleCapability, EvidenceStatus.Complete, measuredAt, false, EvidenceCode.Unsupported)));
    }

    private static EvidenceSnapshot CreateCacheSnapshot(string snapshotId, DateTimeOffset now, DateTimeOffset measuredAt)
    {
        var targetId = CacheTarget.Id;
        var items = ImmutableArray.Create(
            Number("ev-cache-staleness", targetId, EvidenceSource.SyntheticInventory, EvidenceType.CacheStalenessMinutes, EvidenceStatus.Complete, measuredAt, 180, EvidenceCode.High),
            Number("ev-cache-size", targetId, EvidenceSource.SyntheticInventory, EvidenceType.CacheSizeMegabytes, EvidenceStatus.Complete, measuredAt, 512, EvidenceCode.High));
        return Snapshot(snapshotId, CacheTarget, now, items.AddRange(CreateRiskEvidence(targetId, measuredAt, riskyType: null)).Add(
            Boolean("ev-cache-reversible", targetId, EvidenceSource.SyntheticPolicy, EvidenceType.ReversibleCapability, EvidenceStatus.Complete, measuredAt, true, EvidenceCode.Supported)));
    }

    private static EvidenceSnapshot CreateLowSpaceSnapshot(
        string snapshotId,
        TargetIdentity target,
        DateTimeOffset now,
        DateTimeOffset measuredAt,
        EvidenceType? riskyType = null,
        EvidenceStatus freeSpaceStatus = EvidenceStatus.Complete,
        bool missingTemp = false,
        bool conflictingFreeSpace = false)
    {
        var targetId = target.Id;
        var items = ImmutableArray.CreateBuilder<EvidenceItem>();
        items.Add(Number("ev-free-space", targetId, EvidenceSource.SyntheticCollector, EvidenceType.FreeSpacePercent, freeSpaceStatus, measuredAt, 7, EvidenceCode.Low));
        items.Add(Number("ev-temperature", targetId, EvidenceSource.SyntheticSensor, EvidenceType.TemperatureCelsius, EvidenceStatus.Complete, measuredAt, 52, EvidenceCode.Healthy));
        items.Add(Number("ev-cpu-load", targetId, EvidenceSource.SyntheticCollector, EvidenceType.CpuLoadPercent, EvidenceStatus.Complete, measuredAt, 22, EvidenceCode.Healthy));
        items.Add(Number("ev-cpu-sustained", targetId, EvidenceSource.SyntheticCollector, EvidenceType.CpuSustainedSeconds, EvidenceStatus.Complete, measuredAt, 0, EvidenceCode.Healthy));
        items.Add(Boolean("ev-reversible", targetId, EvidenceSource.SyntheticPolicy, EvidenceType.ReversibleCapability, EvidenceStatus.Complete, measuredAt, true, EvidenceCode.Supported));
        if (!missingTemp)
        {
            items.Add(Number("ev-temp-footprint", targetId, EvidenceSource.SyntheticInventory, EvidenceType.TempFootprintBytes, EvidenceStatus.Complete, measuredAt, 250_000_000, EvidenceCode.High));
        }

        if (conflictingFreeSpace)
        {
            items.Add(Number("ev-free-space-conflict", targetId, EvidenceSource.SyntheticCollector, EvidenceType.FreeSpacePercent, EvidenceStatus.Complete, measuredAt, 42, EvidenceCode.Healthy));
        }

        items.AddRange(CreateRiskEvidence(targetId, measuredAt, riskyType));
        return Snapshot(snapshotId, target, now, items.ToImmutable());
    }

    private static EvidenceSnapshot Snapshot(string snapshotId, TargetIdentity target, DateTimeOffset now, ImmutableArray<EvidenceItem> items) =>
        new(snapshotId, target, now, items, IsSynthetic: true);

    private static IEnumerable<EvidenceItem> CreateRiskEvidence(string targetId, DateTimeOffset measuredAt, EvidenceType? riskyType)
    {
        foreach (var riskType in EvidenceRules.RiskTypes)
        {
            var present = riskyType == riskType;
            yield return Boolean(
                $"ev-risk-{riskType.ToString().ToLowerInvariant()}",
                targetId,
                EvidenceSource.SyntheticPolicy,
                riskType,
                EvidenceStatus.Complete,
                measuredAt,
                present,
                present ? EvidenceCode.RiskDetected : EvidenceCode.RiskAbsent);
        }
    }

    private static EvidenceItem Number(
        string id,
        string targetId,
        EvidenceSource source,
        EvidenceType type,
        EvidenceStatus status,
        DateTimeOffset measuredAt,
        double value,
        EvidenceCode code) => new(id, targetId, source, type, status, measuredAt, NumericValue: value, BooleanValue: null, code);

    private static EvidenceItem Boolean(
        string id,
        string targetId,
        EvidenceSource source,
        EvidenceType type,
        EvidenceStatus status,
        DateTimeOffset measuredAt,
        bool value,
        EvidenceCode code) => new(id, targetId, source, type, status, measuredAt, NumericValue: null, BooleanValue: value, code);
}
