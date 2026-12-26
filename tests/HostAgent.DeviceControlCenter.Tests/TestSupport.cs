using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;

namespace HostAgent.DeviceControlCenter.Tests;

internal sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;

    public override DateTimeOffset GetUtcNow() => UtcNow;
}

internal static class TestSnapshots
{
    public static readonly DateTimeOffset MeasuredAt = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);

    public static AudioEndpointRecord Playback(
        string id,
        bool isDefault = false,
        bool muted = false,
        AudioEndpointState state = AudioEndpointState.Active,
        bool supportsMixer = true,
        IReadOnlyList<AudioSessionRecord>? sessions = null) => new()
    {
        Identity = new DeviceIdentity("audio-endpoint", id),
        IdentityFingerprint = $"{id}|fingerprint",
        DisplayName = $"Playback {id}",
        Status = DeviceStatus.Available,
        MeasuredAt = MeasuredAt,
        Source = "test",
        Kind = AudioEndpointKind.Playback,
        EndpointState = state,
        IsDefault = isDefault,
        Volume = state == AudioEndpointState.Active ? 0.5f : null,
        Muted = state == AudioEndpointState.Active ? muted : null,
        SupportsSessionMixer = supportsMixer,
        Sessions = sessions ?? [],
    };

    public static AudioEndpointRecord Capture(string id, bool isDefault = true) => new()
    {
        Identity = new DeviceIdentity("audio-endpoint", id),
        IdentityFingerprint = $"{id}|fingerprint",
        DisplayName = $"Capture {id}",
        Status = DeviceStatus.Available,
        MeasuredAt = MeasuredAt,
        Source = "test",
        Kind = AudioEndpointKind.Capture,
        EndpointState = AudioEndpointState.Active,
        IsDefault = isDefault,
        Volume = 0.4f,
        Muted = false,
        SupportsSessionMixer = false,
    };

    public static AudioSnapshot Audio(params AudioEndpointRecord[] endpoints) => new()
    {
        MeasuredAt = MeasuredAt,
        Source = "test",
        ServiceStatus = AudioServiceStatus.Running,
        Endpoints = endpoints,
    };

    public static BluetoothAdapterRecord Adapter(
        string id,
        BluetoothRadioState state = BluetoothRadioState.On,
        bool present = true) => new()
    {
        Identity = new DeviceIdentity("bluetooth-adapter", id),
        IdentityFingerprint = $"{id}|fingerprint",
        DisplayName = $"Adapter {id}",
        Address = "001122334455",
        RadioState = state,
        IsPresent = present,
        Status = DeviceStatus.Available,
        MeasuredAt = MeasuredAt,
        Source = "test",
    };

    public static BluetoothDeviceRecord BluetoothDevice(
        string id,
        BluetoothConnectionState state = BluetoothConnectionState.Connected,
        bool paired = true,
        bool connected = false,
        BluetoothDeviceCategory category = BluetoothDeviceCategory.Headphones,
        BluetoothBatteryInfo? battery = null) => new()
    {
        Identity = new DeviceIdentity("bluetooth-device", id),
        IdentityFingerprint = $"{id}|fingerprint",
        DisplayName = $"Device {id}",
        Category = category,
        ConnectionState = state,
        IsPaired = paired,
        IsConnected = connected,
        Battery = battery,
        Status = DeviceStatus.Available,
        MeasuredAt = MeasuredAt,
        Source = "test",
    };

    public static BluetoothSnapshot Bluetooth(
        IReadOnlyList<BluetoothAdapterRecord>? adapters = null,
        IReadOnlyList<BluetoothDeviceRecord>? devices = null) => new()
    {
        MeasuredAt = MeasuredAt,
        Source = "test",
        Adapters = adapters ?? [],
        Devices = devices ?? [],
    };

    public static PrinterRecord Printer(
        string id,
        bool isDefault = false,
        PrinterAvailability availability = PrinterAvailability.Available,
        int? jobCount = 0,
        IReadOnlyList<PrinterSupplyInfo>? supplies = null,
        IReadOnlyList<PrintJobRecord>? jobs = null) => new()
    {
        Identity = new DeviceIdentity("printer", id),
        IdentityFingerprint = $"{id}|fingerprint",
        DisplayName = $"Printer {id}",
        IsDefault = isDefault,
        Availability = availability,
        JobCount = jobCount,
        Supplies = supplies ?? [new PrinterSupplyInfo("toner", "present", false, false)],
        Jobs = jobs ?? [],
        Status = DeviceStatus.Available,
        MeasuredAt = MeasuredAt,
        Source = "test",
    };

    public static ScannerRecord Scanner(string id, bool present = true) => new()
    {
        Identity = new DeviceIdentity("scanner", id),
        IdentityFingerprint = $"{id}|fingerprint",
        DisplayName = $"Scanner {id}",
        IsPresent = present,
        Status = present ? DeviceStatus.Available : DeviceStatus.Unavailable,
        MeasuredAt = MeasuredAt,
        Source = "test",
    };

    public static PrinterSnapshot Printers(
        IReadOnlyList<PrinterRecord>? printers = null,
        IReadOnlyList<ScannerRecord>? scanners = null,
        bool? spoolerRunning = true) => new()
    {
        MeasuredAt = MeasuredAt,
        Source = "test",
        SpoolerRunning = spoolerRunning,
        Printers = printers ?? [],
        Scanners = scanners ?? [],
    };

    public static MonitorRecord Monitor(
        string id,
        bool active = true,
        bool primary = false,
        int? width = 1920,
        int? height = 1080,
        double? refresh = 60,
        bool projectionTarget = false,
        MonitorConnectionType connection = MonitorConnectionType.Hdmi,
        DisplayTopology topology = DisplayTopology.Extend) => new()
    {
        Identity = new DeviceIdentity("monitor", id),
        IdentityFingerprint = $"{id}|fingerprint",
        DisplayName = $"Monitor {id}",
        ConnectionType = connection,
        Width = width,
        Height = height,
        RefreshRateHz = refresh,
        IsPrimary = primary,
        IsActive = active,
        IsProjectionTarget = projectionTarget,
        Topology = topology,
        Status = active ? DeviceStatus.Available : DeviceStatus.Unavailable,
        MeasuredAt = MeasuredAt,
        Source = "test",
    };

    public static MonitorSnapshot Monitors(
        IReadOnlyList<MonitorRecord>? monitors = null,
        ProjectionCapability? projection = null,
        DisplayTopology topology = DisplayTopology.Extend) => new()
    {
        MeasuredAt = MeasuredAt,
        Source = "test",
        Topology = topology,
        Monitors = monitors ?? [],
        Projection = projection ?? new ProjectionCapability
        {
            WirelessProjection = ProjectionSupportState.Supported,
            WifiRadioPresent = ProjectionSupportState.Supported,
        },
    };

    public static PeripheralRecord Peripheral(
        string id,
        PeripheralPresence presence = PeripheralPresence.Present,
        PeripheralCategory category = PeripheralCategory.Keyboard,
        int? problemCode = null,
        string? containerId = null) => new()
    {
        Identity = new DeviceIdentity("peripheral", id, containerId),
        IdentityFingerprint = $"{id}|fingerprint",
        DisplayName = $"Peripheral {id}",
        Category = category,
        Presence = presence,
        ProblemCode = problemCode,
        Status = presence == PeripheralPresence.Present ? DeviceStatus.Available : DeviceStatus.Unavailable,
        MeasuredAt = MeasuredAt,
        Source = "test",
    };

    public static PeripheralSnapshot Peripherals(params PeripheralRecord[] peripherals) => new()
    {
        MeasuredAt = MeasuredAt,
        Source = "test",
        Peripherals = peripherals,
    };

    public static OperationGuard Guard(
        bool simulated = false,
        bool requiresConfirmation = false,
        bool confirmed = false,
        string? fingerprint = "fp-current",
        TimeProvider? clock = null) => new(
        "ActionTest",
        "target-1",
        fingerprint,
        simulated,
        requiresConfirmation,
        confirmed,
        clock ?? new FixedTimeProvider(MeasuredAt));
}
