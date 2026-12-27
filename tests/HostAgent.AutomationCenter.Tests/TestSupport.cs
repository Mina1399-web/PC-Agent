using System.Collections.Immutable;

namespace HostAgent.AutomationCenter.Tests;

internal sealed class ManualClock : IClock
{
    public ManualClock(DateTimeOffset start)
    {
        UtcNow = start.ToUniversalTime();
    }

    public DateTimeOffset UtcNow { get; set; }

    public void Advance(TimeSpan delta) => UtcNow = UtcNow.Add(delta);
}

internal static class TestData
{
    public static readonly DateTimeOffset Now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    public static readonly TargetIdentity Workstation = new(
        "synthetic://workstation-test",
        TargetKind.SyntheticWorkstation,
        "synthetic://workstation-test");

    public static readonly TargetIdentity CacheTarget = new(
        "synthetic://mock-cache-test",
        TargetKind.SyntheticMockTarget,
        "synthetic://mock-cache-test");

    public static RuleConfigurationSet DefaultConfigurations() => RuleConfigurationSet.CreateDefault();

    public static RuleConfigurationSet Enabled(params RuleId[] rules)
    {
        var set = RuleConfigurationSet.CreateDefault();
        foreach (var rule in rules)
        {
            set = set.WithEnabled(rule, true);
        }

        return set;
    }

    public static RuleConfigurationSet EnabledAll() => Enabled(
        RuleId.LowFreeSpaceMaintenancePreview,
        RuleId.SustainedCpuLoadGuidance,
        RuleId.ReversibleSyntheticCacheReset);

    public static EvidenceItem Number(
        string id,
        string targetId,
        EvidenceSource source,
        EvidenceType type,
        EvidenceStatus status,
        DateTimeOffset measuredAt,
        double value,
        EvidenceCode code = EvidenceCode.None) =>
        new(id, targetId, source, type, status, measuredAt, NumericValue: value, BooleanValue: null, code);

    public static EvidenceItem Boolean(
        string id,
        string targetId,
        EvidenceSource source,
        EvidenceType type,
        EvidenceStatus status,
        DateTimeOffset measuredAt,
        bool? value,
        EvidenceCode code = EvidenceCode.None) =>
        new(id, targetId, source, type, status, measuredAt, NumericValue: null, BooleanValue: value, code);

    public static IEnumerable<EvidenceItem> RiskEvidence(
        string targetId,
        DateTimeOffset measuredAt,
        EvidenceType? presentRisk = null,
        EvidenceStatus status = EvidenceStatus.Complete)
    {
        foreach (var riskType in EvidenceRules.RiskTypes)
        {
            var present = presentRisk == riskType;
            yield return Boolean(
                $"ev-risk-{riskType.ToString().ToLowerInvariant()}",
                targetId,
                EvidenceSource.SyntheticPolicy,
                riskType,
                status,
                measuredAt,
                present,
                present ? EvidenceCode.RiskDetected : EvidenceCode.RiskAbsent);
        }
    }

