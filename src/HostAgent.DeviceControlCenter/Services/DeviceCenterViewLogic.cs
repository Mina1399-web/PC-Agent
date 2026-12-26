using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Services;

public enum DeviceFilter
{
    All,
    Problems,
    Available,
    Unavailable,
    NotSupported,
}

public static class DeviceCenterViewLogic
{
    public static bool MatchesFilter(DeviceStatus status, bool hasProblems, DeviceFilter filter) => filter switch
    {
        DeviceFilter.All => true,
        DeviceFilter.Problems => hasProblems ||
            status is DeviceStatus.Error or DeviceStatus.Partial or DeviceStatus.Unavailable or DeviceStatus.Stale,
        DeviceFilter.Available => status == DeviceStatus.Available,
        DeviceFilter.Unavailable => status == DeviceStatus.Unavailable,
        DeviceFilter.NotSupported => status == DeviceStatus.NotSupported,
        _ => true,
    };

    public static bool HasProblems(DeviceStatus status, IEnumerable<DeviceIssue> issues) =>
        status is DeviceStatus.Error or DeviceStatus.Partial or DeviceStatus.Unavailable or DeviceStatus.Stale ||
        issues.Any(issue => issue.Severity != IssueSeverity.Info);

    public static bool MatchesSearch(string? query, params string?[] values)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var trimmed = query.Trim();
        return values.Any(value =>
            !string.IsNullOrWhiteSpace(value) &&
            value.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public static string StatusKey(DeviceStatus status) => status switch
    {
        DeviceStatus.Available => "StatusAvailable",
        DeviceStatus.Partial => "StatusPartial",
        DeviceStatus.NotSupported => "StatusNotSupported",
        DeviceStatus.Unavailable => "StatusUnavailable",
        DeviceStatus.Stale => "StatusStale",
        DeviceStatus.Error => "StatusError",
        _ => "StatusUnavailable",
    };

    public static string SeverityKey(IssueSeverity severity) => severity switch
    {
        IssueSeverity.Error => "SeverityError",
        IssueSeverity.Warning => "SeverityWarning",
        _ => "SeverityInfo",
    };

    public static string LocalizeOrCode(DeviceCenterLocalization localization, string key) =>
        DeviceCenterLocalization.HasKey(key) ? localization.Text(key) : key;

    public static bool RequiresRefreshAfterOperation(OperationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.SystemMayHaveChanged ||
            result.Outcome is not (OperationOutcome.SimulationBlocked or OperationOutcome.Cancelled
                or OperationOutcome.ConfirmationRequired or OperationOutcome.Rejected);
    }

    public static string OperationOutcomeKey(OperationOutcome outcome) => outcome switch
    {
        OperationOutcome.Accepted => "OpAccepted",
        OperationOutcome.Confirmed => "OpConfirmed",
        OperationOutcome.Rejected => "OpRejected",
        OperationOutcome.Failed => "OpFailed",
        OperationOutcome.Unsupported => "OpUnsupported",
        OperationOutcome.StaleIdentity => "OpStaleIdentity",
        OperationOutcome.Cancelled => "OpCancelled",
        OperationOutcome.ReadbackFailed => "OpReadbackFailed",
        OperationOutcome.ConfirmationRequired => "OpConfirmationRequired",
        OperationOutcome.SimulationBlocked => "OpSimulationBlocked",
        _ => "OpFailed",
    };

    public static string DescribeOperationResult(DeviceCenterLocalization localization, OperationResult result)
    {
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(result);
        var outcomeKey = OperationOutcomeKey(result.Outcome);
        var actionLabel = string.IsNullOrWhiteSpace(result.ActionCode)
            ? localization.Text("CommonOperationResult")
            : DeviceCenterLocalization.HasKey(result.ActionCode)
                ? localization.Text(result.ActionCode)
                : result.ActionCode;
        var parts = new List<string> { localization.Text(outcomeKey) };
        if (!string.IsNullOrWhiteSpace(result.MessageCode) &&
            !string.Equals(result.MessageCode, outcomeKey, StringComparison.Ordinal))
        {
            parts.Add(LocalizeOrCode(localization, result.MessageCode));
        }

        if (string.Equals(result.Detail, "system_dialog_opened", StringComparison.Ordinal))
        {
            parts.Add(localization.Text("OpSystemDialogOpened"));
        }

        if (string.Equals(result.Detail, "write_confirmed_after_cancel", StringComparison.Ordinal))
        {
            parts.Add(localization.Text("OpWriteConfirmedAfterCancel"));
        }

        if (result.SystemMayHaveChanged)
        {
            parts.Add(localization.Text("OpSystemMayHaveChanged"));
        }

        if (!string.IsNullOrWhiteSpace(result.ReadbackSummary))
        {
            parts.Add($"{localization.Text("CommonOperationResult")}: {result.ReadbackSummary}");
        }

        return $"{actionLabel}: {string.Join(" — ", parts)}";
    }
}
