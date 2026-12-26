using System.Globalization;
using System.Runtime.InteropServices;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Live;

public sealed partial class WindowsMonitorProvider : IMonitorProvider
{
    private readonly ISystemLauncher systemLauncher;
    private readonly TimeProvider timeProvider;

    public WindowsMonitorProvider(ISystemLauncher? launcher = null, TimeProvider? clock = null)
    {
        timeProvider = clock ?? TimeProvider.System;
        systemLauncher = launcher ?? new WindowsSystemLauncher(timeProvider);
    }

    public bool IsSimulated => false;

    public Task<MonitorSnapshot> ReadAsync(CancellationToken cancellationToken) =>
        Task.Run(() => ReadCore(cancellationToken), cancellationToken);

    public Task<OperationResult> OpenDisplaySettingsAsync(CancellationToken cancellationToken) =>
        OpenDialogAsync("ActionDisplayConfig", "display-settings", SystemLaunchTarget.DisplaySettings, cancellationToken);

    public Task<OperationResult> OpenDisplaySwitchAsync(CancellationToken cancellationToken) =>
        OpenDialogAsync("ActionMonitorDisplaySwitchDialog", "display-switch", SystemLaunchTarget.DisplaySwitch, cancellationToken);

    public Task<OperationResult> OpenProjectionSettingsAsync(CancellationToken cancellationToken) =>
        OpenDialogAsync("ActionMonitorProjectionDialog", "projection-settings", SystemLaunchTarget.ProjectionSettings, cancellationToken);

    private async Task<OperationResult> OpenDialogAsync(
        string actionCode,
        string targetId,
        SystemLaunchTarget launchTarget,
        CancellationToken cancellationToken)
    {
        if (IsSimulated)
        {
            return new OperationResult(OperationOutcome.SimulationBlocked, actionCode, targetId, timeProvider.GetUtcNow(), "ErrSimulationBlocked");
        }

        if (WindowsNativeHelpers.IsRemoteSession())
        {
            return new OperationResult(OperationOutcome.Rejected, actionCode, targetId, timeProvider.GetUtcNow(), "IssueMonitorRemoteSessionProtected");
        }

        return await systemLauncher.OpenAsync(actionCode, targetId, launchTarget, null, cancellationToken).ConfigureAwait(false);
    }

    private MonitorSnapshot ReadCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var measuredAt = timeProvider.GetUtcNow();
        var remote = WindowsNativeHelpers.IsRemoteSession();
        try
        {
            var (paths, modes) = QueryActivePaths(cancellationToken);
            var primaryGdiName = TryReadPrimaryGdiName();
            var monitors = new List<MonitorRecord>(paths.Length);
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                monitors.Add(ReadMonitor(path, modes, primaryGdiName, measuredAt));
            }

            var topology = ComputeTopology(paths, monitors);
            for (var index = 0; index < monitors.Count; index++)
            {
                monitors[index] = monitors[index] with { Topology = topology };
            }

            var hasProjectionTarget = monitors.Any(monitor => monitor.IsProjectionTarget);
            var (wifiRadio, wifiLimitation) = ReadWifiRadioPresence(cancellationToken);
            var wirelessProjection = hasProjectionTarget
                ? ProjectionSupportState.Supported
                : wifiRadio == ProjectionSupportState.NotSupported
                    ? ProjectionSupportState.NotSupported
                    : ProjectionSupportState.Unknown;
            bool? targetAvailable = hasProjectionTarget
                ? true
                : wifiRadio == ProjectionSupportState.NotSupported
                    ? false
                    : null;

            var projection = new ProjectionCapability
            {
                WirelessProjection = wirelessProjection,
                WifiRadioPresent = wifiRadio,
                ProjectionTargetAvailable = targetAvailable,
                IsRemoteSession = remote,
                Source = "windows-displayconfig",
                LimitationCode = remote ? "remote_session" : wifiLimitation,
            };

