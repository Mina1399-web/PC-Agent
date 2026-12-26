using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace HostAgent.DeviceControlCenter.Providers.Live;

internal interface IWindowsBluetoothPairingAccess
{
    Task<IWindowsBluetoothPairingDevice?> ResolveDeviceAsync(string deviceId, CancellationToken cancellationToken);
}

internal interface IWindowsBluetoothPairingDevice
{
    string Id { get; }

    string? Address { get; }

    Task<DevicePairingResultStatus> PairAsync();

    Task<DeviceUnpairingResultStatus> UnpairAsync();
}

internal sealed class WinRtBluetoothPairingAccess : IWindowsBluetoothPairingAccess
{
    public async Task<IWindowsBluetoothPairingDevice?> ResolveDeviceAsync(string deviceId, CancellationToken cancellationToken)
    {
        var information = await DeviceInformation.CreateFromIdAsync(deviceId, WindowsBluetoothProvider.RequestedDeviceProperties)
            .AsTask()
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (information?.Pairing is null)
        {
            return null;
        }

        return new WinRtBluetoothPairingDevice(information, information.Pairing);
    }
}

internal sealed class WinRtBluetoothPairingDevice : IWindowsBluetoothPairingDevice
{
    private readonly DeviceInformation information;
    private readonly DeviceInformationPairing pairing;

    public WinRtBluetoothPairingDevice(DeviceInformation information, DeviceInformationPairing pairing)
    {
        this.information = information;
        this.pairing = pairing;
        Id = information.Id?.Trim() ?? string.Empty;
        Address = WindowsBluetoothProvider.NormalizeAddress(
            WindowsBluetoothProvider.TryReadString(information, "System.Devices.Aep.DeviceAddress"));
    }

    public string Id { get; }

    public string? Address { get; }

    public async Task<DevicePairingResultStatus> PairAsync()
    {
        var result = await pairing.PairAsync().AsTask().ConfigureAwait(false);
        return result.Status;
    }

    public async Task<DeviceUnpairingResultStatus> UnpairAsync()
    {
        var result = await pairing.UnpairAsync().AsTask().ConfigureAwait(false);
        return result.Status;
    }
}
