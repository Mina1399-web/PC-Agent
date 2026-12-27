using System.Collections.Immutable;

namespace HostAgent.AutomationCenter;

public sealed record EvidenceItem(
    string Id,
    string TargetId,
    EvidenceSource Source,
    EvidenceType Type,
    EvidenceStatus Status,
    DateTimeOffset MeasuredAtUtc,
    double? NumericValue = null,
    bool? BooleanValue = null,
    EvidenceCode Code = EvidenceCode.None)
{
    public const int MaxIdLength = 80;

    public bool IsValid(out string errorKey)
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > MaxIdLength || HasControlCharacter(Id))
        {
            errorKey = "Automation.Validation.InvalidEvidence";
            return false;
        }

        if (string.IsNullOrWhiteSpace(TargetId) || TargetId.Length > TargetIdentity.MaxIdLength)
        {
            errorKey = "Automation.Validation.InvalidEvidence";
            return false;
        }

        if (!Enum.IsDefined(Source) || !Enum.IsDefined(Type) || !Enum.IsDefined(Status) || !Enum.IsDefined(Code))
        {
            errorKey = "Automation.Validation.InvalidEvidence";
            return false;
        }

        if (MeasuredAtUtc == default || MeasuredAtUtc.Offset != TimeSpan.Zero)
        {
            errorKey = "Automation.Validation.NonUtcTimestamp";
            return false;
        }

        if (EvidenceRules.IsNumericType(Type))
        {
            if (BooleanValue is not null)
            {
                errorKey = "Automation.Validation.InvalidEvidence";
                return false;
            }

            if (Status == EvidenceStatus.Complete)
            {
                if (NumericValue is not { } numeric || !double.IsFinite(numeric) || !IsInBoundedRange(Type, numeric))
                {
                    errorKey = "Automation.Validation.InvalidEvidence";
                    return false;
                }
            }
            else if (NumericValue is { } partialNumeric && (!double.IsFinite(partialNumeric) || !IsInBoundedRange(Type, partialNumeric)))
            {
                errorKey = "Automation.Validation.InvalidEvidence";
                return false;
            }
        }
        else if (EvidenceRules.IsBooleanType(Type))
        {
            if (NumericValue is not null || (Status == EvidenceStatus.Complete && BooleanValue is null))
            {
                errorKey = "Automation.Validation.InvalidEvidence";
                return false;
            }
        }
        else
        {
            errorKey = "Automation.Validation.InvalidEvidence";
            return false;
        }

        errorKey = string.Empty;
        return true;
    }

    private static bool IsInBoundedRange(EvidenceType type, double value) => type switch
    {
        EvidenceType.FreeSpacePercent => value is >= 0 and <= 100,
        EvidenceType.TemperatureCelsius => value is >= -50 and <= 150,
        EvidenceType.TempFootprintBytes => value is >= 0 and <= 1_000_000_000_000_000,
        EvidenceType.CpuLoadPercent => value is >= 0 and <= 100,
        EvidenceType.CpuSustainedSeconds => value is >= 0 and <= 604_800,
        EvidenceType.CacheStalenessMinutes => value is >= 0 and <= 525_600,
        EvidenceType.CacheSizeMegabytes => value is >= 0 and <= 1_048_576,
        _ => false
    };

    private static bool HasControlCharacter(string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character))
            {
                return true;
            }
        }

        return false;
    }
}

public sealed record EvidenceSnapshot(
    string SnapshotId,
    TargetIdentity Target,
    DateTimeOffset CapturedAtUtc,
    ImmutableArray<EvidenceItem> Items,
    bool IsSynthetic = true)
{
    public const int MaxSnapshotIdLength = 80;

    public bool IsValid(out BlockReason blockReason, out string errorKey)
    {
        errorKey = string.Empty;
        if (string.IsNullOrWhiteSpace(SnapshotId) || SnapshotId.Length > MaxSnapshotIdLength || HasControlCharacter(SnapshotId))
        {
            blockReason = BlockReason.InvalidInput;
            errorKey = "Automation.Validation.InvalidSnapshot";
            return false;
        }

        if (Target is null || !Target.IsValid(out errorKey))
        {
            blockReason = BlockReason.InvalidTargetIdentity;
            return false;
        }

        if (CapturedAtUtc == default || CapturedAtUtc.Offset != TimeSpan.Zero)
        {
            blockReason = BlockReason.InvalidInput;
            errorKey = "Automation.Validation.NonUtcTimestamp";
            return false;
        }

        if (!IsSynthetic)
        {
            blockReason = BlockReason.InvalidInput;
            errorKey = "Automation.Validation.NonSyntheticTarget";
            return false;
        }

        if (Items.IsDefault)
        {
            blockReason = BlockReason.InvalidInput;
            errorKey = "Automation.Validation.InvalidSnapshot";
            return false;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Items)
        {
            if (item is null || !item.IsValid(out errorKey))
            {
                blockReason = BlockReason.InvalidInput;
                if (string.IsNullOrEmpty(errorKey))
                {
                    errorKey = "Automation.Validation.InvalidEvidence";
                }

                return false;
            }

            if (!string.Equals(item.TargetId, Target.Id, StringComparison.Ordinal))
            {
                blockReason = BlockReason.InvalidTargetIdentity;
                errorKey = "Automation.Validation.TargetMismatch";
                return false;
            }

            if (!ids.Add(item.Id))
            {
                blockReason = BlockReason.InvalidInput;
                errorKey = "Automation.Validation.InvalidEvidence";
                return false;
            }
        }

        blockReason = BlockReason.None;
        errorKey = string.Empty;
        return true;
    }

    private static bool HasControlCharacter(string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character))
            {
                return true;
            }
        }

        return false;
    }
}