            return new MonitorSnapshot
            {
                MeasuredAt = measuredAt,
                Source = "windows-displayconfig",
                Topology = topology,
                Monitors = monitors,
                Projection = projection,
                LimitationCode = projection.LimitationCode,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            var denied = WindowsNativeHelpers.IsAccessDenied(exception) ||
                (exception is DisplayConfigException display && display.Code == ErrorAccessDenied);
            return new MonitorSnapshot
            {
                MeasuredAt = measuredAt,
                Source = "windows-displayconfig",
                Projection = new ProjectionCapability
                {
                    IsRemoteSession = remote,
                    LimitationCode = denied ? "access_denied" : "display_config_unavailable",
                },
                Issues =
                [
                    new DeviceIssue(
                        denied ? "IssueAccessDenied" : "IssueMonitorDisplayConfigUnavailable",
                        IssueSeverity.Error,
                        null,
                        true),
                ],
                LimitationCode = denied ? "access_denied" : "display_config_unavailable",
            };
        }
    }

    private static (DisplayConfigPathInfo[] Paths, DisplayConfigModeInfo[] Modes) QueryActivePaths(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sizeResult = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount);
            if (sizeResult != 0)
            {
                throw new DisplayConfigException(sizeResult);
            }

            var paths = new DisplayConfigPathInfo[pathCount];
            var modes = new DisplayConfigModeInfo[modeCount];
            var queryResult = QueryDisplayConfigNative(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (queryResult == ErrorInsufficientBuffer)
            {
                continue;
            }

            if (queryResult != 0)
            {
                throw new DisplayConfigException(queryResult);
            }

            Array.Resize(ref paths, (int)pathCount);
            Array.Resize(ref modes, (int)modeCount);
            return (paths, modes);
        }

        throw new DisplayConfigException(ErrorInsufficientBuffer);
    }

    private static MonitorRecord ReadMonitor(
        DisplayConfigPathInfo path,
        DisplayConfigModeInfo[] modes,
        string? primaryGdiName,
        DateTimeOffset measuredAt)
    {
        var source = path.SourceInfo;
        var target = path.TargetInfo;
        var targetName = new DisplayConfigTargetDeviceName
        {
            Header = new DisplayConfigDeviceInfoHeader
            {
                Type = DisplayConfigGetTargetNameInfo,
                Size = (uint)Marshal.SizeOf<DisplayConfigTargetDeviceName>(),
                AdapterId = target.AdapterId,
                Id = target.Id,
            },
        };
        var targetNameOk = DisplayConfigGetTargetName(ref targetName) == 0;

        var sourceName = new DisplayConfigSourceDeviceName
        {
            Header = new DisplayConfigDeviceInfoHeader
            {
                Type = DisplayConfigGetSourceNameInfo,
                Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                AdapterId = source.AdapterId,
                Id = source.Id,
            },
        };
        var sourceNameOk = DisplayConfigGetSourceName(ref sourceName) == 0;

        var gdiName = sourceNameOk ? NullIfWhiteSpace(sourceName.ViewGdiDeviceName) : null;
        var devicePath = targetNameOk ? NullIfWhiteSpace(targetName.MonitorDevicePath) : null;
        var friendlyName = targetNameOk ? NullIfWhiteSpace(targetName.MonitorFriendlyDeviceName) : null;
        var displayName = friendlyName ?? devicePath ?? gdiName ?? "Monitor";
        var connection = MapConnectionType(target.OutputTechnology);
        var stableId = devicePath ?? string.Create(
            CultureInfo.InvariantCulture,
            $"{target.AdapterId.LowPart:X8}:{target.AdapterId.HighPart:X8}:{target.Id}");

        int? width = null;
        int? height = null;
        if (source.ModeInfoIdx < (uint)modes.Length &&
            modes[source.ModeInfoIdx].InfoType == DisplayConfigModeInfoTypeSource &&
            modes[source.ModeInfoIdx].SourceMode.Width is > 0 and <= int.MaxValue &&
            modes[source.ModeInfoIdx].SourceMode.Height is > 0 and <= int.MaxValue)
        {
            width = (int)modes[source.ModeInfoIdx].SourceMode.Width;
            height = (int)modes[source.ModeInfoIdx].SourceMode.Height;
        }

        double? refresh = null;
        if (target.RefreshRate.Denominator > 0 && target.RefreshRate.Numerator > 0)
        {
            var hz = (double)target.RefreshRate.Numerator / target.RefreshRate.Denominator;
            if (double.IsFinite(hz) && hz is > 0 and <= 1000)
            {
                refresh = Math.Round(hz, 2);
            }
        }

        var isProjectionTarget = IsProjectionTargetTechnology(target.OutputTechnology);
        var isPhysical = IsPhysicalOutputTechnology(target.OutputTechnology);
        return new MonitorRecord
        {
            Identity = new DeviceIdentity("monitor", stableId),
            IdentityFingerprint = $"{stableId}|{gdiName}|{connection}",
            DisplayName = displayName,
            ConnectionType = connection,
            Width = width,
            Height = height,
            RefreshRateHz = refresh,
            IsPrimary = gdiName is not null && string.Equals(gdiName, primaryGdiName, StringComparison.OrdinalIgnoreCase),
            IsActive = true,
            IsProjectionTarget = isProjectionTarget,
            IsPhysical = isPhysical,
            GdiDeviceName = gdiName,
            DevicePath = devicePath,
            Topology = DisplayTopology.Unknown,
            Status = DeviceStatus.Available,
            MeasuredAt = measuredAt,
            Source = "windows-displayconfig",
        };
    }

    private static string? TryReadPrimaryGdiName()
    {
        var monitor = MonitorFromPoint(new Point { X = 0, Y = 0 }, MonitorDefaultToPrimary);
        if (monitor == IntPtr.Zero)
        {
            return null;
        }

        var info = new MonitorInfoEx
        {
            Size = (uint)Marshal.SizeOf<MonitorInfoEx>(),
            DeviceName = string.Empty,
        };
        return GetMonitorInfo(monitor, ref info) ? NullIfWhiteSpace(info.DeviceName) : null;
    }

    private static DisplayTopology ComputeTopology(DisplayConfigPathInfo[] paths, IReadOnlyList<MonitorRecord> monitors)
    {
        if (paths.Length == 0)
        {
            return DisplayTopology.Unknown;
        }

        if (paths.Length == 1)
        {
            return monitors.Count == 1 && monitors[0].ConnectionType == MonitorConnectionType.Internal
                ? DisplayTopology.Internal
                : DisplayTopology.External;
        }

        var distinctSources = paths
            .Select(path => (path.SourceInfo.AdapterId.LowPart, path.SourceInfo.AdapterId.HighPart, path.SourceInfo.Id))
            .Distinct()
            .Count();
        return distinctSources == 1 ? DisplayTopology.Clone : DisplayTopology.Extend;
    }

    private static (ProjectionSupportState WifiRadio, string? Limitation) ReadWifiRadioPresence(CancellationToken cancellationToken)
    {
        try
        {
            var radios = Windows.Devices.Radios.Radio.GetRadiosAsync().AsTask().WaitAsync(cancellationToken).GetAwaiter().GetResult();
            return radios.Any(radio => radio.Kind == Windows.Devices.Radios.RadioKind.WiFi)
                ? (ProjectionSupportState.Supported, null)
                : (ProjectionSupportState.NotSupported, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return (ProjectionSupportState.Unknown, "wifi_radio_unavailable");
        }
    }

    internal static MonitorConnectionType MapConnectionType(int technology) => technology switch
    {
        TechnologyInternal or TechnologyLvds or TechnologyDisplayPortEmbedded or TechnologyUdiEmbedded => MonitorConnectionType.Internal,
        TechnologyHdmi => MonitorConnectionType.Hdmi,
        TechnologyDisplayPortExternal or TechnologyUdiExternal => MonitorConnectionType.DisplayPort,
        TechnologyDisplayPortUsbTunnel => MonitorConnectionType.Usb,
        TechnologyDvi => MonitorConnectionType.Dvi,
        TechnologyHd15 => MonitorConnectionType.Vga,
        TechnologyMiracast => MonitorConnectionType.Miracast,
        TechnologyIndirectWired or TechnologyIndirectVirtual => MonitorConnectionType.Indirect,
        _ => MonitorConnectionType.Unknown,
    };

    internal static bool IsProjectionTargetTechnology(int technology) =>
        technology == TechnologyMiracast;

    internal static bool IsPhysicalOutputTechnology(int technology) =>
        technology is not TechnologyMiracast and not TechnologyIndirectWired and not TechnologyIndirectVirtual;

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class DisplayConfigException(int code) : Exception("Windows display configuration API call failed.")
    {
        public int Code { get; } = code;
    }
}
