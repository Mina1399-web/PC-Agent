namespace HostAgent.DeviceControlCenter.Models;

public enum PeripheralCategory
{
    Usb,
    Keyboard,
    Mouse,
    Gamepad,
    Webcam,
    Dock,
    Other,
    Unknown,
}

public enum PeripheralPresence
{
    Present,
    Historical,
    DriverOnly,
    Unknown,
}

public sealed record PeripheralDriverInfo(string? Provider, string? Version, string? Date, string? ServiceName);

public sealed record PeripheralRecord : DeviceRecord
{
    public PeripheralCategory Category { get; init; } = PeripheralCategory.Unknown;

    public PeripheralPresence Presence { get; init; } = PeripheralPresence.Unknown;

    public string? ConnectionType { get; init; }

    public string? EnumeratorName { get; init; }

    public string? DeviceClass { get; init; }

    public string? Manufacturer { get; init; }

    public int? ProblemCode { get; init; }

    public PeripheralDriverInfo? Driver { get; init; }

    public string? InstanceId { get; init; }
}

public sealed record PeripheralSnapshot
{
    public required DateTimeOffset MeasuredAt { get; init; }

    public required string Source { get; init; }

    public IReadOnlyList<PeripheralRecord> Peripherals { get; init; } = [];

    public IReadOnlyList<DeviceIssue> Issues { get; init; } = [];

    public string? LimitationCode { get; init; }
}