    public static EvidenceSnapshot LowSpaceSnapshot(
        DateTimeOffset? measuredAt = null,
        DateTimeOffset? capturedAt = null,
        TargetIdentity? target = null,
        double freeSpace = 7,
        double temperature = 52,
        double? tempFootprint = 250_000_000,
        bool reversible = true,
        EvidenceType? presentRisk = null,
        EvidenceStatus freeSpaceStatus = EvidenceStatus.Complete,
        double? conflictingFreeSpace = null,
        string snapshotId = "snap-low")
    {
        var resolvedTarget = target ?? Workstation;
        var resolvedMeasuredAt = (measuredAt ?? Now - TimeSpan.FromSeconds(30)).ToUniversalTime();
        var resolvedCapturedAt = (capturedAt ?? Now).ToUniversalTime();
        var items = ImmutableArray.CreateBuilder<EvidenceItem>();
        items.Add(Number("ev-free-space", resolvedTarget.Id, EvidenceSource.SyntheticCollector, EvidenceType.FreeSpacePercent, freeSpaceStatus, resolvedMeasuredAt, freeSpace, EvidenceCode.Low));
        items.Add(Number("ev-temperature", resolvedTarget.Id, EvidenceSource.SyntheticSensor, EvidenceType.TemperatureCelsius, EvidenceStatus.Complete, resolvedMeasuredAt, temperature, EvidenceCode.Healthy));
        if (tempFootprint is { } footprint)
        {
            items.Add(Number("ev-temp-footprint", resolvedTarget.Id, EvidenceSource.SyntheticInventory, EvidenceType.TempFootprintBytes, EvidenceStatus.Complete, resolvedMeasuredAt, footprint, EvidenceCode.High));
        }

        items.Add(Number("ev-cpu-load", resolvedTarget.Id, EvidenceSource.SyntheticCollector, EvidenceType.CpuLoadPercent, EvidenceStatus.Complete, resolvedMeasuredAt, 22, EvidenceCode.Healthy));
        items.Add(Number("ev-cpu-sustained", resolvedTarget.Id, EvidenceSource.SyntheticCollector, EvidenceType.CpuSustainedSeconds, EvidenceStatus.Complete, resolvedMeasuredAt, 0, EvidenceCode.Healthy));
        items.Add(Boolean("ev-reversible", resolvedTarget.Id, EvidenceSource.SyntheticPolicy, EvidenceType.ReversibleCapability, EvidenceStatus.Complete, resolvedMeasuredAt, reversible, reversible ? EvidenceCode.Supported : EvidenceCode.Unsupported));
        if (conflictingFreeSpace is { } conflicting)
        {
            items.Add(Number("ev-free-space-conflict", resolvedTarget.Id, EvidenceSource.SyntheticCollector, EvidenceType.FreeSpacePercent, EvidenceStatus.Complete, resolvedMeasuredAt, conflicting, EvidenceCode.Healthy));
        }

        items.AddRange(RiskEvidence(resolvedTarget.Id, resolvedMeasuredAt, presentRisk));
        return new EvidenceSnapshot(snapshotId, resolvedTarget, resolvedCapturedAt, items.ToImmutable(), IsSynthetic: true);
    }

    public static EvidenceSnapshot HealthySnapshot(DateTimeOffset? now = null)
    {
        var timestamp = (now ?? Now).ToUniversalTime();
        var measuredAt = timestamp - TimeSpan.FromSeconds(30);
        var items = ImmutableArray.Create(
            Number("ev-free-space", Workstation.Id, EvidenceSource.SyntheticCollector, EvidenceType.FreeSpacePercent, EvidenceStatus.Complete, measuredAt, 42, EvidenceCode.Healthy),
            Number("ev-temperature", Workstation.Id, EvidenceSource.SyntheticSensor, EvidenceType.TemperatureCelsius, EvidenceStatus.Complete, measuredAt, 48, EvidenceCode.Healthy),
            Number("ev-temp-footprint", Workstation.Id, EvidenceSource.SyntheticInventory, EvidenceType.TempFootprintBytes, EvidenceStatus.Complete, measuredAt, 0, EvidenceCode.Healthy),
            Number("ev-cpu-load", Workstation.Id, EvidenceSource.SyntheticCollector, EvidenceType.CpuLoadPercent, EvidenceStatus.Complete, measuredAt, 18, EvidenceCode.Healthy),
            Number("ev-cpu-sustained", Workstation.Id, EvidenceSource.SyntheticCollector, EvidenceType.CpuSustainedSeconds, EvidenceStatus.Complete, measuredAt, 0, EvidenceCode.Healthy),
            Boolean("ev-reversible", Workstation.Id, EvidenceSource.SyntheticPolicy, EvidenceType.ReversibleCapability, EvidenceStatus.Complete, measuredAt, true, EvidenceCode.Supported));
        return new EvidenceSnapshot("snap-healthy", Workstation, timestamp, items.AddRange(RiskEvidence(Workstation.Id, measuredAt)), IsSynthetic: true);
    }

