using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Simulated;

public sealed class SimulatedBluetoothProvider(TimeProvider? clock = null) : IBluetoothProvider
{
    private readonly TimeProvider timeProvider = clock ?? TimeProvider.System;

    public bool IsSimulated => true;

    public Task<BluetoothSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var measuredAt = timeProvider.GetUtcNow();

        var adapter = new BluetoothAdapterRecord
        {
            Identity = new DeviceIdentity("bluetooth-adapter", "sim-bt:radio-1"),
            IdentityFingerprint = "sim-bt:radio-1|001122334455",
            DisplayName = "Simulated Bluetooth Adapter",
            Address = "001122334455",
            RadioState = BluetoothRadioState.On,
            IsPresent = true,
            Status = DeviceStatus.Available,
            MeasuredAt = measuredAt,
            Source = "simulated",
        };

        BluetoothDeviceRecord Device(string id, string name, BluetoothDeviceCategory category, BluetoothConnectionState state, bool paired, bool connected, string? address, int? battery)
        {
            return new BluetoothDeviceRecord
            {
                Identity = new DeviceIdentity("bluetooth-device", id),
                IdentityFingerprint = id + "|" + address,
                DisplayName = name,
                Category = category,
                ConnectionState = state,
                IsPaired = paired,
                IsConnected = connected,
                Address = address,
                Battery = battery is null ? null : new BluetoothBatteryInfo(battery.Value, "simulated", measuredAt),
                Status = DeviceStatus.Available,
                MeasuredAt = measuredAt,
                Source = "simulated",
            };
        }

        var devices = new[]
        {
            Device("sim-bt:headphones", "Simulated Headphones", BluetoothDeviceCategory.Headphones, BluetoothConnectionState.Connected, true, true, "A0B1C2D3E4F5", 78),
            Device("sim-bt:speakers", "Simulated Speakers", BluetoothDeviceCategory.Speakers, BluetoothConnectionState.Paired, true, false, "A0B1C2D3E4F6", 55),
            Device("sim-bt:mouse", "Simulated Mouse", BluetoothDeviceCategory.Mouse, BluetoothConnectionState.Paired, true, false, "A0B1C2D3E4F7", null),
            Device("sim-bt:gamepad", "Simulated Gamepad", BluetoothDeviceCategory.Gamepad, BluetoothConnectionState.Disconnected, false, false, "A0B1C2D3E4F8", null),
            Device("sim-bt:keyboard", "Simulated Keyboard", BluetoothDeviceCategory.Keyboard, BluetoothConnectionState.Connected, true, true, "A0B1C2D3E4F9", 92),
            Device("sim-bt:unknown", "Simulated Unknown Device", BluetoothDeviceCategory.Unknown, BluetoothConnectionState.Unknown, false, false, null, null),
        };

        return Task.FromResult(new BluetoothSnapshot
        {
            MeasuredAt = measuredAt,
            Source = "simulated",
            Adapters = [adapter],
            Devices = devices,
        });
    }

    public Task<OperationResult> SetRadioAsync(string adapterId, string? expectedFingerprint, bool enabled, bool confirmed, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionBluetoothRadio", adapterId));

    public Task<OperationResult> PairAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionBluetoothPair", deviceId));

    public Task<OperationResult> ConnectAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionBluetoothConnect", deviceId));

    public Task<OperationResult> DisconnectAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionBluetoothDisconnect", deviceId));

    public Task<OperationResult> RemoveAsync(string deviceId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionBluetoothRemove", deviceId));

    public Task<OperationResult> OpenSettingsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(SimulatedSupport.Blocked(timeProvider, "ActionOpenSystemDialog", "bluetooth-settings"));
}
