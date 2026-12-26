namespace HostAgent.DeviceControlCenter.Models;

public enum BluetoothRadioState
{
    Unknown,
    Off,
    On,
    Disabled,
}

public enum BluetoothConnectionState
{
    Paired,
    Connected,
    Disconnected,
    Unknown,
}

public enum BluetoothDeviceCategory
{
    Headphones,
    Speakers,
    Mouse,
    Keyboard,
    Gamepad,
    Other,
    Unknown,
}

public sealed record BluetoothBatteryInfo(int Percent, string Source, DateTimeOffset MeasuredAt);

public sealed record BluetoothAdapterRecord : DeviceRecord
{
    public required string Address { get; init; }

    public BluetoothRadioState RadioState { get; init; } = BluetoothRadioState.Unknown;

    public bool IsPresent { get; init; } = true;
}

public sealed record BluetoothDeviceRecord : DeviceRecord
{
    public BluetoothDeviceCategory Category { get; init; } = BluetoothDeviceCategory.Unknown;

    public BluetoothConnectionState ConnectionState { get; init; } = BluetoothConnectionState.Unknown;

    public bool IsPaired { get; init; }

    public bool IsConnected { get; init; }

    public bool IsLowEnergy { get; init; }

    public string? Address { get; init; }

    public BluetoothBatteryInfo? Battery { get; init; }
}

public sealed record BluetoothSnapshot
{
    public required DateTimeOffset MeasuredAt { get; init; }

    public required string Source { get; init; }

    public IReadOnlyList<BluetoothAdapterRecord> Adapters { get; init; } = [];

    public IReadOnlyList<BluetoothDeviceRecord> Devices { get; init; } = [];

    public IReadOnlyList<DeviceIssue> Issues { get; init; } = [];

    public bool AdaptersComplete { get; init; } = true;

    public bool DevicesComplete { get; init; } = true;

    public bool EnumerationComplete => AdaptersComplete && DevicesComplete;

    public string? LimitationCode { get; init; }
}
