namespace HostAgent.DeviceControlCenter.Models;

public sealed record SectionSummary(
    string SectionCode,
    DeviceStatus Status,
    int TotalCount,
    int ProblemCount,
    IReadOnlyList<DeviceIssue> Issues);

public sealed record DeviceCenterOverview
{
    public required DateTimeOffset MeasuredAt { get; init; }

    public required DeviceStatus Status { get; init; }

    public IReadOnlyList<SectionSummary> Sections { get; init; } = [];

    public IReadOnlyList<DeviceIssue> Issues { get; init; } = [];

    public int DeviceCount { get; init; }

    public int ProblemCount { get; init; }
}

public sealed record DeviceCenterSnapshot
{
    public required DateTimeOffset MeasuredAt { get; init; }

    public required AudioSnapshot Audio { get; init; }

    public required BluetoothSnapshot Bluetooth { get; init; }

    public required PrinterSnapshot Printers { get; init; }

    public required MonitorSnapshot Monitors { get; init; }

    public required PeripheralSnapshot Peripherals { get; init; }

    public required DeviceCenterOverview Overview { get; init; }
}
