using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace HostAgent.DeviceControlCenter.Providers.Live;

internal interface IWindowsRadioAccess
{
    Task<RadioAccessStatus> RequestAccessAsync(CancellationToken cancellationToken);
}

internal interface IWindowsRadioDevice
{
    string InformationId { get; }

    string? Name { get; }

    RadioKind Kind { get; }

    Task<RadioAccessStatus> SetStateAsync(RadioState state, CancellationToken cancellationToken);
}

internal interface IWindowsRadioEnumerator
{
    Task<IReadOnlyList<IWindowsRadioDevice>> FindRadiosAsync(CancellationToken cancellationToken);
}

internal sealed class WinRtRadioAccess : IWindowsRadioAccess
{
    public Task<RadioAccessStatus> RequestAccessAsync(CancellationToken cancellationToken) =>
        Radio.RequestAccessAsync().AsTask().WaitAsync(cancellationToken);
}

internal sealed class WinRtRadioEnumerator : IWindowsRadioEnumerator
{
    public async Task<IReadOnlyList<IWindowsRadioDevice>> FindRadiosAsync(CancellationToken cancellationToken)
    {
        var radioInformation = await DeviceInformation.FindAllAsync(Radio.GetDeviceSelector())
            .AsTask()
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        var radios = new List<IWindowsRadioDevice>();
        foreach (var info in radioInformation)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var infoId = info.Id?.Trim();
            if (string.IsNullOrWhiteSpace(infoId))
            {
                continue;
            }

            var radio = await Radio.FromIdAsync(infoId)
                .AsTask()
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            if (radio is null)
            {
                continue;
            }

            radios.Add(new WinRtRadioDevice(infoId, radio));
        }

        return radios;
    }
}

internal sealed class WinRtRadioDevice : IWindowsRadioDevice
{
    private readonly Radio radio;

    public WinRtRadioDevice(string informationId, Radio radio)
    {
        InformationId = informationId;
        this.radio = radio;
    }

    public string InformationId { get; }

    public string? Name => radio.Name;

    public RadioKind Kind => radio.Kind;

    public async Task<RadioAccessStatus> SetStateAsync(RadioState state, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // WinRT radio mutation has no cancellation handle. Once dispatched, keep observing
        // the native operation so its per-radio reservation survives caller cancellation.
        return await radio.SetStateAsync(state).AsTask().ConfigureAwait(false);
    }
}
