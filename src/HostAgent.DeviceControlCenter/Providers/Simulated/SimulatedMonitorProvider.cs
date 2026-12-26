using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Simulated;

public sealed class SimulatedMonitorProvider(TimeProvider? clock = null) : IMonitorProvider
{
    private readonly TimeProvider timeProvider = clock ?? TimeProvider.System;

    public bool IsSimulated => true;

    public Task<MonitorSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var measuredAt = timeProvider.GetUtcNow();

        MonitorRecord Monitor(
            string id,
            string name,
            MonitorConnectionType connection,
            int width,
            int height,
            double refresh,
            bool primary,
            bool projectionTarget,
            bool physical,
            string gdi,
            string path) =>
            new()
            {
                Identity = new DeviceIdentity("monitor", id, "sim-container:" + id),
                IdentityFingerprint = id + "|" + gdi + "|" + connection,
                DisplayName = name,
                ConnectionType = connection,
                Width = width,
                Height = height,
                RefreshRateHz = refresh,
                IsPrimary = primary,
                IsActive = true,
                IsProjectionTarget = projectionTarget,
                IsPhysical = physical,
                GdiDeviceName = gdi,
                DevicePath = path,
                Topology = DisplayTopology.Extend,
                Status = DeviceStatus.Available,
                MeasuredAt = measuredAt,
                Source = "simulated",
            };

        return Task.FromResult(new MonitorSnapshot
        {
            MeasuredAt = measuredAt,
            Source = "simulated",
            Topology = DisplayTopology.Extend,
            Monitors =
            [
                Monitor("sim-monitor:internal", "Simulated Internal Display", MonitorConnectionType.Internal, 1920, 1200, 60, true, false, true, @"\\.\SIM1", @"\\?\DISPLAY#SIM-INTERNAL"),
                Monitor("sim-monitor:desk", "Simulated Desk Display", MonitorConnectionType.Hdmi, 3840, 2160, 144, false, false, true, @"\\.\SIM2", @"\\?\DISPLAY#SIM-DESK"),
                Monitor("sim-monitor:meeting", "Simulated Meeting Display", MonitorConnectionType.Miracast, 1920, 1080, 60, false, true, false, @"\\.\SIM3", @"\\?\DISPLAY#SIM-MEETING"),
            ],
            Projection = new ProjectionCapability
            {
                WirelessProjection = ProjectionSupportState.Supported,
                WifiRadioPresent = ProjectionSupportState.Supported,
                ProjectionTargetAvailable = true,
                IsRemoteSession = false,
                Source = "simulated",
            },
        });
    }

    public Task<OperationResult> OpenDisplaySettingsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionMonitorDisplayConfig", "display-settings"));

    public Task<OperationResult> OpenDisplaySwitchAsync(CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionMonitorDisplaySwitchDialog", "display-switch"));

    public Task<OperationResult> OpenProjectionSettingsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionMonitorProjectionDialog", "projection"));
}
