using System;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Services;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private DeviceCenterWindow? _deviceCenterWindow;

    private void OpenDeviceCenter()
    {
        if (_deviceCenterWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        var service = DeviceCenterService.CreateLive();
        var localization = new DeviceCenterLocalization(
            DeviceCenterLocalization.ResolveWindowsLanguage(Localization.Culture));
        var actions = new DeviceCenterWindowActions(
            service.Audio.OpenSoundSettingsAsync,
            service.Audio.SetEndpointMuteAsync,
            prompt => Messages.Show(this, prompt, T("Confirm"),
                System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Warning) ==
                System.Windows.MessageBoxResult.OK,
            service.Bluetooth.OpenSettingsAsync,
            token => service.Printers.OpenPrinterSettingsAsync(null, token),
            service.Monitors.OpenDisplaySettingsAsync,
            service.Monitors.OpenDisplaySwitchAsync,
            token => service.Peripherals.OpenDeviceSettingsAsync(null, token),
            service.Audio.SetEndpointVolumeAsync,
            prompt => Messages.Show(this, prompt, T("Confirm"),
                System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Warning) ==
                System.Windows.MessageBoxResult.OK,
            SetBluetoothRadio: service.Bluetooth.SetRadioAsync,
            ConfirmBluetoothRadio: prompt => Messages.Show(this, prompt, T("Confirm"),
                System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Warning) ==
                System.Windows.MessageBoxResult.OK);
        var window = new DeviceCenterWindow(service.GetSnapshotAsync, localization, actions) { Owner = this };
        _deviceCenterWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_deviceCenterWindow, window)) _deviceCenterWindow = null;
        };
        window.Show();
    }
}
