using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Diagnostics;

public static class MonitorDiagnostics
{
    public static MonitorSnapshot Evaluate(MonitorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var globalIssues = new IssueCollector(snapshot.Issues);
        if (snapshot.Monitors.Count == 0)
        {
            globalIssues.Add("IssueMonitorNoMonitors", IssueSeverity.Warning);
        }

        if (snapshot.Projection.IsRemoteSession)
        {
            globalIssues.Add("IssueMonitorRemoteSessionProtected", IssueSeverity.Warning, isBlocking: true);
        }

        switch (snapshot.Projection.WirelessProjection)
        {
            case ProjectionSupportState.Unknown:
                globalIssues.Add("IssueMonitorProjectionUnknown", IssueSeverity.Info);
                break;
            case ProjectionSupportState.NotSupported:
                globalIssues.Add("IssueMonitorProjectionUnsupported", IssueSeverity.Info);
                break;
            case ProjectionSupportState.Supported when snapshot.Projection.ProjectionTargetAvailable == true:
                globalIssues.Add("IssueMonitorProjectionTargetActive", IssueSeverity.Info);
                break;
        }

        if (snapshot.Topology == DisplayTopology.Unknown)
        {
            globalIssues.Add("IssueMonitorTopologyUnknown", IssueSeverity.Info);
        }

        var monitors = snapshot.Monitors.Select(monitor => EvaluateMonitor(monitor, snapshot.Topology)).ToArray();
        return snapshot with
        {
            Monitors = monitors,
            Issues = globalIssues.ToList(),
        };
    }

    private static MonitorRecord EvaluateMonitor(MonitorRecord monitor, DisplayTopology topology)
    {
        var issues = new IssueCollector(monitor.Issues);
        var status = monitor.IsActive ? DeviceStatus.Available : DeviceStatus.Unavailable;
        if (!monitor.IsActive)
        {
            issues.Add("IssueSourceUnavailable", IssueSeverity.Info, monitor.Identity.StableId);
        }

        var width = monitor.Width is > 0 ? monitor.Width : null;
        var height = monitor.Height is > 0 ? monitor.Height : null;
        if (width is null || height is null)
        {
            status = monitor.IsActive ? DeviceStatus.Partial : status;
            issues.Add("IssueMonitorDisplayConfigUnavailable", IssueSeverity.Warning, monitor.Identity.StableId);
        }

        var refresh = monitor.RefreshRateHz is > 0 and <= 1000 ? monitor.RefreshRateHz : null;
        if (refresh is null)
        {
            status = monitor.IsActive ? DeviceStatus.Partial : status;
            issues.Add("IssueMonitorRefreshUnknown", IssueSeverity.Warning, monitor.Identity.StableId);
        }

        var effectiveTopology = monitor.Topology == DisplayTopology.Unknown ? topology : monitor.Topology;
        if (effectiveTopology == DisplayTopology.Unknown)
        {
            issues.Add("IssueMonitorTopologyUnknown", IssueSeverity.Info, monitor.Identity.StableId);
        }

        if (monitor.IsProjectionTarget)
        {
            issues.Add("IssueMonitorProjectionTargetActive", IssueSeverity.Info, monitor.Identity.StableId);
        }

        return monitor with
        {
            Width = width,
            Height = height,
            RefreshRateHz = refresh,
            Topology = effectiveTopology,
            Status = status,
            Issues = issues.ToList(),
        };
    }
}
