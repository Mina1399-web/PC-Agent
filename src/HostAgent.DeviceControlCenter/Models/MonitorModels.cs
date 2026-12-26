namespace HostAgent.DeviceControlCenter.Models;

public enum MonitorConnectionType
{
    Hdmi,
    DisplayPort,
    Internal,
    Miracast,
    Usb,
    Dvi,
    Vga,
    WirelessDock,
    Indirect,
    Unknown,
}

public enum DisplayTopology
{
    Internal,
    Clone,
    Extend,
    External,
    Unknown,
}

public enum ProjectionSupportState
{
    Supported,
    NotSupported,
    Unknown,
}

public sealed record MonitorRecord : DeviceRecord
{
    public MonitorConnectionType ConnectionType { get; init; } = MonitorConnectionType.Unknown;

    public int? Width { get; init; }

    public int? Height { get; init; }

    public double? RefreshRateHz { get; init; }

    public bool IsPrimary { get; init; }

    public bool IsActive { get; init; } = true;

    public bool IsProjectionTarget { get; init; }

    public bool IsPhysical { get; init; } = true;

    public string? GdiDeviceName { get; init; }

    public string? DevicePath { get; init; }

    public DisplayTopology Topology { get; init; } = DisplayTopology.Unknown;
}

public sealed record ProjectionCapability
{
    public ProjectionSupportState WirelessProjection { get; init; } = ProjectionSupportState.Unknown;

    public ProjectionSupportState WifiRadioPresent { get; init; } = ProjectionSupportState.Unknown;

    public bool? ProjectionTargetAvailable { get; init; }

    public bool IsRemoteSession { get; init; }

    public string Source { get; init; } = "windows";

    public string? LimitationCode { get; init; }
}

public sealed record MonitorSnapshot
{
    public required DateTimeOffset MeasuredAt { get; init; }

    public required string Source { get; init; }

    public DisplayTopology Topology { get; init; } = DisplayTopology.Unknown;

    public IReadOnlyList<MonitorRecord> Monitors { get; init; } = [];

    public ProjectionCapability Projection { get; init; } = new();

    public IReadOnlyList<DeviceIssue> Issues { get; init; } = [];

    public string? LimitationCode { get; init; }
}
