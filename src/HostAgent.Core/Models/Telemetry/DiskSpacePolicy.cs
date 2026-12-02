namespace HostAgent.Core.Models.Telemetry;

/// <summary>Shared, read-only capacity-pressure classification; not a media-health claim.</summary>
public static class DiskSpacePolicy
{
    public const double LowSpaceUsedPercent = 95;
    public const long LowSpaceFreeBytes = 1024L * 1024 * 1024;

    /// <summary>Null recorded status supports old payloads; derive only from valid capacity inputs.</summary>
    public static bool? Classify(bool? recordedStatus, long capacityBytes, long freeBytes, double? usedPercent)
    {
        if (capacityBytes <= 0 || freeBytes < 0 || freeBytes > capacityBytes) return null;
        var percent = usedPercent ?? (100d * (capacityBytes - freeBytes) / capacityBytes);
        if (!double.IsFinite(percent) || percent is < 0 or > 100) return null;
        return recordedStatus ?? (percent >= LowSpaceUsedPercent || freeBytes < LowSpaceFreeBytes);
    }
}
