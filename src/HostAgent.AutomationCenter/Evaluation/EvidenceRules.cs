using System.Collections.Immutable;

namespace HostAgent.AutomationCenter;

public static class EvidenceRules
{
    public static readonly ImmutableArray<EvidenceType> RiskTypes = ImmutableArray.Create(
        EvidenceType.SecurityRisk,
        EvidenceType.FirmwareRisk,
        EvidenceType.PrivilegeRisk,
        EvidenceType.DestructiveIntent,
        EvidenceType.UnknownRisk);

    public static bool IsNumericType(EvidenceType type) => type switch
    {
        EvidenceType.FreeSpacePercent or
        EvidenceType.TemperatureCelsius or
        EvidenceType.TempFootprintBytes or
        EvidenceType.CpuLoadPercent or
        EvidenceType.CpuSustainedSeconds or
        EvidenceType.CacheStalenessMinutes or
        EvidenceType.CacheSizeMegabytes => true,
        _ => false
    };

    public static bool IsBooleanType(EvidenceType type) => type switch
    {
        EvidenceType.SecurityRisk or
        EvidenceType.FirmwareRisk or
        EvidenceType.PrivilegeRisk or
        EvidenceType.DestructiveIntent or
        EvidenceType.UnknownRisk or
        EvidenceType.ReversibleCapability => true,
        _ => false
    };

    public static bool IsRiskType(EvidenceType type) => RiskTypes.Contains(type);

    public static FreshnessState GetFreshness(DateTimeOffset measuredAtUtc, DateTimeOffset nowUtc, TimeSpan maxAge)
    {
        if (measuredAtUtc == default)
        {
            return FreshnessState.Missing;
        }

        var age = nowUtc - measuredAtUtc;
        if (age < TimeSpan.Zero)
        {
            return FreshnessState.FutureTimestamp;
        }

        return age > maxAge ? FreshnessState.Stale : FreshnessState.Fresh;
    }

    public static InsufficientReason GetInsufficientReason(EvidenceStatus status) => status switch
    {
        EvidenceStatus.Complete => InsufficientReason.None,
        EvidenceStatus.Partial => InsufficientReason.PartialEvidence,
        EvidenceStatus.Unavailable => InsufficientReason.UnavailableEvidence,
        EvidenceStatus.Denied => InsufficientReason.DeniedEvidence,
        EvidenceStatus.Uncertain => InsufficientReason.UncertainEvidence,
        _ => InsufficientReason.InvalidValue
    };

    public static BlockReason GetRiskBlockReason(EvidenceType type) => type switch
    {
        EvidenceType.SecurityRisk => BlockReason.SecurityRisk,
        EvidenceType.FirmwareRisk => BlockReason.FirmwareRisk,
        EvidenceType.PrivilegeRisk => BlockReason.PrivilegeRisk,
        EvidenceType.DestructiveIntent => BlockReason.DestructiveIntent,
        EvidenceType.UnknownRisk => BlockReason.UnknownRisk,
        _ => BlockReason.None
    };

    public static bool IsRiskPresent(EvidenceItem item) =>
        item.BooleanValue == true || item.Code == EvidenceCode.RiskDetected;

    public static bool HasConflict(EvidenceSnapshot snapshot, out EvidenceType conflictingType)
    {
        foreach (var group in snapshot.Items.GroupBy(item => item.Type))
        {
            var first = group.First();
            foreach (var item in group.Skip(1))
            {
                if (!EquivalentForConflictCheck(first, item))
                {
                    conflictingType = group.Key;
                    return true;
                }
            }
        }

        conflictingType = default;
        return false;
    }

    public static EvidenceItem? Find(EvidenceSnapshot snapshot, EvidenceType type) =>
        snapshot.Items.FirstOrDefault(item => item.Type == type);

    public static ImmutableArray<EvidenceSummaryItem> BuildSummary(
        EvidenceSnapshot? snapshot,
        TimeSpan maxAge,
        DateTimeOffset nowUtc)
    {
        if (snapshot is null || snapshot.Items.IsDefault || snapshot.Items.Length == 0)
        {
            return ImmutableArray<EvidenceSummaryItem>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<EvidenceSummaryItem>(snapshot.Items.Length);
        foreach (var item in snapshot.Items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || item.MeasuredAtUtc == default || item.MeasuredAtUtc.Offset != TimeSpan.Zero)
            {
                continue;
            }

            var freshness = GetFreshness(item.MeasuredAtUtc, nowUtc, maxAge);
            builder.Add(new EvidenceSummaryItem(
                item.Id,
                item.Source,
                item.Type,
                item.Status,
                freshness,
                item.MeasuredAtUtc,
                item.NumericValue,
                item.BooleanValue,
                item.Code,
                AutomationTextKeys.EvidenceType(item.Type)));
        }

        return builder.ToImmutable();
    }

    private static bool EquivalentForConflictCheck(EvidenceItem left, EvidenceItem right) =>
        left.Status == right.Status &&
        left.Code == right.Code &&
        Nullable.Equals(left.NumericValue, right.NumericValue) &&
        left.BooleanValue == right.BooleanValue;
}