    public static EvidenceSnapshot CpuSnapshot(DateTimeOffset? now = null, double load = 94, double sustainedSeconds = 300)
    {
        var timestamp = (now ?? Now).ToUniversalTime();
        var measuredAt = timestamp - TimeSpan.FromSeconds(30);
        var items = ImmutableArray.Create(
            Number("ev-cpu-load", Workstation.Id, EvidenceSource.SyntheticCollector, EvidenceType.CpuLoadPercent, EvidenceStatus.Complete, measuredAt, load, EvidenceCode.High),
            Number("ev-cpu-sustained", Workstation.Id, EvidenceSource.SyntheticCollector, EvidenceType.CpuSustainedSeconds, EvidenceStatus.Complete, measuredAt, sustainedSeconds, EvidenceCode.High),
            Number("ev-free-space", Workstation.Id, EvidenceSource.SyntheticCollector, EvidenceType.FreeSpacePercent, EvidenceStatus.Complete, measuredAt, 38, EvidenceCode.Healthy),
            Number("ev-temperature", Workstation.Id, EvidenceSource.SyntheticSensor, EvidenceType.TemperatureCelsius, EvidenceStatus.Complete, measuredAt, 55, EvidenceCode.Healthy),
            Number("ev-temp-footprint", Workstation.Id, EvidenceSource.SyntheticInventory, EvidenceType.TempFootprintBytes, EvidenceStatus.Complete, measuredAt, 0, EvidenceCode.Healthy),
            Boolean("ev-reversible", Workstation.Id, EvidenceSource.SyntheticPolicy, EvidenceType.ReversibleCapability, EvidenceStatus.Complete, measuredAt, false, EvidenceCode.Unsupported));
        return new EvidenceSnapshot("snap-cpu", Workstation, timestamp, items.AddRange(RiskEvidence(Workstation.Id, measuredAt)), IsSynthetic: true);
    }

    public static EvidenceSnapshot CacheSnapshot(DateTimeOffset? now = null, double stalenessMinutes = 180, double sizeMegabytes = 512, bool reversible = true)
    {
        var timestamp = (now ?? Now).ToUniversalTime();
        var measuredAt = timestamp - TimeSpan.FromSeconds(30);
        var items = ImmutableArray.Create(
            Number("ev-cache-staleness", CacheTarget.Id, EvidenceSource.SyntheticInventory, EvidenceType.CacheStalenessMinutes, EvidenceStatus.Complete, measuredAt, stalenessMinutes, EvidenceCode.High),
            Number("ev-cache-size", CacheTarget.Id, EvidenceSource.SyntheticInventory, EvidenceType.CacheSizeMegabytes, EvidenceStatus.Complete, measuredAt, sizeMegabytes, EvidenceCode.High),
            Boolean("ev-reversible", CacheTarget.Id, EvidenceSource.SyntheticPolicy, EvidenceType.ReversibleCapability, EvidenceStatus.Complete, measuredAt, reversible, reversible ? EvidenceCode.Supported : EvidenceCode.Unsupported));
        return new EvidenceSnapshot("snap-cache", CacheTarget, timestamp, items.AddRange(RiskEvidence(CacheTarget.Id, measuredAt)), IsSynthetic: true);
    }
}

internal sealed class BlockingSimulationAdapter : ISimulatedActionAdapter
{
    private int _executeCallCount;
    private int _readbackCallCount;

    public TaskCompletionSource<bool> ExecuteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<bool> ReleaseExecute { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int ExecuteCallCount => Volatile.Read(ref _executeCallCount);

    public int ReadbackCallCount => Volatile.Read(ref _readbackCallCount);

    public async Task<SimulatedActionResult> ExecuteAsync(SimulatedActionRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _executeCallCount);
        ExecuteStarted.TrySetResult(true);
        await ReleaseExecute.Task.WaitAsync(cancellationToken);
        return new SimulatedActionResult(
            SimulationActionOutcome.Succeeded,
            SimulationResultCode.Completed,
            AutomationTextKeys.ActionResultCompleted,
            DateTimeOffset.UtcNow,
            IsSimulationOnly: true,
            SupportsReversibleRecovery: true);
    }

    public Task<SimulatedReadbackResult> ReadBackAsync(SimulatedActionRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _readbackCallCount);
        return Task.FromResult(new SimulatedReadbackResult(
            ReadbackOutcome.Verified,
            ReadbackResultCode.Verified,
            AutomationTextKeys.ReadbackVerified,
            DateTimeOffset.UtcNow,
            IsSimulationOnly: true,
            ReversibleStateConfirmed: true,
            DiskSpaceFreedConfirmed: false));
    }
}
